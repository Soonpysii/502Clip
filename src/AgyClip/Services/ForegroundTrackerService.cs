using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;

namespace AgyClip.Services;

public sealed class ForegroundWindowState
{
    public AppProfile App { get; }
    public IntPtr Hwnd { get; }
    public bool IsFullScreen { get; }

    public ForegroundWindowState(AppProfile app, IntPtr hwnd, bool isFullScreen)
    {
        App = app;
        Hwnd = hwnd;
        IsFullScreen = isFullScreen;
    }
}

public sealed class ForegroundTrackerService : IDisposable
{
    private readonly IClipLibraryService _library;
    private readonly IAppSettingsStore _settingsStore;
    private readonly int _ownProcessId;
    private readonly HashSet<string> _persistedApps = new(StringComparer.OrdinalIgnoreCase);

    private IntPtr _hookHandle;
    private Win32WindowHook.WinEventDelegate? _hookDelegate;

    // Scoped (pid, tid) location-change hook for ONLY the single active foreground window (0% idle CPU)
    private IntPtr _locationHookHandle;
    private Win32WindowHook.WinEventDelegate? _locationHookDelegate;
    private IntPtr _trackedRootHwnd;
    private uint _trackedPid;
    private uint _trackedTid;

    public AppProfile? CurrentApp { get; private set; }
    public IntPtr LastForegroundHwnd { get; private set; }
    public bool IsCurrentWindowFullScreen { get; private set; }

    public event EventHandler<AppProfile>? ActiveAppChanged;
    public event EventHandler<ForegroundWindowState>? ForegroundStateChanged;

    public ForegroundTrackerService(IClipLibraryService library, IAppSettingsStore settingsStore)
    {
        _library = library;
        _settingsStore = settingsStore;
        _ownProcessId = Net48Compat.CurrentProcessId;
        _settingsStore.SettingsChanged += OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        if (CurrentApp is not null)
        {
            CurrentApp.ProfileKey = settings.ResolveProfileKey(CurrentApp.AppKey);
        }
    }

