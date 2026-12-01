using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Storage;
using AgyClip.ViewModels;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;

namespace AgyClip.Views;

public partial class MainWindow : Window
{
    private const int ShowHotkeyId = 0xA9C1;
    private const int QuickSaveHotkeyId = 0xA9C2;
    private const double OuterShadowMargin = 6.0;
    private const double CompactHorizontalHeight = 58.0;
    private const double CompactVerticalWidth = 66.0;

    private readonly SqliteClipRepository _repository;
    private readonly ForegroundTrackerService _foregroundTracker;
    private readonly ClipboardCoordinatorService _clipboardCoordinator;
    private readonly AppSettings _settings;
    private readonly MainViewModel _viewModel;

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private DockEdge _currentDockEdge;
    private bool _isCollapsed;
    private bool _isDraggingOrResizing;
    private bool _isDialogOpen;
    private bool _isContextMenuOpen;
    private bool _isSearchFocused;
    private bool _allowRealClose;

    // Reliable manual drag state (immune to WS_EX_NOACTIVATE + DragMove quirks)
    private bool _isManualDragging;
    private UIElement? _dragCaptureElement;
    private Win32WindowStyles.POINT _dragStartCursorPx;
    private double _dragStartLeftDip;
    private double _dragStartTopDip;
    private DpiScale _dragDpi;

    private readonly DispatcherTimer _expandTimer;
    private readonly DispatcherTimer _hoverPollTimer;
    private readonly DispatcherTimer _toastTimer;
    private long _cursorLeftSinceTick;

    // Compact horizontal/vertical toolbars are always free-floating (no edge snap, no auto-hide)
    private bool IsEdgeDockingAllowed => _viewModel.DisplayMode == WindowDisplayMode.Standard && _currentDockEdge != DockEdge.None;

