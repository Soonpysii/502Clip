using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Storage;
using Microsoft.Win32;

namespace AgyClip.Views;

public partial class SettingsWindow : Window
{
    private readonly SqliteClipRepository _repository;
    private readonly AppSettings _settings;
    private readonly ObservableCollection<AppMappingRow> _appMappings = new();

    public bool DataWasModified { get; private set; }

    public SettingsWindow(SqliteClipRepository repository, AppSettings settings)
    {
        InitializeComponent();
        _repository = repository;
        _settings = settings;

        LoadUiFromSettings();
    }

    private void LoadUiFromSettings()
    {
        AutoCaptureCheckBox.IsChecked = _settings.AutoCaptureClipboard;
        SelectComboByTag(DisplayModeComboBox, _settings.DisplayMode.ToString());
        SelectComboByTag(DockEdgeComboBox, _settings.DefaultDockEdge.ToString());
        AutoHideCheckBox.IsChecked = _settings.AutoHideWhenDocked;
        AutoFollowCheckBox.IsChecked = _settings.AutoFollowForegroundApp;
        CollapseDelayBox.Text = _settings.CollapseDelayMs.ToString();
        OpacitySlider.Value = Math.Clamp(_settings.WindowOpacity, 0.60, 1.0);
        OpacityValueText.Text = $"{(int)Math.Round(OpacitySlider.Value * 100)}%";
        OpacitySlider.ValueChanged += (_, _) =>
        {
            OpacityValueText.Text = $"{(int)Math.Round(OpacitySlider.Value * 100)}%";
        };

        StartupCheckBox.IsChecked = StartupService.IsStartupEnabled();
        SelectComboByTag(HotkeyModComboBox, _settings.HotkeyModifiers.ToString());
        SelectComboByTag(HotkeyKeyComboBox, _settings.HotkeyVirtualKey.ToString());

        // App mappings
        _appMappings.Clear();
        foreach (var app in _repository.GetAllApps())
        {
            if (string.Equals(app.AppKey, AppProfile.GlobalKey, StringComparison.OrdinalIgnoreCase))
                continue;

            _appMappings.Add(new AppMappingRow
            {
                AppKey = app.AppKey,
                DisplayName = app.DisplayName,
                ProfileKey = _settings.ResolveProfileKey(app.AppKey)
            });
        }
        AppMappingGrid.ItemsSource = _appMappings;

        IgnoredProcessesBox.Text = string.Join(Environment.NewLine, _settings.IgnoredProcesses);

        MaxPerAppBox.Text = _settings.MaxHistoryPerApp.ToString();
        MaxGlobalBox.Text = _settings.MaxGlobalHistory.ToString();
        MaxItemMbBox.Text = _settings.MaxItemSizeMb.ToString();

        RefreshDbStats();
    }

    private void RefreshDbStats()
    {
        DbPathText.Text = _repository.DatabasePath;
        var (total, pinned, bytes) = _repository.GetStats();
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
        var modeTag = (DisplayModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (Enum.TryParse<WindowDisplayMode>(modeTag, out var parsedMode))
            _settings.DisplayMode = parsedMode;

        var edgeTag = (DockEdgeComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (Enum.TryParse<DockEdge>(edgeTag, out var parsedEdge))
            _settings.DefaultDockEdge = parsedEdge;

        _settings.AutoCaptureClipboard = AutoCaptureCheckBox.IsChecked == true;
        _settings.AutoHideWhenDocked = AutoHideCheckBox.IsChecked == true;
        _settings.AutoFollowForegroundApp = AutoFollowCheckBox.IsChecked == true;

        if (int.TryParse(CollapseDelayBox.Text.Trim(), out int delay) && delay >= 80 && delay <= 5000)
            _settings.CollapseDelayMs = delay;

        _settings.WindowOpacity = Math.Clamp(OpacitySlider.Value, 0.55, 1.0);

        bool runStartup = StartupCheckBox.IsChecked == true;
        _settings.RunAtStartup = runStartup;
        StartupService.SetStartupEnabled(runStartup);

        if (uint.TryParse((HotkeyModComboBox.SelectedItem as ComboBoxItem)?.Tag as string, out uint mods))
            _settings.HotkeyModifiers = mods;
        if (uint.TryParse((HotkeyKeyComboBox.SelectedItem as ComboBoxItem)?.Tag as string, out uint vk))
            _settings.HotkeyVirtualKey = vk;

        if (int.TryParse(MaxPerAppBox.Text.Trim(), out int maxApp) && maxApp >= 10)
            _settings.MaxHistoryPerApp = maxApp;
        if (int.TryParse(MaxGlobalBox.Text.Trim(), out int maxGlobal) && maxGlobal >= 50)
            _settings.MaxGlobalHistory = maxGlobal;
        if (int.TryParse(MaxItemMbBox.Text.Trim(), out int maxMb) && maxMb >= 0)
            _settings.MaxItemSizeMb = maxMb;

        _settings.IgnoredProcesses = IgnoredProcessesBox.Text
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Persist updated app group mappings
        _settings.AppGroupMappings.Clear();
        foreach (var row in _appMappings)
        {
            var targetProfile = string.IsNullOrWhiteSpace(row.ProfileKey)
                ? row.AppKey
                : row.ProfileKey.Trim().ToLowerInvariant();

            if (!string.Equals(targetProfile, row.AppKey, StringComparison.OrdinalIgnoreCase))
            {
                _settings.AppGroupMappings[row.AppKey] = targetProfile;
            }
            _repository.SetAppProfileMapping(row.AppKey, targetProfile);
        }

        _repository.SaveSettings(_settings);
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
        var dir = Path.GetDirectoryName(_repository.DatabasePath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{_repository.DatabasePath}\"",
                UseShellExecute = true
            });
        }
    }

    private void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出单份剪贴板数据库备份",
            Filter = "AgyClip 单文件数据库 (*.db)|*.db",
            FileName = $"agyclip-backup-{DateTime.Now:yyyyMMdd-HHmm}.db"
        };

        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                _repository.ExportSingleFileBackup(dialog.FileName);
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
            Title = "选择要合并导入的 AgyClip 备份文件",
            Filter = "AgyClip 数据库 (*.db)|*.db"
        };

        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                int added = _repository.ImportBackup(dialog.FileName, merge: true);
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
            Title = "选择要覆盖恢复的 AgyClip 备份文件",
            Filter = "AgyClip 数据库 (*.db)|*.db"
        };

        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                int total = _repository.ImportBackup(dialog.FileName, merge: false);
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

        int deleted = _repository.ClearUnpinnedHistory();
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
