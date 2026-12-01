using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.ViewModels;
using AgyClip.Views.Controllers;

namespace AgyClip.Views;

/// <summary>
/// Lean Floating Window Shell: coordinates deep controllers (Drag, EdgeDock, Hotkeys, ContextMenus)
/// and hosts the 3 modular display mode UserControls without mixing storage or Win32 state machines.
/// </summary>
public partial class MainWindow : Window
{
    private const double CompactHorizontalHeight = 58.0;
    private const double CompactVerticalWidth = 66.0;

    private readonly IClipLibraryService _library;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ForegroundTrackerService _foregroundTracker;
    private readonly ClipboardCoordinatorService _clipboardCoordinator;
    private readonly MainViewModel _viewModel;

    private readonly WindowDragController _dragController;
    private readonly EdgeDockBehavior _edgeDock;
    private readonly WindowHotkeyController _hotkeys;
    private readonly DispatcherTimer _toastTimer;

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _isResizing;
    private bool _isDialogOpen;
    private bool _isContextMenuOpen;
    private bool _isSearchFocused;
    private bool _allowRealClose;

    private AppSettings Settings => _settingsStore.Current;

    public MainWindow(
        IClipLibraryService library,
        IAppSettingsStore settingsStore,
        ForegroundTrackerService foregroundTracker,
        ClipboardCoordinatorService clipboardCoordinator)
    {
        InitializeComponent();

        _library = library;
        _settingsStore = settingsStore;
        _foregroundTracker = foregroundTracker;
        _clipboardCoordinator = clipboardCoordinator;
        _viewModel = new MainViewModel(library, settingsStore);
        DataContext = _viewModel;

        Opacity = Math.Clamp(Settings.WindowOpacity, 0.55, 1.0);
        ApplyWindowDimensionsForMode(Settings.DisplayMode);

        _dragController = new WindowDragController(this);
        _dragController.DragCompleted += OnDragCompleted;

        _edgeDock = new EdgeDockBehavior(
            this,
            _settingsStore,
            canDockAndAutoHide: () => _viewModel.DisplayMode == WindowDisplayMode.Standard,
            isInteractionBusy: () => _dragController.IsDragging || _isResizing || _isDialogOpen || _isContextMenuOpen || _isSearchFocused);
        _edgeDock.StateChanged += (_, state) => CollapsedHandleControl.SetState(state.IsCollapsed, state.Edge);

        _hotkeys = new WindowHotkeyController();
        _hotkeys.ShowOrToggleRequested += (_, _) => ToggleShowOrExpand();
        _hotkeys.QuickSaveRequested += (_, _) => CaptureCurrentClipboardIntoActiveView();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _viewModel.HideToast();
        };

        WireChildViews();

        MouseLeftButtonDown += (_, _) => { if (_edgeDock.IsCollapsed) _edgeDock.Expand(animate: true); };
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnClosing;

