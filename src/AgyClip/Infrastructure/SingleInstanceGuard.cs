namespace AgyClip.Infrastructure;

/// <summary>
/// Ensures only a single AgyClip instance runs per user session and wakes the running instance on relaunch.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = "Local\\AgyClip_SingleInstance_Mutex_v1";
    private const string WakeEventName = "Local\\AgyClip_ShowWindow_Event_v1";

    private Mutex? _mutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _cts;
    private bool _ownsMutex;

    public bool TryAcquire(Action onWakeSignal)
    {
        _mutex = new Mutex(true, MutexName, out bool isNew);
        if (!isNew)
        {
            SignalExistingInstance();
            return false;
        }

        _ownsMutex = true;
        _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
        _cts = new CancellationTokenSource();

        var token = _cts.Token;
        var listener = new Thread(() =>
        {
            var handles = new[] { _wakeEvent, token.WaitHandle };
            while (!token.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(handles);
                if (signaled == 0)
                {
                    onWakeSignal();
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
        listener.Start();
        return true;
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using var evt = EventWaitHandle.OpenExisting(WakeEventName);
            evt.Set();
        }
        catch
        {
            // Running instance may still be starting up
        }
    }

    public void Dispose()
    {
        try
        {
            _cts?.Cancel();
            _wakeEvent?.Dispose();
            if (_ownsMutex)
            {
                _mutex?.ReleaseMutex();
                _ownsMutex = false;
            }
            _mutex?.Dispose();
        }
        catch
        {
            // Best-effort cleanup on shutdown
        }
    }
}
