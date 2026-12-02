using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.Views;

public partial class SettingsWindow : Window
{
    private readonly IClipLibraryService _library;
    private readonly IAppSettingsStore _settingsStore;
    private readonly ObservableCollection<AppMappingRow> _appMappings = new();

    public bool DataWasModified { get; private set; }

    public SettingsWindow(IClipLibraryService library, IAppSettingsStore settingsStore)
    {
        InitializeComponent();
        _library = library;
        _settingsStore = settingsStore;

        LoadUiFromSettings();
    }

    private void LoadUiFromSettings()
    {
        var settings = _settingsStore.Current;
        AutoPasteCheckBox.IsChecked = settings.AutoPasteOnClick;
        AutoCaptureCheckBox.IsChecked = settings.AutoCaptureClipboard;
        SelectComboByTag(DisplayModeComboBox, settings.DisplayMode.ToString());
        SelectComboByTag(DockEdgeComboBox, settings.DefaultDockEdge.ToString());
        AutoHideCheckBox.IsChecked = settings.AutoHideWhenDocked;
        AutoFollowCheckBox.IsChecked = settings.AutoFollowForegroundApp;
        ShowTopmostBorderCheckBox.IsChecked = settings.ShowTopmostBorder;
        UnpinOnExitCheckBox.IsChecked = settings.UnpinWindowsOnExit;
        CollapseDelayBox.Text = settings.CollapseDelayMs.ToString();
        OpacitySlider.Value = Math.Clamp(settings.WindowOpacity, 0.25, 1.0);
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

        RefreshDbStats();
    }

    private void RefreshDbStats()
    {
        DbPathText.Text = _library.DatabasePath;
        var (total, pinned, bytes) = _library.GetStats();
        DbStatsText.Text = $"总计 {total} 条记录（其中固定片段 {pinned} 条） · 当前单文件大小 {ClipContentHelper.FormatBytes(bytes)}";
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

        _settingsStore.Update(s =>
        {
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

            s.WindowOpacity = Math.Clamp(OpacitySlider.Value, 0.25, 1.0);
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

            s.IgnoredProcesses = IgnoredProcessesBox.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        });

        var mappings = _appMappings.ToDictionary(
            r => r.AppKey,
            r => string.IsNullOrWhiteSpace(r.ProfileKey) ? r.AppKey : r.ProfileKey.Trim().ToLowerInvariant(),
            StringComparer.OrdinalIgnoreCase);
        _library.ApplyAppGroupMappings(mappings);

        DataWasModified = true;
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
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
            Title = "导出单份剪贴板数据库备份",
            Filter = "502Clip 单文件数据库 (*.db)|*.db",
            FileName = $"502clip-backup-{DateTime.Now:yyyyMMdd-HHmm}.db"
        };

        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                _library.ExportSingleFileBackup(dialog.FileName);
                System.Windows.MessageBox.Show(this, $"已成功导出单份备份：\n{dialog.FileName}", "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, $"导出失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void MergeImportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要合并导入的 502Clip 备份文件",
            Filter = "502Clip 数据库 (*.db)|*.db"
        };

        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                int added = _library.ImportBackup(dialog.FileName, merge: true);
                DataWasModified = true;
                RefreshDbStats();
                System.Windows.MessageBox.Show(this, $"合并导入完成，新增 {added} 条不重复记录。", "导入成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, $"导入失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void ReplaceImportBackup_Click(object sender, RoutedEventArgs e)
    {
        var confirm = System.Windows.MessageBox.Show(
            this,
            "覆盖恢复将用备份文件完全替换当前所有历史与固定片段，确定继续吗？",
            "确认覆盖恢复",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要覆盖恢复的 502Clip 备份文件",
            Filter = "502Clip 数据库 (*.db)|*.db"
        };

        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                int total = _library.ImportBackup(dialog.FileName, merge: false);
                DataWasModified = true;
                RefreshDbStats();
                System.Windows.MessageBox.Show(this, $"已恢复备份，当前共 {total} 条记录。", "恢复成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, $"恢复失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        var confirm = System.Windows.MessageBox.Show(
            this,
            "确定清空所有未固定的历史记录吗？（已固定到软件或全局的常用片段将会保留）",
            "确认清空历史",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        int deleted = _library.ClearUnpinnedHistory();
        DataWasModified = true;
        RefreshDbStats();
        System.Windows.MessageBox.Show(this, $"已清理 {deleted} 条未固定历史记录。", "清理完成", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    public sealed class AppMappingRow
    {
        public string AppKey { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string ProfileKey { get; set; } = string.Empty;
    }
}
