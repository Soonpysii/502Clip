using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Storage;
using AgyClip.Views;
using Forms = System.Windows.Forms;

namespace AgyClip;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = "Local\\AgyClip_SingleInstance_Mutex_v1";
    private const string ShowWindowEventName = "Local\\AgyClip_ShowWindow_Event_v1";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private CancellationTokenSource? _signalCts;

    private SqliteClipRepository? _repository;
    private ForegroundTrackerService? _foregroundTracker;
    private ClipboardCoordinatorService? _clipboardCoordinator;
    private MainWindow? _mainWindow;
    private Forms.NotifyIcon? _trayIcon;
    private Icon? _generatedTrayIcon;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                var logPath = Path.Combine(AppContext.BaseDirectory, "agyclip-error.log");
                File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {args.Exception}{Environment.NewLine}{Environment.NewLine}");
            }
            catch
            {
                // Ignore logging errors
            }
            args.Handled = true;
        };

        _instanceMutex = new Mutex(true, SingleInstanceMutexName, out bool isNewInstance);
        if (!isNewInstance)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ShowWindowEventName);
                evt.Set();
            }
            catch
            {
                // Ignore if event isn't ready
            }
            Shutdown();
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        _signalCts = new CancellationTokenSource();
        StartSecondInstanceListener(_signalCts.Token);

        var dbPath = ResolvePortableDatabasePath();
        _repository = new SqliteClipRepository(dbPath);
        _repository.Initialize();

        var settings = _repository.LoadSettings();
        _foregroundTracker = new ForegroundTrackerService(_repository, settings);
        _clipboardCoordinator = new ClipboardCoordinatorService(_repository, _foregroundTracker, settings);

        _mainWindow = new MainWindow(_repository, _foregroundTracker, _clipboardCoordinator, settings);
        MainWindow = _mainWindow;

        InitializeTrayIcon(settings);
        _mainWindow.Show();
    }

    private void StartSecondInstanceListener(CancellationToken token)
    {
        var thread = new Thread(() =>
        {
            var handles = new[] { _showEvent!, token.WaitHandle };
            while (!token.IsCancellationRequested)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (idx == 0)
                {
                    Dispatcher.BeginInvoke(() => _mainWindow?.ShowAndExpand());
                }
                else
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "AgyClip-SingleInstanceListener"
        };
        thread.Start();
    }

    private void InitializeTrayIcon(AppSettings settings)
    {
        _generatedTrayIcon = CreateAppleMonochromeTrayIcon();
        var menu = new Forms.ContextMenuStrip();

        var showItem = new Forms.ToolStripMenuItem("展开 / 收起浮窗 (Alt+V)");
        showItem.Click += (_, _) => Dispatcher.BeginInvoke(() => _mainWindow?.ToggleShowOrExpand());
        menu.Items.Add(showItem);

        var saveNowItem = new Forms.ToolStripMenuItem("存入当前剪贴板 (Alt+S)");
        saveNowItem.Click += (_, _) => Dispatcher.BeginInvoke(() => _mainWindow?.CaptureCurrentClipboardIntoActiveView());
        menu.Items.Add(saveNowItem);

        var modeMenu = new Forms.ToolStripMenuItem("切换窗口形态");
        var stdMode = new Forms.ToolStripMenuItem("完整面板模式");
        stdMode.Click += (_, _) => Dispatcher.BeginInvoke(() => { _mainWindow?.ShowAndExpand(); _mainWindow?.SetDisplayMode(WindowDisplayMode.Standard); });
        var hMode = new Forms.ToolStripMenuItem("极简横向长条（最多 4 字）");
        hMode.Click += (_, _) => Dispatcher.BeginInvoke(() => { _mainWindow?.ShowAndExpand(); _mainWindow?.SetDisplayMode(WindowDisplayMode.CompactHorizontal); });
        var vMode = new Forms.ToolStripMenuItem("极简纵向长条（2 字宽）");
        vMode.Click += (_, _) => Dispatcher.BeginInvoke(() => { _mainWindow?.ShowAndExpand(); _mainWindow?.SetDisplayMode(WindowDisplayMode.CompactVertical); });
        modeMenu.DropDownItems.Add(stdMode);
        modeMenu.DropDownItems.Add(hMode);
        modeMenu.DropDownItems.Add(vMode);
        menu.Items.Add(modeMenu);

        var autoCaptureItem = new Forms.ToolStripMenuItem("自动记录每次 Ctrl+C")
        {
            CheckOnClick = true,
            Checked = settings.AutoCaptureClipboard
        };
        autoCaptureItem.Click += (_, _) =>
        {
            if (_clipboardCoordinator is not null)
                _clipboardCoordinator.IsAutoCaptureEnabled = autoCaptureItem.Checked;
        };
        if (_clipboardCoordinator is not null)
        {
            _clipboardCoordinator.AutoCaptureChanged += (_, enabled) =>
                autoCaptureItem.Checked = enabled;
        }
        menu.Items.Add(autoCaptureItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var settingsItem = new Forms.ToolStripMenuItem("偏好设置与单文件备份...");
        settingsItem.Click += (_, _) => Dispatcher.BeginInvoke(() => _mainWindow?.OpenSettingsDialog());
        menu.Items.Add(settingsItem);

        var openFolderItem = new Forms.ToolStripMenuItem("打开数据文件位置");
        openFolderItem.Click += (_, _) =>
        {
            if (_repository is not null && File.Exists(_repository.DatabasePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{_repository.DatabasePath}\"",
                    UseShellExecute = true
                });
            }
        };
        menu.Items.Add(openFolderItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var exitItem = new Forms.ToolStripMenuItem("退出 AgyClip");
        exitItem.Click += (_, _) => Dispatcher.BeginInvoke(ExitApplication);
        menu.Items.Add(exitItem);

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _generatedTrayIcon,
            Text = "AgyClip — 按应用自动切换的全格式剪贴板",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                Dispatcher.BeginInvoke(() => _mainWindow?.ShowAndExpand());
        };
    }

    private void ExitApplication()
    {
        _mainWindow?.ForceClose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _signalCts?.Cancel();
            _foregroundTracker?.Dispose();
            _repository?.Dispose();

            if (_trayIcon is not null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            _generatedTrayIcon?.Dispose();
            _showEvent?.Dispose();
            _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
        }
        catch
        {
            // Clean exit best-effort
        }

        base.OnExit(e);
    }

    private static string ResolvePortableDatabasePath()
    {
        var baseDir = AppContext.BaseDirectory;
        var portablePath = Path.Combine(baseDir, "agyclip.db");

        try
        {
            var probe = Path.Combine(baseDir, ".agyclip_write_probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return portablePath;
        }
        catch
        {
            var localDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AgyClip");
            Directory.CreateDirectory(localDir);
            return Path.Combine(localDir, "agyclip.db");
        }
    }

    private static Icon CreateAppleMonochromeTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Minimalist Apple graphite-white rounded clipboard badge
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

        var hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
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
}
