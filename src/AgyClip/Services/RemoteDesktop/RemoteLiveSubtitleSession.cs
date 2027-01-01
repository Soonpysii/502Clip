using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;

namespace AgyClip.Services.RemoteDesktop;

/// <summary>
/// Per-endpoint local microphone + TinyASR streaming pipeline.
/// Creates, drains, and disposes WASAPI COM objects on a single dedicated BelowNormal MTA thread,
/// assigns strictly monotonic utterance IDs across mic restarts and typed messages,
/// throttles partial updates to 120 ms, and detects unplugged microphones cleanly.
/// </summary>
public sealed class RemoteLiveSubtitleSession : IDisposable
{
    private const int ChunkSamples = 1600; // 100 ms @ 16 kHz
    private const int PartialThrottleMs = 120;

    private readonly RemoteSubtitleSpeakerRole _role;
    private readonly Func<string> _getSpeakerName;
    private readonly Func<bool> _getLowCpuMode;
    private readonly Action<RemoteLiveSubtitlePayload> _onEmitSubtitle;
    private readonly Func<ILocalAsrEngine> _engineFactory;
    private readonly object _lifecycleLock = new();

    private CancellationTokenSource? _workerCts;
    private Thread? _workerThread;
    private long _sequence;
    private readonly SubtitleUtteranceSequencer _utteranceSequencer = new();
    private volatile bool _isMicRunning;
    private volatile bool _isMuted;
    private volatile string? _pendingContextHint;
    private bool _disposed;

    public bool IsMicRunning => _isMicRunning;
    public bool IsMuted
    {
        get => _isMuted;
        set => _isMuted = value;
    }

    public event EventHandler<bool>? MicStateChanged;
    public event EventHandler<string>? StatusHint;

    public RemoteLiveSubtitleSession(
        RemoteSubtitleSpeakerRole role,
        Func<string> getSpeakerName,
        Func<bool> getLowCpuMode,
        Action<RemoteLiveSubtitlePayload> onEmitSubtitle,
        Func<ILocalAsrEngine>? engineFactory = null)
    {
        _role = role;
        _getSpeakerName = getSpeakerName;
        _getLowCpuMode = getLowCpuMode;
        _onEmitSubtitle = onEmitSubtitle;
        _engineFactory = engineFactory ?? (() => new TinyAsrEngine());
    }

    public void SetContextHint(string? title) => _pendingContextHint = title;

    public Task<(bool Started, string? ErrorCode)> StartMicAsync() => Task.Run(StartMic);

    public (bool Started, string? ErrorCode) StartMic()
    {
        TaskCompletionSource<(bool Started, string? ErrorCode)> startupTcs;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return (false, "Disposed");
            if (_isMicRunning)
                return (true, null);

            startupTcs = new TaskCompletionSource<(bool, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _workerCts = new CancellationTokenSource();
            var ct = _workerCts.Token;
            _isMuted = false;

            var thread = new Thread(() => WorkerEntry(ct, startupTcs))
            {
                IsBackground = true,
                Name = "502Clip-LiveSubtitle",
                Priority = ThreadPriority.BelowNormal
            };
            thread.SetApartmentState(ApartmentState.MTA);
            _workerThread = thread;
            thread.Start();
        }

        var result = startupTcs.Task.GetAwaiter().GetResult();
        if (!result.Started)
        {
            lock (_lifecycleLock)
            {
                _isMicRunning = false;
                _workerCts?.Dispose();
                _workerCts = null;
                _workerThread = null;
            }
            if (!string.IsNullOrEmpty(result.ErrorCode))
                StatusHint?.Invoke(this, result.ErrorCode!);
            return result;
        }

        MicStateChanged?.Invoke(this, true);
        return (true, null);
    }

    public void StopMic()
    {
        CancellationTokenSource? cts;
        Thread? thread;
        bool wasRunning;

        lock (_lifecycleLock)
        {
            wasRunning = _isMicRunning || _workerThread is not null;
            if (!wasRunning)
                return;
            _isMicRunning = false;
            cts = _workerCts;
            thread = _workerThread;
            _workerCts = null;
            _workerThread = null;
        }

        try { cts?.Cancel(); } catch { }
        try
        {
            if (thread is not null && !ReferenceEquals(thread, Thread.CurrentThread))
                thread.Join(1500);
        }
        catch { }
        try { cts?.Dispose(); } catch { }
        MicStateChanged?.Invoke(this, false);
    }