    public MainWindow(
        SqliteClipRepository repository,
        ForegroundTrackerService foregroundTracker,
        ClipboardCoordinatorService clipboardCoordinator,
        AppSettings settings)
    {
        InitializeComponent();

        _repository = repository;
        _foregroundTracker = foregroundTracker;
        _clipboardCoordinator = clipboardCoordinator;
        _settings = settings;
        _viewModel = new MainViewModel(repository, settings);
        DataContext = _viewModel;

        Opacity = Math.Clamp(_settings.WindowOpacity, 0.55, 1.0);
        _currentDockEdge = _settings.DefaultDockEdge;
        ApplyWindowDimensionsForMode(_settings.DisplayMode);

        _expandTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(30, _settings.ExpandDelayMs)) };
        _expandTimer.Tick += (_, _) =>
        {
            _expandTimer.Stop();
            if (_isCollapsed && IsEdgeDockingAllowed && IsCursorInsideWindow(marginPx: 12))
            {
                ExpandFromEdge(animate: true);
            }
        };

        _hoverPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _hoverPollTimer.Tick += HoverPollTimer_Tick;

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _viewModel.HideToast();
        };

        MouseEnter += MainWindow_MouseEnter;
        MouseLeftButtonDown += MainWindow_CollapsedClickExpand;
        MouseMove += MainWindow_MouseMove;
        MouseLeftButtonUp += MainWindow_MouseLeftButtonUp;
        LostMouseCapture += (_, _) => EndManualDrag();
        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;

        _foregroundTracker.ActiveAppChanged += ForegroundTracker_ActiveAppChanged;
        _clipboardCoordinator.ItemCaptured += ClipboardCoordinator_ItemCaptured;
        _clipboardCoordinator.AutoCaptureChanged += (_, enabled) => Dispatcher.Invoke(() => _viewModel.IsAutoCaptureEnabled = enabled);
    }

    private void MainWindow_CollapsedClickExpand(object sender, MouseButtonEventArgs e)
    {
        if (_isCollapsed)
        {
            ExpandFromEdge(animate: true);
        }
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        Win32WindowStyles.ApplyFloatingToolWindowStyles(_hwnd, noActivate: true);
        RegisterGlobalHotkeys();

        _clipboardCoordinator.Start(_hwnd);
        _foregroundTracker.Start();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        PositionWindowForCurrentMode();
        UpdateCollapsedHandleVisuals();

        _viewModel.RefreshApps();
        if (_foregroundTracker.CurrentApp is not null)
        {
            _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true);
        }
        else
        {
            _viewModel.RefreshItems();
        }

        if (IsEdgeDockingAllowed && !_viewModel.IsLockedExpanded)
        {
            _cursorLeftSinceTick = Environment.TickCount64;
            _hoverPollTimer.Start();
        }
    }

    private void ApplyWindowDimensionsForMode(WindowDisplayMode mode)
    {
        switch (mode)
        {
            case WindowDisplayMode.CompactHorizontal:
                Width = Math.Clamp(_settings.CompactHorizontalWidth, 240, 1200);
                Height = CompactHorizontalHeight;
                break;

            case WindowDisplayMode.CompactVertical:
                Width = CompactVerticalWidth;
                Height = Math.Clamp(_settings.CompactVerticalHeight, 200, 960);
                break;

            default:
                Width = Math.Clamp(_settings.WindowWidth, 290, 700);
                Height = Math.Clamp(_settings.WindowHeight, 360, 1000);
                break;
        }
    }

    private void PositionWindowForCurrentMode()
    {
        var dpi = VisualTreeHelper.GetDpi(this);

        if (_viewModel.DisplayMode == WindowDisplayMode.CompactHorizontal)
        {
            var savedX = SanitizeCoord(_settings.CompactHorizontalLeft);
            var savedY = SanitizeCoord(_settings.CompactHorizontalTop);
            var probe = savedX.HasValue && savedY.HasValue
                ? new System.Windows.Point(savedX.Value + 40, savedY.Value + 20)
                : new System.Windows.Point(100, 100);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(probe, dpi.DpiScaleX, dpi.DpiScaleY);

            double x = savedX ?? (wa.Left + (wa.Width - Width) / 2.0);
            double y = savedY ?? (wa.Top + 28);
            Left = ClampVisible(x, wa.Left - Width + 80, wa.Right - 80);
            Top = ClampVisible(y, wa.Top, wa.Bottom - Height);
            _isCollapsed = false;
            return;
        }

        if (_viewModel.DisplayMode == WindowDisplayMode.CompactVertical)
        {
            var savedX = SanitizeCoord(_settings.CompactVerticalLeft);
            var savedY = SanitizeCoord(_settings.CompactVerticalTop);
            var probe = savedX.HasValue && savedY.HasValue
                ? new System.Windows.Point(savedX.Value + 20, savedY.Value + 40)
                : new System.Windows.Point(100, 100);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(probe, dpi.DpiScaleX, dpi.DpiScaleY);

            double x = savedX ?? (wa.Right - Width - 24);
            double y = savedY ?? (wa.Top + (wa.Height - Height) / 2.0);
            Left = ClampVisible(x, wa.Left, wa.Right - Width);
            Top = ClampVisible(y, wa.Top, wa.Bottom - 80);
            _isCollapsed = false;
            return;
        }

        // Standard mode: respects edge docking
        var stdSavedX = SanitizeCoord(_settings.LastLeft);
        var stdSavedY = SanitizeCoord(_settings.LastTop);
        var stdProbe = stdSavedX.HasValue && stdSavedY.HasValue
            ? new System.Windows.Point(stdSavedX.Value + 40, stdSavedY.Value + 40)
            : new System.Windows.Point(100, 100);
        var stdWa = EdgeDockController.GetWorkAreaDipForPoint(stdProbe, dpi.DpiScaleX, dpi.DpiScaleY);

        double startLeft = stdSavedX ?? (stdWa.Right - Width);
        double startTop = stdSavedY ?? (stdWa.Top + (stdWa.Height - Height) / 2.0);

        var target = EdgeDockController.ComputeTargetPosition(
            _currentDockEdge,
            stdWa,
            new System.Windows.Size(Width, Height),
            startLeft,
            startTop,
            Math.Max(14, _settings.EdgeStripThickness),
            collapsed: false,
            outerShadowMargin: OuterShadowMargin);

        Left = target.X;
        Top = target.Y;
        _isCollapsed = false;
    }

    private static double? SanitizeCoord(double? value) =>
        value.HasValue && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value) ? value : null;

    public void SetDisplayMode(WindowDisplayMode newMode)
    {
        if (_viewModel.DisplayMode == newMode && !_isCollapsed)
            return;

        // Persist outgoing mode's exact position and size first
        SaveCurrentModeGeometryToSettings();

        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);

        _viewModel.DisplayMode = newMode;
        _settings.DisplayMode = newMode;
        ApplyWindowDimensionsForMode(newMode);
        PositionWindowForCurrentMode();

        _isCollapsed = false;
        UpdateCollapsedHandleVisuals();

        if (IsEdgeDockingAllowed && !_viewModel.IsLockedExpanded)
        {
            _cursorLeftSinceTick = 0;
            _hoverPollTimer.Start();
        }
        else
        {
            _hoverPollTimer.Stop();
        }

        _repository.SaveSettings(_settings);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case Win32Clipboard.WM_CLIPBOARDUPDATE:
                _clipboardCoordinator.OnClipboardUpdateMessage();
                break;

            case Win32WindowStyles.WM_HOTKEY:
                int hkId = wParam.ToInt32();
                if (hkId == ShowHotkeyId)
                {
                    ToggleShowOrExpand();
                    handled = true;
                }
                else if (hkId == QuickSaveHotkeyId)
                {
                    CaptureCurrentClipboardIntoActiveView();
                    handled = true;
                }
                break;

            case Win32WindowStyles.WM_MOUSEACTIVATE:
                if (!_isSearchFocused && !SearchTextBox.IsMouseOver)
                {
                    handled = true;
                    return new IntPtr(Win32WindowStyles.MA_NOACTIVATE);
                }
                break;
        }

        return IntPtr.Zero;
    }

    private void RegisterGlobalHotkeys()
    {
        if (_hwnd == IntPtr.Zero) return;
        Win32WindowStyles.UnregisterHotKey(_hwnd, ShowHotkeyId);
        Win32WindowStyles.UnregisterHotKey(_hwnd, QuickSaveHotkeyId);

        Win32WindowStyles.RegisterHotKey(
            _hwnd,
            ShowHotkeyId,
            _settings.HotkeyModifiers | Win32WindowStyles.MOD_NOREPEAT,
            _settings.HotkeyVirtualKey);

        Win32WindowStyles.RegisterHotKey(
            _hwnd,
            QuickSaveHotkeyId,
            _settings.QuickSaveHotkeyModifiers | Win32WindowStyles.MOD_NOREPEAT,
            _settings.QuickSaveHotkeyVirtualKey);
    }

    private void ForegroundTracker_ActiveAppChanged(object? sender, AppProfile app)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _viewModel.SetActiveApp(app, forceSwitch: false);
        });
    }

    private void ClipboardCoordinator_ItemCaptured(object? sender, ClipItem item)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _viewModel.RefreshApps();
            _viewModel.RefreshItems();
        });
    }

    // =========================================================================
    // Manual Clipboard Capture
    // =========================================================================

    private void CaptureClipboardButton_Click(object sender, RoutedEventArgs e)
    {
        CaptureCurrentClipboardIntoActiveView();
    }

    public void CaptureCurrentClipboardIntoActiveView()
    {
        bool toGlobal = _viewModel.ScopeMode == ViewScopeMode.GlobalSnippets;
        var targetAppKey = toGlobal ? AppProfile.GlobalKey : _viewModel.ActiveAppKey;
        var targetProfileKey = toGlobal ? AppProfile.GlobalKey : _viewModel.ActiveProfileKey;
        var pinScope = toGlobal ? PinScope.GlobalPinned : PinScope.None;

        var saved = _clipboardCoordinator.CaptureCurrentClipboardManually(targetAppKey, targetProfileKey, pinScope);
        if (saved is not null)
        {
            _viewModel.RefreshApps();
            _viewModel.RefreshItems();
            ShowToast(toGlobal
                ? "已存入全局通用 ✓"
                : $"已存入「{_viewModel.ActiveAppDisplayName}」✓");
        }
        else
        {
            ShowToast("当前系统剪贴板为空，请先复制内容");
        }
    }

    // =========================================================================
    // Mode Switching Click Handlers
    // =========================================================================

    private void SwitchToHorizontalStrip_Click(object sender, RoutedEventArgs e) => SetDisplayMode(WindowDisplayMode.CompactHorizontal);
    private void SwitchToVerticalStrip_Click(object sender, RoutedEventArgs e) => SetDisplayMode(WindowDisplayMode.CompactVertical);
    private void SwitchToStandardPanel_Click(object sender, RoutedEventArgs e) => SetDisplayMode(WindowDisplayMode.Standard);

    private void HorizontalStripScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta * 0.6);
            e.Handled = true;
        }
    }

    // =========================================================================
    // Reliable Win32 Cursor-Delta Dragging (100% immune to WS_EX_NOACTIVATE)
    // =========================================================================

    private void DragSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (_isCollapsed)
        {
            ExpandFromEdge(animate: true);
            return;
        }

        // Ignore interactive controls and clickable clip chips so single-click copy always fires cleanly
        var origin = e.OriginalSource as DependencyObject;
        if (IsAncestorOfType<System.Windows.Controls.Button>(origin) ||
            IsAncestorOfType<System.Windows.Controls.TextBox>(origin) ||
            IsAncestorOfType<Thumb>(origin) ||
            IsInsideClipItemElement(origin))
        {
            return;
        }

        if (!Win32WindowStyles.GetCursorPos(out _dragStartCursorPx))
            return;

        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);

        _dragStartLeftDip = Left;
        _dragStartTopDip = Top;
        _dragDpi = VisualTreeHelper.GetDpi(this);
        _isManualDragging = true;
        _isDraggingOrResizing = true;
        _dragCaptureElement = this;
        CaptureMouse();
        e.Handled = true;
    }

    private void MainWindow_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isManualDragging) return;

        if (Mouse.LeftButton != MouseButtonState.Pressed)
        {
            EndManualDrag();
            return;
        }

        if (Win32WindowStyles.GetCursorPos(out var cur))
        {
            double dxDip = (cur.X - _dragStartCursorPx.X) / _dragDpi.DpiScaleX;
            double dyDip = (cur.Y - _dragStartCursorPx.Y) / _dragDpi.DpiScaleY;
            Left = _dragStartLeftDip + dxDip;
            Top = _dragStartTopDip + dyDip;
        }
    }

    private void MainWindow_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isManualDragging)
        {
            EndManualDrag();
            e.Handled = true;
        }
    }

    private void EndManualDrag()
    {
        if (!_isManualDragging) return;

        try
        {
            _isManualDragging = false;
            _isDraggingOrResizing = false;
            if (_dragCaptureElement is not null && _dragCaptureElement.IsMouseCaptured)
            {
                _dragCaptureElement.ReleaseMouseCapture();
            }
            _dragCaptureElement = null;

            // Compact Horizontal & Vertical modes are pure free-floating toolbars: NO edge snap, NO auto-collapse!
            if (_viewModel.DisplayMode != WindowDisplayMode.Standard)
            {
                _isCollapsed = false;
                _hoverPollTimer.Stop();
                UpdateCollapsedHandleVisuals();
                SaveWindowGeometry();
                return;
            }

            // Standard panel mode: check edge snap
            var dpi = VisualTreeHelper.GetDpi(this);
            var center = new System.Windows.Point(Left + Width / 2, Top + Height / 2);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(center, dpi.DpiScaleX, dpi.DpiScaleY);
            var bounds = new Rect(Left, Top, Width, Height);

            _currentDockEdge = EdgeDockController.DetectSnapEdge(bounds, wa);
            _settings.DefaultDockEdge = _currentDockEdge;

            if (_currentDockEdge != DockEdge.None)
            {
                var snapped = EdgeDockController.ComputeTargetPosition(
                    _currentDockEdge, wa, new System.Windows.Size(Width, Height), Left, Top,
                    Math.Max(14, _settings.EdgeStripThickness), collapsed: false, outerShadowMargin: OuterShadowMargin);
                Left = snapped.X;
                Top = snapped.Y;
                _isCollapsed = false;
                if (!_viewModel.IsLockedExpanded)
                    _hoverPollTimer.Start();
            }
            else
            {
                _isCollapsed = false;
                _hoverPollTimer.Stop();
            }

            UpdateCollapsedHandleVisuals();
            SaveWindowGeometry();
        }
        finally
        {
            _isManualDragging = false;
            _isDraggingOrResizing = false;
            if (IsMouseCaptured)
                ReleaseMouseCapture();
            _dragCaptureElement = null;
        }
    }

    // =========================================================================
    // Edge Docking & High-Contrast Collapsed Handle (Standard Mode Only)
    // =========================================================================

    private void MainWindow_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _cursorLeftSinceTick = 0;
        if (_isCollapsed && IsEdgeDockingAllowed)
        {
            _expandTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(30, _settings.ExpandDelayMs));
            _expandTimer.Stop();
            _expandTimer.Start();
        }
    }

    private void HoverPollTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsEdgeDockingAllowed || _viewModel.IsLockedExpanded || _isCollapsed)
        {
            _cursorLeftSinceTick = 0;
            return;
        }

        if (_isDraggingOrResizing || _isDialogOpen || _isContextMenuOpen || _isSearchFocused)
        {
            _cursorLeftSinceTick = 0;
            return;
        }

        if (IsCursorInsideWindow(marginPx: 8))
        {
            _cursorLeftSinceTick = 0;
            return;
        }

        long now = Environment.TickCount64;
        if (_cursorLeftSinceTick == 0)
        {
            _cursorLeftSinceTick = now;
            return;
        }

        if (now - _cursorLeftSinceTick >= Math.Max(100, _settings.CollapseDelayMs))
        {
            _cursorLeftSinceTick = 0;
            CollapseToEdge(animate: true);
        }
    }

    private bool IsCursorInsideWindow(int marginPx)
    {
        if (!IsVisible || !Win32WindowStyles.GetCursorPos(out var pt))
            return false;

        var dpi = VisualTreeHelper.GetDpi(this);
        double leftPx = Left * dpi.DpiScaleX;
        double topPx = Top * dpi.DpiScaleY;
        double rightPx = (Left + Width) * dpi.DpiScaleX;
        double bottomPx = (Top + Height) * dpi.DpiScaleY;

        return pt.X >= leftPx - marginPx &&
               pt.X <= rightPx + marginPx &&
               pt.Y >= topPx - marginPx &&
               pt.Y <= bottomPx + marginPx;
    }

    public void ExpandFromEdge(bool animate)
    {
        if (!IsVisible) Show();
        if (!IsEdgeDockingAllowed)
        {
            _isCollapsed = false;
            UpdateCollapsedHandleVisuals();
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var wa = EdgeDockController.GetWorkAreaDipForPoint(new System.Windows.Point(Left + Width / 2, Top + Height / 2), dpi.DpiScaleX, dpi.DpiScaleY);
        var target = EdgeDockController.ComputeTargetPosition(
            _currentDockEdge, wa, new System.Windows.Size(Width, Height), Left, Top,
            Math.Max(14, _settings.EdgeStripThickness), collapsed: false, outerShadowMargin: OuterShadowMargin);

        _isCollapsed = false;
        UpdateCollapsedHandleVisuals();
        AnimateWindowPosition(target, animate);
        _cursorLeftSinceTick = 0;
        if (!_viewModel.IsLockedExpanded)
            _hoverPollTimer.Start();
    }

    public void CollapseToEdge(bool animate)
    {
        if (!IsEdgeDockingAllowed || _viewModel.IsLockedExpanded)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var wa = EdgeDockController.GetWorkAreaDipForPoint(new System.Windows.Point(Left + Width / 2, Top + Height / 2), dpi.DpiScaleX, dpi.DpiScaleY);
        var target = EdgeDockController.ComputeTargetPosition(
            _currentDockEdge, wa, new System.Windows.Size(Width, Height), Left, Top,
            Math.Max(14, _settings.EdgeStripThickness), collapsed: true, outerShadowMargin: OuterShadowMargin);

        _isCollapsed = true;
        UpdateCollapsedHandleVisuals();
        AnimateWindowPosition(target, animate);
    }

    private void AnimateWindowPosition(System.Windows.Point target, bool animate)
    {
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);

        if (!animate)
        {
            Left = target.X;
            Top = target.Y;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(160);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        if (Math.Abs(Left - target.X) > 0.5)
        {
            var animX = new DoubleAnimation(Left, target.X, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            };
            animX.Completed += (_, _) => Left = target.X;
            BeginAnimation(LeftProperty, animX);
        }
        else
        {
            Left = target.X;
        }

        if (Math.Abs(Top - target.Y) > 0.5)
        {
            var animY = new DoubleAnimation(Top, target.Y, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            };
            animY.Completed += (_, _) => Top = target.Y;
            BeginAnimation(TopProperty, animY);
        }
        else
        {
            Top = target.Y;
        }
    }

    private void UpdateCollapsedHandleVisuals()
    {
        bool show = _isCollapsed && IsEdgeDockingAllowed;
        LeftCollapsedHandle.Visibility = show && _currentDockEdge == DockEdge.Right ? Visibility.Visible : Visibility.Collapsed;
        RightCollapsedHandle.Visibility = show && _currentDockEdge == DockEdge.Left ? Visibility.Visible : Visibility.Collapsed;
        TopCollapsedHandle.Visibility = show && _currentDockEdge == DockEdge.Top ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ToggleShowOrExpand()
    {
        if (!IsVisible)
        {
            Show();
            ExpandFromEdge(animate: true);
            return;
        }

        if (IsEdgeDockingAllowed)
        {
            if (_isCollapsed)
                ExpandFromEdge(animate: true);
            else if (!_viewModel.IsLockedExpanded)
                CollapseToEdge(animate: true);
            else
                Hide();
        }
        else
        {
            Hide();
        }
    }

    public void ShowAndExpand()
    {
        if (!IsVisible) Show();
        Topmost = true;
        ExpandFromEdge(animate: true);
    }

    // =========================================================================
    // Resize & Geometry Persistence
    // =========================================================================

    private void ResizeCornerThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        _isDraggingOrResizing = true;
        double newWidth = Math.Clamp(Width + e.HorizontalChange, 290, 700);
        double newHeight = Math.Clamp(Height + e.VerticalChange, 360, 1000);

        if (IsEdgeDockingAllowed && _currentDockEdge == DockEdge.Right)
        {
            double deltaW = newWidth - Width;
            Left -= deltaW;
        }

        Width = newWidth;
        Height = newHeight;
    }

    private void HorizontalStripResize_DragDelta(object sender, DragDeltaEventArgs e)
    {
        _isDraggingOrResizing = true;
        Width = Math.Clamp(Width + e.HorizontalChange, 240, 1200);
    }

    private void VerticalStripResize_DragDelta(object sender, DragDeltaEventArgs e)
    {
        _isDraggingOrResizing = true;
        Height = Math.Clamp(Height + e.VerticalChange, 200, 960);
    }

    private void ResizeCornerThumb_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isDraggingOrResizing = false;
        SaveWindowGeometry();
    }

    private void SaveCurrentModeGeometryToSettings()
    {
        switch (_viewModel.DisplayMode)
        {
            case WindowDisplayMode.CompactHorizontal:
                _settings.CompactHorizontalWidth = Width;
                _settings.CompactHorizontalLeft = SanitizeCoord(Left);
                _settings.CompactHorizontalTop = SanitizeCoord(Top);
                break;

            case WindowDisplayMode.CompactVertical:
                _settings.CompactVerticalHeight = Height;
                _settings.CompactVerticalLeft = SanitizeCoord(Left);
                _settings.CompactVerticalTop = SanitizeCoord(Top);
                break;

            default:
                _settings.WindowWidth = Width;
                _settings.WindowHeight = Height;
                if (!_isCollapsed)
                {
                    _settings.LastLeft = SanitizeCoord(Left);
                    _settings.LastTop = SanitizeCoord(Top);
                }
                break;
        }
    }

    private void SaveWindowGeometry()
    {
        SaveCurrentModeGeometryToSettings();
        _repository.SaveSettings(_settings);
    }

    // =========================================================================
    // Top Bar & Settings Actions
    // =========================================================================

    private void AppSelectorButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.RefreshApps();
        var menu = new ContextMenu();
        menu.Opened += (_, _) => _isContextMenuOpen = true;
        menu.Closed += (_, _) => _isContextMenuOpen = false;

        var autoItem = new MenuItem
        {
            Header = _viewModel.IsAutoFollowEnabled ? "✓ 自动跟随当前前台软件" : "恢复自动跟随当前前台软件"
        };
        autoItem.Click += (_, _) =>
        {
            _viewModel.IsAutoFollowEnabled = true;
            _settings.AutoFollowForegroundApp = true;
            _repository.SaveSettings(_settings);
            if (_foregroundTracker.CurrentApp is not null)
                _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true);
        };
        menu.Items.Add(autoItem);

        var globalViewItem = new MenuItem
        {
            Header = _viewModel.ScopeMode == ViewScopeMode.GlobalSnippets ? "✓ 查看：全局通用片段" : "切换到：全局通用片段"
        };
        globalViewItem.Click += (_, _) => _viewModel.ScopeMode = ViewScopeMode.GlobalSnippets;
        menu.Items.Add(globalViewItem);

        var allViewItem = new MenuItem
        {
            Header = _viewModel.ScopeMode == ViewScopeMode.AllHistory ? "✓ 查看：全部软件记录" : "切换到：全部软件记录"
        };
        allViewItem.Click += (_, _) => _viewModel.ScopeMode = ViewScopeMode.AllHistory;
        menu.Items.Add(allViewItem);

        menu.Items.Add(new Separator());

        foreach (var app in _viewModel.KnownApps)
        {
            var capturedApp = app;
            var label = string.Equals(capturedApp.ProfileKey, capturedApp.AppKey, StringComparison.OrdinalIgnoreCase)
                ? $"{capturedApp.DisplayName} ({capturedApp.AppKey})"
                : $"{capturedApp.DisplayName} · {capturedApp.ProfileKey}";

            var item = new MenuItem { Header = label };
            item.Click += (_, _) =>
            {
                _viewModel.IsAutoFollowEnabled = false;
                _viewModel.ScopeMode = ViewScopeMode.CurrentApp;
                _viewModel.SetActiveApp(capturedApp, forceSwitch: true);
            };
            menu.Items.Add(item);
        }

        menu.PlacementTarget = sender as UIElement ?? AppSelectorButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void NewSnippetButton_Click(object sender, RoutedEventArgs e)
    {
        _isDialogOpen = true;
        try
        {
            var defaultScope = _viewModel.ScopeMode == ViewScopeMode.GlobalSnippets
                ? PinScope.GlobalPinned
                : PinScope.AppPinned;

            var dlg = new SnippetEditorWindow(_viewModel.ActiveAppDisplayName, editingItem: null, defaultScope: defaultScope);
            if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.ResultContent))
            {
                var targetApp = dlg.ResultPinScope == PinScope.GlobalPinned ? AppProfile.GlobalKey : _viewModel.ActiveAppKey;
                var targetProfile = dlg.ResultPinScope == PinScope.GlobalPinned ? AppProfile.GlobalKey : _viewModel.ActiveProfileKey;

                _repository.CreateManualSnippet(
                    dlg.ResultContent,
                    dlg.ResultTitle,
                    dlg.ResultNote,
                    targetApp,
                    targetProfile,
                    dlg.ResultPinScope);

                _viewModel.RefreshItems();
                ShowToast("已保存常用片段 ✓");
            }
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private void ToggleAutoFollowButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.IsAutoFollowEnabled = !_viewModel.IsAutoFollowEnabled;
        _settings.AutoFollowForegroundApp = _viewModel.IsAutoFollowEnabled;
        _repository.SaveSettings(_settings);

        if (_viewModel.IsAutoFollowEnabled && _foregroundTracker.CurrentApp is not null)
        {
            _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true);
            ShowToast("已开启：随软件自动切换");
        }
        else
        {
            ShowToast("已锁定当前软件视图");
        }
    }

    private void ToggleLockExpandButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.IsLockedExpanded = !_viewModel.IsLockedExpanded;
        _settings.AutoHideWhenDocked = !_viewModel.IsLockedExpanded;
        _repository.SaveSettings(_settings);

        if (_viewModel.IsLockedExpanded)
        {
            _hoverPollTimer.Stop();
            ShowToast("已锁定常驻展开");
        }
        else
        {
            if (IsEdgeDockingAllowed)
                _hoverPollTimer.Start();
            ShowToast("已开启贴边自动收缩");
        }
    }

    public void OpenSettingsDialog()
    {
        _isDialogOpen = true;
        try
        {
            var dlg = new SettingsWindow(_repository, _settings);
            if (dlg.ShowDialog() == true || dlg.DataWasModified)
            {
                ApplyUpdatedSettings();
            }
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettingsDialog();

    private void ApplyUpdatedSettings()
    {
        _clipboardCoordinator.UpdateSettings(_settings);
        _foregroundTracker.UpdateSettings(_settings);
        Opacity = Math.Clamp(_settings.WindowOpacity, 0.55, 1.0);
        _currentDockEdge = _settings.DefaultDockEdge;
        _viewModel.IsLockedExpanded = !_settings.AutoHideWhenDocked;
        _viewModel.IsAutoFollowEnabled = _settings.AutoFollowForegroundApp;
        _viewModel.IsAutoCaptureEnabled = _settings.AutoCaptureClipboard;

        if (_viewModel.DisplayMode != _settings.DisplayMode)
        {
            SetDisplayMode(_settings.DisplayMode);
        }

        RegisterGlobalHotkeys();
        UpdateCollapsedHandleVisuals();

        if (IsEdgeDockingAllowed)
        {
            ExpandFromEdge(animate: true);
            if (!_viewModel.IsLockedExpanded)
                _hoverPollTimer.Start();
            else
                _hoverPollTimer.Stop();
        }
        else
        {
            _isCollapsed = false;
            _hoverPollTimer.Stop();
        }

        if (_foregroundTracker.CurrentApp is not null && _viewModel.IsAutoFollowEnabled)
            _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true);
        else
            _viewModel.RefreshItems();
    }

    private void HideButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
    }

    // =========================================================================
    // Search & Type Filter
    // =========================================================================

    private void SearchTextBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isSearchFocused && _hwnd != IntPtr.Zero)
        {
            _isSearchFocused = true;
            Win32WindowStyles.ApplyFloatingToolWindowStyles(_hwnd, noActivate: false);
            Activate();
            SearchTextBox.Focus();
        }
    }

    private void SearchTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _isSearchFocused = false;
        if (_hwnd != IntPtr.Zero)
        {
            Win32WindowStyles.ApplyFloatingToolWindowStyles(_hwnd, noActivate: true);
        }
    }

    private void SearchTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (!string.IsNullOrEmpty(SearchTextBox.Text))
            {
                _viewModel.SearchKeyword = string.Empty;
            }
            else
            {
                Keyboard.ClearFocus();
                _isSearchFocused = false;
                if (_hwnd != IntPtr.Zero)
                    Win32WindowStyles.ApplyFloatingToolWindowStyles(_hwnd, noActivate: true);
            }
            e.Handled = true;
        }
    }

    private void ClearSearchButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.SearchKeyword = string.Empty;
    }

    private void TypeChip_Checked(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not System.Windows.Controls.RadioButton rb) return;
        _viewModel.TypeFilter = (rb.Tag as string) switch
        {
            "Text" => ClipContentType.Text,
            "Image" => ClipContentType.Image,
            "Files" => ClipContentType.Files,
            "Other" => ClipContentType.Custom,
            _ => null
        };
    }

    // =========================================================================
    // Card / Chip Interactions: Single-Click Copy, Pin, Edit, Delete, Context Menu
    // =========================================================================

    private async void ClipCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isManualDragging) return;
        if (IsAncestorOfType<System.Windows.Controls.Button>(e.OriginalSource as DependencyObject))
            return;

        if (sender is not FrameworkElement { DataContext: ClipItemViewModel vm })
            return;

        await CopyItemToClipboardAsync(vm, plainTextOnly: false);
    }

    private async Task CopyItemToClipboardAsync(ClipItemViewModel vm, bool plainTextOnly)
    {
        bool ok = _clipboardCoordinator.WriteItemToClipboard(vm.Id, plainTextOnly);
        if (ok)
        {
            vm.JustCopied = true;
            ShowToast(plainTextOnly ? "已写入纯文本到剪贴板 ✓" : "已写入剪贴板 ✓");
            await Task.Delay(550);
            vm.JustCopied = false;
        }
        else
        {
            ShowToast("剪贴板正忙，请重试");
        }
    }

    private void ClipCard_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ClipItemViewModel vm } fe)
            return;

        var menu = new ContextMenu();
        menu.Opened += (_, _) => _isContextMenuOpen = true;
        menu.Closed += (_, _) => _isContextMenuOpen = false;

        var copyAll = new MenuItem { Header = "写入剪贴板（完整原格式）" };
        copyAll.Click += async (_, _) => await CopyItemToClipboardAsync(vm, plainTextOnly: false);
        menu.Items.Add(copyAll);

        if (vm.HasPlainText)
        {
            var copyPlain = new MenuItem { Header = "仅以纯文本写入剪贴板" };
            copyPlain.Click += async (_, _) => await CopyItemToClipboardAsync(vm, plainTextOnly: true);
            menu.Items.Add(copyPlain);
        }

        menu.Items.Add(new Separator());

        var pinApp = new MenuItem { Header = vm.PinScope == PinScope.AppPinned ? "取消当前软件置顶" : "置顶到当前软件" };
        pinApp.Click += (_, _) =>
        {
            _repository.SetPinScope(vm.Id, vm.PinScope == PinScope.AppPinned ? PinScope.None : PinScope.AppPinned);
            _viewModel.RefreshItems();
        };
        menu.Items.Add(pinApp);

        var pinGlobal = new MenuItem { Header = vm.PinScope == PinScope.GlobalPinned ? "取消全局通用置顶" : "存入全局通用片段" };
        pinGlobal.Click += (_, _) =>
        {
            _repository.SetPinScope(vm.Id, vm.PinScope == PinScope.GlobalPinned ? PinScope.None : PinScope.GlobalPinned);
            _viewModel.RefreshItems();
        };
        menu.Items.Add(pinGlobal);

        var editItem = new MenuItem { Header = "编辑短标题 / 备注 / 内容..." };
        editItem.Click += (_, _) => OpenEditDialog(vm);
        menu.Items.Add(editItem);

        _viewModel.RefreshApps();
        var otherApps = _viewModel.KnownApps
            .Where(a => !string.Equals(a.ProfileKey, vm.ProfileKey, StringComparison.OrdinalIgnoreCase))
            .Take(12)
            .ToList();
        if (otherApps.Count > 0)
        {
            var copyToMenu = new MenuItem { Header = "复制到其他软件分组" };
            foreach (var app in otherApps)
            {
                var target = app;
                var sub = new MenuItem { Header = $"{target.DisplayName} ({target.AppKey})" };
                sub.Click += (_, _) =>
                {
                    _repository.DuplicateItemToProfile(vm.Id, target.AppKey, target.ProfileKey, PinScope.AppPinned);
                    ShowToast($"已复制到「{target.DisplayName}」");
                };
                copyToMenu.Items.Add(sub);
            }
            menu.Items.Add(copyToMenu);
        }

        menu.Items.Add(new Separator());

        var delItem = new MenuItem { Header = "删除此条目" };
        delItem.Click += (_, _) =>
        {
            _repository.DeleteItem(vm.Id);
            _viewModel.RefreshItems();
        };
        menu.Items.Add(delItem);

        menu.PlacementTarget = fe;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void CardPinButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { DataContext: ClipItemViewModel vm }) return;

        var nextScope = vm.PinScope == PinScope.None
            ? (_viewModel.ScopeMode == ViewScopeMode.GlobalSnippets ? PinScope.GlobalPinned : PinScope.AppPinned)
            : PinScope.None;

        _repository.SetPinScope(vm.Id, nextScope);
        _viewModel.RefreshItems();
    }

    private void CardEditButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { DataContext: ClipItemViewModel vm }) return;
        OpenEditDialog(vm);
    }

    private void CardDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { DataContext: ClipItemViewModel vm }) return;
        _repository.DeleteItem(vm.Id);
        _viewModel.RefreshItems();
    }

    private void OpenEditDialog(ClipItemViewModel vm)
    {
        var fullItem = _repository.GetItemById(vm.Id);
        if (fullItem is null) return;

        _isDialogOpen = true;
        try
        {
            var dlg = new SnippetEditorWindow(_viewModel.ActiveAppDisplayName, editingItem: fullItem);
            if (dlg.ShowDialog() == true)
            {
                string? newProfile = dlg.ResultPinScope == PinScope.GlobalPinned
                    ? AppProfile.GlobalKey
                    : fullItem.ProfileKey;

                _repository.UpdateItem(
                    fullItem.Id,
                    dlg.ResultTitle,
                    dlg.ResultNote,
                    dlg.ResultContent,
                    dlg.ResultPinScope,
                    newProfile);

                _viewModel.RefreshItems();
                ShowToast("已更新条目 ✓");
            }
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private void ShowToast(string message)
    {
        _viewModel.ShowToast(message);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static bool IsAncestorOfType<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private static bool IsInsideClipItemElement(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is FrameworkElement { DataContext: ClipItemViewModel })
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private static double ClampVisible(double val, double min, double max)
    {
        if (double.IsNaN(val) || double.IsInfinity(val)) return min;
        if (max < min) return min;
        return Math.Clamp(val, min, max);
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowRealClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _expandTimer.Stop();
        _hoverPollTimer.Stop();
        _toastTimer.Stop();
        SaveWindowGeometry();

        if (_hwnd != IntPtr.Zero)
        {
            Win32WindowStyles.UnregisterHotKey(_hwnd, ShowHotkeyId);
            Win32WindowStyles.UnregisterHotKey(_hwnd, QuickSaveHotkeyId);
        }
        _clipboardCoordinator.Stop();
        _hwndSource?.RemoveHook(WndProc);
    }
}
