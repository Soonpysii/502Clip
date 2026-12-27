using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly IClipLibraryService _library;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IScreenshotCacheService? _screenshotCache;
    private readonly IGripPetCatalogService? _gripPetCatalog;
    private readonly IGripPetGrowthService? _gripPetGrowth;
    private GripPetDefinition _activeGripPet = new();
    private int _activeGripPetLevel;

    private ViewScopeMode _scopeMode = ViewScopeMode.CurrentApp;
    private WindowDisplayMode _displayMode = WindowDisplayMode.Standard;
    private ClipContentType? _typeFilter;
    private bool _isFavoritesOnly;
    private string _searchKeyword = string.Empty;
    private bool _isAutoFollowEnabled = true;
    private bool _isAutoCaptureEnabled;
    private bool _isAutoPasteEnabled;
    private bool _isCompactAutoHidePetEnabled;
    private bool _isPetCapsuleCollapsed;
    private bool _isKeepAwakeEnabled;
    private bool _isLockedExpanded;
    private bool _isAirDropEnabled = true;
    private bool _isAirDropActive;
    private int _onlineAirDropPeerCount;
    private string _airDropFooterSummary = string.Empty;
    private string _activeAppKey = AppProfile.GlobalKey;
    private string _activeProfileKey = AppProfile.GlobalKey;
    private string _activeAppDisplayName = "全部记录";
    private BitmapImage? _activeAppIcon;
    private string _toastText = string.Empty;
    private bool _isToastVisible;
    private int _pinnedWindowCount;
    private bool _isWindowDropHoverActive;
    private string _windowDropHintText = string.Empty;
    private string _footerSummary = "单击条目写入剪贴板";
    private string _screenshotCacheSummaryText = string.Empty;

    public ObservableCollection<ClipItemViewModel> Items { get; } = new();
    public ObservableCollection<ScreenshotCacheItemViewModel> ScreenshotCacheItems { get; } = new();
    public ObservableCollection<AppProfile> KnownApps { get; } = new();

    public ViewScopeMode ScopeMode
    {
        get => _scopeMode;
        set
        {
            if (_scopeMode != value)
            {
                _scopeMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsCurrentAppTab));
                OnPropertyChanged(nameof(IsAllTab));
                OnPropertyChanged(nameof(IsScreenshotHistoryTab));
                OnPropertyChanged(nameof(IsAirDropTab));
                OnPropertyChanged(nameof(IsClipboardScope));
                OnPropertyChanged(nameof(IsSearchBarVisible));
                OnPropertyChanged(nameof(IsClipboardActionBarVisible));
                OnPropertyChanged(nameof(SaveButtonLabel));
                if (_scopeMode == ViewScopeMode.ScreenshotHistory)
                    RefreshScreenshotCache();
                else if (_scopeMode == ViewScopeMode.AirDrop)
                    RefreshFooter();
                else
                    RefreshItems();
            }
        }
    }

    public bool IsFavoritesOnly
    {
        get => _isFavoritesOnly;
        set
        {
            if (_isFavoritesOnly != value)
            {
                _isFavoritesOnly = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(EmptyTitleText));
                OnPropertyChanged(nameof(EmptyHintText));
                if (_scopeMode == ViewScopeMode.ScreenshotHistory)
                    RefreshScreenshotCache();
                else
                    RefreshItems();
            }
        }
    }

    public string EmptyTitleText => _isFavoritesOnly
        ? AppLocalization.T("Str_EmptyFavoritesTitle")
        : AppLocalization.T("Str_EmptyTitle");

    public string EmptyHintText => _isFavoritesOnly
        ? AppLocalization.T("Str_EmptyFavoritesHint")
        : AppLocalization.T("Str_EmptyHint");

    public bool IsCurrentAppTab
    {
        get => _scopeMode == ViewScopeMode.CurrentApp;
        set { if (value) ScopeMode = ViewScopeMode.CurrentApp; }
    }

    public bool IsAllTab
    {
        get => _scopeMode == ViewScopeMode.AllHistory;
        set { if (value) ScopeMode = ViewScopeMode.AllHistory; }
    }

    public bool IsScreenshotHistoryTab
    {
        get => _scopeMode == ViewScopeMode.ScreenshotHistory;
        set { if (value) ScopeMode = ViewScopeMode.ScreenshotHistory; }
    }

    public bool IsAirDropTab
    {
        get => _scopeMode == ViewScopeMode.AirDrop;
        set { if (value) ScopeMode = ViewScopeMode.AirDrop; }
    }

    public bool IsClipboardScope => _scopeMode is ViewScopeMode.CurrentApp or ViewScopeMode.AllHistory;
    public bool IsSearchBarVisible => _scopeMode != ViewScopeMode.AirDrop;
    public bool IsClipboardActionBarVisible => _scopeMode != ViewScopeMode.AirDrop;

    public bool IsAirDropEnabled
    {
        get => _isAirDropEnabled;
        private set
        {
            if (_isAirDropEnabled != value)
            {
                _isAirDropEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    public int OnlineAirDropPeerCount
    {
        get => _onlineAirDropPeerCount;
        private set
        {
            if (_onlineAirDropPeerCount != value)
            {
                _onlineAirDropPeerCount = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasOnlineAirDropPeers));
            }
        }
    }

    public bool HasOnlineAirDropPeers => _isAirDropEnabled && _onlineAirDropPeerCount > 0;

    public void SyncAirDropStatus(bool enabled, bool isActive, int peerCount)
    {
        bool changed = _isAirDropEnabled != enabled || _isAirDropActive != isActive || _onlineAirDropPeerCount != peerCount;
        IsAirDropEnabled = enabled;
        _isAirDropActive = isActive;
        OnlineAirDropPeerCount = peerCount;
        if (changed)
            OnPropertyChanged(nameof(HasOnlineAirDropPeers));
        _airDropFooterSummary = !enabled
            ? AppLocalization.T("Str_AirDrop_DisabledShort")
            : !isActive
                ? AppLocalization.T("Str_AirDrop_StandbyShort")
                : peerCount > 0
                    ? AppLocalization.F("Str_AirDrop_OnlineCountFmt", peerCount)
                    : AppLocalization.T("Str_AirDrop_NoPeers");
        if (_scopeMode == ViewScopeMode.AirDrop)
            RefreshFooter();
    }

    public string ScreenshotCacheSummaryText
    {
        get => _screenshotCacheSummaryText;
        private set { _screenshotCacheSummaryText = value; OnPropertyChanged(); }
    }

    public bool IsScreenshotCacheEmpty => ScreenshotCacheItems.Count == 0;

    public string ScreenshotCacheEmptyHintText => _settingsStore.Current.EnableScreenshotCache
        ? AppLocalization.T("Str_ShotCacheEmptyHint")
        : AppLocalization.T("Str_ShotCacheDisabledHint");

    public WindowDisplayMode DisplayMode
    {
        get => _displayMode;
        set
        {
            if (_displayMode != value)
            {
                _displayMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsStandardMode));
                OnPropertyChanged(nameof(IsCompactHorizontalMode));
                OnPropertyChanged(nameof(IsCompactVerticalMode));
            }
        }
    }

    public bool IsStandardMode => _displayMode == WindowDisplayMode.Standard;
    public bool IsCompactHorizontalMode => _displayMode == WindowDisplayMode.CompactHorizontal && !_isPetCapsuleCollapsed;
    public bool IsCompactVerticalMode => _displayMode == WindowDisplayMode.CompactVertical && !_isPetCapsuleCollapsed;

    public bool IsPetCapsuleCollapsed
    {
        get => _isPetCapsuleCollapsed;
        set
        {
            if (_isPetCapsuleCollapsed != value)
            {
                _isPetCapsuleCollapsed = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsCompactHorizontalMode));
                OnPropertyChanged(nameof(IsCompactVerticalMode));
            }
        }
    }

    public bool IsKeepAwakeEnabled
    {
        get => _isKeepAwakeEnabled;
        set
        {
            if (_isKeepAwakeEnabled != value)
            {
                _isKeepAwakeEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    public string SaveButtonLabel => AppLocalization.T("Str_SaveClipBtn");

    public ClipContentType? TypeFilter
    {
        get => _typeFilter;
        set
        {
            if (_typeFilter != value)
            {
                _typeFilter = value;
                OnPropertyChanged();
                RefreshItems();
            }
        }
    }

    public string SearchKeyword
    {
        get => _searchKeyword;
        set
        {
            if (_searchKeyword != value)
            {
                _searchKeyword = value;
                OnPropertyChanged();
                if (_scopeMode == ViewScopeMode.ScreenshotHistory)
                    RefreshScreenshotCache();
                else
                    RefreshItems();
            }
        }
    }

    public bool IsAutoFollowEnabled
    {
        get => _isAutoFollowEnabled;
        set
        {
            if (_isAutoFollowEnabled != value)
            {
                _isAutoFollowEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AutoFollowIcon));
                OnPropertyChanged(nameof(AutoFollowTooltip));
            }
        }
    }

    public string AutoFollowIcon => _isAutoFollowEnabled ? "⇄" : "⊘";
    public string AutoFollowTooltip => _isAutoFollowEnabled
        ? AppLocalization.T("Str_AutoFollowOn")
        : AppLocalization.T("Str_AutoFollowOff");

    public bool IsAutoCaptureEnabled
    {
        get => _isAutoCaptureEnabled;
        set
        {
            if (_isAutoCaptureEnabled != value)
            {
                _isAutoCaptureEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(AutoCaptureIndicator));
                RefreshFooter();
            }
        }
    }

    public string AutoCaptureIndicator => _isAutoCaptureEnabled ? "自动记录" : "手动存入";

    public bool IsAutoPasteEnabled
    {
        get => _isAutoPasteEnabled;
        set
        {
            if (_isAutoPasteEnabled != value)
            {
                _isAutoPasteEnabled = value;
                _settingsStore.Update(s => s.AutoPasteOnClick = value);
                OnPropertyChanged();
                RefreshFooter();
            }
        }
    }

    public void SyncAutoPasteFromSettings(bool enabled)
    {
        if (_isAutoPasteEnabled != enabled)
        {
            _isAutoPasteEnabled = enabled;
            OnPropertyChanged(nameof(IsAutoPasteEnabled));
            RefreshFooter();
        }
    }

    public bool IsCompactAutoHidePetEnabled
    {
        get => _isCompactAutoHidePetEnabled;
        set
        {
            if (_isCompactAutoHidePetEnabled != value)
            {
                _isCompactAutoHidePetEnabled = value;
                _settingsStore.Update(s => s.CompactStripAutoHideAsPet = value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(CompactAutoHidePetIcon));
            }
        }
    }

    public string CompactAutoHidePetIcon => _isCompactAutoHidePetEnabled ? "◧" : "■";

    public void SyncCompactAutoHideFromSettings(bool enabled)
    {
        if (_isCompactAutoHidePetEnabled != enabled)
        {
            _isCompactAutoHidePetEnabled = enabled;
            OnPropertyChanged(nameof(IsCompactAutoHidePetEnabled));
            OnPropertyChanged(nameof(CompactAutoHidePetIcon));
        }
    }

    public bool IsLockedExpanded
    {
        get => _isLockedExpanded;
        set
        {
            if (_isLockedExpanded != value)
            {
                _isLockedExpanded = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(LockExpandIcon));
                OnPropertyChanged(nameof(LockExpandTooltip));
            }
        }
    }

    public string LockExpandIcon => _isLockedExpanded ? "■" : "◧";
    public string LockExpandTooltip => _isLockedExpanded
        ? AppLocalization.T("Str_LockExpandOn")
        : AppLocalization.T("Str_LockExpandOff");

    public string ActiveAppKey => _activeAppKey;
    public string ActiveProfileKey => _activeProfileKey;

    public string ActiveAppDisplayName
    {
        get => _activeAppDisplayName;
        private set
        {
            if (_activeAppDisplayName != value)
            {
                _activeAppDisplayName = value;
                OnPropertyChanged();
            }
        }
    }

    public BitmapImage? ActiveAppIcon
    {
        get => _activeAppIcon;
        private set
        {
            _activeAppIcon = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasActiveAppIcon));
        }
    }

    public bool HasActiveAppIcon => _activeAppIcon is not null;

    public string ToastText
    {
        get => _toastText;
        private set { _toastText = value; OnPropertyChanged(); }
    }

    public bool IsToastVisible
    {
        get => _isToastVisible;
        private set { _isToastVisible = value; OnPropertyChanged(); }
    }

    public int PinnedWindowCount
    {
        get => _pinnedWindowCount;
        set
        {
            if (_pinnedWindowCount != value)
            {
                _pinnedWindowCount = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasPinnedWindows));
                OnPropertyChanged(nameof(PinnedWindowsBadgeText));
            }
        }
    }

    public bool HasPinnedWindows => _pinnedWindowCount > 0;
    public string PinnedWindowsBadgeText => $"📌 {_pinnedWindowCount}";

    public bool IsWindowDropHoverActive
    {
        get => _isWindowDropHoverActive;
        private set { _isWindowDropHoverActive = value; OnPropertyChanged(); }
    }

    public string WindowDropHintText
    {
        get => _windowDropHintText;
        private set { _windowDropHintText = value; OnPropertyChanged(); }
    }

    public void SetWindowDropHover(bool active, string hintText)
    {
        WindowDropHintText = hintText;
        IsWindowDropHoverActive = active;
    }

    public string FooterSummary
    {
        get => _footerSummary;
        private set { _footerSummary = value; OnPropertyChanged(); }
    }

    public bool IsEmptyState => Items.Count == 0;

    public GripPetDefinition ActiveGripPet
    {
        get => _activeGripPet;
        private set
        {
            _activeGripPet = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCustomGripPet));
        }
    }

    public bool HasCustomGripPet => !string.Equals(_activeGripPet.Mode, "dots", StringComparison.OrdinalIgnoreCase);

    public int ActiveGripPetLevel
    {
        get => _activeGripPetLevel;
        private set
        {
            if (_activeGripPetLevel != value)
            {
                _activeGripPetLevel = value;
                OnPropertyChanged();
            }
        }
    }

    public MainViewModel(
        IClipLibraryService library,
        IAppSettingsStore settingsStore,
        IScreenshotCacheService? screenshotCache = null,
        IGripPetCatalogService? gripPetCatalog = null,
        IGripPetGrowthService? gripPetGrowth = null)
    {
        _library = library;
        _settingsStore = settingsStore;
        _screenshotCache = screenshotCache;
        _gripPetCatalog = gripPetCatalog;
        _gripPetGrowth = gripPetGrowth;
        var settings = settingsStore.Current;
        _displayMode = settings.DisplayMode;
        _isAutoFollowEnabled = settings.AutoFollowForegroundApp;
        _isAutoCaptureEnabled = settings.AutoCaptureClipboard;
        _isAutoPasteEnabled = settings.AutoPasteOnClick;
        _isCompactAutoHidePetEnabled = settings.CompactStripAutoHideAsPet;
        _isAirDropEnabled = settings.AirDropEnabled;
        _isLockedExpanded = !settings.AutoHideWhenDocked || settings.DefaultDockEdge == DockEdge.None;
        _activeAppDisplayName = AppLocalization.T("Str_AllRecords");
        _activeGripPet = gripPetCatalog?.GetActivePet(settings.GripPetId) ?? new GripPetDefinition();
        RefreshActiveGripPetLevel();
        AppThemeService.ThemeChanged += OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, string theme)
    {
        var disp = System.Windows.Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess()) RefreshItems();
        else disp.BeginInvoke(RefreshItems);
    }

    public void Dispose() => AppThemeService.ThemeChanged -= OnThemeChanged;

    public void RefreshActiveGripPet()
    {
        if (_gripPetCatalog is null) return;
        ActiveGripPet = _gripPetCatalog.GetActivePet(_settingsStore.Current.GripPetId);
        RefreshActiveGripPetLevel();
    }

    public void RefreshActiveGripPetLevel()
    {
        if (_gripPetGrowth is null || !GripPetGrowthService.IsGrowthSupported(_activeGripPet))
        {
            ActiveGripPetLevel = 0;
            return;
        }
        ActiveGripPetLevel = _gripPetGrowth.GetSnapshot(_activeGripPet).Level;
    }

    public void SelectGripPet(string petId)
    {
        _settingsStore.Update(s => s.GripPetId = petId);
        _gripPetGrowth?.ApplyDecayIfNeeded(petId);
        RefreshActiveGripPet();
    }

    public bool IsActiveAppStripRemembered =>
        Views.Controllers.WindowLayoutController.HasRememberedAppStripPlacement(_settingsStore.Current, _activeAppKey);

    public string CompactAppRememberTooltip =>
        AppLocalization.F(IsActiveAppStripRemembered ? "Str_CompactRememberedTooltip" : "Str_CompactRememberTooltip", ActiveAppDisplayName);

    public void RefreshStripPlacementMemoryState()
    {
        OnPropertyChanged(nameof(IsActiveAppStripRemembered));
        OnPropertyChanged(nameof(CompactAppRememberTooltip));
    }

    public void RefreshLocalization()
    {
        if (string.Equals(_activeAppKey, AppProfile.GlobalKey, StringComparison.OrdinalIgnoreCase))
            ActiveAppDisplayName = AppLocalization.T("Str_AllRecords");

        OnPropertyChanged(nameof(SaveButtonLabel));
        OnPropertyChanged(nameof(AutoFollowTooltip));
        OnPropertyChanged(nameof(LockExpandTooltip));
        OnPropertyChanged(nameof(ScreenshotCacheEmptyHintText));
        OnPropertyChanged(nameof(EmptyTitleText));
        OnPropertyChanged(nameof(EmptyHintText));
        RefreshStripPlacementMemoryState();
        SyncAirDropStatus(_isAirDropEnabled, _isAirDropActive, _onlineAirDropPeerCount);
        RefreshItems();
        RefreshScreenshotCache();
    }

    public bool ToggleAutoFollow()
    {
        IsAutoFollowEnabled = !IsAutoFollowEnabled;
        bool follow = IsAutoFollowEnabled;
        _settingsStore.Update(s => s.AutoFollowForegroundApp = follow);
        return follow;
    }

    public bool ToggleLockExpand()
    {
        IsLockedExpanded = !IsLockedExpanded;
        bool autoHide = !IsLockedExpanded;
        _settingsStore.Update(s =>
        {
            s.AutoHideWhenDocked = autoHide;
            if (autoHide && s.DefaultDockEdge == DockEdge.None)
                s.DefaultDockEdge = DockEdge.Right;
        });
        return IsLockedExpanded;
    }

    public void TogglePinItem(ClipItemViewModel vm)
    {
        var nextScope = vm.PinScope == PinScope.None ? PinScope.AppPinned : PinScope.None;
        _library.SetPinScope(vm.Id, nextScope);
        RefreshItems();
    }

    public bool ToggleFavoriteItem(ClipItemViewModel vm)
    {
        bool next = !vm.IsFavorite;
        _library.SetFavorite(vm.Id, next);
        RefreshItems();
        return next;
    }

    public bool ToggleScreenshotFavorite(ScreenshotCacheItemViewModel vm)
    {
        if (_screenshotCache is null) return false;
        bool next = !vm.IsFavorite;
        _screenshotCache.SetFavorite(vm.Id, next);
        RefreshScreenshotCache();
        return next;
    }

    public void DeleteItem(ClipItemViewModel vm)
    {
        _library.DeleteItem(vm.Id);
        RefreshItems();
    }

    public void ReorderItems(IReadOnlyList<long> orderedItemIds)
    {
        _library.ReorderItems(orderedItemIds);
        RefreshItems();
    }

    public void MoveItemToTop(ClipItemViewModel vm)
    {
        _library.MoveItemToTop(vm.Id);
        RefreshItems();
    }

    public void MoveItemToBottom(ClipItemViewModel vm)
    {
        _library.MoveItemToBottom(vm.Id);
        RefreshItems();
    }

    public void SetActiveApp(AppProfile app, bool forceSwitch = false)
    {
        if (!forceSwitch && !_isAutoFollowEnabled)
            return;

        bool changed = !string.Equals(_activeProfileKey, app.ProfileKey, StringComparison.OrdinalIgnoreCase) ||
                       !string.Equals(_activeAppKey, app.AppKey, StringComparison.OrdinalIgnoreCase);

        _activeAppKey = app.AppKey;
        _activeProfileKey = app.ProfileKey;

        var label = string.Equals(app.ProfileKey, app.AppKey, StringComparison.OrdinalIgnoreCase)
            ? app.DisplayName
            : $"{app.DisplayName} · {app.ProfileKey}";

        ActiveAppDisplayName = label;
        ActiveAppIcon = ImageHelper.FromPngBytes(app.IconPng, decodePixelWidth: 32);
        RefreshStripPlacementMemoryState();

        if (changed || forceSwitch)
        {
            if (!KnownApps.Any(a => string.Equals(a.AppKey, app.AppKey, StringComparison.OrdinalIgnoreCase)))
                RefreshApps();
            RefreshItems();
        }
    }

    public void RefreshApps()
    {
        var apps = _library.GetAllApps();
        KnownApps.Clear();
        foreach (var a in apps)
            KnownApps.Add(a);
    }

    public void RefreshScreenshotCache()
    {
        if (_screenshotCache is null) return;

        var entries = _screenshotCache.GetEntries(_searchKeyword, favoritesOnly: _isFavoritesOnly);
        ScreenshotCacheItems.Clear();
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            var thumb = _screenshotCache.ReadThumbnailPngBytes(e.Id);
            ScreenshotCacheItems.Add(new ScreenshotCacheItemViewModel(e, thumb));
        }

        var stats = _screenshotCache.GetStats();
        var usedText = ClipContentHelper.FormatBytes(stats.TotalBytes);
        ScreenshotCacheSummaryText = AppLocalization.F(
            "Str_ShotCacheSummary",
            usedText,
            _settingsStore.Current.ScreenshotCacheMaxMb,
            stats.EntryCount);

        OnPropertyChanged(nameof(IsScreenshotCacheEmpty));
        OnPropertyChanged(nameof(ScreenshotCacheEmptyHintText));
        if (_scopeMode == ViewScopeMode.ScreenshotHistory)
            RefreshFooter();
    }

    public void RefreshItems()
    {
        if (_scopeMode == ViewScopeMode.ScreenshotHistory)
        {
            RefreshScreenshotCache();
            return;
        }
        if (_scopeMode == ViewScopeMode.AirDrop)
        {
            RefreshFooter();
            return;
        }

        if (KnownApps.Count == 0)
            RefreshApps();

        var appLookup = KnownApps
            .ToDictionary(a => a.AppKey, a => a.DisplayName, StringComparer.OrdinalIgnoreCase);

        var rows = _library.QueryItems(
            _scopeMode,
            _activeProfileKey,
            _searchKeyword,
            _typeFilter,
            favoritesOnly: _isFavoritesOnly);

        bool showAppBadge = _isFavoritesOnly ||
                            _scopeMode == ViewScopeMode.AllHistory ||
                            (_scopeMode == ViewScopeMode.CurrentApp && !string.Equals(_activeProfileKey, _activeAppKey, StringComparison.OrdinalIgnoreCase));

        Items.Clear();
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            appLookup.TryGetValue(row.AppKey, out var appName);
            Items.Add(new ClipItemViewModel(row, appName, showAppBadge, colorIndex: i));
        }

        OnPropertyChanged(nameof(IsEmptyState));
        RefreshFooter();
    }

    private void RefreshFooter()
    {
        if (_scopeMode == ViewScopeMode.ScreenshotHistory)
        {
            FooterSummary = ScreenshotCacheSummaryText;
            return;
        }
        if (_scopeMode == ViewScopeMode.AirDrop)
        {
            FooterSummary = _airDropFooterSummary;
            return;
        }

        var clickMode = _isAutoPasteEnabled
            ? AppLocalization.T("Str_FooterAutoPaste")
            : AppLocalization.T("Str_FooterCopyOnly");
        var scopeName = _isFavoritesOnly
            ? AppLocalization.T("Str_FavoritesScope")
            : _scopeMode == ViewScopeMode.CurrentApp
                ? ActiveAppDisplayName
                : AppLocalization.T("Str_AllRecords");
        FooterSummary = AppLocalization.F("Str_FooterCountFormat", scopeName, Items.Count, clickMode);
    }

    public void ShowToast(string message)
    {
        ToastText = message;
        IsToastVisible = true;
    }

    public void HideToast()
    {
        IsToastVisible = false;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
