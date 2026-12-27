using System.Drawing;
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
    private readonly RemoteKeyboardHook _keyboardHook;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _fullscreenPollTimer;
    private readonly object _renderQueueLock = new();
    private readonly Dictionary<ulong, (BitmapSource Image, short HotX, short HotY)> _cursorCache = new();

    private readonly RemoteVideoHwndHost _videoHost;
    private readonly Grid _surfaceContainer;
    private readonly Image _remoteImage;
    private readonly Canvas _cursorCanvas;
    private readonly Image _remoteCursorImage;

    private RemoteDesktopFullscreenBarWindow? _fullscreenBar;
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

    public RemoteDesktopViewerWindow(
        RemoteDesktopClientSession session,
        AirDropService airDropService,
        IAppSettingsStore settingsStore)
    {
        InitializeComponent();
        _session = session;
        _airDropService = airDropService;
        _settingsStore = settingsStore;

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
        }
        else
        {
            PermissionBadge.Visibility = Visibility.Collapsed;
        }

        // Primary zero-copy DirectX HwndHost surface
        _videoHost = new RemoteVideoHwndHost
        {
            HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
            VerticalAlignment = System.Windows.VerticalAlignment.Stretch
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
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ViewerToastBanner.Visibility = Visibility.Collapsed; };

        _fullscreenPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _fullscreenPollTimer.Tick += OnFullscreenPollTick;

        _isLoadingControls = true;
        try { RefreshDisplayList(session.Topology); }
        finally { _isLoadingControls = false; }

        _session.FrameUpdated += OnSessionFrameUpdated;
        _session.TopologyChanged += OnSessionTopologyChanged;
        _session.CursorShapeUpdated += OnSessionCursorShapeUpdated;
        _session.CursorMoved += OnSessionCursorMoved;
        _session.TelemetryUpdated += OnSessionTelemetryUpdated;
        _session.GpuRendererFallbackRequested += OnGpuRendererFallbackRequested;
        _session.Disconnected += OnSessionDisconnected;

        SourceInitialized += OnSourceInitialized;
        Loaded += OnWindowLoaded;
        Activated += (_, _) => ViewerActivatedForClipboardSync?.Invoke(this, EventArgs.Empty);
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
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (_usingGpuHost)
            {
                _videoHost.UpdateCursorVisibility(move.Visible, move.ShapeHash);
                return;
            }

            if (move.ShapeHash != 0 && move.ShapeHash != _activeCursorHash)
                ApplyCursorVisual(move.ShapeHash);

            if (!move.Visible || !_cursorCache.TryGetValue(_activeCursorHash, out var cur))
            {
                _remoteCursorImage.Visibility = Visibility.Collapsed;
                return;
            }

            Canvas.SetLeft(_remoteCursorImage, move.X - cur.HotX);
            Canvas.SetTop(_remoteCursorImage, move.Y - cur.HotY);
            _remoteCursorImage.Visibility = Visibility.Visible;
        });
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

            DisplayComboBox.Visibility = topo.Displays.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            ElevatedWarningBanner.Visibility = topo.IsForegroundElevated ? Visibility.Visible : Visibility.Collapsed;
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
            ElevatedWarningBanner.Visibility = t.IsForegroundElevated ? Visibility.Visible : Visibility.Collapsed;
        });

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
    private void FullscreenBtn_Click(object sender, RoutedEventArgs e) => SetFullscreen(!_isFullscreen);
    private void FullscreenTopTrigger_MouseEnter(object sender, MouseEventArgs e) { }
    private void CanvasViewport_MouseMove(object sender, MouseEventArgs e) { }

    private void SetFullscreen(bool fullscreen)
    {
        if (_isFullscreen == fullscreen) return;
        _isFullscreen = fullscreen;
        FullscreenBtn.Content = AppLocalization.T(fullscreen ? "Str_Remote_BtnExitFullscreen" : "Str_Remote_BtnFullscreen");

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
    }

    private void EnsureFullscreenBar(Rect monDip)
    {
        if (_fullscreenBar is not null)
        {
            _fullscreenBar.UpdateDisplays(_session.Topology);
            _fullscreenBar.UpdateTelemetry(TelemetryText.Text);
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
            () => SetFullscreen(false),
            () => { _session.Disconnect("ViewerClosed"); Close(); })
        {
            Owner = this
        };
        _fullscreenBar.UpdateDisplays(_session.Topology);
        _fullscreenBar.UpdateTelemetry(TelemetryText.Text);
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

        if (_fullscreenBar.IsPinned || _fullscreenBar.IsMouseOver || (onMon && dy <= 48))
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

    public void ShowViewerToast(string message)
    {
        ViewerToastText.Text = message;
        ViewerToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        _keyboardHook.SetEnabled(false);
        _videoHost.SetSuppressKeyboardForwarding(false);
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
        _fullscreenPollTimer.Stop();
        _keyboardHook.Dispose();
        CloseFullscreenBar();
        _hwndSource?.RemoveHook(WndProc);
        _session.FrameUpdated -= OnSessionFrameUpdated;
        _session.TopologyChanged -= OnSessionTopologyChanged;
        _session.CursorShapeUpdated -= OnSessionCursorShapeUpdated;
        _session.CursorMoved -= OnSessionCursorMoved;
        _session.TelemetryUpdated -= OnSessionTelemetryUpdated;
        _session.GpuRendererFallbackRequested -= OnGpuRendererFallbackRequested;
        _session.Disconnected -= OnSessionDisconnected;
        _session.AttachGpuRenderer(null);
        _session.Dispose();
    }
}
