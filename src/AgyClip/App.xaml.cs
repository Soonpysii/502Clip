using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;
using AgyClip.Services.Kvm;
using AgyClip.Services.RemoteDesktop;
using AgyClip.Storage;
using AgyClip.Views;
using AgyClip.Views.Controllers;

namespace AgyClip;

/// <summary>
/// Lean Composition Root: wires Infrastructure -> Application -> Presentation and owns application lifetime.
/// </summary>
public partial class App : System.Windows.Application
{
    private const string AppStateRegistryKey = @"Software\502Clip";
    private const string LastDataDirValueName = "LastDataDir";
    private const string LegacyDataSourceValueName = "LegacyDataSourceDir";
    private const string LegacyUninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{7E8B1A92-4F55-4E6D-9B2C-502C119A0001}_is1";

    private SingleInstanceGuard? _singleInstance;
    private IClipRepository? _repository;
    private IAppSettingsStore? _settingsStore;
    private IClipLibraryService? _libraryService;
    private IScreenshotCacheService? _screenshotCache;
    private IGripPetCatalogService? _gripPetCatalog;
    private IGripPetGrowthService? _gripPetGrowth;
    private AppIconCoordinator? _appIconCoordinator;
    private AirDropService? _airDropService;
    private RemoteDesktopService? _remoteDesktopService;
    private AgentRemoteController? _agentRemoteController;
    private AgentCliServer? _agentCliServer;
    private CrossScreenKvmService? _kvmService;
    private ForegroundTrackerService? _foregroundTracker;
    private ClipboardCoordinatorService? _clipboardCoordinator;
    private TrayIconController? _trayController;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            AppLogger.LogError("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                AppLogger.LogError($"AppDomain.UnhandledException(isTerminating={args.IsTerminating})", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLogger.LogError("TaskScheduler.UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        _singleInstance = new SingleInstanceGuard();
        if (!_singleInstance.TryAcquire(() => Dispatcher.BeginInvoke(() => _mainWindow?.ShowAndExpand())))
        {
            Shutdown();
            return;
        }

        var dbPath = ResolvePortableDatabasePath();
        _repository = new SqliteClipRepository(dbPath);
        _repository.Initialize();

        _settingsStore = new AppSettingsStore(_repository);
        LocalizationBridge.Initialize(_settingsStore.Current.Language);
        ThemeBridge.Initialize(_settingsStore.Current.Theme);
        _libraryService = new ClipLibraryService(_repository, _settingsStore);
        var baseDir = Path.GetDirectoryName(dbPath) ?? AppContext.BaseDirectory;
        _screenshotCache = new ScreenshotCacheService(Path.Combine(baseDir, "screenshot_cache"));
        var petsDir = Path.Combine(baseDir, "pets");
        _gripPetCatalog = new GripPetCatalogService(petsDir);
        _gripPetGrowth = new GripPetGrowthService(petsDir);
        _appIconCoordinator = new AppIconCoordinator(_gripPetCatalog, _gripPetGrowth, _settingsStore);
        _airDropService = new AirDropService(_settingsStore);
        _remoteDesktopService = new RemoteDesktopService(_settingsStore, _airDropService);
        _agentRemoteController = new AgentRemoteController(_settingsStore, _airDropService, _remoteDesktopService);
        _agentCliServer = new AgentCliServer(_agentRemoteController.ExecuteJsonAsync);
        _agentCliServer.Start();
        _kvmService = new CrossScreenKvmService(_settingsStore, _airDropService, _remoteDesktopService);
        _foregroundTracker = new ForegroundTrackerService(_libraryService, _settingsStore);
        _clipboardCoordinator = new ClipboardCoordinatorService(_libraryService, _foregroundTracker, _settingsStore);
        var windowPinService = new WindowPinService(new Win32TopmostWindow());

        _mainWindow = new MainWindow(_libraryService, _settingsStore, _foregroundTracker, _clipboardCoordinator, windowPinService, _screenshotCache, _gripPetCatalog, _gripPetGrowth, _appIconCoordinator, _airDropService);
        MainWindow = _mainWindow;

        _trayController = new TrayIconController(
            initialAutoCapture: _settingsStore.Current.AutoCaptureClipboard,
            initialAutoPaste: _settingsStore.Current.AutoPasteOnClick,
            initialAirDropEnabled: _settingsStore.Current.AirDropEnabled,
            initialKeepAwake: false,
            initialTranslateHotkey: WindowHotkeyController.FormatTranslateHotkey(_settingsStore.Current),
            getDatabasePath: () => _libraryService.DatabasePath,
            onShowOrExpand: () => Dispatcher.BeginInvoke(() => _mainWindow.ShowAndExpand()),
            onToggleShow: () => Dispatcher.BeginInvoke(() => _mainWindow.ToggleShowOrExpand()),
            onQuickSave: () => Dispatcher.BeginInvoke(() => _mainWindow.CaptureCurrentClipboardIntoActiveView()),
            onScreenshot: () => Dispatcher.BeginInvoke(async () =>
            {
                await Task.Delay(45);
                await _mainWindow.StartScreenshotAsync();
            }),
            onTranslate: () => Dispatcher.BeginInvoke(() => _mainWindow.OpenQuickTranslate()),
            onOpenAirDrop: () => Dispatcher.BeginInvoke(() => _mainWindow.OpenAirDropTab()),
            onToggleAirDrop: enabled => _airDropService.SetEnabled(enabled),
            onUnpinAllWindows: () => Dispatcher.BeginInvoke(() => _mainWindow.UnpinAllExternalWindows()),
            onToggleKeepAwake: enabled => Dispatcher.BeginInvoke(() => _mainWindow.SetKeepAwake(enabled)),
            onSwitchDisplayMode: mode => Dispatcher.BeginInvoke(() =>
            {
                _mainWindow.ShowAndExpand();
                _mainWindow.SetDisplayMode(mode);
            }),
            onToggleAutoCapture: enabled => _clipboardCoordinator.IsAutoCaptureEnabled = enabled,
            onToggleAutoPaste: enabled => _settingsStore.Update(s => s.AutoPasteOnClick = enabled),
            onOpenSettings: () => Dispatcher.BeginInvoke(() => _mainWindow.OpenSettingsDialog()),
            onExit: () => Dispatcher.BeginInvoke(ExitApplication),
            onDisconnectRemote: () => _remoteDesktopService?.DisconnectActiveHostSession("HostEnded"),
            onDisconnectKvm: () => _kvmService?.Disconnect(disableAutoReconnect: true),
            getCurrentDisplayMode: () => _settingsStore.Current.DisplayMode,
            getOnlineAirDropPeers: () => _airDropService.GetPeers().Count,
            buildContextMenu: TrayContextMenuBuilder.Build,
            onDisconnectRemoteViewer: () => _remoteDesktopService?.DisconnectAllViewerSessions("TrayDisconnect"),
            onConfigureRemoteShareScope: () => Dispatcher.BeginInvoke(() => _ = RemoteShareRegionPickerWindow.PickAndApplyAsync(_remoteDesktopService!, windowToTemporarilyHide: _mainWindow)),
            onClearRemoteShareScope: () => _remoteDesktopService?.ClearHostShareScope(),
            onToggleHostSubtitleMic: () => _remoteDesktopService?.RequestToggleHostSubtitleMic(),
            onSendHostTypedSubtitle: () => _remoteDesktopService?.RequestHostTypedSubtitle());

        _clipboardCoordinator.AutoCaptureChanged += (_, enabled) => _trayController.SyncAutoCaptureChecked(enabled);
        _settingsStore.SettingsChanged += (_, s) => { _trayController.SyncAutoPasteChecked(s.AutoPasteOnClick); _trayController.SyncAirDropEnabledChecked(s.AirDropEnabled); _trayController.SyncTranslateHotkey(WindowHotkeyController.FormatTranslateHotkey(s)); };
        _airDropService.EnabledChanged += (_, enabled) => Dispatcher.BeginInvoke(() => _trayController.SyncAirDropEnabledChecked(enabled));
        _mainWindow.KeepAwakeChanged += (_, enabled) => Dispatcher.BeginInvoke(() => _trayController.SyncKeepAwakeChecked(enabled));
        _remoteDesktopService.HostSessionStarted += (_, info) => Dispatcher.BeginInvoke(() => _trayController?.SyncRemoteHostSession(info));
        _remoteDesktopService.HostSessionEnded += (_, _) => Dispatcher.BeginInvoke(() => _trayController?.SyncRemoteHostSession(null));
        _remoteDesktopService.HostSubtitleMicStateChanged += (_, active) => Dispatcher.BeginInvoke(() => _trayController?.SyncHostSubtitleMicActive(active));
        _remoteDesktopService.HostShareScopeChanged += (_, scope) => Dispatcher.BeginInvoke(() => _trayController?.SyncRemoteShareScope(scope));
        _trayController.SyncRemoteShareScope(_remoteDesktopService.CurrentHostShareScope);
        _remoteDesktopService.ViewerSessionsChanged += (_, _) => Dispatcher.BeginInvoke(() => _trayController?.SyncRemoteViewerSessions(_remoteDesktopService?.GetActiveViewerSessionInfos()));
        _trayController.SyncRemoteViewerSessions(_remoteDesktopService.GetActiveViewerSessionInfos());
        _kvmService.StateChanged += (_, snap) => Dispatcher.BeginInvoke(() => _trayController?.SyncKvmStatus(snap));
        _trayController.SyncKvmStatus(_kvmService.GetStatusSnapshot());
        _kvmService.StartBackgroundReconnectIfEnabled();
        _appIconCoordinator.AttachTrayController(_trayController);
        SessionEnding += OnSessionEnding;

        bool isAutoStart = StartupService.IsAutoStartArgs(e.Args);
        StartupService.EnsureStartupArgumentMigrated();
        if (isAutoStart)
        {
            if (_settingsStore.Current.IsHiddenToTray)
                _mainWindow.InitializeHiddenInTray();
            else
                _mainWindow.Show();
        }
        else
        {
            _mainWindow.ShowAndExpand();
        }

        // Trim one-time cold-start pages shortly after initial render completes
        var trimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        trimTimer.Tick += (_, _) =>
        {
            trimTimer.Stop();
            Win32MemoryHelper.TrimWorkingSet(compactLargeObjectHeap: false);
        };
        trimTimer.Start();
    }

