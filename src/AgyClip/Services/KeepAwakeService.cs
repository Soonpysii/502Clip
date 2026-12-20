using AgyClip.Native;

namespace AgyClip.Services;

/// <summary>
/// Session-only Prevent Sleep (Keep Awake) coordinator.
/// Strictly in-memory: never persisted to settings.json or SQLite, automatically disabled on restart,
/// and releases the OS execution-state lock cleanly on Dispose().
/// </summary>
public sealed class KeepAwakeService : IDisposable
{
    private readonly IExecutionStateProvider _provider;
    private readonly object _sync = new();
    private bool _manualEnabled;
    private bool _transferHoldEnabled;
    private bool _osLockActive;
    private bool _disposed;

    public bool IsEnabled { get { lock (_sync) return _manualEnabled; } }
    public bool IsOsKeepAwakeActive { get { lock (_sync) return _osLockActive; } }

    public event EventHandler<bool>? StateChanged;

    public KeepAwakeService(IExecutionStateProvider? provider = null)
    {
        _provider = provider ?? new Win32ExecutionStateProvider();
    }

    public bool Toggle() => SetEnabled(!IsEnabled);

    public bool SetEnabled(bool enabled)
    {
        bool changed;
        bool stateSnapshot;
        lock (_sync)
        {
            if (_disposed)
                return false;

            if (_manualEnabled == enabled)
                return _manualEnabled;

            if (enabled && !_osLockActive)
            {
                if (!_provider.SetKeepAwake(true))
                    return false;
                _osLockActive = true;
            }

            _manualEnabled = enabled;
            SyncOsStateLocked();
            changed = true;
            stateSnapshot = _manualEnabled;
        }

        if (changed)
            StateChanged?.Invoke(this, stateSnapshot);
        return stateSnapshot;
    }

    public void SetTransferHold(bool active)
    {
        lock (_sync)
        {
            if (_disposed || _transferHoldEnabled == active)
                return;

            _transferHoldEnabled = active;
            SyncOsStateLocked();
        }
    }

    private void SyncOsStateLocked()
    {
        bool wantLock = _manualEnabled || _transferHoldEnabled;
        if (wantLock == _osLockActive)
            return;

        if (wantLock)
        {
            if (_provider.SetKeepAwake(true))
                _osLockActive = true;
        }
        else
        {
            try { _provider.SetKeepAwake(false); } catch { }
            _osLockActive = false;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            _manualEnabled = false;
            _transferHoldEnabled = false;
            if (_osLockActive)
            {
                _osLockActive = false;
                try { _provider.SetKeepAwake(false); } catch { }
            }
        }
    }
}
