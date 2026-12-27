using System.Diagnostics;
using System.Drawing;
using System.Net.Sockets;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;

namespace AgyClip.Services.RemoteDesktop;

/// <summary>
/// Active Host-side LAN remote desktop session.
/// Runs the 3-tier capture + hybrid H.264/4:4:4-sharp-settle pipeline on an AboveNormal MTA worker thread,
/// enforces ViewOnly vs Control permissions, maintains closed-loop congestion pacing, and guarantees
/// full release of all held keys/mouse buttons on disconnect or timeout.
/// </summary>
public sealed class RemoteDesktopHostSession : IDisposable
{
    private const int HeartbeatTimeoutMs = 10_000;
    private const int SettleDelayMs = 150;
    private const int MaxInFlightFrames = 6;

    private readonly Socket _controlSocket;
    private readonly RemoteCryptoChannel _controlChannel;
    private readonly IRemoteInputInjector _injector;
    private readonly Func<List<RemoteDisplayInfo>> _displayEnumerator;
    private readonly Func<RemoteDisplayInfo, IRemoteScreenCapturer> _capturerFactory;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<bool> _sessionEndedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<RemoteCryptoChannel> _mediaReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _stateLock = new();

    private Socket? _mediaSocket;
    private RemoteCryptoChannel? _mediaChannel;
    private Thread? _captureThread;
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
            // Wait up to 10s for viewer's dedicated Media TCP channel
            var waitMedia = await Task.WhenAny(_mediaReadyTcs.Task, Task.Delay(10_000, ct)).ConfigureAwait(false);
            if (waitMedia != _mediaReadyTcs.Task)
            {
                Stop("MediaTimeout");
                return;
            }

            StartCaptureThread(ct);
            _ = Task.Run(() => WatchdogLoopAsync(ct), ct);

            while (!ct.IsCancellationRequested)
            {
                var frame = await _controlChannel.ReceiveAsync(ct).ConfigureAwait(false);
                if (frame is null) break;

                Interlocked.Exchange(ref _lastPeerActivityTickMs, Environment.TickCount);
                await HandleControlFrameAsync(frame.Value, ct).ConfigureAwait(false);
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
        _ = Task.Run(async () =>
        {
            try
            {
                byte[] json = RemoteWireProtocol.SerializeJson(payload);
                await _controlChannel.SendAsync(RemoteFrameType.ClipboardSync, json, _cts.Token).ConfigureAwait(false);
            }
            catch { }
        });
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
                    (type, payload, ct) => _controlChannel.SendAsync(type, payload, ct),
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
            _ = _controlChannel.SendAsync(RemoteFrameType.Disconnect, json, CancellationToken.None);
        }
        catch { }