    private void ExitApplication()
    {
        if (_remoteDesktopService?.HasActiveSession == true)
        {
            var resRemote = System.Windows.MessageBox.Show(
                AppLocalization.T("Str_Remote_ExitConfirmMsg"),
                AppLocalization.T("Str_PromptTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (resRemote != MessageBoxResult.Yes)
                return;
            _remoteDesktopService.DisconnectAllSessions("Quit");
        }
        if (_airDropService?.HasActiveTransfer == true)
        {
            var result = System.Windows.MessageBox.Show(
                AppLocalization.T("Str_AirDrop_ExitConfirmMsg"),
                AppLocalization.T("Str_PromptTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes)
                return;
            _airDropService.CancelAllTransfers();
        }
        _mainWindow?.ForceClose();
        Shutdown();
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        try
        {
            _mainWindow?.PrepareForSystemShutdown();
            _kvmService?.Disconnect(disableAutoReconnect: false, reason: "Shutdown");
            _airDropService?.StopWifiHotspot();
            if (_settingsStore?.Current.UnpinWindowsOnExit == true)
                _mainWindow?.UnpinAllExternalWindows();
            _gripPetGrowth?.Flush();
        }
        catch (Exception ex)
        {
            AppLogger.LogError("App.OnSessionEnding", ex);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            PetSparkleOverlayWindow.Shutdown();
            RapidOcrProcessService.Shutdown();
            _kvmService?.Dispose();
            _agentCliServer?.Dispose();
            _agentRemoteController?.Dispose();
            _remoteDesktopService?.Dispose();
            _airDropService?.Dispose();
            _gripPetGrowth?.Flush();
            _foregroundTracker?.Dispose();
            _repository?.Dispose();
            _trayController?.Dispose();
            _singleInstance?.Dispose();
        }
        catch (Exception ex)
        {
            AppLogger.LogError("App.OnExit", ex);
        }

        base.OnExit(e);
    }

    public static bool ShouldForceLocalAppDataForBaseDir(string? baseDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir))
            return false;
        return IsPathUnderDirectory(baseDir!, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) ||
               IsPathUnderDirectory(baseDir!, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
    }

    private static bool IsPathUnderDirectory(string candidatePath, string rootDir)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(rootDir))
            return false;
        try
        {
            string fullCandidate = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(fullCandidate, fullRoot, StringComparison.OrdinalIgnoreCase))
                return true;
            return fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string ResolvePortableDatabasePath()
    {
        var baseDir = AppContext.BaseDirectory;
        if (ShouldForceLocalAppDataForBaseDir(baseDir))
            return ResolveLocalAppDataDatabasePath();

        var portablePath = Path.Combine(baseDir, "502clip.db");
        var legacyPath = Path.Combine(baseDir, "agyclip.db");

        try
        {
            var probe = Path.Combine(baseDir, ".502clip_write_probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);

            // Seamlessly preserve user's existing data if upgrading from agyclip.db
            if (!File.Exists(portablePath) && File.Exists(legacyPath))
            {
                File.Move(legacyPath, portablePath);
            }
            TryRecordLastDataDirectory(Path.GetDirectoryName(portablePath));
            return portablePath;
        }
        catch
        {
            return ResolveLocalAppDataDatabasePath();
        }
    }

    private static string ResolveLocalAppDataDatabasePath()
    {
        var localDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "502Clip");
        Directory.CreateDirectory(localDir);
        MigrateLegacyPerUserInstallDataIfNeeded(localDir);
        TryRecordLastDataDirectory(localDir);
        return Path.Combine(localDir, "502clip.db");
    }

    public static void MigrateLegacyPerUserInstallDataIfNeeded(string localDataDir, string? legacyPerUserDir = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(localDataDir))
                return;

            string targetDb = Path.Combine(localDataDir, "502clip.db");
            if (File.Exists(targetDb))
                return;

            bool explicitSource = !string.IsNullOrWhiteSpace(legacyPerUserDir);
            IEnumerable<string> candidates = explicitSource
                ? new[] { legacyPerUserDir! }
                : ResolveLegacyMigrationSourceDirectories();

            string? sourceDir = null;
            foreach (string candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate) || PathsEqual(candidate, localDataDir))
                    continue;
                if (File.Exists(Path.Combine(candidate, "502clip.db")))
                {
                    sourceDir = candidate;
                    break;
                }
            }

