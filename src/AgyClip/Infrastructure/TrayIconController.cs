using System.Diagnostics;
using System.Drawing;
using System.IO;
using AgyClip.Models;
using Forms = System.Windows.Forms;

namespace AgyClip.Infrastructure;

/// <summary>
/// Manages the 502Clip Windows system tray icon and context menu lifecycle.
/// </summary>
public sealed class TrayIconController : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Icon _trayIcon;
    private readonly Forms.ToolStripMenuItem _autoCaptureItem;
    private readonly Forms.ToolStripMenuItem _autoPasteItem;

    public TrayIconController(
        bool initialAutoCapture,
        bool initialAutoPaste,
        Func<string> getDatabasePath,
        Action onShowOrExpand,
        Action onToggleShow,
        Action onQuickSave,
        Action onScreenshot,
        Action onUnpinAllWindows,
        Action<WindowDisplayMode> onSwitchDisplayMode,
        Action<bool> onToggleAutoCapture,
        Action<bool> onToggleAutoPaste,
        Action onOpenSettings,
        Action onExit)
    {
        _trayIcon = LoadAppIcon();
        var menu = new Forms.ContextMenuStrip();

        var toggleItem = new Forms.ToolStripMenuItem("显示 / 隐藏") { ShortcutKeyDisplayString = "Alt+V" };
        toggleItem.Click += (_, _) => onToggleShow();
        menu.Items.Add(toggleItem);

        var saveNowItem = new Forms.ToolStripMenuItem("存入剪贴板") { ShortcutKeyDisplayString = "Alt+S" };
        saveNowItem.Click += (_, _) => onQuickSave();
        menu.Items.Add(saveNowItem);

        var shotItem = new Forms.ToolStripMenuItem("屏幕截图") { ShortcutKeyDisplayString = "Alt+A" };
        shotItem.Click += (_, _) => onScreenshot();
        menu.Items.Add(shotItem);

        var unpinAllItem = new Forms.ToolStripMenuItem("取消窗口置顶");
        unpinAllItem.Click += (_, _) => onUnpinAllWindows();
        menu.Items.Add(unpinAllItem);

        var modeMenu = new Forms.ToolStripMenuItem("窗口形态");
        var stdMode = new Forms.ToolStripMenuItem("完整面板");
        stdMode.Click += (_, _) => onSwitchDisplayMode(WindowDisplayMode.Standard);
        var hMode = new Forms.ToolStripMenuItem("横向工具条");
        hMode.Click += (_, _) => onSwitchDisplayMode(WindowDisplayMode.CompactHorizontal);
        var vMode = new Forms.ToolStripMenuItem("纵向工具条");
        vMode.Click += (_, _) => onSwitchDisplayMode(WindowDisplayMode.CompactVertical);
        modeMenu.DropDownItems.Add(stdMode);
        modeMenu.DropDownItems.Add(hMode);
        modeMenu.DropDownItems.Add(vMode);
        menu.Items.Add(modeMenu);

        _autoPasteItem = new Forms.ToolStripMenuItem("点击直贴")
        {
            CheckOnClick = true,
            Checked = initialAutoPaste
        };
        _autoPasteItem.Click += (_, _) => onToggleAutoPaste(_autoPasteItem.Checked);
        menu.Items.Add(_autoPasteItem);

        _autoCaptureItem = new Forms.ToolStripMenuItem("自动监听剪贴板")
        {
            CheckOnClick = true,
            Checked = initialAutoCapture
        };
        _autoCaptureItem.Click += (_, _) => onToggleAutoCapture(_autoCaptureItem.Checked);
        menu.Items.Add(_autoCaptureItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var settingsItem = new Forms.ToolStripMenuItem("偏好设置...");
        settingsItem.Click += (_, _) => onOpenSettings();
        menu.Items.Add(settingsItem);

        var openFolderItem = new Forms.ToolStripMenuItem("打开数据目录");
        openFolderItem.Click += (_, _) =>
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
        menu.Items.Add(openFolderItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var exitItem = new Forms.ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => onExit();
        menu.Items.Add(exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _trayIcon,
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

    public void SyncAutoCaptureChecked(bool enabled) => _autoCaptureItem.Checked = enabled;
    public void SyncAutoPasteChecked(bool enabled) => _autoPasteItem.Checked = enabled;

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
        catch
        {
            // Fallback below
        }

        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted is not null)
                    return extracted;
            }
        }
        catch
        {
            // Fallback below
        }

        return (Icon)SystemIcons.Application.Clone();
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _trayIcon.Dispose();
    }
}