        try { _cts.Cancel(); } catch { }
        try { _controlSocket.Close(); } catch { }
        try { _mediaSocket?.Close(); } catch { }
        _mediaReadyTcs.TrySetCanceled();
        FinalizeSession(reasonCode);
    }

    private void FinalizeSession(string reason)
    {
        try { _cts.Cancel(); } catch { }
        try { _clipFileSendCts?.Cancel(); _clipFileSendCts?.Dispose(); _clipFileSendCts = null; } catch { }
        try { _clipFileReceiver.Dispose(); } catch { }
        try { _injector.ReleaseAllInputs(); } catch { }
        try { _captureThread?.Join(1500); } catch { }
        _captureThread = null;
        try { _mediaSocket?.Close(); } catch { }
        try { _mediaChannel?.Dispose(); } catch { }
        try { _controlChannel.Dispose(); } catch { }

        if (_sessionEndedTcs.TrySetResult(true))
        {
            try { Ended?.Invoke(this, reason); } catch { }
        }
    }

    private async Task HandleControlFrameAsync(RemoteDecryptedFrame frame, CancellationToken ct)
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
                    await PushTopologyAsync(ct).ConfigureAwait(false);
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
                await _controlChannel.SendAsync(RemoteFrameType.Pong, RemoteWireProtocol.EncodePingPong(ts), ct).ConfigureAwait(false);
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
                    await PushTopologyAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch { }
    }

    private Task PushTopologyAsync(CancellationToken ct)
    {
        byte[] json = RemoteWireProtocol.SerializeJson(BuildTopologyPayload());
        return _controlChannel.SendAsync(RemoteFrameType.DisplayTopology, json, ct);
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
        var pendingSharpRects = new List<Rectangle>(64);
        var sw = Stopwatch.StartNew();

        int dxgiFailStreak = 0;
        bool forceGdiFallback = false;
        bool h264Unavailable = false;
        uint targetBitrate = 45_000_000U;
        uint currentBitrate = 45_000_000U;
        long lastMotionMs = 0;
        long lastCongestionMs = 0;
        long lastBitrateDropMs = 0;
        long lastFrameSendMs = 0;
        bool hasPendingSharpPatch = false;
        bool hasSentFullInitialTileFrame = false;
        bool hasValidBgraFrame = false;

        try
        {
            var media = _mediaChannel;
            if (media is null) return;

            while (!ct.IsCancellationRequested)
            {
                var display = GetDisplaySafe(_selectedDisplayIndex);
                if (display is null) { Thread.Sleep(50); continue; }

                bool needRebuildCapturer = capturer is null || _displaySwitchRequested ||
                                           capturer.Width != display.Width || capturer.Height != display.Height;
                if (needRebuildCapturer)
                {
                    _displaySwitchRequested = false;
                    capturer?.Dispose();
                    capturer = forceGdiFallback
                        ? new GdiDirtyTileCapturer(display)
                        : _capturerFactory(display);
                    bgraBuffer = new byte[capturer.Stride * capturer.Height];
                    pendingSharpRects.Clear();
                    hasPendingSharpPatch = false;
                    hasSentFullInitialTileFrame = false;
                    hasValidBgraFrame = false;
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
                    pendingSharpRects.Clear();
                    hasPendingSharpPatch = false;
                }

                if (wantH264 && (h264Encoder is null || h264Encoder.Width != evenW || h264Encoder.Height != evenH))
                {
                    h264Encoder?.Dispose();
                    targetBitrate = ResolveTargetBitrate(evenW, evenH, _targetFps);
                    currentBitrate = targetBitrate;
                    h264Encoder = MfH264StreamEncoder.TryCreate(evenW, evenH, _targetFps, currentBitrate, preferHardware: true);
                    if (h264Encoder is null)
                        h264Unavailable = true;
                    _forceKeyFrameRequested = true;
                }
                else if (!wantH264 && h264Encoder is not null)
                {
                    h264Encoder.Dispose();
                    h264Encoder = null;
                }

                int frameIntervalMs = Math.Max(14, 1000 / Math.Max(15, _targetFps));
                long nowMs = sw.ElapsedMilliseconds;
                int waitMs = capturer.IsHardwareAccelerated
                    ? Math.Max(4, Math.Min(12, frameIntervalMs))
                    : 0;

                if (!capturer.IsHardwareAccelerated)
                {
                    long sinceLast = nowMs - lastFrameSendMs;
                    if (sinceLast < frameIntervalMs)
                    {
                        Thread.Sleep((int)Math.Min(12, frameIntervalMs - sinceLast));
                        continue;
                    }
                }

                var status = capturer.TryCaptureFrame(waitMs, bgraBuffer!, dirtyRects, out var cursorUpdate);
                nowMs = sw.ElapsedMilliseconds;

                if (cursorUpdate is not null)
                    SendCursorUpdateFireAndForget(cursorUpdate, ct);

                if (status == CaptureFrameStatus.AccessLost || status == CaptureFrameStatus.FatalError)
                {
                    dxgiFailStreak++;
                    if (capturer.IsHardwareAccelerated && dxgiFailStreak >= 3)
                        forceGdiFallback = true;

                    capturer.Dispose();
                    capturer = null;

                    lock (_stateLock)
                    {
                        _displays = _displayEnumerator();
                        if (_selectedDisplayIndex >= _displays.Count) _selectedDisplayIndex = 0;
                    }
                    _ = PushTopologyAsync(ct);
                    Thread.Sleep(120);
                    continue;
                }

                dxgiFailStreak = 0;

                if (status == CaptureFrameStatus.Updated)
                    hasValidBgraFrame = true;

                int sentSeq = Volatile.Read(ref _sentVideoSeq);
                int ackedSeq = Volatile.Read(ref _lastAckedVideoSeq);
                int inFlight = sentSeq - ackedSeq;
                int e2eMs = Volatile.Read(ref _lastE2eMs);

                bool forceStaticKeyFrame = status == CaptureFrameStatus.NoChange &&
                                           _forceKeyFrameRequested &&
                                           hasValidBgraFrame &&
                                           h264Encoder is not null;

                if (status == CaptureFrameStatus.NoChange && !forceStaticKeyFrame)
                {
                    // Smart Hybrid 150ms idle settle: emit lossless 4:4:4 sharp patch for crisp IDE/PLC text!
                    if (preset == RemoteQualityPreset.SmartHybrid &&
                        h264Encoder is not null &&
                        hasPendingSharpPatch &&
                        pendingSharpRects.Count > 0 &&
                        (nowMs - lastMotionMs) >= SettleDelayMs &&
                        inFlight <= 2)
                    {
                        uint patchSeq = unchecked((uint)Interlocked.Increment(ref _sentVideoSeq));
                        Volatile.Write(ref _sentTimestampBySeq[patchSeq & 63], _sessionClock.ElapsedMilliseconds);
                        var batch = DirtyTileCodec.EncodeDirtyRects(
                            patchSeq,
                            bgraBuffer!,
                            capturer.Width,
                            capturer.Height,
                            capturer.Stride,
                            (byte)_selectedDisplayIndex,
                            pendingSharpRects,
                            losslessOnly: true);

                        pendingSharpRects.Clear();
                        hasPendingSharpPatch = false;

                        if (batch.Tiles.Count > 0)
                        {
                            byte[] encoded = RemoteWireProtocol.EncodeTileBatch(batch);
                            media.SendAsync(RemoteFrameType.SharpSettlePatch, encoded, ct).GetAwaiter().GetResult();
                        }
                    }
                    continue;
                }

                // Bandwidth-adaptive LAN pacing using both in-flight depth and smoothed end-to-end ack latency.
                // Never force IDR on congestion and never collapse below 10 Mbps / 35% of target!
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
                        if (inFlight >= MaxInFlightFrames)
                        {
                            Thread.Sleep(4);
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
                if (!forceStaticKeyFrame)
                    lastMotionMs = nowMs;

                if (h264Encoder is not null)
                {
                    bool forceIdr = _forceKeyFrameRequested;
                    _forceKeyFrameRequested = false;

                    byte[]? annexB = h264Encoder.EncodeBgraFrame(bgraBuffer!, capturer.Stride, forceIdr, out bool isKey);
                    if (annexB is { Length: > 0 })
                    {
                        uint seq = unchecked((uint)Interlocked.Increment(ref _sentVideoSeq));
                        Volatile.Write(ref _sentTimestampBySeq[seq & 63], _sessionClock.ElapsedMilliseconds);
                        var flags = RemoteVideoFrameFlags.None;
                        if (isKey || forceIdr) flags |= RemoteVideoFrameFlags.KeyFrame;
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
                        media.SendAsync(RemoteFrameType.VideoH264Frame, payload, ct).GetAwaiter().GetResult();

                        if (preset == RemoteQualityPreset.SmartHybrid && !forceStaticKeyFrame)
                        {
                            if (pendingSharpRects.Count < 128)
                                pendingSharpRects.AddRange(dirtyRects);
                            else
                            {
                                pendingSharpRects.Clear();
                                pendingSharpRects.Add(new Rectangle(0, 0, capturer.Width, capturer.Height));
                            }
                            hasPendingSharpPatch = true;
                        }
                    }
                }
                else
                {
                    // Crisp RGB 4:4:4 mode OR Tier-3 bulletproof fallback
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
                        media.SendAsync(RemoteFrameType.DirtyTilesFrame, encoded, ct).GetAwaiter().GetResult();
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
            h264Encoder?.Dispose();
            capturer?.Dispose();
        }
    }

    private void SendCursorUpdateFireAndForget(RemoteCapturedCursor cursor, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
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
                    await _controlChannel.SendAsync(RemoteFrameType.CursorShape, RemoteWireProtocol.EncodeCursorShape(shape), ct)
                        .ConfigureAwait(false);
                }

                var move = new RemoteCursorMoveMessage((short)cursor.X, (short)cursor.Y, cursor.Visible, cursor.ShapeHash);
                await _controlChannel.SendAsync(RemoteFrameType.CursorMove, RemoteWireProtocol.EncodeCursorMove(move), ct)
                    .ConfigureAwait(false);
            }
            catch { }
        }, ct);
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
        _cts.Dispose();
    }
}
