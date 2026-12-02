using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// Single Source of Truth for external windows pinned Always-On-Top by 502Clip.
/// </summary>
public sealed class WindowPinService
{
    private readonly IWindowTopmostPlatform _platform;
    private readonly object _sync = new();
    private readonly Dictionary<nint, PinnedWindowInfo> _pinned = new();

    public event EventHandler? PinnedWindowsChanged;

    public WindowPinService(IWindowTopmostPlatform platform)
    {
        _platform = platform;
    }

    public IReadOnlyList<PinnedWindowInfo> GetPinnedWindows()
    {
        lock (_sync)
        {
            return _pinned.Values
                .OrderByDescending(w => w.PinnedAtUtc)
                .ToList();
        }
    }

    public bool IsPinned(nint hwnd)
    {
        lock (_sync)
        {
            return _pinned.ContainsKey(hwnd);
        }
    }

    public (WindowPinResult Result, PinnedWindowInfo? Info) TogglePin(nint targetHwnd, nint ownHwnd)
    {
        if (targetHwnd == 0 || targetHwnd == ownHwnd || !_platform.IsValidWindow(targetHwnd) || _platform.IsIgnoredShellWindow(targetHwnd))
            return (WindowPinResult.InvalidTarget, null);

        PinnedWindowInfo? existing;
        lock (_sync)
        {
            _pinned.TryGetValue(targetHwnd, out existing);
        }

        if (existing is not null)
        {
            _platform.SetTopmost(targetHwnd, topmost: false);
            lock (_sync)
            {
                _pinned.Remove(targetHwnd);
            }
            PinnedWindowsChanged?.Invoke(this, EventArgs.Empty);
            return (WindowPinResult.Unpinned, existing);
        }

        if (!_platform.SetTopmost(targetHwnd, topmost: true))
            return (WindowPinResult.AccessDenied, null);

        // Keep 502Clip independently floating above the newly pinned window
        if (ownHwnd != 0)
            _platform.RaiseTopmost(ownHwnd);

        var title = _platform.GetWindowTitle(targetHwnd);
        var proc = _platform.GetProcessName(targetHwnd);
        var displayTitle = string.IsNullOrWhiteSpace(title) ? proc : title;

        var info = new PinnedWindowInfo(
            Handle: targetHwnd,
            Title: displayTitle,
            ProcessName: proc,
            PinnedAtUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        lock (_sync)
        {
            _pinned[targetHwnd] = info;
        }

        PinnedWindowsChanged?.Invoke(this, EventArgs.Empty);
        return (WindowPinResult.Pinned, info);
    }

    public bool Unpin(nint targetHwnd)
    {
        bool removed;
        lock (_sync)
        {
            removed = _pinned.Remove(targetHwnd);
        }

        if (targetHwnd != 0 && _platform.IsValidWindow(targetHwnd))
            _platform.SetTopmost(targetHwnd, topmost: false);

        if (removed)
            PinnedWindowsChanged?.Invoke(this, EventArgs.Empty);

        return removed;
    }

    public void UnpinAll()
    {
        List<nint> handles;
        lock (_sync)
        {
            handles = _pinned.Keys.ToList();
            _pinned.Clear();
        }

        foreach (var hwnd in handles)
        {
            if (_platform.IsValidWindow(hwnd))
                _platform.SetTopmost(hwnd, topmost: false);
        }

        if (handles.Count > 0)
            PinnedWindowsChanged?.Invoke(this, EventArgs.Empty);
    }

    public int PruneClosedWindows()
    {
        List<nint> dead;
        lock (_sync)
        {
            dead = _pinned.Keys.Where(h => !_platform.IsValidWindow(h)).ToList();
            foreach (var h in dead)
                _pinned.Remove(h);
        }

        if (dead.Count > 0)
            PinnedWindowsChanged?.Invoke(this, EventArgs.Empty);

        return dead.Count;
    }

    public string GetDisplayLabel(nint hwnd)
    {
        var title = _platform.GetWindowTitle(hwnd);
        if (!string.IsNullOrWhiteSpace(title))
            return title.Length > 24 ? title[..24] + "…" : title;
        return _platform.GetProcessName(hwnd);
    }
}