        _foregroundTracker.ActiveAppChanged += (_, app) => Dispatcher.BeginInvoke(() => _viewModel.SetActiveApp(app, forceSwitch: false));
        _clipboardCoordinator.ItemCaptured += (_, _) => Dispatcher.BeginInvoke(() => { _viewModel.RefreshApps(); _viewModel.RefreshItems(); });
        _clipboardCoordinator.AutoCaptureChanged += (_, enabled) => Dispatcher.Invoke(() => _viewModel.IsAutoCaptureEnabled = enabled);
    }

    private void WireChildViews()
    {
        // Standard full panel view
        StandardView.DragSurfaceMouseDown += OnDragSurfaceMouseDown;
        StandardView.AppSelectorClicked += (_, target) => ShowAppSelectorMenu(target);
        StandardView.SwitchModeRequested += (_, mode) => SetDisplayMode(mode);
        StandardView.ToggleAutoFollowClicked += (_, _) => ToggleAutoFollow();
        StandardView.ToggleLockExpandClicked += (_, _) => ToggleLockExpand();
        StandardView.SettingsClicked += (_, _) => OpenSettingsDialog();
        StandardView.HideClicked += (_, _) => Hide();
        StandardView.CaptureClipboardClicked += (_, _) => CaptureCurrentClipboardIntoActiveView();
        StandardView.NewSnippetClicked += (_, _) => OpenNewSnippetDialog();
        StandardView.SearchFocusChanged += (_, focused) => SetSearchFocus(focused);
        StandardView.TypeFilterChanged += (_, filter) => _viewModel.TypeFilter = filter;
        StandardView.ItemClicked += async (_, vm) => await CopyItemToClipboardAsync(vm, plainTextOnly: false);
        StandardView.ItemContextMenuRequested += (_, req) => ShowClipContextMenu(req.Target, req.Item);
        StandardView.ItemPinClicked += (_, vm) => TogglePinItem(vm);
        StandardView.ItemEditClicked += (_, vm) => OpenEditDialog(vm);
        StandardView.ItemDeleteClicked += (_, vm) => DeleteItem(vm);
        StandardView.ResizeDelta += (_, delta) => ResizeStandardWindow(delta.Dx, delta.Dy);
        StandardView.ResizeCompleted += (_, _) => CompleteResize();

        // Compact horizontal strip (max 4 chars)
        HorizontalView.DragSurfaceMouseDown += OnDragSurfaceMouseDown;
        HorizontalView.AppSelectorClicked += (_, target) => ShowAppSelectorMenu(target);
        HorizontalView.CaptureClipboardClicked += (_, _) => CaptureCurrentClipboardIntoActiveView();
        HorizontalView.SwitchModeRequested += (_, mode) => SetDisplayMode(mode);
        HorizontalView.HideClicked += (_, _) => Hide();
        HorizontalView.ItemClicked += async (_, vm) => await CopyItemToClipboardAsync(vm, plainTextOnly: false);
        HorizontalView.ItemContextMenuRequested += (_, req) => ShowClipContextMenu(req.Target, req.Item);
        HorizontalView.ResizeWidthDelta += (_, dx) => { _isResizing = true; Width = Math.Clamp(Width + dx, 240, 1200); };
        HorizontalView.ResizeCompleted += (_, _) => CompleteResize();

        // Compact vertical strip (2 chars wide)
        VerticalView.DragSurfaceMouseDown += OnDragSurfaceMouseDown;
        VerticalView.AppSelectorClicked += (_, target) => ShowAppSelectorMenu(target);
        VerticalView.CaptureClipboardClicked += (_, _) => CaptureCurrentClipboardIntoActiveView();
        VerticalView.SwitchModeRequested += (_, mode) => SetDisplayMode(mode);
        VerticalView.HideClicked += (_, _) => Hide();
        VerticalView.ItemClicked += async (_, vm) => await CopyItemToClipboardAsync(vm, plainTextOnly: false);
        VerticalView.ItemContextMenuRequested += (_, req) => ShowClipContextMenu(req.Target, req.Item);
        VerticalView.ResizeHeightDelta += (_, dy) => { _isResizing = true; Height = Math.Clamp(Height + dy, 200, 960); };
        VerticalView.ResizeCompleted += (_, _) => CompleteResize();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        Win32WindowStyles.ApplyFloatingToolWindowStyles(_hwnd, noActivate: true);
        _hotkeys.Register(_hwnd, Settings);
        _clipboardCoordinator.Start(_hwnd);
        _foregroundTracker.Start();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        PositionWindowForCurrentMode();
        _edgeDock.SyncPolling();

        _viewModel.RefreshApps();
        if (_foregroundTracker.CurrentApp is not null)
            _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true);
        else
            _viewModel.RefreshItems();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Clipboard.WM_CLIPBOARDUPDATE)
        {
            _clipboardCoordinator.OnClipboardUpdateMessage();
        }
        else if (_hotkeys.TryHandleMessage(msg, wParam))
        {
            handled = true;
        }
        else if (msg == Win32WindowStyles.WM_MOUSEACTIVATE)
        {
            if (!_isSearchFocused && !StandardView.IsMouseOverSearchBox)
            {
                handled = true;
                return new IntPtr(Win32WindowStyles.MA_NOACTIVATE);
            }
        }

        return IntPtr.Zero;
    }

    private void OnDragSurfaceMouseDown(object? sender, MouseButtonEventArgs e)
    {
        if (_edgeDock.IsCollapsed)
        {
            _edgeDock.Expand(animate: true);
            return;
        }
        _dragController.TryBeginDrag(e);
    }

    private void OnDragCompleted(object? sender, EventArgs e)
    {
        _edgeDock.SnapAfterDrag();
        SaveWindowGeometry();
    }

    public void SetDisplayMode(WindowDisplayMode newMode)
    {
        if (_viewModel.DisplayMode == newMode && !_edgeDock.IsCollapsed)
            return;

        SaveWindowGeometry();
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);

        _viewModel.DisplayMode = newMode;
        _settingsStore.Update(s => s.DisplayMode = newMode);
        ApplyWindowDimensionsForMode(newMode);
        PositionWindowForCurrentMode();
        _edgeDock.SyncPolling();
    }

    public void ToggleShowOrExpand() => _edgeDock.ToggleVisibilityOrCollapse();

    public void ShowAndExpand()
    {
        if (!IsVisible) Show();
        Topmost = true;
        _edgeDock.Expand(animate: true);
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
            ShowToast(toGlobal ? "已存入全局通用 ✓" : $"已存入「{_viewModel.ActiveAppDisplayName}」✓");
        }
        else
        {
            ShowToast("当前系统剪贴板为空，请先复制内容");
        }
    }

    public void OpenSettingsDialog()
    {
        _isDialogOpen = true;
        try
        {
            var dlg = new SettingsWindow(_library, _settingsStore);
            if (dlg.ShowDialog() == true || dlg.DataWasModified)
                ApplyUpdatedSettings();
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    public void ForceClose()
    {
        _allowRealClose = true;
        Close();
    }

    private void ApplyWindowDimensionsForMode(WindowDisplayMode mode)
    {
        switch (mode)
        {
            case WindowDisplayMode.CompactHorizontal:
                Width = Math.Clamp(Settings.CompactHorizontalWidth, 240, 1200);
                Height = CompactHorizontalHeight;
                break;
            case WindowDisplayMode.CompactVertical:
                Width = CompactVerticalWidth;
                Height = Math.Clamp(Settings.CompactVerticalHeight, 200, 960);
                break;
            default:
                Width = Math.Clamp(Settings.WindowWidth, 290, 700);
                Height = Math.Clamp(Settings.WindowHeight, 360, 1000);
                break;
        }
    }

    private void PositionWindowForCurrentMode()
    {
        var dpi = VisualTreeHelper.GetDpi(this);

        if (_viewModel.DisplayMode == WindowDisplayMode.CompactHorizontal)
        {
            var savedX = AppSettingsStore.SanitizeCoord(Settings.CompactHorizontalLeft);
            var savedY = AppSettingsStore.SanitizeCoord(Settings.CompactHorizontalTop);
            var probe = savedX.HasValue && savedY.HasValue ? new System.Windows.Point(savedX.Value + 40, savedY.Value + 20) : new System.Windows.Point(100, 100);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(probe, dpi.DpiScaleX, dpi.DpiScaleY);
            Left = ClampVisible(savedX ?? (wa.Left + (wa.Width - Width) / 2.0), wa.Left - Width + 80, wa.Right - 80);
            Top = ClampVisible(savedY ?? (wa.Top + 28), wa.Top, wa.Bottom - Height);
            return;
        }

        if (_viewModel.DisplayMode == WindowDisplayMode.CompactVertical)
        {
            var savedX = AppSettingsStore.SanitizeCoord(Settings.CompactVerticalLeft);
            var savedY = AppSettingsStore.SanitizeCoord(Settings.CompactVerticalTop);
            var probe = savedX.HasValue && savedY.HasValue ? new System.Windows.Point(savedX.Value + 20, savedY.Value + 40) : new System.Windows.Point(100, 100);
            var wa = EdgeDockController.GetWorkAreaDipForPoint(probe, dpi.DpiScaleX, dpi.DpiScaleY);
            Left = ClampVisible(savedX ?? (wa.Right - Width - 24), wa.Left, wa.Right - Width);
            Top = ClampVisible(savedY ?? (wa.Top + (wa.Height - Height) / 2.0), wa.Top, wa.Bottom - 80);
            return;
        }

        var stdX = AppSettingsStore.SanitizeCoord(Settings.LastLeft);
        var stdY = AppSettingsStore.SanitizeCoord(Settings.LastTop);
        var stdProbe = stdX.HasValue && stdY.HasValue ? new System.Windows.Point(stdX.Value + 40, stdY.Value + 40) : new System.Windows.Point(100, 100);
        var stdWa = EdgeDockController.GetWorkAreaDipForPoint(stdProbe, dpi.DpiScaleX, dpi.DpiScaleY);

        var target = EdgeDockController.ComputeTargetPosition(
            _edgeDock.CurrentEdge,
            stdWa,
            new System.Windows.Size(Width, Height),
            stdX ?? (stdWa.Right - Width),
            stdY ?? (stdWa.Top + (stdWa.Height - Height) / 2.0),
            Math.Max(14, Settings.EdgeStripThickness),
            collapsed: false,
            outerShadowMargin: EdgeDockBehavior.OuterShadowMargin);

        Left = target.X;
        Top = target.Y;
    }

    private void ResizeStandardWindow(double dx, double dy)
    {
        _isResizing = true;
        double newWidth = Math.Clamp(Width + dx, 290, 700);
        double newHeight = Math.Clamp(Height + dy, 360, 1000);
        if (_viewModel.DisplayMode == WindowDisplayMode.Standard && _edgeDock.CurrentEdge == DockEdge.Right)
            Left -= (newWidth - Width);

        Width = newWidth;
        Height = newHeight;
    }

    private void CompleteResize()
    {
        _isResizing = false;
        SaveWindowGeometry();
    }

    private void SaveWindowGeometry()
    {
        var mode = _viewModel.DisplayMode;
        double w = Width, h = Height, l = Left, t = Top;
        bool collapsed = _edgeDock.IsCollapsed;

        _settingsStore.Update(s =>
        {
            switch (mode)
            {
                case WindowDisplayMode.CompactHorizontal:
                    s.CompactHorizontalWidth = w;
                    s.CompactHorizontalLeft = l;
                    s.CompactHorizontalTop = t;
                    break;
                case WindowDisplayMode.CompactVertical:
                    s.CompactVerticalHeight = h;
                    s.CompactVerticalLeft = l;
                    s.CompactVerticalTop = t;
                    break;
                default:
                    s.WindowWidth = w;
                    s.WindowHeight = h;
                    if (!collapsed) { s.LastLeft = l; s.LastTop = t; }
                    break;
            }
        });
    }

    private void ShowAppSelectorMenu(UIElement placementTarget)
    {
        var menu = ClipContextMenuBuilder.BuildAppSelectorMenu(
            _viewModel,
            onEnableAutoFollow: () =>
            {
                _viewModel.IsAutoFollowEnabled = true;
                _settingsStore.Update(s => s.AutoFollowForegroundApp = true);
                if (_foregroundTracker.CurrentApp is not null)
                    _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true);
            },
            onSelectScope: scope => _viewModel.ScopeMode = scope,
            onSelectSpecificApp: app =>
            {
                _viewModel.IsAutoFollowEnabled = false;
                _viewModel.ScopeMode = ViewScopeMode.CurrentApp;
                _viewModel.SetActiveApp(app, forceSwitch: true);
            },
            onOpenStateChanged: open => _isContextMenuOpen = open);

        menu.PlacementTarget = placementTarget;
        menu.IsOpen = true;
    }

    private void ShowClipContextMenu(FrameworkElement placementTarget, ClipItemViewModel vm)
    {
        var menu = ClipContextMenuBuilder.BuildClipItemMenu(
            vm,
            _viewModel,
            onCopy: async (item, plain) => await CopyItemToClipboardAsync(item, plain),
            onSetPinScope: (item, scope) => { _library.SetPinScope(item.Id, scope); _viewModel.RefreshItems(); },
            onEdit: OpenEditDialog,
            onCopyToApp: (item, target) =>
            {
                _library.DuplicateItemToProfile(item.Id, target.AppKey, target.ProfileKey, PinScope.AppPinned);
                ShowToast($"已复制到「{target.DisplayName}」");
            },
            onDelete: DeleteItem,
            onOpenStateChanged: open => _isContextMenuOpen = open);

        menu.PlacementTarget = placementTarget;
        menu.IsOpen = true;
    }

    private async Task CopyItemToClipboardAsync(ClipItemViewModel vm, bool plainTextOnly)
    {
        if (_dragController.IsDragging) return;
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

    private void TogglePinItem(ClipItemViewModel vm)
    {
        var nextScope = vm.PinScope == PinScope.None
            ? (_viewModel.ScopeMode == ViewScopeMode.GlobalSnippets ? PinScope.GlobalPinned : PinScope.AppPinned)
            : PinScope.None;
        _library.SetPinScope(vm.Id, nextScope);
        _viewModel.RefreshItems();
    }

    private void DeleteItem(ClipItemViewModel vm)
    {
        _library.DeleteItem(vm.Id);
        _viewModel.RefreshItems();
    }

    private void OpenNewSnippetDialog()
    {
        _isDialogOpen = true;
        try
        {
            var defaultScope = _viewModel.ScopeMode == ViewScopeMode.GlobalSnippets ? PinScope.GlobalPinned : PinScope.AppPinned;
            var dlg = new SnippetEditorWindow(_viewModel.ActiveAppDisplayName, editingItem: null, defaultScope: defaultScope);
            if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.ResultContent))
            {
                var targetApp = dlg.ResultPinScope == PinScope.GlobalPinned ? AppProfile.GlobalKey : _viewModel.ActiveAppKey;
                var targetProfile = dlg.ResultPinScope == PinScope.GlobalPinned ? AppProfile.GlobalKey : _viewModel.ActiveProfileKey;
                _library.CreateManualSnippet(dlg.ResultContent, dlg.ResultTitle, dlg.ResultNote, targetApp, targetProfile, dlg.ResultPinScope);
                _viewModel.RefreshItems();
                ShowToast("已保存常用片段 ✓");
            }
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private void OpenEditDialog(ClipItemViewModel vm)
    {
        var fullItem = _library.GetItemById(vm.Id);
        if (fullItem is null) return;

        _isDialogOpen = true;
        try
        {
            var dlg = new SnippetEditorWindow(_viewModel.ActiveAppDisplayName, editingItem: fullItem);
            if (dlg.ShowDialog() == true)
            {
                string? newProfile = dlg.ResultPinScope == PinScope.GlobalPinned ? AppProfile.GlobalKey : fullItem.ProfileKey;
                _library.UpdateItem(fullItem.Id, dlg.ResultTitle, dlg.ResultNote, dlg.ResultContent, dlg.ResultPinScope, newProfile);
                _viewModel.RefreshItems();
                ShowToast("已更新条目 ✓");
            }
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private void ToggleAutoFollow()
    {
        _viewModel.IsAutoFollowEnabled = !_viewModel.IsAutoFollowEnabled;
        bool follow = _viewModel.IsAutoFollowEnabled;
        _settingsStore.Update(s => s.AutoFollowForegroundApp = follow);

        if (follow && _foregroundTracker.CurrentApp is not null)
        {
            _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true);
            ShowToast("已开启：随软件自动切换");
        }
        else
        {
            ShowToast("已锁定当前软件视图");
        }
    }

    private void ToggleLockExpand()
    {
        _viewModel.IsLockedExpanded = !_viewModel.IsLockedExpanded;
        bool autoHide = !_viewModel.IsLockedExpanded;
        _settingsStore.Update(s => s.AutoHideWhenDocked = autoHide);
        _edgeDock.SyncPolling();
        ShowToast(_viewModel.IsLockedExpanded ? "已锁定常驻展开" : "已开启贴边自动收缩");
    }

    private void ApplyUpdatedSettings()
    {
        Opacity = Math.Clamp(Settings.WindowOpacity, 0.55, 1.0);
        _edgeDock.SetEdge(Settings.DefaultDockEdge);
        _viewModel.IsLockedExpanded = !Settings.AutoHideWhenDocked;
        _viewModel.IsAutoFollowEnabled = Settings.AutoFollowForegroundApp;
        _viewModel.IsAutoCaptureEnabled = Settings.AutoCaptureClipboard;

        if (_viewModel.DisplayMode != Settings.DisplayMode)
            SetDisplayMode(Settings.DisplayMode);

        _hotkeys.Register(_hwnd, Settings);
        _edgeDock.Expand(animate: true);
        _edgeDock.SyncPolling();

        if (_foregroundTracker.CurrentApp is not null && _viewModel.IsAutoFollowEnabled)
            _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true);
        else
            _viewModel.RefreshItems();
    }

    private void SetSearchFocus(bool focused)
    {
        if (_hwnd == IntPtr.Zero) return;
        if (focused && !_isSearchFocused)
        {
            _isSearchFocused = true;
            Win32WindowStyles.ApplyFloatingToolWindowStyles(_hwnd, noActivate: false);
            Activate();
            StandardView.FocusSearchInput();
        }
        else if (!focused)
        {
            _isSearchFocused = false;
            Win32WindowStyles.ApplyFloatingToolWindowStyles(_hwnd, noActivate: true);
        }
    }

    private void ShowToast(string message)
    {
        _viewModel.ShowToast(message);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static double ClampVisible(double val, double min, double max) =>
        double.IsNaN(val) || double.IsInfinity(val) || max < min ? min : Math.Clamp(val, min, max);

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowRealClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _toastTimer.Stop();
        _edgeDock.Dispose();
        _hotkeys.Dispose();
        SaveWindowGeometry();
        _clipboardCoordinator.Stop();
        _hwndSource?.RemoveHook(WndProc);
    }
}
