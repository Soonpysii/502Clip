using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;
using AgyClip.Services.RemoteDesktop;
using AgyClip.Views.Controllers;
using AgyClip.Views.Controls;
using Cursors = System.Windows.Input.Cursors;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;
using Image = System.Windows.Controls.Image;
using MouseButton = System.Windows.Input.MouseButton;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;

namespace AgyClip.Views;

/// <summary>
/// Clean Windows mstsc-style LAN Remote Desktop Viewer Window:
/// - Zero-copy Direct3D 11 HwndHost SwapChain + DXVA11 GPU decode (~2 ms at 3440x1440!)
/// - Native Win32 OS hardware cursor rendering (0 ms mouse trail lag)
/// - Un-trappable fullscreen with owned floating top bar (escapes via F11, Ctrl+Alt+Esc/Home/Break/Enter, or top edge hover)
/// - Seamless WriteableBitmap fallback if D3D11 SwapChain is unavailable on unusual drivers.
/// </summary>
public partial class RemoteDesktopViewerWindow : Window
{
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_MOUSEHWHEEL = 0x020E;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const ushort VK_CANCEL = 0x03;
    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_PAUSE = 0x13;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_HOME = 0x24;
    private const ushort VK_INSERT = 0x2D;
    private const ushort VK_F11 = 0x7A;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)] private struct WIN32_POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct WIN32_RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public WIN32_RECT rcMonitor;
        public WIN32_RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out WIN32_POINT pt);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll")] private static extern short GetKeyState(int nVirtKey);
    [DllImport("imm32.dll")] private static extern IntPtr ImmAssociateContext(IntPtr hWnd, IntPtr hIMC);

    private readonly RemoteDesktopClientSession _session;
    private readonly AirDropService _airDropService;
    private readonly IAppSettingsStore _settingsStore;
    private readonly bool _keepSessionAliveOnClose;
    private readonly RemoteKeyboardHook _keyboardHook;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _privacyTimeoutTimer;
    private readonly DispatcherTimer _recordTimer;
    private readonly DispatcherTimer _fullscreenPollTimer;
    private readonly object _renderQueueLock = new();
    private readonly object _cursorMoveLock = new();
    private RemoteCursorMoveMessage _pendingCursorMove;
    private int _cursorMoveScheduled;
    private readonly Dictionary<ulong, (BitmapSource Image, short HotX, short HotY)> _cursorCache = new();

    private readonly RemoteVideoHwndHost _videoHost;
    private readonly Grid _surfaceContainer;
    private readonly Image _remoteImage;
    private readonly Canvas _cursorCanvas;
    private readonly Image _remoteCursorImage;

    private RemoteDesktopFullscreenBarWindow? _fullscreenBar;
    private RemoteDesktopSessionRecorder? _sessionRecorder;
    private System.Windows.Controls.ContextMenu? _recordAudioMenu;
    private System.Windows.Controls.ContextMenu? _subtitleMenu;
    private RemoteSubtitleQuickInputWindow? _subtitleQuickInput;
    private RemoteSubtitleOverlayManager? _subtitleOverlay;
    private RemoteLiveSubtitleSession? _subtitleSession;
    private CancellationTokenSource? _subtitleDownloadCts;
    private bool _isSubtitleDownloading;
    private int _subtitleDownloadPct;
    private Window? _floatingToast;
    private TextBlock? _floatingToastText;
    private System.Windows.Controls.Button? _floatingToastActionBtn;
    private Action? _floatingToastAction;
    private HwndSource? _hwndSource;
    private WriteableBitmap? _frameBitmap;
    private int _pendingWidth;
    private int _pendingHeight;
    private bool _pendingFullRedraw;
    private readonly List<Rectangle> _pendingDirtyRects = new(64);
    private int _renderScheduled;

    private bool _usingGpuHost;
    private bool _isFullscreen;
    private bool _isLoadingControls;
    private bool _hasRemoteHardwareCursor;
    private bool _isPrivacyScreenActive;
    private bool _isPrivacyScreenPending;
    private bool _isRecordingFinalizing;
    private bool _recordDotVisible = true;
    private bool _lastElevationWarningShown;
    private bool _lastIsForegroundElevated;
    private bool _lastIsSecureDesktop;
    private bool _lastIsSystemServiceActive;
    private int _sessionTornDown;
    private ulong _activeCursorHash;
    private long _fullscreenBarRevealUntilMs;
    private long _fullscreenLastTopHoverMs;
    private WIN32_RECT _fullscreenMonPx;
    private WindowState _restoreWindowState;
    private WindowStyle _restoreWindowStyle;
    private ResizeMode _restoreResizeMode;
    private Rect _restoreBounds;

    public string HostDeviceId => _session.HostDeviceId;
    public bool IsClipboardSyncEnabled => _settingsStore.Current.RemoteDesktopClipboardSync;
    public RemoteD3d11VideoRenderer? GpuRenderer => _videoHost.IsHardwareRendererReady ? _videoHost.Renderer : null;

    public event EventHandler? ViewerActivatedForClipboardSync;
    public event EventHandler? BeforePasteShortcut;
    public event EventHandler<string>? RecordingSaved;

    public RemoteDesktopViewerWindow(
        RemoteDesktopClientSession session,
        AirDropService airDropService,
        IAppSettingsStore settingsStore,
        bool keepSessionAliveOnClose = false)
    {
        InitializeComponent();
        _session = session;
        _airDropService = airDropService;
        _settingsStore = settingsStore;
        _keepSessionAliveOnClose = keepSessionAliveOnClose;

        var workArea = SystemParameters.WorkArea;
        Width = Net48Compat.Clamp(Math.Round(workArea.Width * 0.82), 960, 1600);
        Height = Net48Compat.Clamp(Math.Round(workArea.Height * 0.82), 600, 1000);

        ThemeBridge.ApplyTitleBar(this);
        AppIconCoordinator.ApplyCurrentToWindow(this);
        InputMethod.SetIsInputMethodEnabled(this, false);

        Title = AppLocalization.F("Str_Remote_ViewerTitleFmt", session.HostName);
        PeerTitleText.Text = session.HostName;

        if (session.GrantedPermission == RemoteAccessPermission.ViewOnly)
        {
            PermissionBadgeText.Text = AppLocalization.T("Str_Remote_PermViewOnly");
            PermissionBadge.Visibility = Visibility.Visible;
            PrivacyScreenBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            PermissionBadge.Visibility = Visibility.Collapsed;
            PrivacyScreenBtn.Visibility = Visibility.Visible;
        }

        // Primary zero-copy DirectX HwndHost surface
        _videoHost = new RemoteVideoHwndHost
        {
            HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
            VerticalAlignment = System.Windows.VerticalAlignment.Stretch,
            IsControlMode = session.GrantedPermission == RemoteAccessPermission.Control
        };
        _videoHost.RendererReady += OnGpuRendererReady;
        _videoHost.MouseMoved += (nx, ny) =>
        {
            if (_session.GrantedPermission == RemoteAccessPermission.Control)
                _session.EnqueueMouseMove(nx, ny, (byte)GetSelectedDisplayIndex());
        };
        _videoHost.MouseButtonChanged += (nx, ny, btn, down) =>
        {
            if (_session.GrantedPermission == RemoteAccessPermission.Control)
                _session.SendMouseButton(nx, ny, btn, down, (byte)GetSelectedDisplayIndex());
        };
        _videoHost.MouseWheelScrolled += (nx, ny, dy, dx) =>
        {
            if (_session.GrantedPermission == RemoteAccessPermission.Control)
                _session.SendMouseWheel(nx, ny, dy, dx, (byte)GetSelectedDisplayIndex());
        };
        _videoHost.KeyEventReceived += (vk, scan, flags) =>
        {
            if (_session.GrantedPermission == RemoteAccessPermission.Control && !_keyboardHook.IsInstalled)
                _session.SendKeyEvent(vk, scan, flags);
        };
        _videoHost.BeforePasteShortcut += () => BeforePasteShortcut?.Invoke(this, EventArgs.Empty);
        _videoHost.FullscreenEscapeRequested += () => Dispatcher.BeginInvoke(() =>
        {
            if (_isFullscreen) SetFullscreen(false);
        });
        CanvasViewportGrid.Children.Insert(0, _videoHost);

        // Fallback WPF WriteableBitmap surface (hidden when D3D11 SwapChain is ready)
        _surfaceContainer = new Grid { Background = System.Windows.Media.Brushes.Transparent, ClipToBounds = true };
        _remoteImage = new Image { Stretch = Stretch.Fill, SnapsToDevicePixels = true };
        RenderOptions.SetBitmapScalingMode(_remoteImage, BitmapScalingMode.HighQuality);
        _cursorCanvas = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
        _remoteCursorImage = new Image { Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(_remoteCursorImage, BitmapScalingMode.NearestNeighbor);
        _cursorCanvas.Children.Add(_remoteCursorImage);

        _surfaceContainer.Children.Add(_remoteImage);
        _surfaceContainer.Children.Add(_cursorCanvas);
        FitSurfaceHost.Children.Add(_surfaceContainer);
        WireSurfaceMouseEvents();

        // Fullscreen key capture: F11 / Ctrl+Alt+Esc / Home / Break / Pause / Enter ALWAYS escape locally!
        _keyboardHook = new RemoteKeyboardHook(
            shouldIntercept: () => IsActive && _isFullscreen && _session.GrantedPermission == RemoteAccessPermission.Control,
            onKeyForward: (vk, scan, flags) => _session.SendKeyEvent(vk, scan, flags),
            onEscapeGrab: () => Dispatcher.BeginInvoke(() =>
            {
                _keyboardHook?.SetEnabled(false);
                _videoHost.SetSuppressKeyboardForwarding(false);
                _session.SendReleaseAllInputs();
                if (_isFullscreen) SetFullscreen(false);
            }),
            onBeforePasteShortcut: () => BeforePasteShortcut?.Invoke(this, EventArgs.Empty));

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2600) };
        _toastTimer.Tick += (_, _) => HideFloatingToast();

        _privacyTimeoutTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        _privacyTimeoutTimer.Tick += (_, _) =>
        {
            _privacyTimeoutTimer.Stop();
            if (!_isPrivacyScreenPending) return;
            _isPrivacyScreenPending = false;
            ApplyPrivacyScreenVisuals();
            ShowViewerToast(AppLocalization.T("Str_Remote_ToastPrivacyTimeout"), durationMs: 4000);
        };

        _recordTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _recordTimer.Tick += OnRecordTimerTick;

        _fullscreenPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _fullscreenPollTimer.Tick += OnFullscreenPollTick;

        _isLoadingControls = true;
        try { RefreshDisplayList(session.Topology); }
        finally { _isLoadingControls = false; }

        _session.FrameUpdated += OnSessionFrameUpdated;
        _session.TopologyChanged += OnSessionTopologyChanged;
        _session.CursorShapeUpdated += OnSessionCursorShapeUpdated;
        _session.CursorMoved += OnSessionCursorMoved;
        _session.PrivacyScreenStateChanged += OnSessionPrivacyScreenStateChanged;
        _session.SubtitleReceived += OnSessionSubtitleReceived;
        _session.TelemetryUpdated += OnSessionTelemetryUpdated;
        _session.GpuRendererFallbackRequested += OnGpuRendererFallbackRequested;
        _session.Disconnected += OnSessionDisconnected;

        _subtitleOverlay = new RemoteSubtitleOverlayManager(Dispatcher, excludeFromCapture: false);
        _subtitleOverlay.IsSuppressedByUser = !_settingsStore.Current.RemoteDesktopLiveSubtitlesEnabled;
        _subtitleSession = new RemoteLiveSubtitleSession(
            RemoteSubtitleSpeakerRole.Viewer,
            () => string.IsNullOrWhiteSpace(_settingsStore.Current.AirDropDeviceName) ? Environment.MachineName : _settingsStore.Current.AirDropDeviceName!,
            () => _settingsStore.Current.RemoteDesktopSubtitleLowCpuMode,
            payload =>
            {
                _subtitleOverlay?.PushSubtitle(payload);
                _session.SendLiveSubtitle(payload);
            });
        _subtitleSession.SetContextHint(_session.HostName);
        _subtitleSession.MicStateChanged += (_, _) => Dispatcher.BeginInvoke(ApplySubtitleButtonVisuals);
        _subtitleSession.StatusHint += (_, code) => Dispatcher.BeginInvoke(() => HandleSubtitleStatusHint(code));
        _settingsStore.SettingsChanged += OnViewerSettingsChanged;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnWindowLoaded;
        LocationChanged += (_, _) => { RepositionFloatingToast(); UpdateSubtitleOverlayAnchor(); };
        SizeChanged += (_, _) => { RepositionFloatingToast(); UpdateSubtitleOverlayAnchor(); };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                HideFloatingToast();
                _subtitleOverlay?.SetSuppressedByMinimize(true);
            }
            else
            {
                _subtitleOverlay?.SetSuppressedByMinimize(false);
                RepositionFloatingToast();
                UpdateSubtitleOverlayAnchor();
            }
        };
        Activated += (_, _) =>
        {
            ViewerActivatedForClipboardSync?.Invoke(this, EventArgs.Empty);
            if (_sessionTornDown == 0 && _isFullscreen &&
                _session.GrantedPermission == RemoteAccessPermission.Control &&
                !_keyboardHook.IsInstalled)
            {
                _videoHost.SetSuppressKeyboardForwarding(true);
                _keyboardHook.SetEnabled(true);
            }
        };
        Deactivated += OnWindowDeactivated;
        PreviewDragOver += OnPreviewDragOver;
        Drop += OnFileDrop;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
    }

    private void OnGpuRendererReady()
    {
        _usingGpuHost = true;
        FitViewbox.Visibility = Visibility.Collapsed;
        _videoHost.Visibility = Visibility.Visible;
        _session.AttachGpuRenderer(_videoHost.Renderer);
        _videoHost.PushActiveCursorShapeToRenderer();
    }

    private void OnGpuRendererFallbackRequested(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (!_usingGpuHost) return;
            _usingGpuHost = false;
            _session.AttachGpuRenderer(null);
            _videoHost.Visibility = Visibility.Collapsed;
            FitViewbox.Visibility = Visibility.Visible;
        });

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        try { ImmAssociateContext(hwnd, IntPtr.Zero); } catch { }
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        _subtitleOverlay?.AttachOwner(hwnd);
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_videoHost.IsHardwareRendererReady)
        {
            OnGpuRendererReady();
            _videoHost.FocusHost();
        }
        else
        {
            _usingGpuHost = false;
            _videoHost.Visibility = Visibility.Collapsed;
            FitViewbox.Visibility = Visibility.Visible;
        }

        // Start session AFTER renderer attachment so Frame-0 decodes straight to GPU SwapChain!
        _session.Start();
        _session.RequestKeyFrame();
        UpdateSubtitleOverlayAnchor();

        if (!_usingGpuHost)
        {
            if (_session.TryGetLatestFrameSize(out int initW, out int initH))
            {
                lock (_renderQueueLock)
                {
                    _pendingWidth = initW;
                    _pendingHeight = initH;
                    _pendingFullRedraw = true;
                    _pendingDirtyRects.Clear();
                }
                if (Interlocked.Exchange(ref _renderScheduled, 1) == 0)
                    Dispatcher.BeginInvoke(DispatcherPriority.Render, PresentPendingFrame);
            }
            else
            {
                _session.RequestKeyFrame();
            }
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEHWHEEL && !_usingGpuHost && _session.GrantedPermission == RemoteAccessPermission.Control)
        {
            short deltaX = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
            if (deltaX != 0 && TryMapPointToNormalized(Mouse.GetPosition(_remoteImage), out ushort nx, out ushort ny))
            {
                _session.SendMouseWheel(nx, ny, 0, deltaX, (byte)GetSelectedDisplayIndex());
                handled = true;
            }
            return IntPtr.Zero;
        }

        if (msg is WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP)
        {
            ushort vk = (ushort)(wParam.ToInt64() & 0xFFFF);
            bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
            bool shiftDown = (GetKeyState(VK_SHIFT) & 0x8000) != 0;
            bool ctrlDown = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
            bool altDown = (GetKeyState(VK_MENU) & 0x8000) != 0;

            bool isEscape = !isUp && (vk == VK_F11 || (ctrlDown && altDown &&
                (vk == VK_ESCAPE || vk == VK_HOME || vk == VK_CANCEL || vk == VK_PAUSE || vk == VK_RETURN)));
            if (isEscape && !_keyboardHook.IsInstalled)
            {
                SetFullscreen(!_isFullscreen);
                handled = true;
                return IntPtr.Zero;
            }

            if (_keyboardHook.IsInstalled)
                return IntPtr.Zero;

            if (_session.GrantedPermission == RemoteAccessPermission.Control && IsActive)
            {
                if (!isUp && ((ctrlDown && !altDown && vk == 0x56) || (shiftDown && !ctrlDown && !altDown && vk == VK_INSERT)))
                    BeforePasteShortcut?.Invoke(this, EventArgs.Empty);

                long lp = lParam.ToInt64();
                ushort scanCode = (ushort)((lp >> 16) & 0xFF);
                bool extended = ((lp >> 24) & 1) != 0;
                var flags = RemoteKeyFlags.None;
                if (isUp) flags |= RemoteKeyFlags.KeyUp;
                if (extended) flags |= RemoteKeyFlags.Extended;

                _session.SendKeyEvent(vk, scanCode, flags);
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void WireSurfaceMouseEvents()
    {
        _surfaceContainer.MouseMove += (_, e) =>
        {
            if (_session.GrantedPermission != RemoteAccessPermission.Control) return;
            if (TryMapPointToNormalized(e.GetPosition(_remoteImage), out ushort nx, out ushort ny))
                _session.EnqueueMouseMove(nx, ny, (byte)GetSelectedDisplayIndex());
        };

        _surfaceContainer.MouseDown += (_, e) =>
        {
            if (_session.GrantedPermission != RemoteAccessPermission.Control) return;
            if (MapMouseButton(e.ChangedButton) is { } btn &&
                TryMapPointToNormalized(e.GetPosition(_remoteImage), out ushort nx, out ushort ny))
            {
                _surfaceContainer.CaptureMouse();
                _session.SendMouseButton(nx, ny, btn, isDown: true, (byte)GetSelectedDisplayIndex());
                e.Handled = true;
            }
        };

        _surfaceContainer.MouseUp += (_, e) =>
        {
            if (_session.GrantedPermission != RemoteAccessPermission.Control) return;
            if (MapMouseButton(e.ChangedButton) is { } btn &&
                TryMapPointToNormalized(e.GetPosition(_remoteImage), out ushort nx, out ushort ny))
            {
                _session.SendMouseButton(nx, ny, btn, isDown: false, (byte)GetSelectedDisplayIndex());
                if (e.LeftButton == MouseButtonState.Released &&
                    e.RightButton == MouseButtonState.Released &&
                    e.MiddleButton == MouseButtonState.Released)
                {
                    _surfaceContainer.ReleaseMouseCapture();
                }
                e.Handled = true;
            }
        };

        _surfaceContainer.MouseWheel += (_, e) =>
        {
            if (_session.GrantedPermission != RemoteAccessPermission.Control) return;
            if (TryMapPointToNormalized(e.GetPosition(_remoteImage), out ushort nx, out ushort ny))
            {
                _session.SendMouseWheel(nx, ny, (short)e.Delta, 0, (byte)GetSelectedDisplayIndex());
                e.Handled = true;
            }
        };

        _surfaceContainer.MouseEnter += (_, _) => UpdateSurfaceCursorVisibility();
        _surfaceContainer.MouseLeave += (_, _) => _surfaceContainer.Cursor = Cursors.Arrow;
    }

    private void UpdateSurfaceCursorVisibility()
    {
        _surfaceContainer.Cursor = _hasRemoteHardwareCursor ? Cursors.None : Cursors.Arrow;
    }

    private bool TryMapPointToNormalized(Point pos, out ushort normX, out ushort normY)
    {
        normX = 0;
        normY = 0;
        double w = _remoteImage.ActualWidth;
        double h = _remoteImage.ActualHeight;
        if (w <= 1 || h <= 1) return false;

        double rx = Net48Compat.Clamp(pos.X / w, 0.0, 1.0);
        double ry = Net48Compat.Clamp(pos.Y / h, 0.0, 1.0);
        normX = (ushort)Math.Round(rx * 65535.0);
        normY = (ushort)Math.Round(ry * 65535.0);
        return true;
    }

    private static RemoteMouseButtonKind? MapMouseButton(MouseButton button) => button switch
    {
        MouseButton.Left => RemoteMouseButtonKind.Left,
        MouseButton.Right => RemoteMouseButtonKind.Right,
        MouseButton.Middle => RemoteMouseButtonKind.Middle,
        MouseButton.XButton1 => RemoteMouseButtonKind.XButton1,
        MouseButton.XButton2 => RemoteMouseButtonKind.XButton2,
        _ => null
    };

    private void OnSessionFrameUpdated(object? sender, RemoteDecodedFrameEventArgs e)
    {
        if (_usingGpuHost) return;
        lock (_renderQueueLock)
        {
            _pendingWidth = e.Width;
            _pendingHeight = e.Height;
            if (e.DirtyRects is null || e.DirtyRects.Count == 0)
            {
                _pendingFullRedraw = true;
                _pendingDirtyRects.Clear();
            }
            else if (!_pendingFullRedraw)
            {
                if (_pendingDirtyRects.Count + e.DirtyRects.Count > 256)
                {
                    _pendingFullRedraw = true;
                    _pendingDirtyRects.Clear();
                }
                else
                {
                    _pendingDirtyRects.AddRange(e.DirtyRects);
                }
            }
        }

        if (Interlocked.Exchange(ref _renderScheduled, 1) == 0)
            Dispatcher.BeginInvoke(DispatcherPriority.Render, PresentPendingFrame);
    }

    private void PresentPendingFrame()
    {
        Interlocked.Exchange(ref _renderScheduled, 0);

        int w, h;
        bool full;
        List<Rectangle>? dirty = null;

        lock (_renderQueueLock)
        {
            w = _pendingWidth;
            h = _pendingHeight;
            full = _pendingFullRedraw;
            _pendingFullRedraw = false;
            if (!full && _pendingDirtyRects.Count > 0)
            {
                dirty = new List<Rectangle>(_pendingDirtyRects);
                _pendingDirtyRects.Clear();
            }
        }

        if (w < 16 || h < 16) return;

        bool recreated = _frameBitmap is null || _frameBitmap.PixelWidth != w || _frameBitmap.PixelHeight != h;
        if (recreated)
        {
            _frameBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
            _remoteImage.Source = _frameBitmap;
            ApplySurfaceSizing(w, h);
            full = true;
            dirty = null;
        }

        _frameBitmap!.Lock();
        try
        {
            bool copied = _session.CopyFrameToUnmanaged(
                _frameBitmap.BackBuffer,
                _frameBitmap.BackBufferStride,
                w,
                h,
                full ? null : dirty);

            if (!copied) return;

            if (full || dirty is null || dirty.Count == 0)
            {
                _frameBitmap.AddDirtyRect(new Int32Rect(0, 0, w, h));
            }
            else
            {
                for (int i = 0; i < dirty.Count; i++)
                {
                    var r = dirty[i];
                    int x = Math.Max(0, r.Left);
                    int y = Math.Max(0, r.Top);
                    int cw = Math.Min(r.Width, w - x);
                    int ch = Math.Min(r.Height, h - y);
                    if (cw > 0 && ch > 0)
                        _frameBitmap.AddDirtyRect(new Int32Rect(x, y, cw, ch));
                }
            }
        }
        finally
        {
            _frameBitmap.Unlock();
        }
    }

    private void ApplySurfaceSizing(int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0) return;
        _surfaceContainer.Width = pixelWidth;
        _surfaceContainer.Height = pixelHeight;
        _cursorCanvas.Width = pixelWidth;
        _cursorCanvas.Height = pixelHeight;
        _cursorCanvas.RenderTransform = Transform.Identity;
        UpdateAdaptiveScalingMode();
    }

    private void UpdateAdaptiveScalingMode()
    {
        if (_frameBitmap is null) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        double availW = CanvasViewportGrid.ActualWidth * Math.Max(0.5, dpi.DpiScaleX);
        double availH = CanvasViewportGrid.ActualHeight * Math.Max(0.5, dpi.DpiScaleY);
        double scale = Math.Min(availW / Math.Max(1, _frameBitmap.PixelWidth), availH / Math.Max(1, _frameBitmap.PixelHeight));
        bool isExactNativePixel = Math.Abs(scale - 1.0) <= 0.01;
        RenderOptions.SetBitmapScalingMode(_remoteImage, isExactNativePixel ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
    }

    private void CanvasViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_usingGpuHost)
            UpdateAdaptiveScalingMode();
    }

    private void OnSessionCursorShapeUpdated(object? sender, RemoteCursorShapeMessage shape)
    {
        if (shape.Width == 0 || shape.Height == 0 || shape.BgraPixels.Length < shape.Width * shape.Height * 4)
            return;

        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (_usingGpuHost)
            {
                _videoHost.UpdateCursorShape(shape);
                return;
            }

            try
            {
                var bmp = BitmapSource.Create(
                    shape.Width, shape.Height, 96, 96,
                    PixelFormats.Bgra32, null, shape.BgraPixels, shape.Width * 4);
                bmp.Freeze();

                if (_cursorCache.Count > 64) _cursorCache.Clear();
                _cursorCache[shape.ShapeHash] = (bmp, shape.HotX, shape.HotY);
                _hasRemoteHardwareCursor = true;
                ApplyCursorVisual(shape.ShapeHash);
                UpdateSurfaceCursorVisibility();
            }
            catch { }
        });
    }

    private void OnSessionCursorMoved(object? sender, RemoteCursorMoveMessage move)
    {
        lock (_cursorMoveLock)
            _pendingCursorMove = move;

        if (Interlocked.Exchange(ref _cursorMoveScheduled, 1) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                Interlocked.Exchange(ref _cursorMoveScheduled, 0);
                RemoteCursorMoveMessage latest;
                lock (_cursorMoveLock)
                    latest = _pendingCursorMove;

                if (_usingGpuHost)
                {
                    _videoHost.UpdateRemoteCursorPosition(latest);
                    return;
                }

                if (latest.ShapeHash != 0 && latest.ShapeHash != _activeCursorHash)
                    ApplyCursorVisual(latest.ShapeHash);

                bool visible = latest.Visible || _isPrivacyScreenActive;
                if (!visible || !_cursorCache.TryGetValue(_activeCursorHash, out var cur))
                {
                    _remoteCursorImage.Visibility = Visibility.Collapsed;
                    return;
                }

                Canvas.SetLeft(_remoteCursorImage, latest.X - cur.HotX);
                Canvas.SetTop(_remoteCursorImage, latest.Y - cur.HotY);
                _remoteCursorImage.Visibility = Visibility.Visible;
            });
        }
    }

    private void ApplyCursorVisual(ulong hash)
    {
        if (!_cursorCache.TryGetValue(hash, out var cur)) return;
        _activeCursorHash = hash;
        _remoteCursorImage.Source = cur.Image;
        _remoteCursorImage.Width = cur.Image.PixelWidth;
        _remoteCursorImage.Height = cur.Image.PixelHeight;
    }

    private void OnSessionTopologyChanged(object? sender, RemoteDisplayTopologyPayload topo) =>
        Dispatcher.BeginInvoke(() => RefreshDisplayList(topo));

    private void RefreshDisplayList(RemoteDisplayTopologyPayload topo)
    {
        _isLoadingControls = true;
        try
        {
            DisplayComboBox.Items.Clear();
            foreach (var d in topo.Displays)
            {
                string label = d.IsPrimary
                    ? AppLocalization.F("Str_Remote_DisplayPrimaryFmt", d.Index + 1, d.Width, d.Height)
                    : AppLocalization.F("Str_Remote_DisplaySecondaryFmt", d.Index + 1, d.Width, d.Height);
                DisplayComboBox.Items.Add(new ComboBoxItem { Content = label, Tag = d.Index });
            }
            if (topo.SelectedIndex >= 0 && topo.SelectedIndex < DisplayComboBox.Items.Count)
                DisplayComboBox.SelectedIndex = topo.SelectedIndex;
            else if (DisplayComboBox.Items.Count > 0)
                DisplayComboBox.SelectedIndex = 0;

            ScopeLockBadge.Visibility = topo.IsShareScopeLocked ? Visibility.Visible : Visibility.Collapsed;
            if (topo.IsShareScopeLocked)
                ScopeLockBadgeText.Text = AppLocalization.F("Str_Remote_ViewerScopeLockedFmt", topo.ShareScopeLabel);

            DisplayComboBox.Visibility = (!topo.IsShareScopeLocked && topo.Displays.Count > 1) ? Visibility.Visible : Visibility.Collapsed;
            UpdateElevationWarningUi(topo.IsForegroundElevated, topo.IsSecureDesktop, topo.IsSystemServiceActive);
            _fullscreenBar?.UpdateDisplays(topo);
        }
        finally
        {
            _isLoadingControls = false;
        }
    }

    private void OnSessionTelemetryUpdated(object? sender, RemoteSessionTelemetry t) =>
        Dispatcher.BeginInvoke(() =>
        {
            string fpsLabel = t.IsIdle && t.Width > 0
                ? AppLocalization.T("Str_Remote_TelemetryIdle")
                : $"{t.Fps:0} FPS";
            string txt = t.Width > 0
                ? $"{t.Width}×{t.Height} · {fpsLabel} · {t.RttMs}ms"
                : $"{t.Fps:0} FPS · {t.RttMs}ms";
            TelemetryText.Text = txt;
            _fullscreenBar?.UpdateTelemetry(txt);
            UpdateElevationWarningUi(t.IsForegroundElevated, t.IsSecureDesktop, t.IsSystemServiceActive);
        });

    private void UpdateElevationWarningUi(bool isElevated, bool isSecureDesktop, bool isServiceActive)
    {
        _lastIsForegroundElevated = isElevated;
        _lastIsSecureDesktop = isSecureDesktop;
        _lastIsSystemServiceActive = isServiceActive;

        bool show = (isElevated || isSecureDesktop) && !isServiceActive;
        bool newlyShown = show && !_lastElevationWarningShown;
        _lastElevationWarningShown = show;

        string msg = AppLocalization.T(isSecureDesktop ? "Str_Remote_SecureDesktopBannerViewer" : "Str_Remote_ElevatedBannerViewer");
        ElevatedWarningText.Text = msg;
        ElevatedWarningBanner.Visibility = show && !_isFullscreen ? Visibility.Visible : Visibility.Collapsed;

        if (newlyShown && _isFullscreen)
            ShowViewerToast(msg, durationMs: 4500);
    }

    private void OnSessionDisconnected(object? sender, string reason) =>
        Dispatcher.BeginInvoke(() =>
        {
            _keyboardHook.SetEnabled(false);
            _videoHost.SetSuppressKeyboardForwarding(false);
            CloseFullscreenBar();
            try { Close(); } catch { }
        });

    private int GetSelectedDisplayIndex() =>
        DisplayComboBox.SelectedItem is ComboBoxItem { Tag: int idx } ? idx : 0;

    private void DisplayComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingControls) return;
        _session.SwitchDisplay(GetSelectedDisplayIndex());
    }

    private void PinToolbarToggle_Click(object sender, RoutedEventArgs e) { }
    private void PrivacyScreenBtn_Click(object sender, RoutedEventArgs e) => TogglePrivacyScreen();
    private void SubtitleBtn_Click(object sender, RoutedEventArgs e) => ToggleSubtitleMic();
    private void SubtitleTextBtn_Click(object sender, RoutedEventArgs e) => OpenSubtitleQuickInput();
    private void SubtitleBtn_RightClick(object sender, MouseButtonEventArgs e)
    {
        OpenSubtitleContextMenu();
        e.Handled = true;
    }
    private void RecordPauseBtn_Click(object sender, RoutedEventArgs e) => ToggleRecordingPause();
    private void RecordBtn_Click(object sender, RoutedEventArgs e) => ToggleRecording();
    private void FullscreenBtn_Click(object sender, RoutedEventArgs e) => SetFullscreen(!_isFullscreen);
    private void FullscreenTopTrigger_MouseEnter(object sender, MouseEventArgs e) { }
    private void CanvasViewport_MouseMove(object sender, MouseEventArgs e) { }

    private void OnSessionSubtitleReceived(object? sender, RemoteLiveSubtitlePayload payload)
    {
        if (_sessionTornDown != 0) return;
        _subtitleOverlay?.PushSubtitle(payload);
    }

    private async void ToggleSubtitleMic()
    {
        if (_sessionTornDown != 0 || _subtitleSession is null || _isSubtitleDownloading)
            return;

        if (_subtitleSession.IsMicRunning)
        {
            _subtitleSession.StopMic();
            ShowViewerToast(AppLocalization.T("Str_Remote_SubToastMicOff"), durationMs: 1800);
            if (_usingGpuHost) _videoHost.FocusHost();
            return;
        }

        if (_subtitleOverlay is not null && _subtitleOverlay.IsSuppressedByUser)
            _subtitleOverlay.IsSuppressedByUser = false;

        var install = TinyAsrModelManager.InspectInstallation();
        if (!install.HasNativeDll)
        {
            ShowViewerToast(AppLocalization.T("Str_Remote_SubModelMissingDll"), durationMs: 3800);
            return;
        }

        if (!install.IsReady)
        {
            _isSubtitleDownloading = true;
            _subtitleDownloadPct = 0;
            ApplySubtitleButtonVisuals();
            ShowViewerToast(AppLocalization.T("Str_Remote_SubToastDownloading"), durationMs: 3000);

            _subtitleDownloadCts?.Cancel();
            _subtitleDownloadCts?.Dispose();
            _subtitleDownloadCts = new CancellationTokenSource();
            var ct = _subtitleDownloadCts.Token;

            var progress = new Progress<double>(pct =>
            {
                if (_sessionTornDown != 0) return;
                _subtitleDownloadPct = (int)Math.Round(Math.Max(0, Math.Min(100, pct)));
                ApplySubtitleButtonVisuals();
            });

            var (dlOk, dlErr, _) = await TinyAsrModelManager.DownloadAndInstallAsync(progress, ct);
            _isSubtitleDownloading = false;
            ApplySubtitleButtonVisuals();
            if (_sessionTornDown != 0) return;

            if (!dlOk)
            {
                ShowViewerToast(AppLocalization.F("Str_Remote_SubToastDownloadFailFmt", dlErr ?? "Error"), durationMs: 4200);
                return;
            }
            ShowViewerToast(AppLocalization.T("Str_Remote_SubToastDownloadDone"), durationMs: 2200);
        }

        _subtitleSession.SetContextHint(_session.HostName);
        var (started, errCode) = await _subtitleSession.StartMicAsync();
        if (_sessionTornDown != 0) return;

        ApplySubtitleButtonVisuals();
        if (started)
            ShowViewerToast(AppLocalization.T("Str_Remote_SubToastMicOn"), durationMs: 2400);
        else
            HandleSubtitleStatusHint(errCode ?? "EngineError");

        if (_usingGpuHost) _videoHost.FocusHost();
    }

    private void HandleSubtitleStatusHint(string code)
    {
        if (_sessionTornDown != 0) return;
        string msg = code switch
        {
            "NoMicrophone" => AppLocalization.T("Str_Remote_SubToastNoMic"),
            "ModelMissing" => AppLocalization.T("Str_Remote_SubModelMissing"),
            "MissingDll" => AppLocalization.T("Str_Remote_SubModelMissingDll"),
            _ => AppLocalization.T("Str_Remote_SubToastEngineError")
        };
        ShowViewerToast(msg, durationMs: 3600);
    }

    private void OpenSubtitleContextMenu()
    {
        var menu = new System.Windows.Controls.ContextMenu();
        bool micOn = _subtitleSession?.IsMicRunning == true;
        var micItem = new System.Windows.Controls.MenuItem
        {
            Header = AppLocalization.T(micOn ? "Str_Remote_SubMenuMicOff" : "Str_Remote_SubMenuMicOn")
        };
        micItem.Click += (_, _) => ToggleSubtitleMic();
        menu.Items.Add(micItem);

        var textItem = new System.Windows.Controls.MenuItem
        {
            Header = AppLocalization.T("Str_Remote_SubMenuQuickText")
        };
        textItem.Click += (_, _) => OpenSubtitleQuickInput();
        menu.Items.Add(textItem);

        bool hidden = _subtitleOverlay?.IsSuppressedByUser == true;
        var visItem = new System.Windows.Controls.MenuItem
        {
            Header = AppLocalization.T(hidden ? "Str_Remote_SubMenuShowBar" : "Str_Remote_SubMenuHideBar")
        };
        visItem.Click += (_, _) =>
        {
            if (_subtitleOverlay is not null)
                _subtitleOverlay.IsSuppressedByUser = !hidden;
        };
        menu.Items.Add(visItem);

        _subtitleMenu = menu;
        menu.PlacementTarget = _isFullscreen && _fullscreenBar is not null ? _fullscreenBar.SubtitleBtn : SubtitleBtn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnViewerSettingsChanged(object? sender, AppSettings settings) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_sessionTornDown != 0) return;
            if (_subtitleOverlay is not null)
                _subtitleOverlay.IsSuppressedByUser = !settings.RemoteDesktopLiveSubtitlesEnabled;
        });

    private void OpenSubtitleQuickInput()
    {
        if (_sessionTornDown != 0 || _subtitleSession is null) return;
        _keyboardHook.SetEnabled(false);
        _videoHost.SetSuppressKeyboardForwarding(false);
        _session.SendReleaseAllInputs();

        if (_subtitleQuickInput is { IsVisible: true } existing)
        {
            existing.FocusInput();
            return;
        }

        var input = new RemoteSubtitleQuickInputWindow(
            text =>
            {
                if (_subtitleOverlay is not null && _subtitleOverlay.IsSuppressedByUser)
                    _subtitleOverlay.IsSuppressedByUser = false;
                _subtitleSession?.SendTypedSubtitle(text);
            },
            excludeFromCapture: false,
            owner: this);
        _subtitleQuickInput = input;
        input.Closed += (_, _) =>
        {
            if (ReferenceEquals(_subtitleQuickInput, input))
                _subtitleQuickInput = null;
            if (_sessionTornDown == 0 && _isFullscreen && IsActive &&
                _session.GrantedPermission == RemoteAccessPermission.Control)
            {
                _videoHost.SetSuppressKeyboardForwarding(true);
                _keyboardHook.SetEnabled(true);
            }
            if (_sessionTornDown == 0 && _usingGpuHost)
                _videoHost.FocusHost();
        };
        input.Show();
    }

    private void ApplySubtitleButtonVisuals()
    {
        bool micOn = _subtitleSession?.IsMicRunning == true;
        if (_isSubtitleDownloading)
        {
            SubtitleBtn.IsEnabled = false;
            SubtitleDot.Visibility = Visibility.Visible;
            SubtitleDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x6B, 0x00));
            SubtitleBtnText.Text = AppLocalization.F("Str_Remote_SubBtnDownloadingFmt", _subtitleDownloadPct);
            SubtitleBtn.ClearValue(BackgroundProperty);
            SubtitleBtn.ClearValue(BorderBrushProperty);
            SubtitleBtn.ClearValue(ForegroundProperty);
            SubtitleBtnText.FontWeight = FontWeights.Normal;
        }
        else if (micOn)
        {
            SubtitleBtn.IsEnabled = true;
            SubtitleDot.Visibility = Visibility.Visible;
            SubtitleDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x6B, 0x00));
            SubtitleBtnText.Text = AppLocalization.T("Str_Remote_SubBtnOn");
            SubtitleBtn.SetResourceReference(BackgroundProperty, "BrandOrangeSoftBrush");
            SubtitleBtn.SetResourceReference(BorderBrushProperty, "BrandOrangeBrush");
            SubtitleBtn.SetResourceReference(ForegroundProperty, "BrandOrangeBrush");
            SubtitleBtnText.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            SubtitleBtn.IsEnabled = true;
            SubtitleDot.Visibility = Visibility.Collapsed;
            SubtitleDot.Fill = TryFindResource("BrandOrangeBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Orange;
            SubtitleBtnText.Text = AppLocalization.T("Str_Remote_SubBtn");
            SubtitleBtn.ClearValue(BackgroundProperty);
            SubtitleBtn.ClearValue(BorderBrushProperty);
            SubtitleBtn.ClearValue(ForegroundProperty);
            SubtitleBtnText.FontWeight = FontWeights.Normal;
        }
        _fullscreenBar?.UpdateSubtitleState(micOn, _isSubtitleDownloading, _subtitleDownloadPct);
    }

    private void UpdateSubtitleOverlayAnchor()
    {
        if (_subtitleOverlay is null || _sessionTornDown != 0) return;
        try
        {
            if (_isFullscreen)
            {
                _subtitleOverlay.UpdateAnchorScreenRect(Rectangle.FromLTRB(
                    _fullscreenMonPx.Left, _fullscreenMonPx.Top, _fullscreenMonPx.Right, _fullscreenMonPx.Bottom));
                return;
            }
            if (PresentationSource.FromVisual(CanvasViewportGrid) is not null &&
                CanvasViewportGrid.ActualWidth > 0 && CanvasViewportGrid.ActualHeight > 0)
            {
                var p0 = CanvasViewportGrid.PointToScreen(new Point(0, 0));
                var p1 = CanvasViewportGrid.PointToScreen(new Point(CanvasViewportGrid.ActualWidth, CanvasViewportGrid.ActualHeight));
                _subtitleOverlay.UpdateAnchorScreenRect(Rectangle.FromLTRB(
                    (int)Math.Round(p0.X), (int)Math.Round(p0.Y),
                    (int)Math.Round(p1.X), (int)Math.Round(p1.Y)));
            }
        }
        catch { }
    }

    private void TogglePrivacyScreen()
    {
        if (_session.GrantedPermission != RemoteAccessPermission.Control)
        {
            ShowViewerToast(AppLocalization.T("Str_Remote_ToastPrivacyDenied"));
            return;
        }
        if (_isPrivacyScreenPending) return;

        bool targetEnable = !_isPrivacyScreenActive;
        _isPrivacyScreenPending = true;
        ApplyPrivacyScreenVisuals();
        _privacyTimeoutTimer.Stop();
        _privacyTimeoutTimer.Start();
        _session.SetPrivacyScreen(targetEnable);
        if (_usingGpuHost) _videoHost.FocusHost();
    }

    private void OnSessionPrivacyScreenStateChanged(object? sender, RemotePrivacyScreenStatePayload state) =>
        Dispatcher.BeginInvoke(() =>
        {
            _privacyTimeoutTimer.Stop();
            _isPrivacyScreenPending = false;
            _isPrivacyScreenActive = state.IsActive;
            _videoHost.ForceVisibleCursor = _isPrivacyScreenActive;
            _videoHost.SyncCursorOverlayToRenderer();
            ApplyPrivacyScreenVisuals();

            string msg;
            int durationMs = 2800;
            if (state.ReasonCode == "UnsupportedOs" && state.HostOsBuild > 0 && state.HostOsBuild < 19041)
            {
                msg = AppLocalization.F("Str_Remote_ToastPrivacyUnsupportedBuildFmt", state.HostOsBuild);
                durationMs = 4500;
            }
            else
            {
                string msgKey = state.ReasonCode switch
                {
                    "Enabled" => "Str_Remote_ToastPrivacyEnabled",
                    "Disabled" => "Str_Remote_ToastPrivacyDisabled",
                    "LocalEscape" => "Str_Remote_ToastPrivacyLocalEscape",
                    "UnsupportedOs" => "Str_Remote_ToastPrivacyUnsupported",
                    "PermissionDenied" => "Str_Remote_ToastPrivacyDenied",
                    "ScopeLocked" => "Str_Remote_ToastPrivacyScopeLocked",
                    "Failed" => "Str_Remote_ToastPrivacyFailed",
                    _ => state.IsActive ? "Str_Remote_ToastPrivacyEnabled" : "Str_Remote_ToastPrivacyDisabled"
                };
                msg = AppLocalization.T(msgKey);
                if (state.ReasonCode is "UnsupportedOs" or "PermissionDenied" or "ScopeLocked" or "Failed" or "LocalEscape")
                    durationMs = 4000;
            }
            ShowViewerToast(msg, durationMs: durationMs);
        });

    private void ApplyPrivacyScreenVisuals()
    {
        PrivacyScreenBtn.IsEnabled = !_isPrivacyScreenPending;
        PrivacyDot.Visibility = _isPrivacyScreenActive ? Visibility.Visible : Visibility.Collapsed;
        PrivacyBtnText.Text = AppLocalization.T(_isPrivacyScreenActive ? "Str_Remote_BtnPrivacyScreenOn" : "Str_Remote_BtnPrivacyScreen");

        if (_isPrivacyScreenActive)
        {
            PrivacyScreenBtn.SetResourceReference(BackgroundProperty, "BrandOrangeSoftBrush");
            PrivacyScreenBtn.SetResourceReference(BorderBrushProperty, "BrandOrangeBrush");
            PrivacyScreenBtn.SetResourceReference(ForegroundProperty, "BrandOrangeBrush");
            PrivacyBtnText.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            PrivacyScreenBtn.ClearValue(BackgroundProperty);
            PrivacyScreenBtn.ClearValue(BorderBrushProperty);
            PrivacyScreenBtn.ClearValue(ForegroundProperty);
            PrivacyBtnText.FontWeight = FontWeights.Normal;
        }

        _fullscreenBar?.UpdatePrivacyScreenState(_isPrivacyScreenActive, _isPrivacyScreenPending);
    }

    internal static System.Windows.Controls.ContextMenu BuildRecordAudioMenu(Action<ScreenRecordAudioMode> onSelectMode)
    {
        var menu = new System.Windows.Controls.ContextMenu();
        var options = new[]
        {
            ("Str_Remote_RecMenuMute", ScreenRecordAudioMode.None),
            ("Str_Remote_RecMenuSystem", ScreenRecordAudioMode.SystemAudio),
            ("Str_Remote_RecMenuMic", ScreenRecordAudioMode.Microphone),
            ("Str_Remote_RecMenuBoth", ScreenRecordAudioMode.SystemAndMic)
        };
        foreach (var (key, mode) in options)
        {
            var capturedMode = mode;
            var item = new System.Windows.Controls.MenuItem { Header = AppLocalization.T(key) };
            item.Click += (_, _) => onSelectMode(capturedMode);
            menu.Items.Add(item);
        }
        return menu;
    }

    private void ToggleRecording()
    {
        if (_isRecordingFinalizing) return;

        if (_sessionRecorder is not null)
        {
            StopRecordingAsync();
            return;
        }

        _recordAudioMenu = BuildRecordAudioMenu(StartRecordingWithAudio);
        _recordAudioMenu.PlacementTarget = RecordBtn;
        _recordAudioMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        _recordAudioMenu.IsOpen = true;
    }

    private void StartRecordingWithAudio(ScreenRecordAudioMode audioMode)
    {
        if (_sessionRecorder is not null || _isRecordingFinalizing) return;

        _session.RequestKeyFrame();

        if (!_session.TryGetLatestFrameSize(out int srcW, out int srcH))
        {
            var topoDisp = _session.Topology.Displays.FirstOrDefault(d => d.Index == GetSelectedDisplayIndex())
                           ?? _session.Topology.Displays.FirstOrDefault();
            srcW = topoDisp?.Width ?? 1920;
            srcH = topoDisp?.Height ?? 1080;
        }

        string outPath = RemoteDesktopSessionRecorder.BuildOutputFilePath(_session.HostName);
        var recorder = new RemoteDesktopSessionRecorder(
            frameGrabber: GrabRemoteFrameForRecording,
            cursorProvider: () =>
            {
                bool has = _session.TryGetLatestCursorSnapshot(out var cur);
                return (has, cur);
            },
            onStoppedCleanup: () => GpuRenderer?.ReleaseRecordingStaging(),
            outputPath: outPath,
            initialSrcWidth: srcW,
            initialSrcHeight: srcH,
            audioMode: audioMode,
            fps: 30);

        _sessionRecorder = recorder;
        _recordDotVisible = true;
        recorder.Start();
        _recordTimer.Start();
        ApplyRecordingVisuals(TimeSpan.Zero);
        ShowViewerToast(AppLocalization.T("Str_Remote_ToastRecStarted"), durationMs: 1800);
        if (_usingGpuHost) _videoHost.FocusHost();
    }

    private void ToggleRecordingPause()
    {
        var recorder = _sessionRecorder;
        if (recorder is null || _isRecordingFinalizing) return;
        recorder.TogglePause();
        ApplyRecordingVisuals(recorder.Elapsed);
        if (_usingGpuHost) _videoHost.FocusHost();
    }

    private (bool Ok, Rectangle DestRect, int SrcW, int SrcH) GrabRemoteFrameForRecording(byte[] dstBottomUp, int targetW, int targetH)
    {
        var gpu = GpuRenderer;
        if (gpu is { IsReady: true } &&
            gpu.TryReadLatestFrameBottomUpBgra(dstBottomUp, targetW, targetH, out var gpuRect, out int gpuSrcW, out int gpuSrcH))
        {
            return (true, gpuRect, gpuSrcW, gpuSrcH);
        }

        if (_session.TryCopyLatestFrameBottomUpBgra(dstBottomUp, targetW, targetH, out var cpuRect, out int cpuSrcW, out int cpuSrcH))
            return (true, cpuRect, cpuSrcW, cpuSrcH);

        return (false, Rectangle.Empty, 0, 0);
    }

    private void OnRecordTimerTick(object? sender, EventArgs e)
    {
        var recorder = _sessionRecorder;
        if (recorder is null)
        {
            _recordTimer.Stop();
            return;
        }
        _recordDotVisible = !_recordDotVisible;
        ApplyRecordingVisuals(recorder.Elapsed);
    }

    private void StopRecordingAsync()
    {
        var recorder = _sessionRecorder;
        _sessionRecorder = null;
        if (recorder is null) return;

        _recordTimer.Stop();
        _isRecordingFinalizing = true;
        ApplyRecordingVisuals(recorder.Elapsed);

        _ = Task.Run(() =>
        {
            var result = recorder.Stop();
            recorder.Dispose();
            Dispatcher.BeginInvoke(() =>
            {
                _isRecordingFinalizing = false;
                if (_sessionTornDown != 0)
                {
                    if (result is not null)
                        RecordingSaved?.Invoke(this, AppLocalization.F("Str_Remote_ToastRecSavedDirFmt", Path.GetFileName(result.Value.FilePath)));
                    return;
                }

                ApplyRecordingVisuals(TimeSpan.Zero);
                if (result is { } saved && File.Exists(saved.FilePath))
                {
                    // Release remote keyboard hook & held keys while preview popup is open
                    _keyboardHook.SetEnabled(false);
                    _videoHost.SetSuppressKeyboardForwarding(false);
                    _session.SendReleaseAllInputs();

                    var preview = new ScreenRecordingPreviewWindow(saved, isSavedFile: true)
                    {
                        Owner = this
                    };
                    preview.Closed += (_, _) =>
                    {
                        if (_sessionTornDown == 0 && _isFullscreen && IsActive &&
                            _session.GrantedPermission == RemoteAccessPermission.Control)
                        {
                            _videoHost.SetSuppressKeyboardForwarding(true);
                            _keyboardHook.SetEnabled(true);
                        }
                        if (_sessionTornDown == 0 && _usingGpuHost)
                            _videoHost.FocusHost();
                    };
                    preview.Show();
                    preview.Activate();
                }
                else
                {
                    ShowViewerToast(AppLocalization.T("Str_Remote_ToastRecFailed"), durationMs: 3600);
                    if (_usingGpuHost) _videoHost.FocusHost();
                }
            });
        });
    }

    private void ApplyRecordingVisuals(TimeSpan elapsed)
    {
        bool isRec = _sessionRecorder is not null;
        bool isPaused = _sessionRecorder?.IsPaused == true;
        RecordBtn.IsEnabled = !_isRecordingFinalizing;
        RecordPauseBtn.Visibility = (isRec && !_isRecordingFinalizing) ? Visibility.Visible : Visibility.Collapsed;
        if (isRec && !_isRecordingFinalizing)
            RecordPauseBtn.Content = AppLocalization.T(isPaused ? "Str_RecResumeBtn" : "Str_RecPauseBtn");

        if (_isRecordingFinalizing)
        {
            RecordDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x3B, 0x30));
            RecordDot.Opacity = 0.45;
            RecordBtnText.Text = AppLocalization.T("Str_Remote_BtnRecordSaving");
            RecordBtn.ToolTip = AppLocalization.T("Str_Remote_RecordStopTip");
            RecordBtn.ClearValue(BackgroundProperty);
            RecordBtn.ClearValue(BorderBrushProperty);
            RecordBtn.ClearValue(ForegroundProperty);
            RecordBtnText.FontWeight = FontWeights.Normal;
        }
        else if (isRec)
        {
            RecordDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x3B, 0x30));
            RecordDot.Opacity = isPaused ? 0.35 : (_recordDotVisible ? 1.0 : 0.35);
            RecordBtnText.Text = isPaused
                ? $"⏸ {(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}"
                : $"{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
            RecordBtn.ToolTip = AppLocalization.T("Str_Remote_RecordStopTip");
            RecordBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x28, 0xFF, 0x3B, 0x30));
            RecordBtn.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x88, 0xFF, 0x3B, 0x30));
            RecordBtn.SetResourceReference(ForegroundProperty, "DangerBrush");
            RecordBtnText.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            RecordDot.Fill = TryFindResource("TextMutedBrush") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray;
            RecordDot.Opacity = 0.75;
            RecordBtnText.Text = AppLocalization.T("Str_Remote_BtnRecord");
            RecordBtn.ToolTip = AppLocalization.T("Str_Remote_RecordTip");
            RecordBtn.ClearValue(BackgroundProperty);
            RecordBtn.ClearValue(BorderBrushProperty);
            RecordBtn.ClearValue(ForegroundProperty);
            RecordBtnText.FontWeight = FontWeights.Normal;
        }

        _fullscreenBar?.UpdateRecordingState(isRec, elapsed, _isRecordingFinalizing, _recordDotVisible, isPaused);
    }

    private void SetFullscreen(bool fullscreen)
    {
        if (_isFullscreen == fullscreen) return;
        _isFullscreen = fullscreen;
        FullscreenBtnText.Text = AppLocalization.T(fullscreen ? "Str_Remote_BtnExitFullscreen" : "Str_Remote_BtnFullscreen");
        if (TryFindResource(fullscreen ? "IconExitFullscreenGeo" : "IconFullscreenGeo") is Geometry fsGeo)
            FullscreenBtnIcon.Data = fsGeo;

        if (fullscreen)
        {
            _restoreWindowState = WindowState;
            _restoreWindowStyle = WindowStyle;
            _restoreResizeMode = ResizeMode;
            _restoreBounds = new Rect(Left, Top, Width, Height);

            var hwnd = new WindowInteropHelper(this).Handle;
            var hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref mi))
                _fullscreenMonPx = mi.rcMonitor;

            var dpi = VisualTreeHelper.GetDpi(this);
            double sx = Math.Max(0.5, dpi.DpiScaleX);
            double sy = Math.Max(0.5, dpi.DpiScaleY);
            var monDip = new Rect(
                _fullscreenMonPx.Left / sx,
                _fullscreenMonPx.Top / sy,
                (_fullscreenMonPx.Right - _fullscreenMonPx.Left) / sx,
                (_fullscreenMonPx.Bottom - _fullscreenMonPx.Top) / sy);

            TopToolbarRow.Height = new GridLength(0);
            ToolbarHost.Visibility = Visibility.Collapsed;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Normal;
            Left = monDip.Left;
            Top = monDip.Top;
            Width = monDip.Width;
            Height = monDip.Height;

            EnsureFullscreenBar(monDip);
            _fullscreenBarRevealUntilMs = Net48Compat.TickCount64 + 3000;
            _fullscreenLastTopHoverMs = Net48Compat.TickCount64;
            _fullscreenBar!.Show();
            _fullscreenBar.CenterOnMonitor(monDip);
            _fullscreenPollTimer.Start();

            ShowViewerToast(AppLocalization.T("Str_Remote_FullscreenExitHint"));

            if (_session.GrantedPermission == RemoteAccessPermission.Control)
            {
                _videoHost.SetSuppressKeyboardForwarding(true);
                _keyboardHook.SetEnabled(true);
            }
        }
        else
        {
            _fullscreenPollTimer.Stop();
            _keyboardHook.SetEnabled(false);
            _videoHost.SetSuppressKeyboardForwarding(false);
            CloseFullscreenBar();

            TopToolbarRow.Height = GridLength.Auto;
            ToolbarHost.Visibility = Visibility.Visible;
            WindowStyle = _restoreWindowStyle;
            ResizeMode = _restoreResizeMode;
            WindowState = _restoreWindowState;
            if (_restoreWindowState == WindowState.Normal)
            {
                Left = _restoreBounds.Left;
                Top = _restoreBounds.Top;
                Width = _restoreBounds.Width;
                Height = _restoreBounds.Height;
            }
        }
        UpdateElevationWarningUi(_lastIsForegroundElevated, _lastIsSecureDesktop, _lastIsSystemServiceActive);
        _subtitleOverlay?.SetTopmost(_isFullscreen);
        UpdateSubtitleOverlayAnchor();
        RepositionFloatingToast();
    }

    private void EnsureFullscreenBar(Rect monDip)
    {
        if (_fullscreenBar is not null)
        {
            _fullscreenBar.UpdateDisplays(_session.Topology);
            _fullscreenBar.UpdateTelemetry(TelemetryText.Text);
            _fullscreenBar.SetPrivacyButtonVisible(_session.GrantedPermission == RemoteAccessPermission.Control);
            _fullscreenBar.UpdatePrivacyScreenState(_isPrivacyScreenActive, _isPrivacyScreenPending);
            _fullscreenBar.UpdateSubtitleState(_subtitleSession?.IsMicRunning == true, _isSubtitleDownloading, _subtitleDownloadPct);
            _fullscreenBar.UpdateRecordingState(_sessionRecorder is not null, _sessionRecorder?.Elapsed ?? TimeSpan.Zero, _isRecordingFinalizing, _recordDotVisible, _sessionRecorder?.IsPaused == true);
            _fullscreenBar.CenterOnMonitor(monDip);
            return;
        }

        _fullscreenBar = new RemoteDesktopFullscreenBarWindow(
            _session.HostName,
            idx =>
            {
                _session.SwitchDisplay(idx);
                if (idx >= 0 && idx < DisplayComboBox.Items.Count)
                {
                    _isLoadingControls = true;
                    try { DisplayComboBox.SelectedIndex = idx; }
                    finally { _isLoadingControls = false; }
                }
            },
            TogglePrivacyScreen,
            StartRecordingWithAudio,
            ToggleRecordingPause,
            StopRecordingAsync,
            () => SetFullscreen(false),
            () => { _session.Disconnect("ViewerClosed"); Close(); },
            onToggleSubtitleMic: ToggleSubtitleMic,
            onOpenSubtitleText: OpenSubtitleQuickInput,
            onOpenSubtitleMenu: OpenSubtitleContextMenu)
        {
            Owner = this
        };
        _fullscreenBar.UpdateDisplays(_session.Topology);
        _fullscreenBar.UpdateTelemetry(TelemetryText.Text);
        _fullscreenBar.SetPrivacyButtonVisible(_session.GrantedPermission == RemoteAccessPermission.Control);
        _fullscreenBar.UpdatePrivacyScreenState(_isPrivacyScreenActive, _isPrivacyScreenPending);
        _fullscreenBar.UpdateSubtitleState(_subtitleSession?.IsMicRunning == true, _isSubtitleDownloading, _subtitleDownloadPct);
        _fullscreenBar.UpdateRecordingState(_sessionRecorder is not null, _sessionRecorder?.Elapsed ?? TimeSpan.Zero, _isRecordingFinalizing, _recordDotVisible, _sessionRecorder?.IsPaused == true);
    }

    private void CloseFullscreenBar()
    {
        if (_fullscreenBar is not null)
        {
            try { _fullscreenBar.Close(); } catch { }
            _fullscreenBar = null;
        }
    }

    private void OnFullscreenPollTick(object? sender, EventArgs e)
    {
        if (!_isFullscreen || _fullscreenBar is null) return;
        if (!GetCursorPos(out var pt)) return;

        bool onMon = pt.X >= _fullscreenMonPx.Left && pt.X <= _fullscreenMonPx.Right &&
                     pt.Y >= _fullscreenMonPx.Top && pt.Y <= _fullscreenMonPx.Bottom;
        int dy = pt.Y - _fullscreenMonPx.Top;
        long now = Net48Compat.TickCount64;

        if (onMon && dy <= 6)
        {
            _fullscreenLastTopHoverMs = now;
            if (!_fullscreenBar.IsVisible) _fullscreenBar.Show();
            return;
        }

        if (_fullscreenBar.IsPinned || _fullscreenBar.IsMouseOver || _fullscreenBar.IsRecordMenuOpen || _subtitleMenu?.IsOpen == true || (onMon && dy <= 48))
        {
            _fullscreenLastTopHoverMs = now;
            return;
        }

        if (now >= _fullscreenBarRevealUntilMs && (now - _fullscreenLastTopHoverMs) >= 1400 && _fullscreenBar.IsVisible)
            _fullscreenBar.Hide();
    }

    private void DisconnectBtn_Click(object sender, RoutedEventArgs e)
    {
        _session.Disconnect("ViewerClosed");
        Close();
    }

    private void OnPreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private async void OnFileDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
            return;

        e.Handled = true;
        ShowViewerToast(AppLocalization.F("Str_Remote_ToastFileSendingFmt", files.Length, _session.HostName));
        try
        {
            var res = await _airDropService.SendPathsAsync(_session.Peer, files, null, CancellationToken.None);
            _ = Dispatcher.BeginInvoke(() => ShowViewerToast(res.Success
                ? AppLocalization.F("Str_AirDrop_SentDoneFmt", _session.HostName)
                : (res.Error ?? AppLocalization.T("Str_AirDrop_StatusFailed"))));
        }
        catch (Exception ex)
        {
            _ = Dispatcher.BeginInvoke(() => ShowViewerToast(ex.Message));
        }
    }

    public void ShowViewerToast(string message, string? actionText = null, Action? onAction = null, int durationMs = 2600)
    {
        if (_sessionTornDown != 0 || !IsLoaded) return;

        EnsureFloatingToast();
        _floatingToastText!.Text = message;
        _floatingToastAction = onAction;
        if (!string.IsNullOrWhiteSpace(actionText) && onAction is not null)
        {
            _floatingToastActionBtn!.Content = actionText;
            _floatingToastActionBtn.Visibility = Visibility.Visible;
        }
        else
        {
            _floatingToastActionBtn!.Visibility = Visibility.Collapsed;
        }

        if (WindowState != WindowState.Minimized)
        {
            if (!_floatingToast!.IsVisible)
                _floatingToast.Show();
            RepositionFloatingToast();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RepositionFloatingToast);
        }

        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1000, durationMs));
        _toastTimer.Start();
    }

    private void EnsureFloatingToast()
    {
        if (_floatingToast is not null) return;

        _floatingToastText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = System.Windows.Media.Brushes.White,
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI Variable Text, Microsoft YaHei UI"),
            VerticalAlignment = VerticalAlignment.Center
        };

        _floatingToastActionBtn = new System.Windows.Controls.Button
        {
            Visibility = Visibility.Collapsed,
            MinHeight = 24,
            Height = 24,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(10, 0, 0, 0),
            FontSize = 11,
            Focusable = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (TryFindResource("SecondaryButtonStyle") is Style secStyle)
            _floatingToastActionBtn.Style = secStyle;
        _floatingToastActionBtn.Click += (_, _) =>
        {
            var act = _floatingToastAction;
            HideFloatingToast();
            try { act?.Invoke(); } catch { }
        };

        var panel = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(_floatingToastText);
        panel.Children.Add(_floatingToastActionBtn);

        var pill = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 9, 16, 9),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0xF2, 0x1D, 0x1D, 0x1F)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Child = panel
        };

        _floatingToast = new Window
        {
            Owner = this,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            ShowInTaskbar = false,
            ShowActivated = false,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            Focusable = false,
            Topmost = true,
            Content = pill
        };
        _floatingToast.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(_floatingToast).Handle;
            if (hwnd != IntPtr.Zero)
                Win32WindowStyles.ApplyFloatingToolWindowStyles(hwnd, noActivate: true);
        };
        _floatingToast.SizeChanged += (_, _) => RepositionFloatingToast();
    }

    private Rect GetCanvasScreenDipBounds()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = Math.Max(0.5, dpi.DpiScaleX);
        double sy = Math.Max(0.5, dpi.DpiScaleY);
        double cw = CanvasViewportGrid.ActualWidth > 0 ? CanvasViewportGrid.ActualWidth : ActualWidth;
        double ch = CanvasViewportGrid.ActualHeight > 0 ? CanvasViewportGrid.ActualHeight : ActualHeight;

        try
        {
            if (PresentationSource.FromVisual(CanvasViewportGrid) is not null)
            {
                var ptPx = CanvasViewportGrid.PointToScreen(new Point(0, 0));
                return new Rect(ptPx.X / sx, ptPx.Y / sy, cw, ch);
            }
        }
        catch { }

        return new Rect(Left, Top, cw, ch);
    }

    private Rect GetMonitorClampDipBounds(bool fullMonitor)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = Math.Max(0.5, dpi.DpiScaleX);
        double sy = Math.Max(0.5, dpi.DpiScaleY);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                var rc = fullMonitor ? mi.rcMonitor : mi.rcWork;
                return new Rect(rc.Left / sx, rc.Top / sy, (rc.Right - rc.Left) / sx, (rc.Bottom - rc.Top) / sy);
            }
        }
        return SystemParameters.WorkArea;
    }

    private void RepositionFloatingToast()
    {
        if (_floatingToast is null || !_floatingToast.IsVisible || WindowState == WindowState.Minimized)
            return;

        _floatingToast.UpdateLayout();
        double tw = _floatingToast.ActualWidth > 0 ? _floatingToast.ActualWidth : 240;
        double th = _floatingToast.ActualHeight > 0 ? _floatingToast.ActualHeight : 38;
        var canvasDip = GetCanvasScreenDipBounds();
        var clampDip = GetMonitorClampDipBounds(fullMonitor: _isFullscreen);

        double desiredLeft = canvasDip.Left + (canvasDip.Width - tw) / 2.0;
        double desiredTop = canvasDip.Bottom - th - 24;

        double maxLeft = Math.Max(clampDip.Left + 8, clampDip.Right - tw - 8);
        double maxTop = Math.Max(clampDip.Top + 8, clampDip.Bottom - th - 12);

        _floatingToast.Left = Net48Compat.Clamp(desiredLeft, clampDip.Left + 8, maxLeft);
        _floatingToast.Top = Net48Compat.Clamp(desiredTop, clampDip.Top + 8, maxTop);
    }

    private void HideFloatingToast()
    {
        _toastTimer.Stop();
        _floatingToastAction = null;
        if (_floatingToast is { IsVisible: true })
            _floatingToast.Hide();
    }

    private void CloseFloatingToast()
    {
        _toastTimer.Stop();
        _floatingToastAction = null;
        if (_floatingToast is not null)
        {
            try { _floatingToast.Close(); } catch { }
            _floatingToast = null;
            _floatingToastText = null;
            _floatingToastActionBtn = null;
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        _keyboardHook.SetEnabled(false);
        _videoHost.SetSuppressKeyboardForwarding(false);
        _videoHost.NotifyLocalMouseLeft();
        _session.SendReleaseAllInputs();
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Stop decode thread & detach GPU renderer BEFORE WPF destroys the child HWND & D3D11 SwapChain!
        TeardownSessionBeforeHwndDestroy();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        TeardownSessionBeforeHwndDestroy();
        _videoHost.Dispose();
    }

    private void TeardownSessionBeforeHwndDestroy()
    {
        if (Interlocked.Exchange(ref _sessionTornDown, 1) != 0)
            return;

        _toastTimer.Stop();
        _privacyTimeoutTimer.Stop();
        _recordTimer.Stop();
        _fullscreenPollTimer.Stop();

        // Finalize any active recording BEFORE detaching D3D11 renderer & disposing session!
        var activeRecorder = _sessionRecorder;
        _sessionRecorder = null;
        if (activeRecorder is not null)
        {
            try
            {
                var saved = activeRecorder.Stop();
                activeRecorder.Dispose();
                if (saved is { } s && File.Exists(s.FilePath))
                    RecordingSaved?.Invoke(this, AppLocalization.F("Str_Remote_ToastRecSavedDirFmt", Path.GetFileName(s.FilePath)));
            }
            catch { }
        }

        _settingsStore.SettingsChanged -= OnViewerSettingsChanged;
        var quickInput = _subtitleQuickInput;
        _subtitleQuickInput = null;
        try { quickInput?.Close(); } catch { }
        _keyboardHook.Dispose();
        _subtitleDownloadCts?.Cancel();
        _subtitleDownloadCts?.Dispose();
        _subtitleDownloadCts = null;
        _subtitleSession?.Dispose();
        _subtitleSession = null;
        _subtitleOverlay?.Dispose();
        _subtitleOverlay = null;
        TinyAsrEngine.ReleaseIdleModels();
        CloseFloatingToast();
        CloseFullscreenBar();
        _hwndSource?.RemoveHook(WndProc);
        _session.FrameUpdated -= OnSessionFrameUpdated;
        _session.TopologyChanged -= OnSessionTopologyChanged;
        _session.CursorShapeUpdated -= OnSessionCursorShapeUpdated;
        _session.CursorMoved -= OnSessionCursorMoved;
        _session.PrivacyScreenStateChanged -= OnSessionPrivacyScreenStateChanged;
        _session.SubtitleReceived -= OnSessionSubtitleReceived;
        _session.TelemetryUpdated -= OnSessionTelemetryUpdated;
        _session.GpuRendererFallbackRequested -= OnGpuRendererFallbackRequested;
        _session.Disconnected -= OnSessionDisconnected;
        if (_keepSessionAliveOnClose)
        {
            _session.DetachGpuRendererAndResumeHeadless();
        }
        else
        {
            _session.AttachGpuRenderer(null);
            _session.Dispose();
        }
    }
}
