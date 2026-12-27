using System.Drawing;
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
using ContextMenu = System.Windows.Controls.ContextMenu;
using Cursors = System.Windows.Input.Cursors;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;
using Image = System.Windows.Controls.Image;
using MenuItem = System.Windows.Controls.MenuItem;
using MouseButton = System.Windows.Input.MouseButton;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;

namespace AgyClip.Views;

/// <summary>
/// Full-featured LAN Remote Desktop Viewer Window with zero-black-screen WriteableBitmap rendering,
/// local hardware cursor overlay, multi-monitor switching, Smart Hybrid / Performance / 4:4:4 presets,
/// Fit vs 1:1 DPI-exact scaling, system key grab, fullscreen auto-hide toolbar, and drag-and-drop AirDrop file upload.
/// </summary>
public partial class RemoteDesktopViewerWindow : Window
{
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_MOUSEHWHEEL = 0x020E;
    private const ushort VK_F11 = 0x7A;

    private readonly RemoteDesktopClientSession _session;
    private readonly AirDropService _airDropService;
    private readonly IAppSettingsStore _settingsStore;
    private readonly RemoteKeyboardHook _keyboardHook;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _fullscreenHideTimer;
    private readonly object _renderQueueLock = new();
    private readonly Dictionary<ulong, (BitmapSource Image, short HotX, short HotY)> _cursorCache = new();

    private readonly Grid _surfaceContainer;
    private readonly Image _remoteImage;
    private readonly Canvas _cursorCanvas;
    private readonly Image _remoteCursorImage;

    private HwndSource? _hwndSource;
    private WriteableBitmap? _frameBitmap;
    private int _pendingWidth;
    private int _pendingHeight;
    private bool _pendingFullRedraw;
    private readonly List<Rectangle> _pendingDirtyRects = new(64);
    private int _renderScheduled;

    private bool _isFullscreen;
    private bool _isOriginalScale;
    private bool _isLoadingControls;
    private bool _hasRemoteHardwareCursor;
    private ulong _activeCursorHash;
    private WindowState _restoreWindowState;
    private WindowStyle _restoreWindowStyle;
    private ResizeMode _restoreResizeMode;
    private Rect _restoreBounds;

    public string HostDeviceId => _session.HostDeviceId;
    public bool IsClipboardSyncEnabled => ClipboardSyncToggle.IsChecked == true;

    public RemoteDesktopViewerWindow(
        RemoteDesktopClientSession session,
        AirDropService airDropService,
        IAppSettingsStore settingsStore)
    {
        InitializeComponent();
        _session = session;
        _airDropService = airDropService;
        _settingsStore = settingsStore;

        ThemeBridge.ApplyTitleBar(this);
        AppIconCoordinator.ApplyCurrentToWindow(this);
        InputMethod.SetIsInputMethodEnabled(this, false);

        Title = AppLocalization.F("Str_Remote_ViewerTitleFmt", session.HostName);
        PeerTitleText.Text = session.HostName;
        PermissionBadgeText.Text = AppLocalization.T(
            session.GrantedPermission == RemoteAccessPermission.Control
                ? "Str_Remote_PermControl"
                : "Str_Remote_PermViewOnly");

        // Build unified remote surface (desktop image + hardware cursor overlay inside exact pixel-aligned Grid)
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

        _keyboardHook = new RemoteKeyboardHook(
            shouldIntercept: () => IsActive && GrabKeysToggle.IsChecked == true && _session.GrantedPermission == RemoteAccessPermission.Control,
            onKeyForward: (vk, scan, flags) => _session.SendKeyEvent(vk, scan, flags),
            onEscapeGrab: () => Dispatcher.BeginInvoke(() =>
            {
                GrabKeysToggle.IsChecked = false;
                _keyboardHook?.SetEnabled(false);
                _session.SendReleaseAllInputs();
                if (_isFullscreen) SetFullscreen(false);
            }));

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ViewerToastBanner.Visibility = Visibility.Collapsed; };

        _fullscreenHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        _fullscreenHideTimer.Tick += (_, _) =>
        {
            _fullscreenHideTimer.Stop();
            if (_isFullscreen && PinToolbarToggle.IsChecked != true && !ToolbarHost.IsMouseOver)
                ToolbarHost.Visibility = Visibility.Collapsed;
        };

