using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.ViewModels;
using AgyClip.Views.Controllers;

namespace AgyClip.Views;

/// <summary>
/// Thin Floating Window Shell coordinating Drag, Layout, EdgeDock, Hotkeys, Screenshot,
/// and Always-On-Top Window Pin controllers across the 3 modular display-mode UserControls.
/// </summary>
public partial class MainWindow : Window
{
    private readonly IClipLibraryService _library;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IScreenshotCacheService _screenshotCache;
    private readonly IGripPetCatalogService _gripPetCatalog;
    private readonly IGripPetGrowthService _gripPetGrowth;
    private readonly AppIconCoordinator _appIconCoordinator;
    private readonly ForegroundTrackerService _foregroundTracker;
    private readonly ClipboardCoordinatorService _clipboardCoordinator;
    private readonly MainViewModel _viewModel;
    private readonly GripPetGrowthCoordinator _petGrowthCoordinator;

    private readonly WindowDragController _dragController;
    private readonly WindowLayoutController _layoutController;
    private readonly EdgeDockBehavior _edgeDock;
    private readonly WindowHotkeyController _hotkeys;
    private readonly ScreenshotController _screenshotController;
    private readonly WindowPinDropController _windowPinController;
    private readonly AirDropWindowController _airDropController;
    private readonly TranslationController _translationController;
    private readonly KeepAwakeService _keepAwakeService = new();
    private readonly DispatcherTimer _toastTimer;

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _isDialogOpen;
    private bool _isContextMenuOpen;
    private bool _isSearchFocused;
    private bool _allowRealClose, _expandOnFirstLoad;
    public event EventHandler<bool>? KeepAwakeChanged;

    private AppSettings Settings => _settingsStore.Current;