    public RemoteLiveSubtitlePayload? SendTypedSubtitle(string text)
    {
        if (_disposed) return null;
        string clean = (text ?? string.Empty).Trim();
        if (clean.Length == 0) return null;
        if (clean.Length > 240)
            clean = clean.Substring(0, 240);

        var payload = new RemoteLiveSubtitlePayload
        {
            SpeakerRole = _role,
            SpeakerName = SafeSpeakerName(),
            UtteranceId = _utteranceSequencer.NextTypedUtteranceId(),
            Text = clean,
            IsFinal = true,
            IsTyped = true,
            Sequence = Interlocked.Increment(ref _sequence)
        };
        _onEmitSubtitle(payload);
        return payload;
    }

    private void WorkerEntry(CancellationToken ct, TaskCompletionSource<(bool Started, string? ErrorCode)> startupTcs)
    {
        WasapiMic16kCapturer? mic = null;
        ILocalAsrEngine? engine = null;
        ILocalAsrSession? session = null;
        bool unexpectedStop = false;
        string? unexpectedHint = null;

        try
        {
            mic = WasapiMic16kCapturer.TryCreate();
            if (mic is null)
            {
                startupTcs.TrySetResult((false, "NoMicrophone"));
                return;
            }

            engine = _engineFactory();
            session = engine.CreateSession("zh-Hans", _getLowCpuMode(), out string? error);
            if (session is null)
            {
                string code = string.IsNullOrWhiteSpace(error) ? "EngineError" : error!;
                startupTcs.TrySetResult((false, code));
                return;
            }

            string? ctx = _pendingContextHint;
            if (!string.IsNullOrWhiteSpace(ctx))
                session.SetContextHint(ctx);

            _isMicRunning = true;
            startupTcs.TrySetResult((true, null));

            var pending = new List<float>(ChunkSamples * 4);
            var chunk = new float[ChunkSamples];
            long lastPartialEmitMs = 0;
            string lastEmittedPartial = string.Empty;
            long lastEmittedPartialUttId = -1;
            long lastLocalUttId = -1;
            long mappedUttId = 0;
            string? appliedContext = ctx;

            while (!ct.IsCancellationRequested)
            {
                string? desiredCtx = _pendingContextHint;
                if (!string.Equals(desiredCtx, appliedContext, StringComparison.Ordinal))
                {
                    appliedContext = desiredCtx;
                    session.SetContextHint(desiredCtx);
                }

                if (_isMuted)
                {
                    mic.DiscardBuffered();
                    pending.Clear();
                    Thread.Sleep(50);
                    continue;
                }

                mic.DrainMono16k(pending);
                if (mic.IsDeviceInvalidated)
                {
                    unexpectedStop = true;
                    unexpectedHint = "NoMicrophone";
                    break;
                }

                if (pending.Count < ChunkSamples)
                {
                    Thread.Sleep(35);
                    continue;
                }

                while (!ct.IsCancellationRequested && pending.Count >= ChunkSamples)
                {
                    pending.CopyTo(0, chunk, 0, ChunkSamples);
                    pending.RemoveRange(0, ChunkSamples);

                    var events = session.PushAudio(chunk, ChunkSamples);
                    EmitEvents(events, ref lastLocalUttId, ref mappedUttId, ref lastPartialEmitMs, ref lastEmittedPartial, ref lastEmittedPartialUttId);
                }
            }

            if (!unexpectedStop && pending.Count > 0)
            {
                var tail = pending.ToArray();
                var tailEvents = session.PushAudio(tail, tail.Length);
                EmitEvents(tailEvents, ref lastLocalUttId, ref mappedUttId, ref lastPartialEmitMs, ref lastEmittedPartial, ref lastEmittedPartialUttId);
            }

            var finalEvents = session.Finish();
            EmitEvents(finalEvents, ref lastLocalUttId, ref mappedUttId, ref lastPartialEmitMs, ref lastEmittedPartial, ref lastEmittedPartialUttId);
        }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteLiveSubtitleSession.WorkerEntry", ex);
            if (!startupTcs.TrySetResult((false, "EngineError")))
            {
                unexpectedStop = true;
                unexpectedHint = "EngineError";
            }
        }
        finally
        {
            try { session?.Dispose(); } catch { }
            try { engine?.Dispose(); } catch { }
            try { mic?.Dispose(); } catch { }

            if (unexpectedStop)
            {
                lock (_lifecycleLock)
                {
                    if (ReferenceEquals(_workerThread, Thread.CurrentThread))
                    {
                        _isMicRunning = false;
                        _workerThread = null;
                        _workerCts?.Dispose();
                        _workerCts = null;
                    }
                }
                MicStateChanged?.Invoke(this, false);
                if (!string.IsNullOrEmpty(unexpectedHint))
                    StatusHint?.Invoke(this, unexpectedHint!);
            }
        }
    }

    private void EmitEvents(
        List<LocalAsrRecognitionEvent> events,
        ref long lastLocalUttId,
        ref long mappedUttId,
        ref long lastPartialEmitMs,
        ref string lastEmittedPartial,
        ref long lastEmittedPartialUttId)
    {
        if (events.Count == 0) return;

        long nowMs = Net48Compat.TickCount64;
        for (int i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            string clean = (ev.Text ?? string.Empty).Trim();
            if (clean.Length == 0) continue;

            mappedUttId = _utteranceSequencer.MapVoiceUtteranceId(ev.UtteranceId, ref lastLocalUttId, mappedUttId);

            if (ev.IsFinal)
            {
                lastEmittedPartial = string.Empty;
                lastEmittedPartialUttId = -1;
                lastPartialEmitMs = nowMs;
                _onEmitSubtitle(new RemoteLiveSubtitlePayload
                {
                    SpeakerRole = _role,
                    SpeakerName = SafeSpeakerName(),
                    UtteranceId = mappedUttId,
                    Text = clean,
                    IsFinal = true,
                    IsTyped = false,
                    Sequence = Interlocked.Increment(ref _sequence)
                });
            }
            else
            {
                if (mappedUttId == lastEmittedPartialUttId &&
                    string.Equals(clean, lastEmittedPartial, StringComparison.Ordinal))
                {
                    continue;
                }
                if (nowMs - lastPartialEmitMs < PartialThrottleMs)
                    continue;

                lastEmittedPartial = clean;
                lastEmittedPartialUttId = mappedUttId;
                lastPartialEmitMs = nowMs;
                _onEmitSubtitle(new RemoteLiveSubtitlePayload
                {
                    SpeakerRole = _role,
                    SpeakerName = SafeSpeakerName(),
                    UtteranceId = mappedUttId,
                    Text = clean,
                    IsFinal = false,
                    IsTyped = false,
                    Sequence = Interlocked.Increment(ref _sequence)
                });
            }
        }
    }

    private string SafeSpeakerName()
    {
        try { return (_getSpeakerName() ?? string.Empty).Trim(); }
        catch { return string.Empty; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopMic();
    }
}

/// <summary>
/// Thread-safe monotonic UtteranceId allocator shared across voice mic restarts and typed quick-subtitles,
/// ensuring downstream RemoteSubtitleTrackState never drops a valid update as stale.
/// </summary>
public sealed class SubtitleUtteranceSequencer
{
    private long _counter;

    public long NextTypedUtteranceId() => Interlocked.Increment(ref _counter);

    public long MapVoiceUtteranceId(long localUtteranceId, ref long lastLocalUtteranceId, long currentMappedId)
    {
        long latest = Interlocked.Read(ref _counter);
        if (localUtteranceId != lastLocalUtteranceId || currentMappedId < latest || currentMappedId <= 0)
        {
            lastLocalUtteranceId = localUtteranceId;
            return Interlocked.Increment(ref _counter);
        }
        return currentMappedId;
    }
}
