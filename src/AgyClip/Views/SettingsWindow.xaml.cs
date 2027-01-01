using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Services.RemoteDesktop;
using AgyClip.Views.Controllers;

namespace AgyClip.Views;

public partial class SettingsWindow : Window
{
    private readonly IClipLibraryService _library;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IScreenshotCacheService? _screenshotCache;
    private readonly IGripPetCatalogService? _gripPetCatalog;
    private readonly IGripPetGrowthService? _gripPetGrowth;
    private readonly AppIconCoordinator? _appIconCoordinator;
    private readonly RemoteDesktopService? _remoteDesktopService;
    private readonly ObservableCollection<AppMappingRow> _appMappings = new();
    private readonly string _originalLanguage;
    private readonly string _originalTheme;
    private readonly AppUpdateService _updateService = new();
    private UpdateManifestInfo? _availableUpdate;
    private CancellationTokenSource? _updateCts;
    private CancellationTokenSource? _ocrInstallCts;
    private CancellationTokenSource? _subtitleInstallCts;
    private CancellationTokenSource? _translateTestCts;
    private bool _isLoadingUi;
    private bool _saved;

    public bool DataWasModified { get; private set; }

    public SettingsWindow(
        IClipLibraryService library,
        IAppSettingsStore settingsStore,
        IScreenshotCacheService? screenshotCache = null,
        IGripPetCatalogService? gripPetCatalog = null,
        IGripPetGrowthService? gripPetGrowth = null,
        AppIconCoordinator? appIconCoordinator = null,
        RemoteDesktopService? remoteDesktopService = null)
    {
        InitializeComponent();
        _library = library;
        _settingsStore = settingsStore;
        _screenshotCache = screenshotCache;
        _gripPetCatalog = gripPetCatalog;
        _gripPetGrowth = gripPetGrowth;
        _appIconCoordinator = appIconCoordinator;
        _remoteDesktopService = remoteDesktopService;
        if (_remoteDesktopService is not null)
            _remoteDesktopService.HostShareScopeChanged += OnHostShareScopeChanged;
        _originalLanguage = AppLocalization.NormalizeLanguage(settingsStore.Current.Language);
        _originalTheme = AppThemeService.NormalizeTheme(settingsStore.Current.Theme);

        ThemeBridge.ApplyTitleBar(this);
        AppIconCoordinator.ApplyCurrentToWindow(this);
        SourceInitialized += (_, _) =>
        {
            if (_remoteDesktopService?.CurrentHostShareScope.IsLocked == true)
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                    Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, true);
            }
        };
        LoadUiFromSettings();
        LoadAboutInfo();
        Closed += OnClosed;
    }

    private void LoadAboutInfo()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        var versionText = ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.0.0";
        AboutVersionBadge.Text = $"v{versionText}";
        AboutVersionValue.Text = versionText;
        AboutRuntimeValue.Text = $".NET Framework 4.8 · Windows {RuntimeInformation.ProcessArchitecture}";
    }

    private void LoadUiFromSettings()
    {
        _isLoadingUi = true;
        try
        {
            var settings = _settingsStore.Current;
            AutoPasteCheckBox.IsChecked = settings.AutoPasteOnClick;
            AutoCaptureCheckBox.IsChecked = settings.AutoCaptureClipboard;
            SelectComboByTag(LanguageComboBox, AppLocalization.NormalizeLanguage(settings.Language));
            RefreshThemeList(AppThemeService.NormalizeTheme(settings.Theme));
            SelectComboByTag(DisplayModeComboBox, settings.DisplayMode.ToString());
            SelectComboByTag(DockEdgeComboBox, settings.DefaultDockEdge.ToString());
            AutoFollowCheckBox.IsChecked = settings.AutoFollowForegroundApp;
            ShowTopmostBorderCheckBox.IsChecked = settings.ShowTopmostBorder;
            UnpinOnExitCheckBox.IsChecked = settings.UnpinWindowsOnExit;
            CollapseDelayBox.Text = settings.CollapseDelayMs.ToString();
            OpacitySlider.Value = Net48Compat.Clamp(settings.WindowOpacity, 0.05, 1.0);
            OpacityValueText.Text = $"{(int)Math.Round(OpacitySlider.Value * 100)}%";
            EnablePetSparkleCheckBox.IsChecked = settings.EnablePetSparkleEffect;
            EnableEdgeGlowCheckBox.IsChecked = settings.EnableEdgeGlowEffect;
            OpacitySlider.ValueChanged += (_, _) =>
            {
                OpacityValueText.Text = $"{(int)Math.Round(OpacitySlider.Value * 100)}%";
            };

            StartupCheckBox.IsChecked = StartupService.IsStartupEnabled();
            SelectComboByTag(HotkeyModComboBox, settings.ScreenshotHotkeyModifiers.ToString());
            SelectComboByTag(HotkeyKeyComboBox, settings.ScreenshotHotkeyVirtualKey.ToString());
            if (settings.TranslateUseDoubleAlt)
            {
                SelectComboByTag(TranslateModComboBox, "DOUBLE_ALT");
                TranslateKeyComboBox.Visibility = Visibility.Collapsed;
            }
            else
            {
                SelectComboByTag(TranslateModComboBox, settings.TranslateHotkeyModifiers.ToString());
                TranslateKeyComboBox.Visibility = Visibility.Visible;
            }
            SelectComboByTag(TranslateKeyComboBox, settings.TranslateHotkeyVirtualKey.ToString());

            TranslationUseCustomApiCheckBox.IsChecked = settings.TranslationUseCustomApi;
            TranslationApiBaseUrlBox.Text = string.IsNullOrWhiteSpace(settings.TranslationApiBaseUrl) ? "https://api.deepseek.com/v1" : settings.TranslationApiBaseUrl;
            TranslationApiModelBox.Text = string.IsNullOrWhiteSpace(settings.TranslationApiModel) ? "deepseek-chat" : settings.TranslationApiModel;
            TranslationApiKeyBox.Password = settings.TranslationApiKey ?? string.Empty;
            TranslationCustomApiPanel.Visibility = settings.TranslationUseCustomApi ? Visibility.Visible : Visibility.Collapsed;

            _appMappings.Clear();
            foreach (var app in _library.GetAllApps())
            {
                if (string.Equals(app.AppKey, AppProfile.GlobalKey, StringComparison.OrdinalIgnoreCase))
                    continue;

                _appMappings.Add(new AppMappingRow
                {
                    AppKey = app.AppKey,
                    DisplayName = app.DisplayName,
                    ProfileKey = settings.ResolveProfileKey(app.AppKey)
                });
            }
            AppMappingGrid.ItemsSource = _appMappings;

            IgnoredProcessesBox.Text = string.Join(Environment.NewLine, settings.IgnoredProcesses);

            MaxPerAppBox.Text = settings.MaxHistoryPerApp.ToString();
            MaxGlobalBox.Text = settings.MaxGlobalHistory.ToString();
            MaxItemMbBox.Text = settings.MaxItemSizeMb.ToString();
            EnableShotCacheCheckBox.IsChecked = settings.EnableScreenshotCache;
            ShotCacheMaxMbBox.Text = settings.ScreenshotCacheMaxMb.ToString();

            AirDropEnabledCheckBox.IsChecked = settings.AirDropEnabled;
            AirDropDeviceNameBox.Text = string.IsNullOrWhiteSpace(settings.AirDropDeviceName) ? Environment.MachineName : settings.AirDropDeviceName;
            AirDropSaveDirBox.Text = string.IsNullOrWhiteSpace(settings.AirDropSaveDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "502Clip")
                : settings.AirDropSaveDirectory;
            AirDropTrustedCountText.Text = AppLocalization.F("Str_AirDrop_TrustedCountFmt", settings.AirDropTrustedDeviceIds.Count);
            RemoteBackgroundStandbyCheckBox.IsChecked = settings.RemoteDesktopAllowBackgroundStandby;
            RemoteClipboardSyncCheckBox.IsChecked = settings.RemoteDesktopClipboardSync;
            RemoteLiveSubtitlesCheckBox.IsChecked = settings.RemoteDesktopLiveSubtitlesEnabled;
            RemoteSubtitleLowCpuCheckBox.IsChecked = settings.RemoteDesktopSubtitleLowCpuMode;
            AgentCliEnabledCheckBox.IsChecked = settings.AgentCliEnabled;
            RefreshRemoteAuthorizedList();
            RefreshKvmAuthorizedList();
            RefreshRemoteServiceUi();
            RefreshRemoteShareScopeUi();
            RefreshSubtitleModelUi();

            RefreshDbStats();
            RefreshShotCacheStats();
            RefreshOcrEngineUi();
            RefreshGripPetList(settings.GripPetId);
            RefreshLocalizedHeaders();
        }
        finally
        {
            _isLoadingUi = false;
        }
    }

    private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        var langTag = (LanguageComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (!string.IsNullOrWhiteSpace(langTag))
        {
            AppLocalization.SetLanguage(langTag);
            RefreshThemeList((ThemeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? _settingsStore.Current.Theme);
            RefreshDbStats();
            RefreshGripPetList((GripPetComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? _settingsStore.Current.GripPetId);
            RefreshLocalizedHeaders();
            RefreshRemoteAuthorizedList();
            RefreshKvmAuthorizedList();
            RefreshRemoteServiceUi();
            RefreshRemoteShareScopeUi();
            RefreshSubtitleModelUi();
        }
    }

    private void RefreshThemeList(string selectedThemeId)
    {
        bool prevLoading = _isLoadingUi;
        _isLoadingUi = true;
        try
        {
            ThemeComboBox.Items.Clear();
            foreach (var theme in AppThemeService.AllThemes)
            {
                var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(BuildThemeSwatchDot(theme.Bg));
                row.Children.Add(BuildThemeSwatchDot(theme.Surface));
                row.Children.Add(BuildThemeSwatchDot(theme.Accent, rightMargin: 7));
                row.Children.Add(new TextBlock
                {
                    Text = AppLocalization.T(theme.LocalizationKey),
                    VerticalAlignment = VerticalAlignment.Center
                });
                ThemeComboBox.Items.Add(new ComboBoxItem { Content = row, Tag = theme.Id });
            }
            SelectComboByTag(ThemeComboBox, AppThemeService.NormalizeTheme(selectedThemeId));
        }
        finally
        {
            _isLoadingUi = prevLoading;
        }
    }

    private static Border BuildThemeSwatchDot(RgbByte rgb, double rightMargin = 2.5)
    {
        var fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(rgb.R, rgb.G, rgb.B));
        fill.Freeze();
        var border = new Border
        {
            Width = 9,
            Height = 9,
            CornerRadius = new CornerRadius(4.5),
            Background = fill,
            BorderThickness = new Thickness(0.75),
            Margin = new Thickness(0, 0, rightMargin, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        border.SetResourceReference(Border.BorderBrushProperty, "BorderStrongBrush");
        return border;
    }

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        var themeTag = (ThemeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (!string.IsNullOrWhiteSpace(themeTag))
            AppThemeService.SetTheme(themeTag);
    }

    private void RefreshLocalizedHeaders()
    {
        ColAppHeader.Header = AppLocalization.T("Str_ColApp");
        ColProcHeader.Header = AppLocalization.T("Str_ColProcess");
        ColGroupHeader.Header = AppLocalization.T("Str_ColGroup");
    }

    private void RefreshDbStats()
    {
        DbPathText.Text = _library.DatabasePath;
        var (total, pinned, bytes) = _library.GetStats();
        DbStatsText.Text = AppLocalization.F("Str_DbStatsFormat", total, pinned, ClipContentHelper.FormatBytes(bytes));
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0)
            combo.SelectedIndex = 0;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        bool runStartup = StartupCheckBox.IsChecked == true;
        StartupService.SetStartupEnabled(runStartup);

        var selectedLang = AppLocalization.NormalizeLanguage((LanguageComboBox.SelectedItem as ComboBoxItem)?.Tag as string);
        var selectedTheme = AppThemeService.NormalizeTheme((ThemeComboBox.SelectedItem as ComboBoxItem)?.Tag as string);

        _settingsStore.Update(s =>
        {
            s.Language = selectedLang;
            s.Theme = selectedTheme;

            var modeTag = (DisplayModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
            if (Enum.TryParse<WindowDisplayMode>(modeTag, out var parsedMode))
                s.DisplayMode = parsedMode;

            var edgeTag = (DockEdgeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
            if (Enum.TryParse<DockEdge>(edgeTag, out var parsedEdge))
            {
                s.DefaultDockEdge = parsedEdge;
                if (parsedEdge == DockEdge.None)
                    s.AutoHideWhenDocked = false;
            }

            s.AutoPasteOnClick = AutoPasteCheckBox.IsChecked == true;
            s.AutoCaptureClipboard = AutoCaptureCheckBox.IsChecked == true;
            s.AutoFollowForegroundApp = AutoFollowCheckBox.IsChecked == true;
            s.ShowTopmostBorder = ShowTopmostBorderCheckBox.IsChecked == true;
            s.UnpinWindowsOnExit = UnpinOnExitCheckBox.IsChecked == true;

            if (int.TryParse(CollapseDelayBox.Text.Trim(), out int delay) && delay >= 80 && delay <= 5000)
                s.CollapseDelayMs = delay;

            s.WindowOpacity = Net48Compat.Clamp(OpacitySlider.Value, 0.05, 1.0);
            s.EnablePetSparkleEffect = EnablePetSparkleCheckBox.IsChecked == true;
            s.EnableEdgeGlowEffect = EnableEdgeGlowCheckBox.IsChecked == true;
            var petId = (GripPetComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
            if (!string.IsNullOrWhiteSpace(petId))
                s.GripPetId = petId!;
            s.RunAtStartup = runStartup;

            if (uint.TryParse((HotkeyModComboBox.SelectedItem as ComboBoxItem)?.Tag as string, out uint mods))
                s.ScreenshotHotkeyModifiers = mods;
            if (uint.TryParse((HotkeyKeyComboBox.SelectedItem as ComboBoxItem)?.Tag as string, out uint vk))
                s.ScreenshotHotkeyVirtualKey = vk;
            var translateModTag = (TranslateModComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
            if (string.Equals(translateModTag, "DOUBLE_ALT", StringComparison.Ordinal))
            {
                s.TranslateUseDoubleAlt = true;
            }
            else
            {
                s.TranslateUseDoubleAlt = false;
                if (uint.TryParse(translateModTag, out uint tMods))
                    s.TranslateHotkeyModifiers = tMods;
            }
            if (uint.TryParse((TranslateKeyComboBox.SelectedItem as ComboBoxItem)?.Tag as string, out uint tVk))
                s.TranslateHotkeyVirtualKey = tVk;

            s.TranslationUseCustomApi = TranslationUseCustomApiCheckBox.IsChecked == true;
            s.TranslationApiBaseUrl = string.IsNullOrWhiteSpace(TranslationApiBaseUrlBox.Text) ? null : TranslationApiBaseUrlBox.Text.Trim();
            s.TranslationApiModel = string.IsNullOrWhiteSpace(TranslationApiModelBox.Text) ? null : TranslationApiModelBox.Text.Trim();
            s.TranslationApiKey = string.IsNullOrWhiteSpace(TranslationApiKeyBox.Password) ? null : TranslationApiKeyBox.Password.Trim();

            if (int.TryParse(MaxPerAppBox.Text.Trim(), out int maxApp) && maxApp >= 10)
                s.MaxHistoryPerApp = maxApp;
            if (int.TryParse(MaxGlobalBox.Text.Trim(), out int maxGlobal) && maxGlobal >= 50)
                s.MaxGlobalHistory = maxGlobal;
            if (int.TryParse(MaxItemMbBox.Text.Trim(), out int maxMb) && maxMb >= 0)
                s.MaxItemSizeMb = maxMb;

            s.EnableScreenshotCache = EnableShotCacheCheckBox.IsChecked == true;
            if (int.TryParse(ShotCacheMaxMbBox.Text.Trim(), out int shotMaxMb) && shotMaxMb >= 10)
                s.ScreenshotCacheMaxMb = Net48Compat.Clamp(shotMaxMb, 10, 2048);

            s.AirDropEnabled = AirDropEnabledCheckBox.IsChecked == true;
            s.AirDropDeviceName = string.IsNullOrWhiteSpace(AirDropDeviceNameBox.Text) ? null : AirDropDeviceNameBox.Text.Trim();
            s.AirDropSaveDirectory = string.IsNullOrWhiteSpace(AirDropSaveDirBox.Text) ? null : AirDropSaveDirBox.Text.Trim();
            s.RemoteDesktopAllowBackgroundStandby = RemoteBackgroundStandbyCheckBox.IsChecked == true;
            s.RemoteDesktopClipboardSync = RemoteClipboardSyncCheckBox.IsChecked == true;
            s.RemoteDesktopLiveSubtitlesEnabled = RemoteLiveSubtitlesCheckBox.IsChecked == true;
            s.RemoteDesktopSubtitleLowCpuMode = RemoteSubtitleLowCpuCheckBox.IsChecked == true;
            s.AgentCliEnabled = AgentCliEnabledCheckBox.IsChecked == true;
            s.IgnoredProcesses = IgnoredProcessesBox.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        });

        AppLocalization.SetLanguage(selectedLang);
        AppThemeService.SetTheme(selectedTheme);

        var mappings = _appMappings.ToDictionary(
            r => r.AppKey,
            r => string.IsNullOrWhiteSpace(r.ProfileKey) ? r.AppKey : r.ProfileKey.Trim().ToLowerInvariant(),
            StringComparer.OrdinalIgnoreCase);
        _library.ApplyAppGroupMappings(mappings);
        _screenshotCache?.EnforceQuota(_settingsStore.Current.ScreenshotCacheMaxMb);

        _saved = true;
        DataWasModified = true;
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_remoteDesktopService is not null)
            _remoteDesktopService.HostShareScopeChanged -= OnHostShareScopeChanged;
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = null;
        _ocrInstallCts?.Cancel();
        _ocrInstallCts?.Dispose();
        _ocrInstallCts = null;
        _subtitleInstallCts?.Cancel();
        _subtitleInstallCts?.Dispose();
        _subtitleInstallCts = null;
        _translateTestCts?.Cancel();
        _translateTestCts?.Dispose();
        _translateTestCts = null;

        if (!_saved)
        {
            AppLocalization.SetLanguage(_originalLanguage);
            AppThemeService.SetTheme(_originalTheme);
        }
    }

    private void BrowseAirDropSaveDir_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            SelectedPath = Directory.Exists(AirDropSaveDirBox.Text)
                ? AirDropSaveDirBox.Text
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            AirDropSaveDirBox.Text = dlg.SelectedPath;
    }

    private void ClearAirDropTrusted_Click(object sender, RoutedEventArgs e)
    {
        _settingsStore.Update(s => s.AirDropTrustedDeviceIds.Clear());
        AirDropTrustedCountText.Text = AppLocalization.F("Str_AirDrop_TrustedCountFmt", 0);
    }

    private void RefreshRemoteAuthorizedList()
    {
        RemoteAuthorizedListPanel.Children.Clear();
        var devices = _settingsStore.Current.RemoteDesktopAuthorizedDevices;
        ClearRemoteAuthBtn.Visibility = devices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (devices.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = AppLocalization.T("Str_Remote_AuthorizedEmpty"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            RemoteAuthorizedListPanel.Children.Add(empty);
            return;
        }

        foreach (var dev in devices)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string permText = AppLocalization.T(
                dev.Permission == RemoteAccessPermission.Control ? "Str_Remote_PermControl" : "Str_Remote_PermViewOnly");
            var label = new TextBlock
            {
                Text = $"{dev.DeviceName} · {permText}",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Grid.SetColumn(label, 0);

            string capturedId = dev.DeviceId;
            var removeBtn = new System.Windows.Controls.Button
            {
                Content = AppLocalization.T("Str_Remote_BtnRevoke"),
                MinHeight = 24,
                Height = 24,
                Padding = new Thickness(9, 0, 9, 0),
                FontSize = 11,
                Margin = new Thickness(8, 0, 0, 0)
            };
            removeBtn.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButtonStyle");
            removeBtn.Click += (_, _) =>
            {
                _settingsStore.Update(s => s.RemoteDesktopAuthorizedDevices.RemoveAll(
                    d => string.Equals(d.DeviceId, capturedId, StringComparison.OrdinalIgnoreCase)));
                RefreshRemoteAuthorizedList();
            };
            Grid.SetColumn(removeBtn, 1);

            row.Children.Add(label);
            row.Children.Add(removeBtn);
            RemoteAuthorizedListPanel.Children.Add(row);
        }
    }

    private void ClearRemoteAuthorized_Click(object sender, RoutedEventArgs e)
    {
        _settingsStore.Update(s => s.RemoteDesktopAuthorizedDevices.Clear());
        RefreshRemoteAuthorizedList();
    }

    private void RefreshKvmAuthorizedList()
    {
        KvmAuthorizedListPanel.Children.Clear();
        var devices = _settingsStore.Current.KvmAuthorizedDevices;
        ClearKvmAuthBtn.Visibility = devices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (devices.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = AppLocalization.T("Str_Kvm_AuthorizedEmpty"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            KvmAuthorizedListPanel.Children.Add(empty);
            return;
        }

        foreach (var dev in devices)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = dev.DeviceName,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Grid.SetColumn(label, 0);

            string capturedId = dev.DeviceId;
            var removeBtn = new System.Windows.Controls.Button
            {
                Content = AppLocalization.T("Str_Kvm_BtnRevoke"),
                MinHeight = 24,
                Height = 24,
                Padding = new Thickness(9, 0, 9, 0),
                FontSize = 11,
                Margin = new Thickness(8, 0, 0, 0)
            };
            removeBtn.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButtonStyle");
            removeBtn.Click += (_, _) =>
            {
                _settingsStore.Update(s => s.KvmAuthorizedDevices.RemoveAll(
                    d => string.Equals(d.DeviceId, capturedId, StringComparison.OrdinalIgnoreCase)));
                RefreshKvmAuthorizedList();
            };
            Grid.SetColumn(removeBtn, 1);

            row.Children.Add(label);
            row.Children.Add(removeBtn);
            KvmAuthorizedListPanel.Children.Add(row);
        }
    }

    private void ClearKvmAuthorized_Click(object sender, RoutedEventArgs e)
    {
        _settingsStore.Update(s => s.KvmAuthorizedDevices.Clear());
        RefreshKvmAuthorizedList();
    }

    private int _copyCliPromptNonce;

    private async void CopyAgentCliPrompt_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string prompt = AgyClip.Services.RemoteDesktop.AgentRemoteController.BuildAgentOnboardingPrompt(
                AppContext.BaseDirectory,
                AppLocalization.IsEnglish);
            System.Windows.Clipboard.SetText(prompt);

            int nonce = Interlocked.Increment(ref _copyCliPromptNonce);
            CopyAgentCliPromptBtn.Content = AppLocalization.T("Str_Remote_AgentCliBtnCopied");
            await Task.Delay(2000);
            if (IsLoaded && Volatile.Read(ref _copyCliPromptNonce) == nonce)
                CopyAgentCliPromptBtn.Content = AppLocalization.T("Str_Remote_AgentCliBtnCopyPrompt");
        }
        catch (Exception ex)
        {
            AppLogger.LogError("SettingsWindow.CopyAgentCliPrompt_Click", ex);
        }
    }

    private void RefreshRemoteServiceUi()
    {
        if (RemoteServiceStatusText is null || RemoteServiceActionBtn is null || RemoteServiceStatusDot is null)
            return;

        bool running = AgyClip.Native.RemoteDesktop.ElevationServiceInstaller.IsRunningForExecutable(Net48Compat.CurrentProcessPath);
        RemoteServiceStatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, running ? "SuccessBrush" : "TextMutedBrush");
        RemoteServiceStatusText.Text = AppLocalization.T(running ? "Str_Remote_ServiceStatusRunning" : "Str_Remote_ServiceStatusStopped");
        RemoteServiceActionBtn.Content = AppLocalization.T(running ? "Str_Remote_ServiceBtnRemove" : "Str_Remote_ServiceBtnEnable");
        RemoteServiceActionBtn.IsEnabled = true;
    }

    private async void ToggleRemoteService_Click(object sender, RoutedEventArgs e)
    {
        bool install = !AgyClip.Native.RemoteDesktop.ElevationServiceInstaller.IsRunningForExecutable(Net48Compat.CurrentProcessPath);

        RemoteServiceActionBtn.IsEnabled = false;
        RemoteServiceActionBtn.Content = AppLocalization.T("Str_Remote_ServiceBusy");

        bool ok = await AgyClip.Native.RemoteDesktop.ElevationServiceInstaller.RunElevatedInstallOrUninstallAsync(install);
        if (install && ok)
            AgyClip.Native.RemoteDesktop.ElevationHelperClient.ReconnectAll();

        if (!IsLoaded)
            return;

        RefreshRemoteServiceUi();
        if (!ok)
        {
            System.Windows.MessageBox.Show(
                this,
                AppLocalization.T("Str_Remote_ServiceErrFailed"),
                AppLocalization.T("Str_PromptTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnHostShareScopeChanged(object? sender, RemoteShareScope scope) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (IsLoaded) RefreshRemoteShareScopeUi();
        });

    private void RefreshRemoteShareScopeUi()
    {
        if (RemoteShareScopeDot is null || RemoteShareScopeStatusText is null ||
            PickRemoteShareScopeBtn is null || ClearRemoteShareScopeBtn is null)
            return;

        var scope = _remoteDesktopService?.CurrentHostShareScope ?? RemoteShareScope.FullScreen;
        PickRemoteShareScopeBtn.IsEnabled = _remoteDesktopService is not null;

        if (!scope.IsLocked)
        {
            RemoteShareScopeDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextMutedBrush");
            RemoteShareScopeStatusText.Text = AppLocalization.T("Str_Remote_ScopeStatusFull");
            PickRemoteShareScopeBtn.Content = AppLocalization.T("Str_Remote_ScopeBtnPick");
            ClearRemoteShareScopeBtn.Visibility = Visibility.Collapsed;
            return;
        }

        RemoteShareScopeDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "BrandOrangeBrush");
        RemoteShareScopeStatusText.Text = scope.Mode == RemoteShareScopeMode.LockedWindow
            ? AppLocalization.F("Str_Remote_ScopeStatusWindowFmt", scope.DisplayLabel)
            : AppLocalization.F("Str_Remote_ScopeStatusRegionFmt", scope.DisplayLabel);
        PickRemoteShareScopeBtn.Content = AppLocalization.T("Str_Remote_ScopeBtnChange");
        ClearRemoteShareScopeBtn.Visibility = Visibility.Visible;
    }

    private void PickRemoteShareScope_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteDesktopService is not null)
            _ = RemoteShareRegionPickerWindow.PickAndApplyAsync(_remoteDesktopService, windowToTemporarilyHide: this);
    }

    private void ClearRemoteShareScope_Click(object sender, RoutedEventArgs e) =>
        _remoteDesktopService?.ClearHostShareScope();

    private void RepoHyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = e.Uri.AbsoluteUri,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell open error
        }
        e.Handled = true;
    }

    private void OpenDbFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.GetDirectoryName(_library.DatabasePath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{_library.DatabasePath}\"",
                UseShellExecute = true
            });
        }
    }

    private void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = AppLocalization.T("Str_BtnExport"),
            Filter = "502Clip (*.db)|*.db",
            FileName = $"502clip-backup-{DateTime.Now:yyyyMMdd-HHmm}.db"
        };

        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                _library.ExportSingleFileBackup(dialog.FileName);
                System.Windows.MessageBox.Show(this, AppLocalization.F("Str_MsgExportSuccess", dialog.FileName), AppLocalization.T("Str_PromptTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, AppLocalization.F("Str_MsgExportFailed", ex.Message), AppLocalization.T("Str_ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void MergeImportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = AppLocalization.T("Str_BtnMergeImport"),
            Filter = "502Clip (*.db)|*.db"
        };

        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                int added = _library.ImportBackup(dialog.FileName, merge: true);
                DataWasModified = true;
                RefreshDbStats();
                System.Windows.MessageBox.Show(this, AppLocalization.F("Str_MsgMergeSuccess", added), AppLocalization.T("Str_PromptTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, AppLocalization.F("Str_MsgImportFailed", ex.Message), AppLocalization.T("Str_ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void ReplaceImportBackup_Click(object sender, RoutedEventArgs e)
    {
        var confirm = System.Windows.MessageBox.Show(
            this,
            AppLocalization.T("Str_MsgReplaceConfirm"),
            AppLocalization.T("Str_BtnReplaceImport"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = AppLocalization.T("Str_BtnReplaceImport"),
            Filter = "502Clip (*.db)|*.db"
        };

        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                int total = _library.ImportBackup(dialog.FileName, merge: false);
                DataWasModified = true;
                RefreshDbStats();
                System.Windows.MessageBox.Show(this, AppLocalization.F("Str_MsgReplaceSuccess", total), AppLocalization.T("Str_PromptTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, AppLocalization.F("Str_MsgImportFailed", ex.Message), AppLocalization.T("Str_ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        var confirm = System.Windows.MessageBox.Show(
            this,
            AppLocalization.T("Str_MsgClearConfirm"),
            AppLocalization.T("Str_BtnClearHistory"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        int deleted = _library.ClearUnpinnedHistory();
        DataWasModified = true;
        RefreshDbStats();
        System.Windows.MessageBox.Show(this, AppLocalization.F("Str_MsgClearSuccess", deleted), AppLocalization.T("Str_PromptTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void RefreshShotCacheStats()
    {
        if (_screenshotCache is null)
        {
            ShotCacheStatsText.Text = AppLocalization.F("Str_ShotCacheStatsFmt", "0 B", 0);
            return;
        }
        var stats = _screenshotCache.GetStats();
        ShotCacheStatsText.Text = AppLocalization.F("Str_ShotCacheStatsFmt", ClipContentHelper.FormatBytes(stats.TotalBytes), stats.EntryCount);
    }

    private void OpenShotCacheDir_Click(object sender, RoutedEventArgs e)
    {
        if (_screenshotCache is null) return;
        Directory.CreateDirectory(_screenshotCache.CacheDirectory);
        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{_screenshotCache.CacheDirectory}\"", UseShellExecute = true });
    }

    private void ClearShotCache_Click(object sender, RoutedEventArgs e)
    {
        if (_screenshotCache is null) return;
        var confirm = System.Windows.MessageBox.Show(this, AppLocalization.T("Str_ShotCacheClearConfirm"), AppLocalization.T("Str_BtnClearShotCache"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        _screenshotCache.ClearAll();
        DataWasModified = true;
        RefreshShotCacheStats();
    }

    private void RefreshGripPetList(string? selectedPetId)
    {
        if (_gripPetCatalog is null) return;
        _gripPetCatalog.ReloadCustomPets();
        var pets = _gripPetCatalog.GetAllPets();

        bool prevLoading = _isLoadingUi;
        _isLoadingUi = true;
        try
        {
            GripPetComboBox.Items.Clear();
            foreach (var pet in pets)
            {
                var displayName = _gripPetGrowth is not null
                    ? _gripPetGrowth.GetDisplayName(pet)
                    : GripPetCatalogService.GetLocalizedName(pet);
                string suffix = string.Empty;
                if (_gripPetGrowth is not null && GripPetGrowthService.IsGrowthSupported(pet))
                    suffix = $" · Lv.{_gripPetGrowth.GetSnapshot(pet).Level}";
                var label = pet.IsBuiltIn
                    ? $"{displayName}{suffix}"
                    : $"{displayName}{suffix} (.502pet)";
                GripPetComboBox.Items.Add(new ComboBoxItem { Content = label, Tag = pet.Id });
            }

            SelectComboByTag(GripPetComboBox, selectedPetId ?? GripPetDefinition.ClassicDotsId);
            SyncGripPetPreview();
        }
        finally
        {
            _isLoadingUi = prevLoading;
        }
    }

    private void SyncGripPetPreview()
    {
        if (_gripPetCatalog is null) return;
        var id = (GripPetComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var pet = _gripPetCatalog.GetActivePet(id);
        GripPetPreview.Pet = pet;
    }

    private void GripPetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        SyncGripPetPreview();
    }

    private void ManagePets_Click(object sender, RoutedEventArgs e)
    {
        if (_gripPetCatalog is null) return;
        var mgr = new GripPetManagerWindow(_gripPetCatalog, _settingsStore, _gripPetGrowth, _appIconCoordinator);
        mgr.Owner = this;
        mgr.ShowDialog();
        if (mgr.Changed)
        {
            DataWasModified = true;
            RefreshGripPetList(_settingsStore.Current.GripPetId);
        }
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var ct = _updateCts.Token;

        _availableUpdate = null;
        CheckUpdateBtn.IsEnabled = false;
        DownloadUpdateBtn.Visibility = Visibility.Collapsed;
        CancelUpdateBtn.Visibility = Visibility.Collapsed;
        UpdateProgressBar.Visibility = Visibility.Collapsed;
        UpdateNotesText.Visibility = Visibility.Collapsed;
        UpdateStatusText.Text = AppLocalization.T("Str_UpdateChecking");

        try
        {
            var result = await _updateService.CheckForUpdatesAsync(ct);
            if (!IsLoaded) return;

            if (!result.Success || result.Latest is null)
            {
                UpdateStatusText.Text = AppLocalization.T("Str_UpdateCheckFailed");
                return;
            }

            if (!result.HasUpdate)
            {
                UpdateStatusText.Text = AppLocalization.F("Str_UpdateUpToDate", result.CurrentVersion);
                return;
            }

            _availableUpdate = result.Latest;
            UpdateStatusText.Text = AppLocalization.F("Str_UpdateAvailable", result.Latest.Version, result.Latest.SourceName);
            var notes = AppLocalization.IsEnglish ? result.Latest.NotesEn : result.Latest.NotesZh;
            if (!string.IsNullOrWhiteSpace(notes))
            {
                UpdateNotesText.Text = notes.Trim();
                UpdateNotesText.Visibility = Visibility.Visible;
            }

            var (downloadUrl, _, _) = AppUpdateService.ResolvePackageForCurrentInstall(result.Latest);
            if (!string.IsNullOrWhiteSpace(downloadUrl))
            {
                CheckUpdateBtn.Visibility = Visibility.Collapsed;
                DownloadUpdateBtn.Content = AppLocalization.F("Str_BtnDownloadVersion", result.Latest.Version);
                DownloadUpdateBtn.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException)
        {
            if (IsLoaded) UpdateStatusText.Text = AppLocalization.T("Str_UpdateStatusIdle");
        }
        catch (Exception ex)
        {
            AppLogger.LogError("SettingsWindow.CheckUpdate_Click", ex);
            if (IsLoaded) UpdateStatusText.Text = AppLocalization.T("Str_UpdateCheckFailed");
        }
        finally
        {
            if (IsLoaded) CheckUpdateBtn.IsEnabled = true;
        }
    }

    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null) return;
        var manifest = _availableUpdate;
        var (_, _, isInstaller) = AppUpdateService.ResolvePackageForCurrentInstall(manifest);

        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        var ct = _updateCts.Token;

        DownloadUpdateBtn.IsEnabled = false;
        CancelUpdateBtn.Visibility = Visibility.Visible;
        UpdateProgressBar.Visibility = Visibility.Visible;
        UpdateProgressBar.IsIndeterminate = true;
        UpdateStatusText.Text = AppLocalization.F("Str_UpdateDownloading", 0);

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (!IsLoaded) return;
            if (p.TotalBytes.HasValue && p.TotalBytes.Value > 0)
            {
                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = p.Percent;
                UpdateStatusText.Text = AppLocalization.F(
                    "Str_UpdateDownloadingProgress",
                    (int)Math.Round(p.Percent),
                    ClipContentHelper.FormatBytes(p.BytesReceived),
                    ClipContentHelper.FormatBytes(p.TotalBytes.Value));
            }
            else
            {
                UpdateStatusText.Text = AppLocalization.F("Str_UpdateDownloadingBytes", ClipContentHelper.FormatBytes(p.BytesReceived));
            }
        });

        try
        {
            var downloadedPath = await _updateService.DownloadUpdatePackageAsync(manifest, progress, ct);
            if (!IsLoaded) return;

            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Value = 100;
            UpdateStatusText.Text = AppLocalization.T("Str_UpdateReadyToInstall");
            CancelUpdateBtn.Visibility = Visibility.Collapsed;

            var confirm = System.Windows.MessageBox.Show(
                this,
                AppLocalization.F("Str_UpdateInstallConfirm", manifest.Version),
                "502Clip",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm == MessageBoxResult.Yes)
            {
                AppUpdateService.LaunchDownloadedUpdateAndPrepareExit(downloadedPath, isInstaller);
                System.Windows.Application.Current.Shutdown();
            }
            else
            {
                DownloadUpdateBtn.IsEnabled = true;
            }
        }
        catch (OperationCanceledException)
        {
            if (IsLoaded)
            {
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                CancelUpdateBtn.Visibility = Visibility.Collapsed;
                DownloadUpdateBtn.IsEnabled = true;
                UpdateStatusText.Text = AppLocalization.T("Str_UpdateDownloadCancelled");
            }
        }
        catch (Exception ex)
        {
            AppLogger.LogError("SettingsWindow.DownloadUpdate_Click", ex);
            if (IsLoaded)
            {
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                CancelUpdateBtn.Visibility = Visibility.Collapsed;
                DownloadUpdateBtn.IsEnabled = true;
                UpdateStatusText.Text = AppLocalization.T("Str_UpdateDownloadFailed");
            }
        }
    }

    private void CancelUpdate_Click(object sender, RoutedEventArgs e)
    {
        _updateCts?.Cancel();
    }

    private void RefreshOcrEngineUi(string? overrideMessage = null)
    {
        var info = OcrEngineManager.InspectInstallation();
        if (info.IsInstalled)
        {
            double mb = Math.Round(info.InstalledBytes / (1024.0 * 1024.0), 1);
            OcrEngineStatusText.Text = overrideMessage ?? AppLocalization.F("Str_OcrEngineStatusInstalledFmt", info.ModelLabel, mb);
            InstallOcrEngineBtn.Visibility = Visibility.Collapsed;
            UninstallOcrEngineBtn.Visibility = Visibility.Visible;
            UninstallOcrEngineBtn.IsEnabled = true;
        }
        else
        {
            OcrEngineStatusText.Text = overrideMessage ?? AppLocalization.T("Str_OcrEngineStatusBuiltin");
            InstallOcrEngineBtn.Visibility = Visibility.Visible;
            InstallOcrEngineBtn.IsEnabled = true;
            InstallOcrEngineBtn.Content = AppLocalization.T("Str_OcrEngineBtnInstall");
            UninstallOcrEngineBtn.Visibility = Visibility.Collapsed;
        }
        OcrEngineProgressBar.Visibility = Visibility.Collapsed;
    }

    private async void InstallOcrEngine_Click(object sender, RoutedEventArgs e)
    {
        _ocrInstallCts?.Cancel();
        _ocrInstallCts?.Dispose();
        _ocrInstallCts = new CancellationTokenSource();
        var ct = _ocrInstallCts.Token;

        InstallOcrEngineBtn.IsEnabled = false;
        OcrEngineProgressBar.Value = 0;
        OcrEngineProgressBar.Visibility = Visibility.Visible;

        var progress = new Progress<double>(ratio =>
        {
            if (!IsLoaded) return;
            int pct = (int)Math.Round(Math.Max(0, Math.Min(1.0, ratio)) * 100);
            OcrEngineProgressBar.Value = pct;
            InstallOcrEngineBtn.Content = AppLocalization.F("Str_OcrEngineBtnDownloadingFmt", pct);
        });

        var (ok, err, _) = await OcrEngineManager.DownloadAndInstallAsync(progress, ct);
        if (!IsLoaded) return;

        if (ok)
            RefreshOcrEngineUi(AppLocalization.T("Str_OcrEngineInstallSuccess"));
        else
            RefreshOcrEngineUi(AppLocalization.F("Str_OcrEngineInstallFailedFmt", err ?? "Error"));
    }

    private void UninstallOcrEngine_Click(object sender, RoutedEventArgs e)
    {
        OcrEngineManager.Uninstall(RapidOcrProcessService.Shutdown);
        RefreshOcrEngineUi(AppLocalization.T("Str_OcrEngineUninstalled"));
    }

    private void RefreshSubtitleModelUi(string? overrideMessage = null)
    {
        if (SubtitleModelStatusText is null) return;
        var info = TinyAsrModelManager.InspectInstallation();
        if (info.IsReady)
        {
            double mb = info.TotalBytes / (1024.0 * 1024.0);
            SubtitleModelStatusText.Text = overrideMessage ?? AppLocalization.F("Str_Remote_SubModelReadyFmt", mb);
            DownloadSubtitleModelBtn.Visibility = Visibility.Collapsed;
            UninstallSubtitleModelBtn.Visibility = Visibility.Visible;
            UninstallSubtitleModelBtn.IsEnabled = true;
        }
        else if (!info.HasNativeDll)
        {
            SubtitleModelStatusText.Text = overrideMessage ?? AppLocalization.T("Str_Remote_SubModelMissingDll");
            DownloadSubtitleModelBtn.Visibility = Visibility.Collapsed;
            UninstallSubtitleModelBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            SubtitleModelStatusText.Text = overrideMessage ?? AppLocalization.T("Str_Remote_SubModelMissing");
            DownloadSubtitleModelBtn.Visibility = Visibility.Visible;
            DownloadSubtitleModelBtn.IsEnabled = true;
            DownloadSubtitleModelBtn.Content = AppLocalization.T("Str_Remote_SubBtnDownload");
            UninstallSubtitleModelBtn.Visibility = Visibility.Collapsed;
        }
        SubtitleModelProgressBar.Visibility = Visibility.Collapsed;
    }

    private async void DownloadSubtitleModel_Click(object sender, RoutedEventArgs e)
    {
        _subtitleInstallCts?.Cancel();
        _subtitleInstallCts?.Dispose();
        _subtitleInstallCts = new CancellationTokenSource();
        var ct = _subtitleInstallCts.Token;

        DownloadSubtitleModelBtn.IsEnabled = false;
        ImportSubtitleModelBtn.IsEnabled = false;
        SubtitleModelProgressBar.Value = 0;
        SubtitleModelProgressBar.Visibility = Visibility.Visible;

        var progress = new Progress<double>(pct =>
        {
            if (!IsLoaded) return;
            int p = (int)Math.Round(Math.Max(0, Math.Min(100, pct)));
            SubtitleModelProgressBar.Value = p;
            DownloadSubtitleModelBtn.Content = AppLocalization.F("Str_Remote_SubBtnDownloadingFmt", p);
        });

        var (ok, err, _) = await TinyAsrModelManager.DownloadAndInstallAsync(progress, ct);
        if (!IsLoaded) return;
        ImportSubtitleModelBtn.IsEnabled = true;

        if (ok)
            RefreshSubtitleModelUi(AppLocalization.T("Str_Remote_SubToastDownloadDone"));
        else
            RefreshSubtitleModelUi(AppLocalization.F("Str_Remote_SubToastDownloadFailFmt", err ?? "Error"));
    }

    private void ImportSubtitleModel_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true,
            Filter = "TinyASR Models|*.tzf;*.tzf.gz;*.onnx;*.onnx.gz|All Files|*.*"
        };
        if (dlg.ShowDialog(this) != true || dlg.FileNames.Length == 0)
            return;

        var (ok, err, _) = TinyAsrModelManager.ImportLocalFiles(dlg.FileNames);
        if (ok)
            RefreshSubtitleModelUi(AppLocalization.T("Str_Remote_SubImportOk"));
        else
            RefreshSubtitleModelUi(AppLocalization.F("Str_Remote_SubImportFailFmt", err ?? "Error"));
    }

    private void UninstallSubtitleModel_Click(object sender, RoutedEventArgs e)
    {
        TinyAsrModelManager.UninstallModels();
        RefreshSubtitleModelUi(AppLocalization.T("Str_Remote_SubUninstalled"));
    }

    private void TranslateModComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TranslateKeyComboBox is null) return;
        var tag = (TranslateModComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        TranslateKeyComboBox.Visibility = string.Equals(tag, "DOUBLE_ALT", StringComparison.Ordinal)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void TranslationUseCustomApiCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (TranslationCustomApiPanel is null) return;
        TranslationCustomApiPanel.Visibility = TranslationUseCustomApiCheckBox.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void TestTranslationApi_Click(object sender, RoutedEventArgs e)
    {
        _translateTestCts?.Cancel();
        _translateTestCts?.Dispose();
        _translateTestCts = new CancellationTokenSource();
        var ct = _translateTestCts.Token;

        TestTranslationApiBtn.IsEnabled = false;
        TestTranslationApiStatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        TestTranslationApiStatusText.Text = AppLocalization.T("Str_Translate_TestingApi");

        var cfg = new TranslationProviderConfig
        {
            UseCustomApi = true,
            ApiBaseUrl = TranslationApiBaseUrlBox.Text?.Trim(),
            ApiModel = TranslationApiModelBox.Text?.Trim(),
            ApiKey = TranslationApiKeyBox.Password?.Trim()
        };

        try
        {
            using var svc = new TranslationService();
            var (ok, msg, ms) = await svc.TestCustomApiAsync(cfg, ct);
            if (!IsLoaded) return;

            TestTranslationApiStatusText.SetResourceReference(TextBlock.ForegroundProperty, ok ? "SuccessBrush" : "DangerBrush");
            TestTranslationApiStatusText.Text = ok
                ? AppLocalization.F("Str_Translate_TestOkFmt", ms, msg)
                : AppLocalization.F("Str_Translate_TestFailFmt", msg);
        }
        catch (OperationCanceledException)
        {
            // Window closed
        }
        finally
        {
            if (IsLoaded) TestTranslationApiBtn.IsEnabled = true;
        }
    }

    public sealed class AppMappingRow
    {
        public string AppKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string ProfileKey { get; set; } = string.Empty;
    }
}
