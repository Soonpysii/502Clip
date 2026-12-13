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
    private bool _isEnabled;
    private bool _disposed;

    public bool IsEnabled => _isEnabled;

    public event EventHandler<bool>? StateChanged;

    public KeepAwakeService(IExecutionStateProvider? provider = null)
    {
        _provider = provider ?? new Win32ExecutionStateProvider();
    }

    public bool Toggle() => SetEnabled(!_isEnabled);

    public bool SetEnabled(bool enabled)
    {
        if (_disposed)
            return false;

        if (_isEnabled == enabled)
            return _isEnabled;

        if (enabled)
        {
            if (!_provider.SetKeepAwake(true))
                return false;
            _isEnabled = true;
        }
        else
        {
            _provider.SetKeepAwake(false);
            _isEnabled = false;
        }

        StateChanged?.Invoke(this, _isEnabled);
        return _isEnabled;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_isEnabled)
        {
            _isEnabled = false;
            try { _provider.SetKeepAwake(false); } catch { }
        }
    }
}
