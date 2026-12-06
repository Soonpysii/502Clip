using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.Views;

public partial class SettingsWindow : Window
{
    private readonly IClipLibraryService _library;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IScreenshotCacheService? _screenshotCache;
    private readonly IGripPetCatalogService? _gripPetCatalog;
    private readonly ObservableCollection<AppMappingRow> _appMappings = new();
    private readonly string _originalLanguage;
    private bool _isLoadingUi;
    private bool _saved;

    public bool DataWasModified { get; private set; }

    public SettingsWindow(
        IClipLibraryService library,
        IAppSettingsStore settingsStore,
        IScreenshotCacheService? screenshotCache = null,
        IGripPetCatalogService? gripPetCatalog = null)
    {
        InitializeComponent();
        _library = library;
        _settingsStore = settingsStore;
        _screenshotCache = screenshotCache;
        _gripPetCatalog = gripPetCatalog;
        _originalLanguage = AppLocalization.NormalizeLanguage(settingsStore.Current.Language);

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
            SelectComboByTag(DisplayModeComboBox, settings.DisplayMode.ToString());
            SelectComboByTag(DockEdgeComboBox, settings.DefaultDockEdge.ToString());
            AutoHideCheckBox.IsChecked = settings.AutoHideWhenDocked;
            AutoFollowCheckBox.IsChecked = settings.AutoFollowForegroundApp;
            ShowTopmostBorderCheckBox.IsChecked = settings.ShowTopmostBorder;
            UnpinOnExitCheckBox.IsChecked = settings.UnpinWindowsOnExit;
            CollapseDelayBox.Text = settings.CollapseDelayMs.ToString();
            OpacitySlider.Value = Net48Compat.Clamp(settings.WindowOpacity, 0.25, 1.0);
            OpacityValueText.Text = $"{(int)Math.Round(OpacitySlider.Value * 100)}%";
            OpacitySlider.ValueChanged += (_, _) =>
            {
                OpacityValueText.Text = $"{(int)Math.Round(OpacitySlider.Value * 100)}%";
            };

            StartupCheckBox.IsChecked = StartupService.IsStartupEnabled();
            SelectComboByTag(HotkeyModComboBox, settings.HotkeyModifiers.ToString());
            SelectComboByTag(HotkeyKeyComboBox, settings.HotkeyVirtualKey.ToString());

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

            RefreshDbStats();
            RefreshShotCacheStats();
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
            RefreshDbStats();
            RefreshGripPetList((GripPetComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? _settingsStore.Current.GripPetId);
            RefreshLocalizedHeaders();
        }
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

        _settingsStore.Update(s =>
        {
            s.Language = selectedLang;

            var modeTag = (DisplayModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
            if (Enum.TryParse<WindowDisplayMode>(modeTag, out var parsedMode))
                s.DisplayMode = parsedMode;

            var edgeTag = (DockEdgeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
            if (Enum.TryParse<DockEdge>(edgeTag, out var parsedEdge))
                s.DefaultDockEdge = parsedEdge;

            s.AutoPasteOnClick = AutoPasteCheckBox.IsChecked == true;
            s.AutoCaptureClipboard = AutoCaptureCheckBox.IsChecked == true;
            s.AutoHideWhenDocked = AutoHideCheckBox.IsChecked == true;
            s.AutoFollowForegroundApp = AutoFollowCheckBox.IsChecked == true;
            s.ShowTopmostBorder = ShowTopmostBorderCheckBox.IsChecked == true;
            s.UnpinWindowsOnExit = UnpinOnExitCheckBox.IsChecked == true;

            if (int.TryParse(CollapseDelayBox.Text.Trim(), out int delay) && delay >= 80 && delay <= 5000)
                s.CollapseDelayMs = delay;

            s.WindowOpacity = Net48Compat.Clamp(OpacitySlider.Value, 0.25, 1.0);
            var petId = (GripPetComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
            if (!string.IsNullOrWhiteSpace(petId))
                s.GripPetId = petId!;
            s.RunAtStartup = runStartup;

            if (uint.TryParse((HotkeyModComboBox.SelectedItem as ComboBoxItem)?.Tag as string, out uint mods))
                s.HotkeyModifiers = mods;
            if (uint.TryParse((HotkeyKeyComboBox.SelectedItem as ComboBoxItem)?.Tag as string, out uint vk))
                s.HotkeyVirtualKey = vk;

            if (int.TryParse(MaxPerAppBox.Text.Trim(), out int maxApp) && maxApp >= 10)
                s.MaxHistoryPerApp = maxApp;
            if (int.TryParse(MaxGlobalBox.Text.Trim(), out int maxGlobal) && maxGlobal >= 50)
                s.MaxGlobalHistory = maxGlobal;
            if (int.TryParse(MaxItemMbBox.Text.Trim(), out int maxMb) && maxMb >= 0)
                s.MaxItemSizeMb = maxMb;

            s.EnableScreenshotCache = EnableShotCacheCheckBox.IsChecked == true;
            if (int.TryParse(ShotCacheMaxMbBox.Text.Trim(), out int shotMaxMb) && shotMaxMb >= 10)
                s.ScreenshotCacheMaxMb = Net48Compat.Clamp(shotMaxMb, 10, 2048);

            s.IgnoredProcesses = IgnoredProcessesBox.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        });

        AppLocalization.SetLanguage(selectedLang);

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
        if (!_saved)
            AppLocalization.SetLanguage(_originalLanguage);
    }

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
                var label = pet.IsBuiltIn
                    ? GripPetCatalogService.GetLocalizedName(pet)
                    : $"{GripPetCatalogService.GetLocalizedName(pet)} (.502pet)";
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
        DeleteCustomPetBtn.Visibility = pet.IsBuiltIn ? Visibility.Collapsed : Visibility.Visible;
    }

    private void GripPetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi) return;
        SyncGripPetPreview();
    }

