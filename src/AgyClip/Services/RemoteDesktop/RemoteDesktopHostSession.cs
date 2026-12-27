using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;

namespace AgyClip.Services.RemoteDesktop;

/// <summary>
/// Active Host-side LAN remote desktop session.
/// Runs the zero-copy GPU capture -> D3D11 VideoProcessor -> HW H.264 pipeline with timeBeginPeriod(1),
/// dedicated async media sender, prioritized FIFO control sender (so file chunks never block cursor/sync),
/// guaranteed Frame-0 keyframe delivery, and crash-free ordered teardown.
/// </summary>
public sealed class RemoteDesktopHostSession : IDisposable
{
    private const int HeartbeatTimeoutMs = 10_000;
    private const int MaxInFlightFrames = 6;

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeEndPeriod(uint uPeriod);

    private readonly Socket _controlSocket;
    private readonly RemoteCryptoChannel _controlChannel;
    private readonly IRemoteInputInjector _injector;
    private readonly Func<List<RemoteDisplayInfo>> _displayEnumerator;
    private readonly Func<RemoteDisplayInfo, IRemoteScreenCapturer> _capturerFactory;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<bool> _sessionEndedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<RemoteCryptoChannel> _mediaReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _stateLock = new();

    // Prioritized FIFO control send queues (never use unordered Task.Run)
    private readonly ConcurrentQueue<(RemoteFrameType Type, byte[] Payload)> _highCtrlQueue = new();
    private readonly ConcurrentQueue<(RemoteFrameType Type, byte[] Payload)> _lowCtrlQueue = new();
    private readonly object _cursorMoveLock = new();
    private bool _hasPendingCursorMove;
    private byte[]? _pendingCursorMoveBytes;
    private readonly SemaphoreSlim _ctrlSendSignal = new(0);

    // Single-slot overlapping media mailbox so Capture+Encode overlaps Encrypt+TCP-Send
    private readonly object _mediaSlotLock = new();
    private (RemoteFrameType Type, byte[] Payload, uint Seq)? _pendingMediaFrame;
    private readonly AutoResetEvent _mediaSlotAvailable = new(true);
    private readonly SemaphoreSlim _mediaSendSignal = new(0);

    private Socket? _mediaSocket;
    private RemoteCryptoChannel? _mediaChannel;
    private Thread? _captureThread;
    private Task? _controlSendTask;
    private Task? _mediaSendTask;
    private List<RemoteDisplayInfo> _displays;
    private volatile int _selectedDisplayIndex;
    private volatile RemoteQualityPreset _qualityPreset;
    private volatile int _preferredBitrateMbps;
    private volatile int _targetFps = 60;
    private volatile bool _forceKeyFrameRequested = true;
    private volatile bool _displaySwitchRequested;
    private volatile bool _presetChangeRequested;
    private volatile bool _bitrateChangeRequested;
    private volatile bool _isForegroundElevated;
    private readonly RemoteClipboardFileReceiver _clipFileReceiver = new();
    private CancellationTokenSource? _clipFileSendCts;
    private readonly long[] _sentTimestampBySeq = new long[64];
    private readonly Stopwatch _sessionClock = Stopwatch.StartNew();
    private int _lastE2eMs;
    private int _sentVideoSeq;
    private int _lastAckedVideoSeq;
    private long _lastPeerActivityTickMs;
    private int _endedFlag;
    private int _finalizedFlag;
    private bool _disposed;

    public string SessionId { get; }
    public string MediaToken { get; }
    public string ViewerDeviceId { get; }
    public string ViewerName { get; }
    public string ViewerIp { get; }
    public RemoteAccessPermission Permission { get; private set; }
    public RemoteSessionKeys MediaKeys { get; }
    public Task SessionEndedTask => _sessionEndedTcs.Task;

    public event EventHandler<RemoteHostSessionInfo>? SessionInfoUpdated;
    public event EventHandler<RemoteClipboardPayload>? ClipboardReceived;
    public event EventHandler<RemoteClipboardFilesReadyEventArgs>? ClipboardFilesReceived;
    public event EventHandler<string>? Ended;

    public RemoteDesktopHostSession(
        string sessionId,
        string mediaToken,
        string viewerDeviceId,
        string viewerName,
        string viewerIp,
        RemoteAccessPermission permission,
        RemoteQualityPreset initialQuality,
        int initialBitrateMbps,
        Socket controlSocket,
        RemoteCryptoChannel controlChannel,
        RemoteSessionKeys mediaKeys,
        IRemoteInputInjector injector,
        List<RemoteDisplayInfo> initialDisplays,
        Func<List<RemoteDisplayInfo>>? displayEnumerator = null,
        Func<RemoteDisplayInfo, IRemoteScreenCapturer>? capturerFactory = null)
    {
        SessionId = sessionId;
        MediaToken = mediaToken;
        ViewerDeviceId = viewerDeviceId;
        ViewerName = viewerName;
        ViewerIp = viewerIp;
        Permission = permission;
        _qualityPreset = initialQuality;
        _preferredBitrateMbps = initialBitrateMbps;
        _controlSocket = controlSocket;
        _controlChannel = controlChannel;
        MediaKeys = mediaKeys;
        _injector = injector;
        _displays = initialDisplays.Count > 0 ? initialDisplays : RemoteDisplayEnumerator.EnumerateDisplays();
        _displayEnumerator = displayEnumerator ?? RemoteDisplayEnumerator.EnumerateDisplays;
        _capturerFactory = capturerFactory ?? CreateBestCapturer;
        _lastPeerActivityTickMs = Environment.TickCount;
    }