    public MainWindow(
        IClipLibraryService library, IAppSettingsStore settingsStore, ForegroundTrackerService foregroundTracker,
        ClipboardCoordinatorService clipboardCoordinator, WindowPinService windowPinService, IScreenshotCacheService screenshotCache,
        IGripPetCatalogService gripPetCatalog, IGripPetGrowthService gripPetGrowth, AppIconCoordinator appIconCoordinator, AirDropService airDropService)
    {
        InitializeComponent();
        _library = library; _settingsStore = settingsStore; _screenshotCache = screenshotCache;
        _gripPetCatalog = gripPetCatalog; _gripPetGrowth = gripPetGrowth; _appIconCoordinator = appIconCoordinator;
        _foregroundTracker = foregroundTracker; _clipboardCoordinator = clipboardCoordinator;
        _viewModel = new MainViewModel(library, settingsStore, screenshotCache, gripPetCatalog, gripPetGrowth);
        DataContext = _viewModel;
        Opacity = 1.0;

        _dragController = new WindowDragController(this);
        _layoutController = new WindowLayoutController(this, _settingsStore, _foregroundTracker, () => (_viewModel.DisplayMode, _dragController.IsDragging), mode => SetDisplayMode(mode, isAutoSwitch: true));
        _layoutController.StripPlacementMemoryChanged += (_, _) => _viewModel.RefreshStripPlacementMemoryState();
        _layoutController.ApplyDimensions(Settings.DisplayMode);
        _screenshotController = new ScreenshotController(this, _library, _settingsStore, _foregroundTracker, _clipboardCoordinator, _screenshotCache, _viewModel, ShowToast, RestoreAfterScreenshot, open => _isDialogOpen = open);
        _windowPinController = new WindowPinDropController(this, windowPinService, _settingsStore);
        _windowPinController.DropHoverChanged += (_, e) => _viewModel.SetWindowDropHover(e.IsHovering, e.HintText);
        _windowPinController.FeedbackToastRequested += (_, msg) => ShowToast(msg);
        _windowPinController.PinnedCountChanged += (_, count) => _viewModel.PinnedWindowCount = count;

        _edgeDock = new EdgeDockBehavior(this, _settingsStore,
            canDockAndAutoHide: () => _viewModel.DisplayMode == WindowDisplayMode.Standard,
            isInteractionBusy: () => _dragController.IsDragging || _layoutController.IsResizing || _isDialogOpen || _isContextMenuOpen || _isSearchFocused || _screenshotController.IsCapturing || _windowPinController.IsDraggingForeignWindow || ClipItemReorderHelper.IsReordering,
            isCompactStripMode: () => _viewModel.DisplayMode != WindowDisplayMode.Standard, backdropElement: ShellBackdrop, shellElement: RootShell, shellScale: ShellScale, stripViewsElement: StripViewsLayer, collapsedHandleElement: CollapsedHandleControl);
        _edgeDock.StateChanged += (_, state) => { _viewModel.IsPetCapsuleCollapsed = state.IsPetCapsule; CollapsedHandleControl.SetState(state.IsCollapsed, state.Edge, state.IsPetCapsule); };
        _edgeDock.CompactPetDockExited += (_, _) => { _layoutController.ApplyDimensions(_viewModel.DisplayMode); _layoutController.PositionForMode(_viewModel.DisplayMode, _edgeDock.CurrentEdge); };
        _dragController.DragCompleted += (_, _) =>
        {
            _edgeDock.SnapAfterDrag();
            _viewModel.IsLockedExpanded = !Settings.AutoHideWhenDocked || _edgeDock.CurrentEdge == DockEdge.None;
            _layoutController.SaveGeometry(_viewModel.DisplayMode, _edgeDock.IsCollapsed, autoRememberIfUnremembered: true, activeAppKey: _viewModel.ActiveAppKey);
        };

        _hotkeys = new WindowHotkeyController();
        _hotkeys.ScreenshotRequested += (_, _) => Dispatcher.BeginInvoke(() => _ = StartScreenshotAsync());
        _hotkeys.TranslateRequested += (_, isDoubleAlt) => Dispatcher.BeginInvoke(() => _ = _translationController.TriggerSelectionTranslateAsync(triggeredByDoubleAlt: isDoubleAlt));
        _translationController = new TranslationController(_settingsStore, _foregroundTracker, _clipboardCoordinator, () => _hwnd, _library.DatabasePath, Dispatcher);

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); _viewModel.HideToast(); };
        _petGrowthCoordinator = new GripPetGrowthCoordinator(_gripPetCatalog, _gripPetGrowth, _settingsStore, _viewModel, Dispatcher, ShowSoftToast, ShowPersistentSoftToast, ClearSoftToast);
        _airDropController = new AirDropWindowController(this, airDropService, _keepAwakeService, _clipboardCoordinator, _library, _viewModel, _gripPetCatalog, _gripPetGrowth, _settingsStore, StandardView.AirDropPanel, ShowSoftToast, OpenAirDropTab, open => _isDialogOpen = open, OnRemoteSessionStarted);
        CollapsedHandleControl.GripPetContextMenuRequested += (_, target) => ShowGripPetMenu(target);
        WireChildViews();

        MouseLeftButtonDown += (_, _) => { Controls.GripPetActivityBus.Pulse(); if (_edgeDock.IsCollapsed) _edgeDock.Expand(animate: true); };
        MouseEnter += (_, _) => Controls.GripPetActivityBus.Pulse();
        PreviewMouseDown += (_, _) => Controls.GripPetActivityBus.Pulse();
        PreviewMouseWheel += (_, _) => Controls.GripPetActivityBus.Pulse();
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Deactivated += (_, _) => { if (_isSearchFocused) { Keyboard.ClearFocus(); SetTextInputFocus(false, null); } };
        Closing += OnClosing;

        _foregroundTracker.ActiveAppChanged += (_, app) => Dispatcher.BeginInvoke(() => _viewModel.SetActiveApp(app, forceSwitch: false));
        _clipboardCoordinator.ItemCaptured += (_, _) => Dispatcher.BeginInvoke(() => { _viewModel.RefreshApps(); _viewModel.RefreshItems(); });
        _clipboardCoordinator.AutoCaptureChanged += (_, enabled) => Dispatcher.Invoke(() => _viewModel.IsAutoCaptureEnabled = enabled);
        _settingsStore.SettingsChanged += (_, s) => Dispatcher.BeginInvoke(() => { _viewModel.SyncAutoPasteFromSettings(s.AutoPasteOnClick); _viewModel.SyncCompactAutoHideFromSettings(s.CompactStripAutoHideAsPet); Controls.GripPetActivityBus.ApplyEffectPreferences(s.EnablePetSparkleEffect, s.EnableEdgeGlowEffect); if (IsLoaded && IsVisible) { _edgeDock.SyncPolling(); _edgeDock.SyncOpacity(); } });
        Controls.GripPetActivityBus.ApplyEffectPreferences(Settings.EnablePetSparkleEffect, Settings.EnableEdgeGlowEffect);
        AppLocalization.LanguageChanged += (_, _) => Dispatcher.BeginInvoke(_viewModel.RefreshLocalization);
    }

    private void WireChildViews()
    {
        StandardView.DragSurfaceMouseDown += OnDragSurfaceMouseDown;
        StandardView.GripPetContextMenuRequested += (_, target) => ShowGripPetMenu(target);
        StandardView.AppSelectorClicked += (_, target) => ShowAppSelectorMenu(target);
        StandardView.PinnedWindowsBadgeClicked += (_, _) => _windowPinController.UnpinAll();
        StandardView.SwitchModeRequested += (_, mode) => SetDisplayMode(mode);
        StandardView.ToggleAutoFollowClicked += (_, _) => ToggleAutoFollow();
        StandardView.ToggleLockExpandClicked += (_, _) => ToggleLockExpand();
        StandardView.SettingsClicked += (_, _) => OpenSettingsDialog();
        StandardView.HideClicked += (_, _) => HideToTray();
        StandardView.CaptureClipboardClicked += (_, _) => CaptureCurrentClipboardIntoActiveView();
        StandardView.ScreenshotClicked += async (_, _) => await StartScreenshotAsync();
        StandardView.TranslateClicked += (_, _) => _ = _translationController.TriggerSelectionTranslateAsync(allowRestoreLastExternal: true);
        StandardView.NewSnippetClicked += (_, _) => OpenNewSnippetDialog();
        StandardView.TextInputFocusChanged += (_, args) => SetTextInputFocus(args.Focused, args.Target);
        StandardView.TypeFilterChanged += (_, filter) => _viewModel.TypeFilter = filter;
        StandardView.ItemClicked += async (_, vm) => await CopyItemToClipboardAsync(vm, plainTextOnly: false);
        StandardView.ItemContextMenuRequested += (_, req) => ShowClipContextMenu(req.Target, req.Item);
        StandardView.ItemFavoriteClicked += (_, vm) => ShowToast(AppLocalization.T(_viewModel.ToggleFavoriteItem(vm) ? "Str_ToastFavorited" : "Str_ToastUnfavorited"));
        StandardView.ItemPinClicked += (_, vm) => _viewModel.TogglePinItem(vm);
        StandardView.ItemEditClicked += (_, vm) => OpenEditDialog(vm);
        StandardView.ItemDeleteClicked += (_, vm) => _viewModel.DeleteItem(vm);
        StandardView.ItemsReordered += (_, ids) => _viewModel.ReorderItems(ids);
        StandardView.ScreenshotCacheItemClicked += (_, vm) => _screenshotController.OpenCachedScreenshotForEdit(vm);
        StandardView.ScreenshotCacheFavoriteClicked += (_, vm) => ShowToast(AppLocalization.T(_viewModel.ToggleScreenshotFavorite(vm) ? "Str_ToastFavorited" : "Str_ToastUnfavorited"));
        StandardView.ScreenshotCacheCopyClicked += (_, vm) => _screenshotController.CopyCachedScreenshot(vm);
        StandardView.ScreenshotCacheRenameClicked += (_, vm) => _screenshotController.RenameCachedScreenshot(vm);
        StandardView.ScreenshotCacheDeleteClicked += (_, vm) => _screenshotController.DeleteCachedScreenshot(vm);
        StandardView.ScreenshotCacheClearClicked += (_, _) => _screenshotController.ClearScreenshotCache();
        StandardView.ResizeDelta += (_, d) => _layoutController.ResizeStandard(d.DLeft, d.DTop, d.DWidth, d.DHeight, _edgeDock.CurrentEdge);
        StandardView.ResizeCompleted += (_, _) => _layoutController.CompleteResize(_viewModel.DisplayMode, _edgeDock.IsCollapsed);
        HorizontalView.DragSurfaceMouseDown += OnDragSurfaceMouseDown;
        HorizontalView.GripPetContextMenuRequested += (_, target) => ShowGripPetMenu(target);
        HorizontalView.AppSelectorClicked += (_, _) => RememberCurrentAppStripPlacement();
        HorizontalView.AppSelectorRightClicked += (_, target) => ShowCompactAppMemoryMenu(target);
        HorizontalView.PinnedWindowsBadgeClicked += (_, _) => _windowPinController.UnpinAll();
        HorizontalView.CaptureClipboardClicked += (_, _) => CaptureCurrentClipboardIntoActiveView();
        HorizontalView.ScreenshotClicked += async (_, _) => await StartScreenshotAsync();
        HorizontalView.TranslateClicked += (_, _) => _ = _translationController.TriggerSelectionTranslateAsync(allowRestoreLastExternal: true);
        HorizontalView.SwitchModeRequested += (_, mode) => SetDisplayMode(mode);
        HorizontalView.HideClicked += (_, _) => HideToTray();
        HorizontalView.ItemClicked += async (_, vm) => await CopyItemToClipboardAsync(vm, plainTextOnly: false);
        HorizontalView.ItemContextMenuRequested += (_, req) => ShowClipContextMenu(req.Target, req.Item);
        HorizontalView.ItemsReordered += (_, ids) => _viewModel.ReorderItems(ids);
        HorizontalView.ResizeWidthDelta += (_, dx) => _layoutController.ResizeHorizontalWidth(dx);
        HorizontalView.ResizeCompleted += (_, _) => _layoutController.CompleteResize(_viewModel.DisplayMode, _edgeDock.IsCollapsed, _viewModel.ActiveAppKey);

        VerticalView.DragSurfaceMouseDown += OnDragSurfaceMouseDown;
        VerticalView.GripPetContextMenuRequested += (_, target) => ShowGripPetMenu(target);
        VerticalView.AppSelectorClicked += (_, _) => RememberCurrentAppStripPlacement();
        VerticalView.AppSelectorRightClicked += (_, target) => ShowCompactAppMemoryMenu(target);
        VerticalView.PinnedWindowsBadgeClicked += (_, _) => _windowPinController.UnpinAll();
        VerticalView.CaptureClipboardClicked += (_, _) => CaptureCurrentClipboardIntoActiveView();
        VerticalView.ScreenshotClicked += async (_, _) => await StartScreenshotAsync();
        VerticalView.TranslateClicked += (_, _) => _ = _translationController.TriggerSelectionTranslateAsync(allowRestoreLastExternal: true);
        VerticalView.SwitchModeRequested += (_, mode) => SetDisplayMode(mode);
        VerticalView.HideClicked += (_, _) => HideToTray();
        VerticalView.ItemClicked += async (_, vm) => await CopyItemToClipboardAsync(vm, plainTextOnly: false);
        VerticalView.ItemContextMenuRequested += (_, req) => ShowClipContextMenu(req.Target, req.Item);
        VerticalView.ItemsReordered += (_, ids) => _viewModel.ReorderItems(ids);
        VerticalView.ResizeHeightDelta += (_, dy) => _layoutController.ResizeVerticalHeight(dy);
        VerticalView.ResizeCompleted += (_, _) => _layoutController.CompleteResize(_viewModel.DisplayMode, _edgeDock.IsCollapsed, _viewModel.ActiveAppKey);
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
        _windowPinController.Start(_hwnd);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        bool startCollapsedAsPet = !_expandOnFirstLoad && Settings.CompactStripAutoHideAsPet && _viewModel.DisplayMode != WindowDisplayMode.Standard;
        _expandOnFirstLoad = false;
        _layoutController.PositionForMode(_viewModel.DisplayMode, _edgeDock.CurrentEdge);
        _edgeDock.InitializeOnStartup(collapseImmediately: startCollapsedAsPet);
        _viewModel.RefreshApps();
        if (_foregroundTracker.CurrentApp is not null) _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true); else _viewModel.RefreshItems();
        if (!startCollapsedAsPet) AnimateShellEntrance();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Clipboard.WM_CLIPBOARDUPDATE)
            _clipboardCoordinator.OnClipboardUpdateMessage();
        else if (_hotkeys.TryHandleMessage(msg, wParam))
            handled = true;
        else if (msg == Win32WindowStyles.WM_MOUSEACTIVATE && !_isSearchFocused && !StandardView.IsMouseOverTextInput)
        {
            handled = true;
            return new IntPtr(Win32WindowStyles.MA_NOACTIVATE);
        }

        return IntPtr.Zero;
    }

    private void OnDragSurfaceMouseDown(object? sender, MouseButtonEventArgs e)
    {
        if (_edgeDock.IsCollapsed) { _edgeDock.Expand(animate: true); return; }
        _dragController.TryBeginDrag(e);
    }

    public Task StartScreenshotAsync() => _screenshotController.StartCaptureAsync();
    public void OpenQuickTranslate() => _translationController.OpenEmptyAtCursor();
    public void UnpinAllExternalWindows() => _windowPinController.UnpinAll();
    public void SetKeepAwake(bool enabled) { bool on = _keepAwakeService.SetEnabled(enabled); _viewModel.IsKeepAwakeEnabled = on; ShowToast(AppLocalization.T(on ? "Str_ToastKeepAwakeOn" : "Str_ToastKeepAwakeOff")); KeepAwakeChanged?.Invoke(this, on); }
    public void ToggleKeepAwake() => SetKeepAwake(!_keepAwakeService.IsEnabled);

    private void RestoreAfterScreenshot(bool wasVisible)
    {
        if (!wasVisible) return;
        if (!IsVisible) Show();
        Topmost = true;
        if (_edgeDock.IsCollapsed) { _edgeDock.SyncOpacity(); return; }
        _edgeDock.SyncPolling(); AnimateShellEntrance();
    }
    public void SetDisplayMode(WindowDisplayMode newMode, bool isAutoSwitch = false)
    {
        if (_viewModel.DisplayMode == newMode && !_edgeDock.IsCollapsed) return;
        if (!isAutoSwitch) _layoutController.SaveGeometry(_viewModel.DisplayMode, _edgeDock.IsCollapsed);
        _edgeDock.ExitCollapsedStateForModeSwitch();
        BeginAnimation(LeftProperty, null);
        BeginAnimation(TopProperty, null);

        _layoutController.ApplyDimensions(newMode);
        _viewModel.DisplayMode = newMode;
        if (newMode != WindowDisplayMode.Standard && _viewModel.ScopeMode is ViewScopeMode.ScreenshotHistory or ViewScopeMode.AirDrop)
            _viewModel.ScopeMode = ViewScopeMode.CurrentApp;
        _settingsStore.Update(s => s.DisplayMode = newMode);
        if (IsVisible) { _layoutController.PositionForMode(newMode, _edgeDock.CurrentEdge); _edgeDock.SyncPolling(animateSnap: true, usePersistedPetAnchor: true); AnimateShellEntrance(); if (!isAutoSwitch) _layoutController.TryAutoRememberStripPlacementIfUnremembered(_viewModel.ActiveAppKey, newMode, _edgeDock.IsCollapsed); }
    }

    public void InitializeHiddenInTray() { new WindowInteropHelper(this).EnsureHandle(); _viewModel.RefreshApps(); if (_foregroundTracker.CurrentApp is not null) _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true); else _viewModel.RefreshItems(); }
    public void PrepareForSystemShutdown() { _allowRealClose = true; PersistHiddenToTray(!IsVisible && !_screenshotController.IsCapturing); if (IsLoaded) _layoutController.SaveGeometry(_viewModel.DisplayMode, _edgeDock.IsCollapsed); }
    private void HideToTray() { Hide(); PersistHiddenToTray(true); }
    private void PersistHiddenToTray(bool hidden) { if (Settings.IsHiddenToTray != hidden) _settingsStore.Update(s => s.IsHiddenToTray = hidden); }
    public void ToggleShowOrExpand() { if (!IsVisible) { ShowAndExpand(); return; } _edgeDock.ToggleVisibilityOrCollapse(); if (!IsVisible) PersistHiddenToTray(true); }
    public void ShowAndExpand() { PersistHiddenToTray(false); if (!IsLoaded) { _expandOnFirstLoad = true; Show(); Topmost = true; return; } bool wasHidden = !IsVisible; if (wasHidden) { _layoutController.ApplyDimensions(_viewModel.DisplayMode); Show(); } Topmost = true; _edgeDock.Expand(animate: true); if (wasHidden) { _edgeDock.SyncPolling(animateSnap: false); _edgeDock.SyncOpacity(); AnimateShellEntrance(); } }

    private void AnimateShellEntrance()
    {
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        RootShell.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
        ShellScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.965, 1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
        ShellScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.965, 1.0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
    }

    public void OpenAirDropTab() { ShowAndExpand(); SetDisplayMode(WindowDisplayMode.Standard); _viewModel.ScopeMode = ViewScopeMode.AirDrop; }
    public void OnRemoteSessionStarted(bool isHost) { if (isHost) { if (IsVisible) Hide(); return; } if (!IsVisible || _edgeDock.IsPetCapsuleCollapsed) return; if (!Settings.CompactStripAutoHideAsPet) _settingsStore.Update(s => s.CompactStripAutoHideAsPet = true); if (_viewModel.DisplayMode == WindowDisplayMode.Standard) SetDisplayMode(WindowDisplayMode.CompactHorizontal, isAutoSwitch: true); _edgeDock.CollapseToPetEdgeImmediately(); }
    public void CaptureCurrentClipboardIntoActiveView()
    {
        var saved = _clipboardCoordinator.CaptureCurrentClipboardManually(_viewModel.ActiveAppKey, _viewModel.ActiveProfileKey, PinScope.None);
        if (saved is not null) { _viewModel.RefreshApps(); _viewModel.RefreshItems(); ShowToast(AppLocalization.F("Str_ToastSavedApp", _viewModel.ActiveAppDisplayName)); }
        else ShowToast(AppLocalization.T("Str_ToastClipboardEmpty"));
    }

    public void OpenSettingsDialog()
    {
        _isDialogOpen = true;
        try { var dlg = new SettingsWindow(_library, _settingsStore, _screenshotCache, _gripPetCatalog, _gripPetGrowth, _appIconCoordinator, _airDropController.RemoteDesktopService); if (dlg.ShowDialog() == true || dlg.DataWasModified) ApplyUpdatedSettings(); }
        finally { _isDialogOpen = false; }
    }

    public void ForceClose() { _allowRealClose = true; Close(); }

    private void RememberCurrentAppStripPlacement() { if (_layoutController.RememberCurrentAppStripPlacement(_viewModel.ActiveAppKey, _viewModel.DisplayMode, _edgeDock.IsCollapsed)) { _viewModel.RefreshStripPlacementMemoryState(); Controls.GripPetActivityBus.PulseCopyFlash(); ShowSoftToast(AppLocalization.F("Str_ToastAppStripRemembered", _viewModel.ActiveAppDisplayName)); } }
    private void ShowCompactAppMemoryMenu(UIElement target) { if (!_viewModel.IsActiveAppStripRemembered) return; var menu = ClipContextMenuBuilder.BuildCompactAppMemoryMenu(onClear: () => { if (_layoutController.ClearAppStripPlacement(_viewModel.ActiveAppKey)) { _viewModel.RefreshStripPlacementMemoryState(); ShowSoftToast(AppLocalization.F("Str_ToastAppStripCleared", _viewModel.ActiveAppDisplayName)); } }, onOpenStateChanged: open => _isContextMenuOpen = open); menu.PlacementTarget = target; menu.IsOpen = true; }

    private void ShowAppSelectorMenu(UIElement placementTarget)
    {
        var menu = ClipContextMenuBuilder.BuildAppSelectorMenu(
            _viewModel,
            onEnableAutoFollow: () => { _viewModel.IsAutoFollowEnabled = true; _settingsStore.Update(s => s.AutoFollowForegroundApp = true); if (_foregroundTracker.CurrentApp is not null) _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true); },
            onSelectScope: scope => _viewModel.ScopeMode = scope,
            onSelectSpecificApp: app => { _viewModel.IsAutoFollowEnabled = false; _viewModel.ScopeMode = ViewScopeMode.CurrentApp; _viewModel.SetActiveApp(app, forceSwitch: true); },
            onOpenStateChanged: open => _isContextMenuOpen = open);

        menu.PlacementTarget = placementTarget;
        menu.IsOpen = true;
    }

    private void OpenGripPetManagerDialog()
    {
        _isDialogOpen = true;
        try { var dlg = new GripPetManagerWindow(_gripPetCatalog, _settingsStore, _gripPetGrowth, _appIconCoordinator, _ => _viewModel.RefreshActiveGripPet()); dlg.ShowDialog(); if (dlg.Changed) _viewModel.RefreshActiveGripPet(); }
        finally { _isDialogOpen = false; }
    }

    private void ShowGripPetMenu(UIElement placementTarget)
    {
        var menu = ClipContextMenuBuilder.BuildGripPetMenu(_gripPetCatalog, _gripPetGrowth, Settings.GripPetId, Settings.AppIconPetId, _viewModel.IsAutoPasteEnabled, _keepAwakeService.IsEnabled, _airDropController.IsEnabled, _airDropController.OnlinePeerCount,
            onToggleAppIcon: petId => { if (_appIconCoordinator.TrySetAppIconPet(petId, out var msg) && !string.IsNullOrEmpty(msg)) ShowSoftToast(msg!); },
            onToggleAutoPaste: () => _viewModel.IsAutoPasteEnabled = !_viewModel.IsAutoPasteEnabled,
            onToggleKeepAwake: ToggleKeepAwake,
            onOpenAirDrop: OpenAirDropTab, onToggleAirDrop: _airDropController.ToggleEnabled,
            onManagePets: OpenGripPetManagerDialog, onOpenSettings: OpenSettingsDialog, onOpenStateChanged: open => _isContextMenuOpen = open);
        menu.PlacementTarget = placementTarget; menu.IsOpen = true;
    }

    private void ShowClipContextMenu(FrameworkElement placementTarget, ClipItemViewModel vm)
    {
        var menu = ClipContextMenuBuilder.BuildClipItemMenu(
            vm,
            onCopy: async (item, plain) => await CopyItemToClipboardAsync(item, plain),
            onReplaceWithClipboard: item => { if (_clipboardCoordinator.ReplaceItemWithCurrentClipboard(item.Id)) { _viewModel.RefreshItems(); ShowToast(AppLocalization.T("Str_ToastUpdatedFromClipboard")); } else ShowToast(AppLocalization.T("Str_ToastClipboardEmpty")); },
            onMoveToTop: item => { _viewModel.MoveItemToTop(item); ShowSoftToast(AppLocalization.T("Str_ToastMovedToTop")); },
            onMoveToBottom: item => { _viewModel.MoveItemToBottom(item); ShowSoftToast(AppLocalization.T("Str_ToastMovedToBottom")); },
            onEdit: OpenEditDialog,
            onDelete: _viewModel.DeleteItem,
            onOpenStateChanged: open => _isContextMenuOpen = open,
            onAppendExtraItems: _airDropController.AppendClipItemAirDropMenu,
            onTranslate: item => _translationController.TranslateText(item.Model.PlainText ?? item.PreviewText));
        menu.PlacementTarget = placementTarget; menu.IsOpen = true;
    }

    private async Task CopyItemToClipboardAsync(ClipItemViewModel vm, bool plainTextOnly)
    {
        if (_dragController.IsDragging) return;
        var (ok, autoPasted) = await _clipboardCoordinator.WriteAndOptionallyPasteAsync(vm.Id, plainTextOnly, _hwnd);
        if (ok)
        {
            Controls.GripPetActivityBus.PulseCopyFlash();
            ShowToast(autoPasted
                ? AppLocalization.T(plainTextOnly ? "Str_ToastPastedPlain" : "Str_ToastPasted")
                : AppLocalization.T(plainTextOnly ? "Str_ToastCopiedPlain" : "Str_ToastCopied"));
        }
        else ShowToast(AppLocalization.T("Str_ToastClipboardBusy"));
    }

    private void OpenNewSnippetDialog()
    {
        _isDialogOpen = true;
        try
        {
            var dlg = new SnippetEditorWindow(_viewModel.ActiveAppDisplayName, editingItem: null, defaultScope: PinScope.AppPinned);
            if (dlg.ShowDialog() == true && !string.IsNullOrEmpty(dlg.ResultContent))
            {
                _library.CreateManualSnippet(dlg.ResultContent!, dlg.ResultTitle, dlg.ResultNote, _viewModel.ActiveAppKey, _viewModel.ActiveProfileKey, dlg.ResultPinScope);
                _viewModel.RefreshItems(); ShowToast(AppLocalization.T("Str_ToastSnippetSaved"));
            }
        }
        finally { _isDialogOpen = false; }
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
                ShowToast(AppLocalization.T("Str_ToastItemUpdated"));
            }
        }
        finally { _isDialogOpen = false; }
    }

    private void ToggleAutoFollow()
    {
        if (_viewModel.ToggleAutoFollow() && _foregroundTracker.CurrentApp is not null)
        {
            _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true);
            ShowToast(AppLocalization.T("Str_ToastAutoFollowEnabled"));
        }
        else ShowToast(AppLocalization.T("Str_ToastAutoFollowLocked"));
    }

    private void ToggleLockExpand()
    {
        bool locked = _viewModel.ToggleLockExpand();
        if (locked) _edgeDock.SyncPolling(); else _edgeDock.EnableAutoCollapseAndDock();
        ShowToast(AppLocalization.T(locked ? "Str_ToastLockExpanded" : "Str_ToastAutoCollapse"));
    }

    private void ApplyUpdatedSettings()
    {
        _edgeDock.SetEdge(Settings.DefaultDockEdge); _edgeDock.SyncOpacity();
        _viewModel.IsLockedExpanded = !Settings.AutoHideWhenDocked || Settings.DefaultDockEdge == DockEdge.None;
        _viewModel.IsAutoFollowEnabled = Settings.AutoFollowForegroundApp;
        _viewModel.IsAutoCaptureEnabled = Settings.AutoCaptureClipboard;
        if (_viewModel.DisplayMode != Settings.DisplayMode) SetDisplayMode(Settings.DisplayMode);
        else if (IsVisible && _viewModel.DisplayMode == WindowDisplayMode.Standard && Settings.DefaultDockEdge != DockEdge.None)
            _layoutController.PositionForMode(_viewModel.DisplayMode, _edgeDock.CurrentEdge);
        _hotkeys.Register(_hwnd, Settings);
        if (IsVisible) { if (!_edgeDock.IsCollapsed) _edgeDock.Expand(animate: true); _edgeDock.SyncPolling(); _edgeDock.SyncOpacity(); }
        if (_foregroundTracker.CurrentApp is not null && _viewModel.IsAutoFollowEnabled)
            _viewModel.SetActiveApp(_foregroundTracker.CurrentApp, forceSwitch: true);
        else _viewModel.RefreshItems();
        _viewModel.RefreshScreenshotCache(); _viewModel.RefreshActiveGripPet(); _airDropController.RefreshLocalIdentity();
    }

    private void SetTextInputFocus(bool focused, UIElement? target)
    {
        if (_hwnd == IntPtr.Zero) return;
        if (focused)
        {
            if (!_isSearchFocused) { _isSearchFocused = true; Win32WindowStyles.ApplyFloatingToolWindowStyles(_hwnd, noActivate: false); Activate(); }
            if (target is not null) target.Focus(); else StandardView.FocusSearchInput();
        }
        else if (_isSearchFocused) { _isSearchFocused = false; Win32WindowStyles.ApplyFloatingToolWindowStyles(_hwnd, noActivate: true); }
    }

    private void ShowToast(string message) { Controls.GripPetActivityBus.PulseReact(); ShowSoftToast(message); }
    private void ShowSoftToast(string message) { _viewModel.ShowToast(message); _toastTimer.Stop(); _toastTimer.Start(); }
    private void ShowPersistentSoftToast(string message) { _toastTimer.Stop(); _viewModel.ShowToast(message); }
    private void ClearSoftToast() { _toastTimer.Stop(); _viewModel.HideToast(); }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowRealClose) { e.Cancel = true; HideToTray(); return; }
        _toastTimer.Stop(); _translationController.Dispose(); _airDropController.Dispose(); _petGrowthCoordinator.Dispose(); _viewModel.Dispose(); _edgeDock.Dispose(); _hotkeys.Dispose(); _windowPinController.Dispose(); _keepAwakeService.Dispose();
        _layoutController.SaveGeometry(_viewModel.DisplayMode, _edgeDock.IsCollapsed); _layoutController.Dispose();
        _clipboardCoordinator.Stop(); _hwndSource?.RemoveHook(WndProc);
    }
}
