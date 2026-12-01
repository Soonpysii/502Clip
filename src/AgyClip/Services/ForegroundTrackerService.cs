using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Storage;

namespace AgyClip.Services;

public sealed class ForegroundTrackerService : IDisposable
{
    private readonly SqliteClipRepository _repository;
    private readonly int _ownProcessId;
    private AppSettings _settings;

    private IntPtr _hookHandle;
    // Keep delegate alive so GC cannot collect callback passed to Win32
    private Win32WindowHook.WinEventDelegate? _hookDelegate;

    public AppProfile? CurrentApp { get; private set; }
    public event EventHandler<AppProfile>? ActiveAppChanged;

    public ForegroundTrackerService(SqliteClipRepository repository, AppSettings settings)
    {
        _repository = repository;
        _settings = settings;
        _ownProcessId = Environment.ProcessId;
    }

    public void UpdateSettings(AppSettings settings)
    {
        _settings = settings;
        if (CurrentApp is not null)
        {
            CurrentApp.ProfileKey = _settings.ResolveProfileKey(CurrentApp.AppKey);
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

        // Seed with current foreground window immediately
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

        resolved.ProfileKey = _settings.ResolveProfileKey(resolved.AppKey);

        bool changed = CurrentApp is null ||
                       !string.Equals(CurrentApp.AppKey, resolved.AppKey, StringComparison.OrdinalIgnoreCase) ||
                       !string.Equals(CurrentApp.ProfileKey, resolved.ProfileKey, StringComparison.OrdinalIgnoreCase);

        CurrentApp = resolved;

        try
        {
            _repository.UpsertApp(resolved);
        }
        catch
        {
            // Avoid crashing hook callback on transient IO error
        }

        if (changed)
        {
            ActiveAppChanged?.Invoke(this, resolved);
        }
    }

    public void Dispose()
    {
        if (_hookHandle != IntPtr.Zero)
        {
            Win32WindowHook.UnhookWinEvent(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
        _hookDelegate = null;
    }
}