    public RemoteHostSessionInfo BuildInfo() => new()
    {
        SessionId = SessionId,
        ViewerDeviceId = ViewerDeviceId,
        ViewerName = ViewerName,
        ViewerIp = ViewerIp,
        Permission = Permission,
        IsForegroundElevated = _isForegroundElevated,
        IsHostProcessElevated = _injector.IsCurrentProcessElevated()
    };

    public RemoteDisplayTopologyPayload BuildTopologyPayload()
    {
        lock (_stateLock)
        {
            return new RemoteDisplayTopologyPayload
            {
                SelectedIndex = _selectedDisplayIndex,
                IsForegroundElevated = _isForegroundElevated,
                IsHostProcessElevated = _injector.IsCurrentProcessElevated(),
                Displays = _displays.ToList()
            };
        }
    }

    public bool AttachMediaChannel(Socket mediaSocket, RemoteCryptoChannel mediaChannel)
    {
        lock (_stateLock)
        {
            if (_disposed || _mediaChannel is not null) return false;
            _mediaSocket = mediaSocket;
            _mediaChannel = mediaChannel;
        }
        return _mediaReadyTcs.TrySetResult(mediaChannel);
    }

    public async Task RunAsync(CancellationToken serverCt)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, serverCt);
        var ct = linked.Token;
        using var ctrlCancelReg = AirDropFraming.BindSocketCancellation(_controlSocket, ct);

        try
        {
            var waitMedia = await Task.WhenAny(_mediaReadyTcs.Task, Task.Delay(10_000, ct)).ConfigureAwait(false);
            if (waitMedia != _mediaReadyTcs.Task)
            {
                Stop("MediaTimeout");
                return;
            }

            _controlSendTask = Task.Run(() => ControlSendLoopAsync(ct), ct);
            _mediaSendTask = Task.Run(() => MediaSendLoopAsync(_mediaChannel!, ct), ct);
            StartCaptureThread(ct);
            _ = Task.Run(() => WatchdogLoopAsync(ct), ct);

            while (!ct.IsCancellationRequested)
            {
                var frame = await _controlChannel.ReceiveAsync(ct).ConfigureAwait(false);
                if (frame is null) break;

                Interlocked.Exchange(ref _lastPeerActivityTickMs, Environment.TickCount);
                HandleControlFrame(frame.Value);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteDesktopHostSession.RunAsync", ex);
        }
        finally
        {
            FinalizeSession("Disconnected");
        }
    }

    public void SendClipboardUpdate(RemoteClipboardPayload payload)
    {
        if (_disposed || _cts.IsCancellationRequested) return;
        EnqueueHighControl(RemoteFrameType.ClipboardSync, RemoteWireProtocol.SerializeJson(payload));
    }

    public void SendClipboardFiles(IReadOnlyList<string> localPaths, Action<string>? onStatusHint = null)
    {
        if (_disposed || _cts.IsCancellationRequested || localPaths is null || localPaths.Count == 0)
            return;

        var oldCts = Interlocked.Exchange(ref _clipFileSendCts, new CancellationTokenSource());
        try { oldCts?.Cancel(); oldCts?.Dispose(); } catch { }
        var sendCts = _clipFileSendCts!;

        _ = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, sendCts.Token);
            try
            {
                var plan = RemoteClipboardFileTransfer.BuildBatchFromPaths(localPaths);
                if (plan.TooLarge)
                {
                    onStatusHint?.Invoke("TooLarge");
                    return;
                }
                if (plan.RootEntryNames.Count == 0)
                    return;
                if (plan.TotalBytes >= 5 * 1024 * 1024)
                    onStatusHint?.Invoke($"Syncing:{plan.RootEntryNames.Count}");

                await RemoteClipboardFileTransfer.SendBatchAsync(
                    EnqueueLowControlAsync,
                    plan,
                    linked.Token).ConfigureAwait(false);
            }
            catch { }
        });
    }

    public void Stop(string reasonCode = "HostEnded")
    {
        if (Interlocked.Exchange(ref _endedFlag, 1) != 0) return;

        try
        {
            byte[] json = RemoteWireProtocol.SerializeJson(new RemoteDisconnectPayload { ReasonCode = reasonCode });
            EnqueueHighControl(RemoteFrameType.Disconnect, json);
        }
        catch { }

        try { _cts.Cancel(); } catch { }
        try { _mediaSlotAvailable.Set(); } catch { }
        try { _ctrlSendSignal.Release(); } catch { }
        try { _mediaSendSignal.Release(); } catch { }
        try { _controlSocket.Close(); } catch { }
        try { _mediaSocket?.Close(); } catch { }
        _mediaReadyTcs.TrySetCanceled();
        FinalizeSession(reasonCode);
    }

    private void FinalizeSession(string reason)
    {
        if (Interlocked.Exchange(ref _finalizedFlag, 1) != 0) return;

        try { _cts.Cancel(); } catch { }
        try { _mediaSlotAvailable.Set(); } catch { }
        try { _ctrlSendSignal.Release(); } catch { }
        try { _mediaSendSignal.Release(); } catch { }
        try { _clipFileSendCts?.Cancel(); _clipFileSendCts?.Dispose(); _clipFileSendCts = null; } catch { }
        try { _injector.ReleaseAllInputs(); } catch { }

        // Wait for capture & sender threads BEFORE disposing channels or crypto primitives!
        try { _captureThread?.Join(1500); } catch { }
        _captureThread = null;
        WaitTaskSafe(_mediaSendTask, 1500);
        WaitTaskSafe(_controlSendTask, 1500);

        try { _clipFileReceiver.Dispose(); } catch { }
        try { _mediaSocket?.Close(); } catch { }
        try { _controlSocket.Close(); } catch { }
        try { _mediaChannel?.Dispose(); } catch { }
        try { _controlChannel.Dispose(); } catch { }

        if (_sessionEndedTcs.TrySetResult(true))
        {
            try { Ended?.Invoke(this, reason); } catch { }
        }
    }

    private static void WaitTaskSafe(Task? task, int timeoutMs)
    {
        if (task is null) return;
        try { task.Wait(timeoutMs); } catch { }
    }

    private void EnqueueHighControl(RemoteFrameType type, byte[] payload)
    {
        if (_cts.IsCancellationRequested) return;
        _highCtrlQueue.Enqueue((type, payload));
        try { _ctrlSendSignal.Release(); } catch { }
    }

    private void EnqueueCursorMove(byte[] payload)
    {
        if (_cts.IsCancellationRequested) return;
        lock (_cursorMoveLock)
        {
            _pendingCursorMoveBytes = payload;
            _hasPendingCursorMove = true;
        }
        try { _ctrlSendSignal.Release(); } catch { }
    }

    private Task EnqueueLowControlAsync(RemoteFrameType type, byte[] payload, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.CompletedTask;
        // Backpressure so huge file batches don't bloat memory while still yielding to high-priority control frames
        if (_lowCtrlQueue.Count > 32)
        {
            return WaitAndEnqueueLowAsync(type, payload, ct);
        }
        _lowCtrlQueue.Enqueue((type, payload));
        try { _ctrlSendSignal.Release(); } catch { }
        return Task.CompletedTask;
    }

    private async Task WaitAndEnqueueLowAsync(RemoteFrameType type, byte[] payload, CancellationToken ct)
    {
        while (_lowCtrlQueue.Count > 32 && !ct.IsCancellationRequested)
            await Task.Delay(5, ct).ConfigureAwait(false);
        if (!ct.IsCancellationRequested)
        {
            _lowCtrlQueue.Enqueue((type, payload));
            try { _ctrlSendSignal.Release(); } catch { }
        }
    }

    private async Task ControlSendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _ctrlSendSignal.WaitAsync(ct).ConfigureAwait(false);

                while (!ct.IsCancellationRequested)
                {
                    if (_highCtrlQueue.TryDequeue(out var high))
                    {
                        await _controlChannel.SendAsync(high.Type, high.Payload, ct).ConfigureAwait(false);
                        continue;
                    }

                    byte[]? cursorBytes = null;
                    lock (_cursorMoveLock)
                    {
                        if (_hasPendingCursorMove)
                        {
                            cursorBytes = _pendingCursorMoveBytes;
                            _pendingCursorMoveBytes = null;
                            _hasPendingCursorMove = false;
                        }
                    }
                    if (cursorBytes is not null)
                    {
                        await _controlChannel.SendAsync(RemoteFrameType.CursorMove, cursorBytes, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (_lowCtrlQueue.TryDequeue(out var low))
                    {
                        await _controlChannel.SendAsync(low.Type, low.Payload, ct).ConfigureAwait(false);
                        continue;
                    }

                    break;
                }
            }
        }
        catch { }
    }

    private void EnqueueMediaFrame(RemoteFrameType type, byte[] payload, uint seq, bool isKeyFrame, CancellationToken ct)
    {
        int waitMs = isKeyFrame ? 250 : 60;
        var sw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested)
        {
            lock (_mediaSlotLock)
            {
                if (_pendingMediaFrame is null)
                {
                    _pendingMediaFrame = (type, payload, seq);
                    try { _mediaSendSignal.Release(); } catch { }
                    return;
                }
            }

            if (sw.ElapsedMilliseconds >= waitMs)
                return;

            _mediaSlotAvailable.WaitOne(5);
        }
    }

    private async Task MediaSendLoopAsync(RemoteCryptoChannel media, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _mediaSendSignal.WaitAsync(ct).ConfigureAwait(false);
                while (!ct.IsCancellationRequested)
                {
                    (RemoteFrameType Type, byte[] Payload, uint Seq)? item;
                    lock (_mediaSlotLock)
                    {
                        item = _pendingMediaFrame;
                        _pendingMediaFrame = null;
                        _mediaSlotAvailable.Set();
                    }
                    if (item is null) break;

                    Volatile.Write(ref _sentTimestampBySeq[item.Value.Seq & 63], _sessionClock.ElapsedMilliseconds);
                    await media.SendAsync(item.Value.Type, item.Value.Payload, ct).ConfigureAwait(false);
                }
            }
        }
        catch { }
    }

    private void HandleControlFrame(RemoteDecryptedFrame frame)
    {
        switch (frame.Type)
        {
            case RemoteFrameType.MouseMove:
                if (Permission == RemoteAccessPermission.Control)
                {
                    var m = RemoteWireProtocol.DecodeMouseMove(frame.Payload, frame.Length);
                    var d = GetDisplaySafe(m.MonitorIndex);
                    if (d is not null) _injector.InjectMouseMove(d, m.NormX, m.NormY);
                }
                break;

            case RemoteFrameType.MouseButton:
                if (Permission == RemoteAccessPermission.Control)
                {
                    var m = RemoteWireProtocol.DecodeMouseButton(frame.Payload, frame.Length);
                    var d = GetDisplaySafe(m.MonitorIndex);
                    if (d is not null) _injector.InjectMouseButton(d, m.NormX, m.NormY, m.Button, m.IsDown);
                }
                break;

            case RemoteFrameType.MouseWheel:
                if (Permission == RemoteAccessPermission.Control)
                {
                    var m = RemoteWireProtocol.DecodeMouseWheel(frame.Payload, frame.Length);
                    var d = GetDisplaySafe(m.MonitorIndex);
                    if (d is not null) _injector.InjectMouseWheel(d, m.NormX, m.NormY, m.DeltaY, m.DeltaX);
                }
                break;

            case RemoteFrameType.KeyEvent:
                if (Permission == RemoteAccessPermission.Control)
                {
                    var k = RemoteWireProtocol.DecodeKeyEvent(frame.Payload, frame.Length);
                    _injector.InjectKey(k.VirtualKey, k.ScanCode, k.Flags);
                }
                break;

            case RemoteFrameType.ReleaseAllInputs:
                _injector.ReleaseAllInputs();
                break;

            case RemoteFrameType.SpecialShortcut:
                if (Permission == RemoteAccessPermission.Control && frame.Length >= 1)
                    _injector.InjectSpecialShortcut((RemoteSpecialShortcut)frame.Payload[0]);
                break;

            case RemoteFrameType.SwitchDisplay:
                if (frame.Length >= 1)
                {
                    int idx = frame.Payload[0];
                    lock (_stateLock)
                    {
                        _displays = _displayEnumerator();
                        if (idx >= 0 && idx < _displays.Count)
                            _selectedDisplayIndex = idx;
                    }
                    _displaySwitchRequested = true;
                    _forceKeyFrameRequested = true;
                    EnqueueTopology();
                }
                break;

            case RemoteFrameType.QualityConfig:
                var q = RemoteWireProtocol.DecodeQualityConfig(frame.Payload, frame.Length);
                bool presetChanged = _qualityPreset != q.Preset;
                _qualityPreset = q.Preset;
                _targetFps = Math.Max(15, Math.Min(60, q.TargetFps == 0 ? 60 : q.TargetFps));
                _preferredBitrateMbps = q.TargetBitrateMbps;
                _bitrateChangeRequested = true;
                if (presetChanged)
                {
                    _presetChangeRequested = true;
                    _forceKeyFrameRequested = true;
                }
                break;

            case RemoteFrameType.RequestKeyFrame:
                _forceKeyFrameRequested = true;
                break;

            case RemoteFrameType.VideoAck:
                var ack = RemoteWireProtocol.DecodeVideoAck(frame.Payload, frame.Length);
                int ackSeq = unchecked((int)ack.DecodedFrameSeq);
                int curAck = Volatile.Read(ref _lastAckedVideoSeq);
                if (ackSeq > curAck)
                    Interlocked.Exchange(ref _lastAckedVideoSeq, ackSeq);
                long sentAt = Volatile.Read(ref _sentTimestampBySeq[ackSeq & 63]);
                if (sentAt > 0)
                {
                    int sampleE2e = (int)Math.Max(0, Math.Min(2000, _sessionClock.ElapsedMilliseconds - sentAt));
                    int prevE2e = Volatile.Read(ref _lastE2eMs);
                    int smoothed = prevE2e <= 0 ? sampleE2e : (prevE2e * 3 + sampleE2e) / 4;
                    Volatile.Write(ref _lastE2eMs, smoothed);
                }
                break;

            case RemoteFrameType.Ping:
                long ts = RemoteWireProtocol.DecodePingPong(frame.Payload, frame.Length);
                EnqueueHighControl(RemoteFrameType.Pong, RemoteWireProtocol.EncodePingPong(ts));
                break;

            case RemoteFrameType.ClipboardSync:
                var clip = RemoteWireProtocol.DeserializeJson<RemoteClipboardPayload>(frame.Payload, frame.Length);
                if (clip is not null)
                    ClipboardReceived?.Invoke(this, clip);
                break;

            case RemoteFrameType.ClipboardFileStart:
                var startPayload = RemoteWireProtocol.DeserializeJson<RemoteClipboardFileBatchStartPayload>(frame.Payload, frame.Length);
                if (startPayload is not null)
                    _clipFileReceiver.HandleStart(startPayload);
                break;

            case RemoteFrameType.ClipboardFileChunk:
                var chunkMsg = RemoteWireProtocol.DecodeClipboardFileChunk(frame.Payload, frame.Length);
                _clipFileReceiver.HandleChunk(chunkMsg);
                break;

            case RemoteFrameType.ClipboardFileComplete:
                var completePayload = RemoteWireProtocol.DeserializeJson<RemoteClipboardFileBatchCompletePayload>(frame.Payload, frame.Length);
                if (completePayload is not null)
                {
                    var ready = _clipFileReceiver.HandleComplete(completePayload);
                    if (ready is not null)
                        ClipboardFilesReceived?.Invoke(this, ready);
                }
                break;

            case RemoteFrameType.Disconnect:
                Stop("ViewerClosed");
                break;
        }
    }

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);

                long elapsed = unchecked((uint)(Environment.TickCount - (int)Interlocked.Read(ref _lastPeerActivityTickMs)));
                if (elapsed > HeartbeatTimeoutMs)
                {
                    Stop("HeartbeatTimeout");
                    return;
                }

                bool elev = _injector.IsForegroundWindowElevated();
                if (elev != _isForegroundElevated)
                {
                    _isForegroundElevated = elev;
                    SessionInfoUpdated?.Invoke(this, BuildInfo());
                    EnqueueTopology();
                }
            }
        }
        catch { }
    }

    private void EnqueueTopology()
    {
        byte[] json = RemoteWireProtocol.SerializeJson(BuildTopologyPayload());
        EnqueueHighControl(RemoteFrameType.DisplayTopology, json);
    }

    private RemoteDisplayInfo? GetDisplaySafe(int index)
    {
        lock (_stateLock)
        {
            if (_displays.Count == 0) return null;
            return index >= 0 && index < _displays.Count ? _displays[index] : _displays[0];
        }
    }

    private void StartCaptureThread(CancellationToken ct)
    {
        _captureThread = new Thread(() => CaptureAndStreamLoop(ct))
        {
            IsBackground = true,
            Name = "502Clip-RemoteHostCapture",
            Priority = ThreadPriority.AboveNormal
        };
        _captureThread.SetApartmentState(ApartmentState.MTA);
        _captureThread.Start();
    }

    private void CaptureAndStreamLoop(CancellationToken ct)
    {
        IRemoteScreenCapturer? capturer = null;
        MfH264StreamEncoder? h264Encoder = null;
        byte[]? bgraBuffer = null;
        var dirtyRects = new List<Rectangle>(32);
        var sw = Stopwatch.StartNew();

        int dxgiFailStreak = 0;
        bool forceGdiFallback = false;
        bool h264Unavailable = false;
        uint targetBitrate = 45_000_000U;
        uint currentBitrate = 45_000_000U;
        long lastCongestionMs = 0;
        long lastBitrateDropMs = 0;
        long lastFrameSendMs = 0;
        bool hasSentFullInitialTileFrame = false;
        bool hasValidCpuBgraFrame = false;
        bool hasSentFirstH264Frame = false;

        timeBeginPeriod(1);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var display = GetDisplaySafe(_selectedDisplayIndex);
                if (display is null) { Thread.Sleep(50); continue; }

                bool needRebuildCapturer = capturer is null || _displaySwitchRequested ||
                                           capturer.Width != display.Width || capturer.Height != display.Height;
                if (needRebuildCapturer)
                {
                    _displaySwitchRequested = false;
                    h264Encoder?.Dispose();
                    h264Encoder = null;
                    capturer?.Dispose();
                    capturer = forceGdiFallback
                        ? new GdiDirtyTileCapturer(display)
                        : _capturerFactory(display);
                    bgraBuffer = new byte[capturer.Stride * capturer.Height];
                    hasSentFullInitialTileFrame = false;
                    hasValidCpuBgraFrame = false;
                    hasSentFirstH264Frame = false;
                    _forceKeyFrameRequested = true;
                }

                var preset = _qualityPreset;
                bool wantH264 = preset != RemoteQualityPreset.CrispRgb && !h264Unavailable;
                int evenW = Math.Max(64, capturer!.Width & ~1);
                int evenH = Math.Max(64, capturer.Height & ~1);

                uint desiredBitrate = ResolveTargetBitrate(evenW, evenH, _targetFps);
                if (desiredBitrate != targetBitrate || _bitrateChangeRequested)
                {
                    _bitrateChangeRequested = false;
                    targetBitrate = desiredBitrate;
                    currentBitrate = targetBitrate;
                    h264Encoder?.UpdateBitrate(currentBitrate);
                }

                if (_presetChangeRequested)
                {
                    _presetChangeRequested = false;
                    hasSentFullInitialTileFrame = false;
                }

                if (wantH264 && (h264Encoder is null || h264Encoder.Width != evenW || h264Encoder.Height != evenH))
                {
                    h264Encoder?.Dispose();
                    targetBitrate = ResolveTargetBitrate(evenW, evenH, _targetFps);
                    currentBitrate = targetBitrate;

                    IntPtr sharedDev = capturer is DxgiDesktopDuplicator dxgiCap ? dxgiCap.D3D11Device : IntPtr.Zero;
                    IntPtr sharedCtx = capturer is DxgiDesktopDuplicator dxgiCap2 ? dxgiCap2.D3D11Context : IntPtr.Zero;
                    h264Encoder = MfH264StreamEncoder.TryCreate(evenW, evenH, _targetFps, currentBitrate, preferHardware: true, sharedDev, sharedCtx);
                    if (h264Encoder is null)
                        h264Unavailable = true;
                    _forceKeyFrameRequested = true;
                    hasSentFirstH264Frame = false;
                }
                else if (!wantH264 && h264Encoder is not null)
                {
                    h264Encoder.Dispose();
                    h264Encoder = null;
                }

                int frameIntervalMs = Math.Max(14, 1000 / Math.Max(15, _targetFps));
                long nowMs = sw.ElapsedMilliseconds;
                int waitMs = capturer.IsHardwareAccelerated
                    ? Math.Max(2, Math.Min(10, frameIntervalMs))
                    : 0;

                if (!capturer.IsHardwareAccelerated)
                {
                    long sinceLast = nowMs - lastFrameSendMs;
                    if (sinceLast < frameIntervalMs)
                    {
                        Thread.Sleep((int)Math.Min(8, frameIntervalMs - sinceLast));
                        continue;
                    }
                }

                byte[]? gpuEncodedAnnexB = null;
                bool gpuEncodedIsKey = false;
                bool usedGpuZeroCopy = false;
                RemoteCapturedCursor? cursorUpdate;
                CaptureFrameStatus status;

                if (capturer is DxgiDesktopDuplicator dxgi && h264Encoder is { SupportsGpuBgraInput: true })
                {
                    bool wantIdr = _forceKeyFrameRequested;
                    status = dxgi.TryCaptureFrame(waitMs, bgraBuffer!, dirtyRects, out cursorUpdate, (gpuTex, _) =>
                    {
                        int maxAttempts = (!hasSentFirstH264Frame || wantIdr) ? 6 : 1;
                        for (int attempt = 0; attempt < maxAttempts; attempt++)
                        {
                            byte[]? nal = h264Encoder.EncodeGpuBgraTexture(gpuTex, forceKeyFrame: wantIdr && attempt == 0, out bool isKey);
                            if (nal is { Length: > 0 })
                            {
                                gpuEncodedAnnexB = nal;
                                gpuEncodedIsKey = isKey || wantIdr;
                                break;
                            }
                        }
                        usedGpuZeroCopy = true;
                        return true; // Skip CPU staging CopyResource & Map!
                    });
                }
                else
                {
                    status = capturer.TryCaptureFrame(waitMs, bgraBuffer!, dirtyRects, out cursorUpdate);
                }

                nowMs = sw.ElapsedMilliseconds;
                if (cursorUpdate is not null)
                    EnqueueCursorUpdate(cursorUpdate);

                if (status == CaptureFrameStatus.AccessLost || status == CaptureFrameStatus.FatalError)
                {
                    dxgiFailStreak++;
                    if (capturer.IsHardwareAccelerated && dxgiFailStreak >= 3)
                        forceGdiFallback = true;

                    h264Encoder?.Dispose();
                    h264Encoder = null;
                    capturer.Dispose();
                    capturer = null;

                    lock (_stateLock)
                    {
                        _displays = _displayEnumerator();
                        if (_selectedDisplayIndex >= _displays.Count) _selectedDisplayIndex = 0;
                    }
                    EnqueueTopology();
                    Thread.Sleep(100);
                    continue;
                }

                dxgiFailStreak = 0;

                if (status == CaptureFrameStatus.Updated && !usedGpuZeroCopy)
                    hasValidCpuBgraFrame = true;

                // Idle desktop on initial connect: bootstrap Frame 0 via one-shot GDI BitBlt so viewer never sees black!
                if (status == CaptureFrameStatus.NoChange &&
                    !hasSentFirstH264Frame &&
                    !hasValidCpuBgraFrame &&
                    capturer is DxgiDesktopDuplicator dxgiBoot &&
                    !dxgiBoot.HasValidLastGpuFrame)
                {
                    if (dxgiBoot.TryBootstrapInitialFrameGdi(bgraBuffer!))
                    {
                        hasValidCpuBgraFrame = true;
                        dirtyRects.Clear();
                        dirtyRects.Add(new Rectangle(0, 0, capturer.Width, capturer.Height));
                        status = CaptureFrameStatus.Updated;
                    }
                }

                int sentSeq = Volatile.Read(ref _sentVideoSeq);
                int ackedSeq = Volatile.Read(ref _lastAckedVideoSeq);
                int inFlight = sentSeq - ackedSeq;
                int e2eMs = Volatile.Read(ref _lastE2eMs);

                bool hasLastGpuFrame = capturer is DxgiDesktopDuplicator dLast && dLast.HasValidLastGpuFrame;
                bool forceStaticKeyFrame = status == CaptureFrameStatus.NoChange &&
                                           _forceKeyFrameRequested &&
                                           h264Encoder is not null &&
                                           (hasLastGpuFrame || hasValidCpuBgraFrame);

                if (status == CaptureFrameStatus.NoChange && !forceStaticKeyFrame)
                    continue;

                // Adaptive LAN bitrate pacing (never collapse below 10 Mbps / 35% target; never force IDR on congestion)
                if (!forceStaticKeyFrame)
                {
                    if (inFlight >= MaxInFlightFrames || (inFlight >= 4 && e2eMs > 85))
                    {
                        lastCongestionMs = nowMs;
                        if ((nowMs - lastBitrateDropMs) >= 400)
                        {
                            lastBitrateDropMs = nowMs;
                            uint floorBps = Math.Max(10_000_000U, (uint)((ulong)targetBitrate * 35UL / 100UL));
                            uint nextBps = Math.Max(floorBps, (uint)((ulong)currentBitrate * 85UL / 100UL));
                            if (nextBps < currentBitrate)
                            {
                                currentBitrate = nextBps;
                                h264Encoder?.UpdateBitrate(currentBitrate);
                            }
                        }
                        if (inFlight >= MaxInFlightFrames && !usedGpuZeroCopy)
                        {
                            Thread.Sleep(2);
                            continue;
                        }
                    }
                    else if (inFlight <= 2 && e2eMs < 45 && (nowMs - lastCongestionMs) > 800 && currentBitrate < targetBitrate)
                    {
                        uint step = Math.Max(5_000_000U, targetBitrate / 5U);
                        currentBitrate = Math.Min(targetBitrate, currentBitrate + step);
                        h264Encoder?.UpdateBitrate(currentBitrate);
                        lastCongestionMs = nowMs;
                    }
                }

                lastFrameSendMs = nowMs;

                if (h264Encoder is not null)
                {
                    byte[]? annexB = gpuEncodedAnnexB;
                    bool isKey = gpuEncodedIsKey;
                    bool forceIdr = _forceKeyFrameRequested;

                    if (annexB is null && !usedGpuZeroCopy)
                    {
                        if (forceStaticKeyFrame && capturer is DxgiDesktopDuplicator dxgiRep && dxgiRep.HasValidLastGpuFrame && h264Encoder.SupportsGpuBgraInput)
                        {
                            dxgiRep.TryReprocessLastGpuFrame((gpuTex, _) =>
                            {
                                for (int attempt = 0; attempt < 6; attempt++)
                                {
                                    byte[]? nal = h264Encoder.EncodeGpuBgraTexture(gpuTex, forceKeyFrame: attempt == 0, out bool k);
                                    if (nal is { Length: > 0 })
                                    {
                                        annexB = nal;
                                        isKey = k || forceIdr;
                                        break;
                                    }
                                }
                                return true;
                            });
                        }
                        else if (hasValidCpuBgraFrame)
                        {
                            int maxAttempts = (!hasSentFirstH264Frame || forceIdr) ? 6 : 1;
                            for (int attempt = 0; attempt < maxAttempts; attempt++)
                            {
                                byte[]? nal = h264Encoder.EncodeBgraFrame(bgraBuffer!, capturer.Stride, forceKeyFrame: forceIdr && attempt == 0, out bool k);
                                if (nal is { Length: > 0 })
                                {
                                    annexB = nal;
                                    isKey = k || forceIdr;
                                    break;
                                }
                            }
                        }
                    }

                    // ONLY clear _forceKeyFrameRequested once a real H.264 packet was emitted!
                    if (annexB is { Length: > 0 })
                    {
                        if (forceIdr && isKey)
                            _forceKeyFrameRequested = false;
                        hasSentFirstH264Frame = true;

                        uint seq = unchecked((uint)Interlocked.Increment(ref _sentVideoSeq));
                        var flags = RemoteVideoFrameFlags.None;
                        if (isKey) flags |= RemoteVideoFrameFlags.KeyFrame;
                        if (h264Encoder.IsHardware) flags |= RemoteVideoFrameFlags.HardwareEncoded;

                        var msg = new RemoteH264FrameMessage
                        {
                            FrameSeq = seq,
                            Width = (ushort)h264Encoder.Width,
                            Height = (ushort)h264Encoder.Height,
                            MonitorIndex = (byte)_selectedDisplayIndex,
                            Flags = flags,
                            CaptureTimestampMs = nowMs,
                            AnnexBData = annexB
                        };
                        byte[] payload = RemoteWireProtocol.EncodeH264Frame(msg);
                        EnqueueMediaFrame(RemoteFrameType.VideoH264Frame, payload, seq, isKey, ct);
                    }
                }
                else
                {
                    // Crisp RGB 4:4:4 mode OR Tier-3 fallback (only when H.264 is unavailable or explicitly requested)
                    if (!hasSentFullInitialTileFrame)
                    {
                        dirtyRects.Clear();
                        dirtyRects.Add(new Rectangle(0, 0, capturer.Width, capturer.Height));
                        hasSentFullInitialTileFrame = true;
                    }

                    uint seq = unchecked((uint)Interlocked.Increment(ref _sentVideoSeq));
                    var batch = DirtyTileCodec.EncodeDirtyRects(
                        seq,
                        bgraBuffer!,
                        capturer.Width,
                        capturer.Height,
                        capturer.Stride,
                        (byte)_selectedDisplayIndex,
                        dirtyRects,
                        losslessOnly: false);

                    if (batch.Tiles.Count > 0)
                    {
                        byte[] encoded = RemoteWireProtocol.EncodeTileBatch(batch);
                        EnqueueMediaFrame(RemoteFrameType.DirtyTilesFrame, encoded, seq, isKeyFrame: false, ct);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteDesktopHostSession.CaptureLoop", ex);
            Stop("CaptureFailed");
        }
        finally
        {
            timeEndPeriod(1);
            h264Encoder?.Dispose();
            capturer?.Dispose();
        }
    }

    private void EnqueueCursorUpdate(RemoteCapturedCursor cursor)
    {
        if (cursor.ShapeChanged && cursor.BgraPixels is { Length: > 0 })
        {
            var shape = new RemoteCursorShapeMessage
            {
                ShapeHash = cursor.ShapeHash,
                Width = (ushort)cursor.Width,
                Height = (ushort)cursor.Height,
                HotX = (short)cursor.HotX,
                HotY = (short)cursor.HotY,
                Format = cursor.Format,
                BgraPixels = cursor.BgraPixels
            };
            EnqueueHighControl(RemoteFrameType.CursorShape, RemoteWireProtocol.EncodeCursorShape(shape));
        }

        var move = new RemoteCursorMoveMessage((short)cursor.X, (short)cursor.Y, cursor.Visible, cursor.ShapeHash);
        EnqueueCursorMove(RemoteWireProtocol.EncodeCursorMove(move));
    }

    private uint ResolveTargetBitrate(int width, int height, int fps)
    {
        int preferred = _preferredBitrateMbps;
        if (preferred > 0)
        {
            ulong bps = (ulong)preferred * 1_000_000UL;
            return (uint)Math.Max(MfH264StreamEncoder.MinBitrateBps, Math.Min(MfH264StreamEncoder.MaxBitrateBps, bps));
        }
        return MfH264StreamEncoder.RecommendBitrateForResolution(width, height, fps);
    }

    private static IRemoteScreenCapturer CreateBestCapturer(RemoteDisplayInfo display)
    {
        var dxgi = DxgiDesktopDuplicator.TryCreate(display);
        if (dxgi is not null) return dxgi;
        return new GdiDirtyTileCapturer(display);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop("Disposed");
        try { _mediaSlotAvailable.Dispose(); } catch { }
        try { _ctrlSendSignal.Dispose(); } catch { }
        try { _mediaSendSignal.Dispose(); } catch { }
        _cts.Dispose();
    }
}
