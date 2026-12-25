using System.Diagnostics;
using System.Drawing;
using System.IO;
using AgyClip.Models;
using AgyClip.Services;
using Forms = System.Windows.Forms;

namespace AgyClip.Infrastructure;

/// <summary>
/// Manages the 502Clip Windows system tray icon and live-localized context menu lifecycle.
/// </summary>
public sealed class TrayIconController : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Icon _defaultTrayIcon;
    private Icon? _customTrayIcon;

    private readonly Forms.ToolStripMenuItem _toggleItem;
    private readonly Forms.ToolStripMenuItem _saveNowItem;
    private readonly Forms.ToolStripMenuItem _shotItem;
    private readonly Forms.ToolStripMenuItem _translateItem;
    private readonly Forms.ToolStripMenuItem _airDropOpenItem;
    private readonly Forms.ToolStripMenuItem _airDropToggleItem;
    private readonly Forms.ToolStripMenuItem _unpinAllItem;
    private readonly Forms.ToolStripMenuItem _keepAwakeItem;
    private readonly Forms.ToolStripMenuItem _modeMenu;
    private readonly Forms.ToolStripMenuItem _stdMode;
    private readonly Forms.ToolStripMenuItem _hMode;
    private readonly Forms.ToolStripMenuItem _vMode;
    private readonly Forms.ToolStripMenuItem _autoPasteItem;
    private readonly Forms.ToolStripMenuItem _autoCaptureItem;
    private readonly Forms.ToolStripMenuItem _settingsItem;
    private readonly Forms.ToolStripMenuItem _openFolderItem;
    private readonly Forms.ToolStripMenuItem _exitItem;

    public TrayIconController(
        bool initialAutoCapture,
        bool initialAutoPaste,
        bool initialAirDropEnabled,
        bool initialKeepAwake,
        string initialTranslateHotkey,
        Func<string> getDatabasePath,
        Action onShowOrExpand,
        Action onToggleShow,
        Action onQuickSave,
        Action onScreenshot,
        Action onTranslate,
        Action onOpenAirDrop,
        Action<bool> onToggleAirDrop,
        Action onUnpinAllWindows,
        Action<bool> onToggleKeepAwake,
        Action<WindowDisplayMode> onSwitchDisplayMode,
        Action<bool> onToggleAutoCapture,
        Action<bool> onToggleAutoPaste,
        Action onOpenSettings,
        Action onExit)
    {
        _defaultTrayIcon = LoadAppIcon();
        var menu = new Forms.ContextMenuStrip();

        _toggleItem = new Forms.ToolStripMenuItem { ShortcutKeyDisplayString = "Alt+V" };
        _toggleItem.Click += (_, _) => onToggleShow();
        menu.Items.Add(_toggleItem);

        _saveNowItem = new Forms.ToolStripMenuItem { ShortcutKeyDisplayString = "Alt+S" };
        _saveNowItem.Click += (_, _) => onQuickSave();
        menu.Items.Add(_saveNowItem);

        _shotItem = new Forms.ToolStripMenuItem { ShortcutKeyDisplayString = "Alt+A" };
        _shotItem.Click += (_, _) => onScreenshot();
        menu.Items.Add(_shotItem);

        _translateItem = new Forms.ToolStripMenuItem { ShortcutKeyDisplayString = initialTranslateHotkey };
        _translateItem.Click += (_, _) => onTranslate();
        menu.Items.Add(_translateItem);

        _airDropOpenItem = new Forms.ToolStripMenuItem();
        _airDropOpenItem.Click += (_, _) => onOpenAirDrop();
        menu.Items.Add(_airDropOpenItem);

        _airDropToggleItem = new Forms.ToolStripMenuItem { CheckOnClick = true, Checked = initialAirDropEnabled };
        _airDropToggleItem.Click += (_, _) => onToggleAirDrop(_airDropToggleItem.Checked);
        menu.Items.Add(_airDropToggleItem);

        _unpinAllItem = new Forms.ToolStripMenuItem();
        _unpinAllItem.Click += (_, _) => onUnpinAllWindows();
        menu.Items.Add(_unpinAllItem);

        _keepAwakeItem = new Forms.ToolStripMenuItem { CheckOnClick = true, Checked = initialKeepAwake };
        _keepAwakeItem.Click += (_, _) => onToggleKeepAwake(_keepAwakeItem.Checked);
        menu.Items.Add(_keepAwakeItem);

        _modeMenu = new Forms.ToolStripMenuItem();
        _stdMode = new Forms.ToolStripMenuItem();
        _stdMode.Click += (_, _) => onSwitchDisplayMode(WindowDisplayMode.Standard);
        _hMode = new Forms.ToolStripMenuItem();
        _hMode.Click += (_, _) => onSwitchDisplayMode(WindowDisplayMode.CompactHorizontal);
        _vMode = new Forms.ToolStripMenuItem();
        _vMode.Click += (_, _) => onSwitchDisplayMode(WindowDisplayMode.CompactVertical);
        _modeMenu.DropDownItems.Add(_stdMode);
        _modeMenu.DropDownItems.Add(_hMode);
        _modeMenu.DropDownItems.Add(_vMode);
        menu.Items.Add(_modeMenu);

        _autoPasteItem = new Forms.ToolStripMenuItem { CheckOnClick = true, Checked = initialAutoPaste };
        _autoPasteItem.Click += (_, _) => onToggleAutoPaste(_autoPasteItem.Checked);
        menu.Items.Add(_autoPasteItem);

        _autoCaptureItem = new Forms.ToolStripMenuItem { CheckOnClick = true, Checked = initialAutoCapture };
        _autoCaptureItem.Click += (_, _) => onToggleAutoCapture(_autoCaptureItem.Checked);
        menu.Items.Add(_autoCaptureItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        _settingsItem = new Forms.ToolStripMenuItem();
        _settingsItem.Click += (_, _) => onOpenSettings();
        menu.Items.Add(_settingsItem);

        _openFolderItem = new Forms.ToolStripMenuItem();
        _openFolderItem.Click += (_, _) =>
        {
            var dbPath = getDatabasePath();
            if (!string.IsNullOrEmpty(dbPath) && File.Exists(dbPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{dbPath}\"",
                    UseShellExecute = true
                });
            }
        };
        menu.Items.Add(_openFolderItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        _exitItem = new Forms.ToolStripMenuItem();
        _exitItem.Click += (_, _) => onExit();
        menu.Items.Add(_exitItem);

        ApplyLocalizedLabels();
        AppLocalization.LanguageChanged += OnLanguageChanged;

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _defaultTrayIcon,
            Text = "502Clip",
            Visible = true,
            ContextMenuStrip = menu
        };
        _notifyIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                onShowOrExpand();
        };
    }

    private void OnLanguageChanged(object? sender, string lang) => ApplyLocalizedLabels();

    private void ApplyLocalizedLabels()
    {
        _toggleItem.Text = AppLocalization.T("Str_TrayShowHide");
        _saveNowItem.Text = AppLocalization.T("Str_TraySaveClip");
        _shotItem.Text = AppLocalization.T("Str_TrayScreenshot");
        _translateItem.Text = AppLocalization.T("Str_TrayTranslate");
        _airDropOpenItem.Text = AppLocalization.T("Str_AirDrop_MenuOpen");
        _airDropToggleItem.Text = AppLocalization.T("Str_AirDrop_MenuDisabled");
        _unpinAllItem.Text = AppLocalization.T("Str_TrayUnpinAll");
        _keepAwakeItem.Text = AppLocalization.T("Str_PetMenuKeepAwake");
        _modeMenu.Text = AppLocalization.T("Str_TrayDisplayMode");
        _stdMode.Text = AppLocalization.T("Str_ModeStandard");
        _hMode.Text = AppLocalization.T("Str_ModeHorizontal");
        _vMode.Text = AppLocalization.T("Str_ModeVertical");
        _autoPasteItem.Text = AppLocalization.T("Str_AutoPaste");
        _autoCaptureItem.Text = AppLocalization.T("Str_TrayAutoCapture");
        _settingsItem.Text = AppLocalization.T("Str_TraySettings");
        _openFolderItem.Text = AppLocalization.T("Str_TrayOpenDataDir");
        _exitItem.Text = AppLocalization.T("Str_TrayExit");
    }

    public void SyncAutoCaptureChecked(bool enabled) => _autoCaptureItem.Checked = enabled;
    public void SyncAutoPasteChecked(bool enabled) => _autoPasteItem.Checked = enabled;
    public void SyncAirDropEnabledChecked(bool enabled) => _airDropToggleItem.Checked = enabled;
    public void SyncKeepAwakeChecked(bool enabled) => _keepAwakeItem.Checked = enabled;
    public void SyncTranslateHotkey(string hotkeyText) => _translateItem.ShortcutKeyDisplayString = hotkeyText;

    public void SetCustomIcon(Icon? customIcon, string? tooltipSuffix = null)
    {
        var previous = _customTrayIcon;
        _customTrayIcon = customIcon;
        _notifyIcon.Icon = customIcon ?? _defaultTrayIcon;

        var tip = string.IsNullOrWhiteSpace(tooltipSuffix)
            ? "502Clip"
            : $"502Clip · {tooltipSuffix!.Trim()}";
        if (tip.Length > 63)
            tip = tip.Substring(0, 62) + "…";
        _notifyIcon.Text = tip;

        previous?.Dispose();
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var resourceInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Resources/502Clip.ico"));
            if (resourceInfo?.Stream is not null)
            {
                using var stream = resourceInfo.Stream;
                return new Icon(stream, new Size(32, 32));
            }
        }
        catch { }

        try
        {
            var exe = Net48Compat.CurrentProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted is not null)
                    return extracted;
            }
        }
        catch { }

        return (Icon)SystemIcons.Application.Clone();
    }

    public void Dispose()
    {
        AppLocalization.LanguageChanged -= OnLanguageChanged;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _customTrayIcon?.Dispose();
        _defaultTrayIcon.Dispose();
    }
}