            if (sourceDir is null)
                return;

            Directory.CreateDirectory(localDataDir);
            string[] dataFiles = { "502clip.db", "502clip.db-wal", "502clip.db-shm", "settings.json", "translation_history.json" };
            foreach (string name in dataFiles)
            {
                string src = Path.Combine(sourceDir, name);
                string dst = Path.Combine(localDataDir, name);
                if (File.Exists(src) && !File.Exists(dst))
                    File.Copy(src, dst, overwrite: false);
            }

            string[] dataDirs = { "pets", "screenshot_cache", "ocr-engine" };
            foreach (string dirName in dataDirs)
            {
                string srcDir = Path.Combine(sourceDir, dirName);
                string dstDir = Path.Combine(localDataDir, dirName);
                if (Directory.Exists(srcDir) && !Directory.Exists(dstDir))
                    CopyDirectoryRecursive(srcDir, dstDir);
            }

            if (!explicitSource)
                TryClearLegacyDataSourceValue();
        }
        catch
        {
            // Non-destructive best-effort migration; startup must continue safely
        }
    }

    private static IEnumerable<string> ResolveLegacyMigrationSourceDirectories()
    {
        var list = new List<string>(6);
        AddIfNotEmpty(list, TryReadRegistryString(Registry.CurrentUser, AppStateRegistryKey, LegacyDataSourceValueName));
        AddIfNotEmpty(list, TryReadRegistryString(Registry.LocalMachine, AppStateRegistryKey, LegacyDataSourceValueName));
        AddIfNotEmpty(list, TryReadRegistryString(Registry.CurrentUser, AppStateRegistryKey, LastDataDirValueName));
        AddIfNotEmpty(list, TryReadRegistryString(Registry.CurrentUser, LegacyUninstallKey, "InstallLocation"));
        AddIfNotEmpty(list, TryReadRegistryString(Registry.CurrentUser, LegacyUninstallKey, "Inno Setup: App Path"));
        AddIfNotEmpty(list, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "502Clip"));
        AddIfNotEmpty(list, AppContext.BaseDirectory);
        return list;
    }

    private static void AddIfNotEmpty(List<string> list, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            list.Add(value!.Trim().TrimEnd('\\', '/'));
    }

    private static bool PathsEqual(string a, string b)
    {
        try
        {
            string fullA = Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullB = Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string? TryReadRegistryString(RegistryKey hive, string subKey, string valueName)
    {
        try
        {
            using var key = hive.OpenSubKey(subKey, writable: false);
            return key?.GetValue(valueName) as string;
        }
        catch
        {
            return null;
        }
    }

    private static void TryRecordLastDataDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(AppStateRegistryKey, writable: true);
            key?.SetValue(LastDataDirValueName, dir!.Trim(), RegistryValueKind.String);
        }
        catch { }
    }

    private static void TryClearLegacyDataSourceValue()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppStateRegistryKey, writable: true);
            key?.DeleteValue(LegacyDataSourceValueName, throwOnMissingValue: false);
        }
        catch { }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            string dst = Path.Combine(targetDir, Path.GetFileName(file));
            if (!File.Exists(dst))
                File.Copy(file, dst, overwrite: false);
        }
        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryRecursive(subDir, Path.Combine(targetDir, Path.GetFileName(subDir)));
        }
    }
}
