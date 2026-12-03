using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;

namespace AgyClip.Services;

public sealed class ForegroundTrackerService : IDisposable
{
    private readonly IClipLibraryService _library;
    private readonly IAppSettingsStore _settingsStore;
    private readonly int _ownProcessId;
    private readonly HashSet<string> _persistedApps = new(StringComparer.OrdinalIgnoreCase);

    private IntPtr _hookHandle;
    private Win32WindowHook.WinEventDelegate? _hookDelegate;

    public AppProfile? CurrentApp { get; private set; }
    public IntPtr LastForegroundHwnd { get; private set; }
    public event EventHandler<AppProfile>? ActiveAppChanged;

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

    private void HandleForegroundWindow(IntPtr hwnd)
    {
        if (Win32WindowHook.IsIgnoredSystemShellWindow(hwnd))
            return;

        var resolved = Win32WindowHook.ResolveAppFromWindow(hwnd, _ownProcessId);
        if (resolved is null)
            return;

        LastForegroundHwnd = hwnd;
        resolved.ProfileKey = _settingsStore.Current.ResolveProfileKey(resolved.AppKey);

        bool changed = CurrentApp is null ||
                       !string.Equals(CurrentApp.AppKey, resolved.AppKey, StringComparison.OrdinalIgnoreCase) ||
                       !string.Equals(CurrentApp.ProfileKey, resolved.ProfileKey, StringComparison.OrdinalIgnoreCase);

        CurrentApp = resolved;

        // Avoid redundant SQLite disk writes on every focus switch for already-recorded apps
        if (changed && _persistedApps.Add(resolved.AppKey))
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

        if (changed)
        {
            ActiveAppChanged?.Invoke(this, resolved);
        }
    }

    public void Dispose()
    {
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        if (_hookHandle != IntPtr.Zero)
        {
            Win32WindowHook.UnhookWinEvent(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
        _hookDelegate = null;
    }
}