        _isLoadingControls = true;
        try
        {
            SelectQualityTag(_settingsStore.Current.RemoteDesktopQualityPreset);
            SelectBitrateTag(_settingsStore.Current.RemoteDesktopBitrateMbps);
            UpdateBitrateComboAvailability(_settingsStore.Current.RemoteDesktopQualityPreset);
            ClipboardSyncToggle.IsChecked = _settingsStore.Current.RemoteDesktopClipboardSync;
            GrabKeysToggle.IsEnabled = session.GrantedPermission == RemoteAccessPermission.Control;
            ShortcutsBtn.IsEnabled = session.GrantedPermission == RemoteAccessPermission.Control;
            RefreshDisplayList(session.Topology);
        }
        finally
        {
            _isLoadingControls = false;
        }

        _session.FrameUpdated += OnSessionFrameUpdated;
        _session.TopologyChanged += OnSessionTopologyChanged;
        _session.CursorShapeUpdated += OnSessionCursorShapeUpdated;
        _session.CursorMoved += OnSessionCursorMoved;
        _session.TelemetryUpdated += OnSessionTelemetryUpdated;
        _session.Disconnected += OnSessionDisconnected;

        SourceInitialized += OnSourceInitialized;
        Deactivated += OnWindowDeactivated;
        PreviewDragOver += OnPreviewDragOver;
        Drop += OnFileDrop;
        Closed += OnWindowClosed;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEHWHEEL && _session.GrantedPermission == RemoteAccessPermission.Control)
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

            if (!isUp && vk == VK_F11 && !_keyboardHook.IsInstalled)
            {
                SetFullscreen(!_isFullscreen);
                handled = true;
                return IntPtr.Zero;
            }

            // If low-level hook is active, it already forwarded the key
            if (_keyboardHook.IsInstalled)
                return IntPtr.Zero;

            if (_session.GrantedPermission == RemoteAccessPermission.Control && IsActive)
            {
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
        if (_isOriginalScale)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double dipW = pixelWidth / Math.Max(0.5, dpi.DpiScaleX);
            double dipH = pixelHeight / Math.Max(0.5, dpi.DpiScaleY);
            _surfaceContainer.Width = dipW;
            _surfaceContainer.Height = dipH;
            _cursorCanvas.Width = pixelWidth;
            _cursorCanvas.Height = pixelHeight;
            _cursorCanvas.RenderTransform = new ScaleTransform(1.0 / Math.Max(0.5, dpi.DpiScaleX), 1.0 / Math.Max(0.5, dpi.DpiScaleY));
            RenderOptions.SetBitmapScalingMode(_remoteImage, BitmapScalingMode.NearestNeighbor);
        }
        else
        {
            _surfaceContainer.Width = pixelWidth;
            _surfaceContainer.Height = pixelHeight;
            _cursorCanvas.Width = pixelWidth;
            _cursorCanvas.Height = pixelHeight;
            _cursorCanvas.RenderTransform = Transform.Identity;
            UpdateAdaptiveScalingMode();
        }
    }

    private void UpdateAdaptiveScalingMode()
    {
        if (_isOriginalScale || _frameBitmap is null)
            return;

        // When Fit/Fullscreen renders at exact 1:1 physical pixels, disable subpixel resampling
        // so desktop fonts and thin hairlines stay razor-sharp without interpolation softness.
        var dpi = VisualTreeHelper.GetDpi(this);
        double availW = CanvasViewportGrid.ActualWidth * Math.Max(0.5, dpi.DpiScaleX);
        double availH = CanvasViewportGrid.ActualHeight * Math.Max(0.5, dpi.DpiScaleY);
        double scale = Math.Min(availW / Math.Max(1, _frameBitmap.PixelWidth), availH / Math.Max(1, _frameBitmap.PixelHeight));
        bool isExactNativePixel = Math.Abs(scale - 1.0) <= 0.01;
        RenderOptions.SetBitmapScalingMode(_remoteImage, isExactNativePixel ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
    }

    private void CanvasViewport_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateAdaptiveScalingMode();

    private void OnSessionCursorShapeUpdated(object? sender, RemoteCursorShapeMessage shape)
    {
        if (shape.Width == 0 || shape.Height == 0 || shape.BgraPixels.Length < shape.Width * shape.Height * 4)
            return;

        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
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

            ElevatedWarningBanner.Visibility = topo.IsForegroundElevated ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _isLoadingControls = false;
        }
    }

    private void OnSessionTelemetryUpdated(object? sender, RemoteSessionTelemetry t) =>
        Dispatcher.BeginInvoke(() =>
        {
            string codecLabel = t.ActiveCodec switch
            {
                RemoteVideoCodecKind.H264Hardware => "HW H.264",
                RemoteVideoCodecKind.H264Software => "H.264",
                _ => "RGB 4:4:4"
            };
            string sharpTag = t.IsSharpSettled && t.ActiveCodec != RemoteVideoCodecKind.DirtyTilesRgb ? " · 4:4:4" : string.Empty;
            TelemetryText.Text = $"{t.Fps:0} FPS · {t.RttMs}ms · {t.BitrateMbps:0.0} Mbps · {codecLabel}{sharpTag}";
            ElevatedWarningBanner.Visibility = t.IsForegroundElevated ? Visibility.Visible : Visibility.Collapsed;
        });

    private void OnSessionDisconnected(object? sender, string reason) =>
        Dispatcher.BeginInvoke(() =>
        {
            _keyboardHook.SetEnabled(false);
            try { Close(); } catch { }
        });

    private int GetSelectedDisplayIndex() =>
        DisplayComboBox.SelectedItem is ComboBoxItem { Tag: int idx } ? idx : 0;

    private void SelectQualityTag(RemoteQualityPreset preset)
    {
        string target = preset.ToString();
        foreach (ComboBoxItem item in QualityComboBox.Items)
        {
            if (string.Equals(item.Tag as string, target, StringComparison.OrdinalIgnoreCase))
            {
                QualityComboBox.SelectedItem = item;
                return;
            }
        }
        if (QualityComboBox.Items.Count > 0) QualityComboBox.SelectedIndex = 0;
    }

    private void SelectBitrateTag(int bitrateMbps)
    {
        string target = bitrateMbps.ToString();
        foreach (ComboBoxItem item in BitrateComboBox.Items)
        {
            if (string.Equals(item.Tag as string, target, StringComparison.Ordinal))
            {
                BitrateComboBox.SelectedItem = item;
                return;
            }
        }
        if (BitrateComboBox.Items.Count > 0) BitrateComboBox.SelectedIndex = 0;
    }

    private int GetSelectedBitrateMbps() =>
        BitrateComboBox.SelectedItem is ComboBoxItem { Tag: string s } && int.TryParse(s, out int v) ? v : 0;

    private RemoteQualityPreset GetSelectedQualityPreset() =>
        QualityComboBox.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<RemoteQualityPreset>(tag, out var p)
            ? p
            : RemoteQualityPreset.SmartHybrid;

    private void UpdateBitrateComboAvailability(RemoteQualityPreset preset)
    {
        BitrateComboBox.IsEnabled = preset != RemoteQualityPreset.CrispRgb;
    }

    private void DisplayComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingControls) return;
        _session.SwitchDisplay(GetSelectedDisplayIndex());
    }

    private void QualityComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingControls) return;
        var preset = GetSelectedQualityPreset();
        int bitrateMbps = GetSelectedBitrateMbps();
        UpdateBitrateComboAvailability(preset);
        _session.SetQualityPreset(preset, 60, (ushort)Math.Max(0, bitrateMbps));
        _settingsStore.Update(s => s.RemoteDesktopQualityPreset = preset);
    }

    private void BitrateComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingControls) return;
        var preset = GetSelectedQualityPreset();
        int bitrateMbps = GetSelectedBitrateMbps();
        _session.SetQualityPreset(preset, 60, (ushort)Math.Max(0, bitrateMbps));
        _settingsStore.Update(s => s.RemoteDesktopBitrateMbps = bitrateMbps);
    }

    private void ScaleModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _isOriginalScale = !_isOriginalScale;
        ScaleModeBtn.Content = AppLocalization.T(_isOriginalScale ? "Str_Remote_ScaleOriginal" : "Str_Remote_ScaleFit");

        if (_isOriginalScale)
        {
            FitSurfaceHost.Children.Remove(_surfaceContainer);
            OriginalSurfaceHost.Children.Add(_surfaceContainer);
            FitViewbox.Visibility = Visibility.Collapsed;
            OriginalScrollViewer.Visibility = Visibility.Visible;
        }
        else
        {
            OriginalSurfaceHost.Children.Remove(_surfaceContainer);
            FitSurfaceHost.Children.Add(_surfaceContainer);
            OriginalScrollViewer.Visibility = Visibility.Collapsed;
            FitViewbox.Visibility = Visibility.Visible;
        }

        if (_frameBitmap is not null)
            ApplySurfaceSizing(_frameBitmap.PixelWidth, _frameBitmap.PixelHeight);
    }

    private void ShortcutsBtn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        ContextMenuDismissHelper.AttachOutsideClickDismiss(menu);
        AddShortcutItem(menu, "Ctrl + Shift + Esc (Task Manager)", RemoteSpecialShortcut.CtrlShiftEsc);
        AddShortcutItem(menu, "Win + D (Desktop)", RemoteSpecialShortcut.WinD);
        AddShortcutItem(menu, "Alt + Tab", RemoteSpecialShortcut.AltTab);
        menu.Items.Add(new Separator());
        AddShortcutItem(menu, "Win + L (Lock Screen)", RemoteSpecialShortcut.WinL);
        menu.PlacementTarget = ShortcutsBtn;
        menu.IsOpen = true;
    }

    private void AddShortcutItem(ContextMenu menu, string label, RemoteSpecialShortcut shortcut)
    {
        var mi = new MenuItem { Header = label };
        mi.Click += (_, _) => _session.SendSpecialShortcut(shortcut);
        menu.Items.Add(mi);
    }

    private void ClipboardSyncToggle_Click(object sender, RoutedEventArgs e) =>
        _settingsStore.Update(s => s.RemoteDesktopClipboardSync = ClipboardSyncToggle.IsChecked == true);

    private void GrabKeysToggle_Click(object sender, RoutedEventArgs e) =>
        _keyboardHook.SetEnabled(GrabKeysToggle.IsChecked == true);

    private void PinToolbarToggle_Click(object sender, RoutedEventArgs e)
    {
        if (PinToolbarToggle.IsChecked == true)
        {
            _fullscreenHideTimer.Stop();
            ToolbarHost.Visibility = Visibility.Visible;
        }
    }

    private void FullscreenBtn_Click(object sender, RoutedEventArgs e) => SetFullscreen(!_isFullscreen);

    private void SetFullscreen(bool fullscreen)
    {
        if (_isFullscreen == fullscreen) return;
        _isFullscreen = fullscreen;

        if (fullscreen)
        {
            _restoreWindowState = WindowState;
            _restoreWindowStyle = WindowStyle;
            _restoreResizeMode = ResizeMode;
            _restoreBounds = new Rect(Left, Top, Width, Height);

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            TopToolbarRow.Height = new GridLength(0);
            Grid.SetRow(ToolbarHost, 1);
            ToolbarHost.VerticalAlignment = VerticalAlignment.Top;
            ToolbarHost.Visibility = Visibility.Collapsed;
            PinToolbarToggle.Visibility = Visibility.Visible;
            FullscreenTopTrigger.Visibility = Visibility.Visible;

            if (_session.GrantedPermission == RemoteAccessPermission.Control)
            {
                GrabKeysToggle.IsChecked = true;
                _keyboardHook.SetEnabled(true);
            }
        }
        else
        {
            _fullscreenHideTimer.Stop();
            FullscreenTopTrigger.Visibility = Visibility.Collapsed;
            PinToolbarToggle.Visibility = Visibility.Collapsed;
            Grid.SetRow(ToolbarHost, 0);
            TopToolbarRow.Height = GridLength.Auto;
            ToolbarHost.VerticalAlignment = VerticalAlignment.Stretch;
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

            GrabKeysToggle.IsChecked = false;
            _keyboardHook.SetEnabled(false);
        }
    }

    private void FullscreenTopTrigger_MouseEnter(object sender, MouseEventArgs e)
    {
        if (!_isFullscreen) return;
        _fullscreenHideTimer.Stop();
        ToolbarHost.Visibility = Visibility.Visible;
    }

    private void CanvasViewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isFullscreen || ToolbarHost.Visibility != Visibility.Visible || PinToolbarToggle.IsChecked == true)
            return;
        if (e.GetPosition(CanvasViewportGrid).Y > 48 && !_fullscreenHideTimer.IsEnabled)
            _fullscreenHideTimer.Start();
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
        _session.SendReleaseAllInputs();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _toastTimer.Stop();
        _fullscreenHideTimer.Stop();
        _keyboardHook.Dispose();
        _hwndSource?.RemoveHook(WndProc);
        _session.FrameUpdated -= OnSessionFrameUpdated;
        _session.TopologyChanged -= OnSessionTopologyChanged;
        _session.CursorShapeUpdated -= OnSessionCursorShapeUpdated;
        _session.CursorMoved -= OnSessionCursorMoved;
        _session.TelemetryUpdated -= OnSessionTelemetryUpdated;
        _session.Disconnected -= OnSessionDisconnected;
        _session.Dispose();
    }
}