    public void Start()
    {
        if (_hookHandle != IntPtr.Zero) return;

        _hookDelegate = OnWinEvent;
        _locationHookDelegate = OnLocationWinEvent;
        _hookHandle = Win32WindowHook.SetWinEventHook(
            Win32WindowHook.EVENT_SYSTEM_FOREGROUND,
            Win32WindowHook.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _hookDelegate,
            0,
            0,
            Win32WindowHook.WINEVENT_OUTOFCONTEXT | Win32WindowHook.WINEVENT_SKIPOWNPROCESS);

        var fg = Win32WindowHook.GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            HandleForegroundWindow(fg);
        }
    }

    public bool IsForegroundWindowCurrentlyFullScreen()
    {
        if (LastForegroundHwnd == IntPtr.Zero || CurrentApp is null)
            return false;

        if (_settingsStore.Current.IsFullscreenPlacementExcluded(CurrentApp.AppKey))
            return false;

        var liveFg = Win32WindowHook.GetForegroundWindow();
        if (liveFg == IntPtr.Zero)
            return false;

        var liveRoot = Win32WindowHook.GetRootWindow(liveFg);
        var trackedRoot = Win32WindowHook.GetRootWindow(LastForegroundHwnd);
        if (trackedRoot == IntPtr.Zero)
            return false;

        if (liveRoot != trackedRoot)
        {
            Win32WindowHook.GetWindowThreadProcessId(liveRoot, out uint livePid);
            if (livePid != (uint)_ownProcessId)
                return false;
        }

        return Win32WindowHook.IsWindowFullScreenOrMaximized(trackedRoot);
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (hwnd == IntPtr.Zero) return;
        HandleForegroundWindow(hwnd);
    }

    private void OnLocationWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (hwnd == IntPtr.Zero || hwnd != _trackedRootHwnd || idObject != Win32WindowHook.OBJID_WINDOW || idChild != 0)
            return;

        var app = CurrentApp;
        if (app is null) return;

        bool nowFull = Win32WindowHook.IsWindowFullScreenOrMaximized(hwnd);
        if (nowFull == IsCurrentWindowFullScreen)
            return;

        IsCurrentWindowFullScreen = nowFull;
        ForegroundStateChanged?.Invoke(this, new ForegroundWindowState(app, hwnd, nowFull));
    }

    private void HandleForegroundWindow(IntPtr hwnd)
    {
        if (Win32WindowHook.IsIgnoredSystemShellWindow(hwnd))
            return;

        var resolved = Win32WindowHook.ResolveAppFromWindow(hwnd, _ownProcessId);
        if (resolved is null)
            return;

        var settings = _settingsStore.Current;
        if (settings.IsProcessIgnored(resolved.AppKey) || AppSettings.IsSystemShellExcluded(resolved.AppKey))
            return;

        var rootHwnd = Win32WindowHook.GetRootWindow(hwnd);
        bool isFull = Win32WindowHook.IsWindowFullScreenOrMaximized(rootHwnd);

        LastForegroundHwnd = hwnd;
        resolved.ProfileKey = settings.ResolveProfileKey(resolved.AppKey);

        bool appChanged = CurrentApp is null ||
                          !string.Equals(CurrentApp.AppKey, resolved.AppKey, StringComparison.OrdinalIgnoreCase) ||
                          !string.Equals(CurrentApp.ProfileKey, resolved.ProfileKey, StringComparison.OrdinalIgnoreCase);
        bool fullChanged = isFull != IsCurrentWindowFullScreen;

        CurrentApp = resolved;
        IsCurrentWindowFullScreen = isFull;
        UpdateScopedLocationHook(rootHwnd);

        // Avoid redundant SQLite disk writes on every focus switch for already-recorded apps
        if (appChanged && _persistedApps.Add(resolved.AppKey))
        {
            try
            {
                _library.UpsertApp(resolved);
            }
            catch (Exception ex)
            {
                AppLogger.LogError("ForegroundTrackerService.UpsertApp", ex);
            }
        }

        if (appChanged)
        {
            ActiveAppChanged?.Invoke(this, resolved);
        }

        if (appChanged || fullChanged)
        {
            ForegroundStateChanged?.Invoke(this, new ForegroundWindowState(resolved, rootHwnd, isFull));
        }
    }

    private void UpdateScopedLocationHook(IntPtr rootHwnd)
    {
        _trackedRootHwnd = rootHwnd;
        if (rootHwnd == IntPtr.Zero || _locationHookDelegate is null)
        {
            ReleaseLocationHook();
            return;
        }

        uint tid = Win32WindowHook.GetWindowThreadProcessId(rootHwnd, out uint pid);
        if (pid == 0 || tid == 0)
        {
            ReleaseLocationHook();
            return;
        }

        if (_locationHookHandle != IntPtr.Zero && pid == _trackedPid && tid == _trackedTid)
            return;

        ReleaseLocationHook();
        _trackedPid = pid;
        _trackedTid = tid;
        _locationHookHandle = Win32WindowHook.SetWinEventHook(
            Win32WindowHook.EVENT_OBJECT_LOCATIONCHANGE,
            Win32WindowHook.EVENT_OBJECT_LOCATIONCHANGE,
            IntPtr.Zero,
            _locationHookDelegate,
            pid,
            tid,
            Win32WindowHook.WINEVENT_OUTOFCONTEXT | Win32WindowHook.WINEVENT_SKIPOWNPROCESS);
    }

    private void ReleaseLocationHook()
    {
        if (_locationHookHandle != IntPtr.Zero)
        {
            Win32WindowHook.UnhookWinEvent(_locationHookHandle);
            _locationHookHandle = IntPtr.Zero;
        }
        _trackedPid = 0;
        _trackedTid = 0;
    }

    public void Dispose()
    {
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        ReleaseLocationHook();
        if (_hookHandle != IntPtr.Zero)
        {
            Win32WindowHook.UnhookWinEvent(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
        _hookDelegate = null;
        _locationHookDelegate = null;
    }
}
