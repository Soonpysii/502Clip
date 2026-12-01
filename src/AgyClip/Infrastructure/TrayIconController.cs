using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using AgyClip.Models;
using Forms = System.Windows.Forms;

namespace AgyClip.Infrastructure;

/// <summary>
/// Manages the Apple-monochrome Windows system tray icon and context menu lifecycle.
/// </summary>
public sealed class TrayIconController : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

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
        Action<WindowDisplayMode> onSwitchDisplayMode,
        Action<bool> onToggleAutoCapture,
        Action<bool> onToggleAutoPaste,
        Action onOpenSettings,
        Action onExit)
    {
        _trayIcon = CreateAppleMonochromeIcon();
        var menu = new Forms.ContextMenuStrip();

        var toggleItem = new Forms.ToolStripMenuItem("展开 / 收起浮窗 (Alt+V)");
        toggleItem.Click += (_, _) => onToggleShow();
        menu.Items.Add(toggleItem);

        var saveNowItem = new Forms.ToolStripMenuItem("存入当前剪贴板 (Alt+S)");
        saveNowItem.Click += (_, _) => onQuickSave();
        menu.Items.Add(saveNowItem);

        var modeMenu = new Forms.ToolStripMenuItem("切换窗口形态");
        var stdMode = new Forms.ToolStripMenuItem("完整面板模式");
        stdMode.Click += (_, _) => onSwitchDisplayMode(WindowDisplayMode.Standard);
        var hMode = new Forms.ToolStripMenuItem("极简横向长条（最多 4 字）");
        hMode.Click += (_, _) => onSwitchDisplayMode(WindowDisplayMode.CompactHorizontal);
        var vMode = new Forms.ToolStripMenuItem("极简纵向长条（2 字宽）");
        vMode.Click += (_, _) => onSwitchDisplayMode(WindowDisplayMode.CompactVertical);
        modeMenu.DropDownItems.Add(stdMode);
        modeMenu.DropDownItems.Add(hMode);
        modeMenu.DropDownItems.Add(vMode);
        menu.Items.Add(modeMenu);

        _autoPasteItem = new Forms.ToolStripMenuItem("点击直接粘贴 (自动 Ctrl+V)")
        {
            CheckOnClick = true,
            Checked = initialAutoPaste
        };
        _autoPasteItem.Click += (_, _) => onToggleAutoPaste(_autoPasteItem.Checked);
        menu.Items.Add(_autoPasteItem);

        _autoCaptureItem = new Forms.ToolStripMenuItem("自动记录每次 Ctrl+C")
        {
            CheckOnClick = true,
            Checked = initialAutoCapture
        };
        _autoCaptureItem.Click += (_, _) => onToggleAutoCapture(_autoCaptureItem.Checked);
        menu.Items.Add(_autoCaptureItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var settingsItem = new Forms.ToolStripMenuItem("偏好设置与单文件备份...");
        settingsItem.Click += (_, _) => onOpenSettings();
        menu.Items.Add(settingsItem);

        var openFolderItem = new Forms.ToolStripMenuItem("打开数据文件位置");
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

        var exitItem = new Forms.ToolStripMenuItem("退出 AgyClip");
        exitItem.Click += (_, _) => onExit();
        menu.Items.Add(exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "AgyClip — 按应用自动切换的全格式剪贴板",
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

    private static Icon CreateAppleMonochromeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(Color.FromArgb(29, 29, 31));
        using var path = RoundedRect(new Rectangle(4, 5, 24, 24), 6);
        g.FillPath(bgBrush, path);

        using var clipBrush = new SolidBrush(Color.FromArgb(245, 245, 247));
        using var clipPath = RoundedRect(new Rectangle(10, 2, 12, 6), 3);
        g.FillPath(clipBrush, clipPath);

        using var pen = new Pen(Color.FromArgb(245, 245, 247), 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(pen, 10, 14, 22, 14);
        g.DrawLine(pen, 10, 19, 20, 19);
        g.DrawLine(pen, 10, 24, 17, 24);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _trayIcon.Dispose();
    }
}