    private void ImportPet_Click(object sender, RoutedEventArgs e)
    {
        if (_gripPetCatalog is null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = AppLocalization.T("Str_BtnImportPet"),
            Filter = AppLocalization.T("Str_PetImportFilter")
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            var imported = _gripPetCatalog.ImportFromFile(dlg.FileName);
            _settingsStore.Update(s => s.GripPetId = imported.Id);
            DataWasModified = true;
            RefreshGripPetList(imported.Id);
            System.Windows.MessageBox.Show(
                this,
                AppLocalization.F("Str_MsgPetImportSuccess", GripPetCatalogService.GetLocalizedName(imported)),
                AppLocalization.T("Str_PromptTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                this,
                AppLocalization.F("Str_MsgPetImportFailed", ex.Message),
                AppLocalization.T("Str_ErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OpenPetsDir_Click(object sender, RoutedEventArgs e)
    {
        if (_gripPetCatalog is null) return;
        Directory.CreateDirectory(_gripPetCatalog.PetsDirectory);
        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{_gripPetCatalog.PetsDirectory}\"", UseShellExecute = true });
    }

    private void ShowPetSkillGuide_Click(object sender, RoutedEventArgs e)
    {
        if (_gripPetCatalog is null) return;
        Directory.CreateDirectory(_gripPetCatalog.PetsDirectory);
        System.Windows.MessageBox.Show(
            this,
            AppLocalization.F("Str_MsgPetSkillHint", _gripPetCatalog.PetsDirectory),
            AppLocalization.T("Str_BtnCopyPetSkill"),
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void DeleteCustomPet_Click(object sender, RoutedEventArgs e)
    {
        if (_gripPetCatalog is null) return;
        var id = (GripPetComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (string.IsNullOrWhiteSpace(id)) return;
        if (_gripPetCatalog.DeleteCustomPet(id!))
        {
            _settingsStore.Update(s => s.GripPetId = GripPetDefinition.ClassicDotsId);
            DataWasModified = true;
            RefreshGripPetList(GripPetDefinition.ClassicDotsId);
        }
    }

    public sealed class AppMappingRow
    {
        public string AppKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string ProfileKey { get; set; } = string.Empty;
    }
}
