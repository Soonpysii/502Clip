using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Net.Sockets;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;

namespace AgyClip.Services.RemoteDesktop;

public readonly record struct RemoteCursorSnapshot(
    int X,
    int Y,
    bool Visible,
    int HotX,
    int HotY,
    int Width,
    int Height,
    byte[] BgraPixels);

public sealed class RemoteDecodedFrameEventArgs : EventArgs
{
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public IReadOnlyList<Rectangle>? DirtyRects { get; }
    public bool IsSharpSettled { get; }

    public RemoteDecodedFrameEventArgs(int width, int height, int stride, IReadOnlyList<Rectangle>? dirtyRects, bool isSharpSettled)
    {
        Width = width;
        Height = height;
        Stride = stride;
        DirtyRects = dirtyRects;
        IsSharpSettled = isSharpSettled;
    }
}

/// <summary>
/// Viewer-side LAN remote desktop session.
/// Features:
/// - Zero-copy DXVA11 GPU decoding straight into RemoteD3d11VideoRenderer SwapChain (~2 ms at 3440x1440!)
/// - Single prioritized FIFO control sender (strictly ordered keys/clicks, instant coalesced mouse moves,
///   file transfer chunks strictly deferred behind input)
/// - Single-thread decoder ownership eliminating use-after-free crashes on rapid disconnect/dispose
/// - Guaranteed valid-frame tracking so TryGetLatestFrameSize never returns an all-black zero buffer.
/// </summary>
public sealed class RemoteDesktopClientSession : IDisposable
{
    private readonly Socket _controlSocket;
    private readonly Socket _mediaSocket;
    private readonly RemoteCryptoChannel _controlChannel;
    private readonly RemoteCryptoChannel _mediaChannel;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _frameLock = new();
    private readonly object _gpuRendererLock = new();
    private ManualResetEventSlim? _decoderResetAck;

    // Prioritized FIFO control send queues (strict ordering: keys/clicks NEVER scramble!)
    private readonly ConcurrentQueue<(RemoteFrameType Type, byte[] Payload)> _highPriorityQueue = new();
    private readonly ConcurrentQueue<(RemoteFrameType Type, byte[] Payload)> _lowPriorityQueue = new();
    private readonly object _mouseLock = new();
    private bool _hasPendingMouseMove;
    private RemoteMouseMoveMessage _pendingMouseMove;
    private readonly SemaphoreSlim _controlSendSignal = new(0);

    private readonly RemoteClipboardFileReceiver _clipFileReceiver = new();
    private readonly object _cursorLock = new();
    private readonly Dictionary<ulong, RemoteCursorShapeMessage> _cursorShapes = new();
    private RemoteCursorMoveMessage _lastCursorMove;
    private ulong _activeCursorShapeHash;
    private CancellationTokenSource? _clipFileSendCts;
    private RemoteD3d11VideoRenderer? _gpuRenderer;
    private byte[] _frameBgra = Array.Empty<byte>();
    private int _frameWidth;
    private int _frameHeight;
    private volatile bool _hasValidDecodedFrame;
    private bool _gpuDecodeDisabled;
    private volatile bool _decoderResetRequested;
    private int _gpuDecodeFailStreak;
    private long _lastKeyFrameRequestTickMs;

    private readonly ConcurrentQueue<RemoteDecryptedFrame> _mediaDecodeQueue = new();
    private readonly SemaphoreSlim _mediaDecodeSignal = new(0);
    private Thread? _mediaDecodeThread;

    private Task? _controlLoopTask;
    private Task? _controlSendTask;
    private Task? _mediaLoopTask;
    private Task? _telemetryTask;

    private uint _mouseSeq;
    private long _mediaBytesWindow;
    private int _framesWindow;
    private readonly object _fpsLock = new();
    private readonly Stopwatch _fpsClock = Stopwatch.StartNew();
    private long _lastDecodedFrameMs = -1;
    private double _activeDeltaSumMs;
    private int _activeDeltaCount;
    private double _lastActiveFps;
    private int _lastRttMs;
    private volatile bool _isSharpSettled;
    private volatile RemoteVideoCodecKind _activeCodec;
    private volatile bool _isForegroundElevated;
    private volatile bool _isSecureDesktop;
    private volatile bool _isSystemServiceActive;
    private int _startedFlag;
    private int _endedFlag;
    private bool _disposed;

    public string SessionId { get; }
    public AirDropPeerNode Peer { get; }
    public string HostDeviceId { get; }
    public string HostName { get; }
    public int HostProtocolVersion { get; }
    public bool SupportsUnicodeKeyInput => HostProtocolVersion >= 2;
    public bool IsDisposedOrEnded => _disposed || Volatile.Read(ref _endedFlag) != 0;
    public RemoteAccessPermission GrantedPermission { get; private set; }
    public RemoteDisplayTopologyPayload Topology { get; private set; }
    public bool IsPrivacyScreenActive { get; private set; }

    public event EventHandler<RemoteDecodedFrameEventArgs>? FrameUpdated;
    public event EventHandler<RemoteDisplayTopologyPayload>? TopologyChanged;
    public event EventHandler<RemoteCursorShapeMessage>? CursorShapeUpdated;
    public event EventHandler<RemoteCursorMoveMessage>? CursorMoved;
    public event EventHandler<RemoteClipboardPayload>? ClipboardReceived;
    public event EventHandler<RemoteClipboardFilesReadyEventArgs>? ClipboardFilesReceived;
    public event EventHandler<RemotePrivacyScreenStatePayload>? PrivacyScreenStateChanged;
    public event EventHandler<RemoteLiveSubtitlePayload>? SubtitleReceived;
    public event EventHandler<RemoteSessionTelemetry>? TelemetryUpdated;
    public event EventHandler? GpuRendererFallbackRequested;
    public event EventHandler<string>? Disconnected;

    public RemoteDesktopClientSession(
        string sessionId,
        AirDropPeerNode peer,
        RemoteControlAcceptPayload accept,
        Socket controlSocket,
        RemoteCryptoChannel controlChannel,
        Socket mediaSocket,
        RemoteCryptoChannel mediaChannel)
    {
        SessionId = sessionId;
        Peer = peer;
        HostDeviceId = accept.HostDeviceId;
        HostName = string.IsNullOrWhiteSpace(accept.HostName) ? peer.DeviceName : accept.HostName;
        HostProtocolVersion = accept.ProtocolVersion;
        GrantedPermission = accept.GrantedPermission;
        _activeCodec = accept.InitialCodec;
        Topology = accept.Topology ?? new RemoteDisplayTopologyPayload();
        _isForegroundElevated = Topology.IsForegroundElevated;
        _isSecureDesktop = Topology.IsSecureDesktop;
        _isSystemServiceActive = Topology.IsSystemServiceActive;
        _controlSocket = controlSocket;
        _controlChannel = controlChannel;
        _mediaSocket = mediaSocket;
        _mediaChannel = mediaChannel;
    }

    public void AttachGpuRenderer(RemoteD3d11VideoRenderer? renderer)
    {
        bool needReset = false;
        lock (_gpuRendererLock)
        {
            bool changed = !ReferenceEquals(_gpuRenderer, renderer);
            _gpuRenderer = renderer;
            if (renderer is not null)
            {
                _gpuDecodeDisabled = false;
                _gpuDecodeFailStreak = 0;
            }
            if (changed && Volatile.Read(ref _startedFlag) != 0)
            {
                _decoderResetRequested = true;
                needReset = true;
            }
        }

        if (needReset)
        {
            try { _mediaDecodeSignal.Release(); } catch { }
        }
        if (renderer is not null && !IsDisposedOrEnded)
            RequestKeyFrame(force: true);
    }

    public void DetachGpuRendererAndResumeHeadless()
    {
        ManualResetEventSlim? ack = null;
        bool waitForDecodeThread;
        lock (_gpuRendererLock)
        {
            _gpuRenderer = null;
            _decoderResetRequested = true;
            waitForDecodeThread = !IsDisposedOrEnded &&
                                  !_cts.IsCancellationRequested &&
                                  _mediaDecodeThread is { IsAlive: true };
            if (waitForDecodeThread)
            {
                ack = new ManualResetEventSlim(false);
                _decoderResetAck = ack;
            }
        }

        if (waitForDecodeThread && ack is not null)
        {
            try { _mediaDecodeSignal.Release(); } catch { }
            try { ack.Wait(500); } catch { }
            lock (_gpuRendererLock)
            {
                if (ReferenceEquals(_decoderResetAck, ack))
                    _decoderResetAck = null;
            }
            ack.Dispose();
        }

        if (!IsDisposedOrEnded)
            RequestKeyFrame(force: true);
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _startedFlag, 1) != 0 || _disposed) return;
        var ct = _cts.Token;
        _mediaDecodeThread = new Thread(() => MediaDecodeLoop(ct))
        {
            IsBackground = true,
            Name = "502Clip-RemoteDecode",
            Priority = ThreadPriority.AboveNormal
        };
        _mediaDecodeThread.SetApartmentState(ApartmentState.MTA);
        _mediaDecodeThread.Start();

        _controlSendTask = Task.Run(() => ControlSendLoopAsync(ct), ct);
        _controlLoopTask = Task.Run(() => ControlReceiveLoopAsync(ct), ct);
        _mediaLoopTask = Task.Run(() => MediaReceiveLoopAsync(ct), ct);
        _telemetryTask = Task.Run(() => HeartbeatAndTelemetryLoopAsync(ct), ct);
    }

    public bool TryGetLatestFrameSize(out int width, out int height)
    {
        var renderer = Volatile.Read(ref _gpuRenderer);
        lock (_frameLock)
        {
            width = _frameWidth;
            height = _frameHeight;
            return _hasValidDecodedFrame && _frameWidth >= 16 && _frameHeight >= 16 &&
                   (renderer is { HasPresentedVideoFrame: true } || _frameBgra.Length >= _frameWidth * _frameHeight * 4);
        }
    }

    public void RequestKeyFrame(bool force = false)
    {
        if (_disposed) return;
        long now = Environment.TickCount;
        long prev = Interlocked.Read(ref _lastKeyFrameRequestTickMs);
        if (!force && unchecked((uint)(now - (int)prev)) < 250 && prev != 0)
            return;
        Interlocked.Exchange(ref _lastKeyFrameRequestTickMs, now);
        EnqueueHighControl(RemoteFrameType.RequestKeyFrame, new byte[] { 1 });
    }

    public bool CopyFrameToUnmanaged(IntPtr dstBackBuffer, int dstStride, int expectedWidth, int expectedHeight, IReadOnlyList<Rectangle>? dirtyRects)
    {
        lock (_frameLock)
        {
            if (!_hasValidDecodedFrame || _frameWidth != expectedWidth || _frameHeight != expectedHeight ||
                _frameBgra.Length < expectedWidth * expectedHeight * 4)
                return false;

            int srcStride = _frameWidth * 4;
            if (dirtyRects is null || dirtyRects.Count == 0)
            {
                PixelColorConverter.CopyBgraToUnmanaged(_frameBgra, srcStride, dstBackBuffer, dstStride, _frameWidth, _frameHeight);
                return true;
            }

            for (int i = 0; i < dirtyRects.Count; i++)
            {
                var r = dirtyRects[i];
                int x = Math.Max(0, r.Left);
                int y = Math.Max(0, r.Top);
                int w = Math.Min(r.Width, _frameWidth - x);
                int h = Math.Min(r.Height, _frameHeight - y);
                if (w > 0 && h > 0)
                    PixelColorConverter.CopyRectBgraToUnmanaged(_frameBgra, srcStride, dstBackBuffer, dstStride, x, y, w, h);
            }
            return true;
        }
    }

    public unsafe bool TryCopyLatestFrameBottomUpBgra(
        byte[] dstBottomUpBgra,
        int targetWidth,
        int targetHeight,
        out Rectangle destRect,
        out int srcWidth,
        out int srcHeight)
    {
        destRect = Rectangle.Empty;
        srcWidth = 0;
        srcHeight = 0;
        lock (_frameLock)
        {
            if (!_hasValidDecodedFrame || _frameWidth < 16 || _frameHeight < 16 ||
                _frameBgra.Length < _frameWidth * _frameHeight * 4)
                return false;

            srcWidth = _frameWidth;
            srcHeight = _frameHeight;
            fixed (byte* srcPtr = _frameBgra)
            {
                RemoteDesktopSessionRecorder.BlitTopDownBgraToBottomUp(
                    (IntPtr)srcPtr,
                    _frameWidth * 4,
                    _frameWidth,
                    _frameHeight,
                    dstBottomUpBgra,
                    targetWidth,
                    targetHeight,
                    out destRect);
            }
            return !destRect.IsEmpty;
        }
    }

    public bool TryCopyLatestFrameTopDownBgra(out byte[] bgraBytes, out int width, out int height)
    {
        lock (_gpuRendererLock)
        {
            if (_gpuRenderer is { IsReady: true, HasPresentedVideoFrame: true } renderer &&
                TryGetLatestFrameSize(out int gw, out int gh))
            {
                int stride = gw * 4;
                var bottomUp = new byte[stride * gh];
                if (renderer.TryReadLatestFrameBottomUpBgra(bottomUp, gw, gh, out _, out _, out _))
                {
                    bgraBytes = new byte[stride * gh];
                    for (int y = 0; y < gh; y++)
                        Buffer.BlockCopy(bottomUp, (gh - 1 - y) * stride, bgraBytes, y * stride, stride);
                    width = gw;
                    height = gh;
                    return true;
                }
            }
        }

        lock (_frameLock)
        {
            if (!_hasValidDecodedFrame || _frameWidth < 16 || _frameHeight < 16 ||
                _frameBgra.Length < _frameWidth * _frameHeight * 4)
            {
                bgraBytes = Array.Empty<byte>();
                width = 0;
                height = 0;
                return false;
            }

            int byteCount = _frameWidth * _frameHeight * 4;
            bgraBytes = new byte[byteCount];
            Buffer.BlockCopy(_frameBgra, 0, bgraBytes, 0, byteCount);
            width = _frameWidth;
            height = _frameHeight;
            return true;
        }
    }

    public RemoteSessionTelemetry GetCurrentTelemetrySnapshot()
    {
        int w, h;
        bool valid;
        lock (_frameLock)
        {
            valid = _hasValidDecodedFrame;
            w = valid ? _frameWidth : 0;
            h = valid ? _frameHeight : 0;
        }

        double fps;
        long idleMs;
        lock (_fpsLock)
        {
            fps = _lastActiveFps;
            idleMs = _lastDecodedFrameMs >= 0 ? (_fpsClock.ElapsedMilliseconds - _lastDecodedFrameMs) : long.MaxValue;
        }

        return new RemoteSessionTelemetry
        {
            Fps = fps,
            IsIdle = !valid || idleMs > 1000,
            RttMs = Volatile.Read(ref _lastRttMs),
            ActiveCodec = _activeCodec,
            IsSharpSettled = _isSharpSettled,
            IsForegroundElevated = _isForegroundElevated,
            IsSecureDesktop = _isSecureDesktop,
            IsSystemServiceActive = _isSystemServiceActive,
            Width = w,
            Height = h
        };
    }

    public void SendUnicodeChar(char utf16Unit)
    {
        if (GrantedPermission != RemoteAccessPermission.Control || _disposed) return;
        SendKeyEvent(0, utf16Unit, RemoteKeyFlags.Unicode);
        SendKeyEvent(0, utf16Unit, RemoteKeyFlags.Unicode | RemoteKeyFlags.KeyUp);
    }

    public bool TryGetLatestCursorSnapshot(out RemoteCursorSnapshot snapshot)
    {
        lock (_cursorLock)
        {
            if (!_lastCursorMove.Visible || _activeCursorShapeHash == 0 ||
                !_cursorShapes.TryGetValue(_activeCursorShapeHash, out var shape) ||
                shape.Width == 0 || shape.Height == 0 ||
                shape.BgraPixels.Length < shape.Width * shape.Height * 4)
            {
                snapshot = default;
                return false;
            }

            snapshot = new RemoteCursorSnapshot(
                _lastCursorMove.X,
                _lastCursorMove.Y,
                _lastCursorMove.Visible,
                shape.HotX,
                shape.HotY,
                shape.Width,
                shape.Height,
                shape.BgraPixels);
            return true;
        }
    }

    public void SetPrivacyScreen(bool enable)
    {
        if (GrantedPermission != RemoteAccessPermission.Control || _disposed) return;
        EnqueueHighControl(RemoteFrameType.PrivacyScreenControl, RemoteWireProtocol.EncodePrivacyScreenControl(enable));
    }

    public void EnqueueMouseMove(ushort normX, ushort normY, byte monitorIndex)
    {
        if (GrantedPermission != RemoteAccessPermission.Control || _disposed) return;
        lock (_mouseLock)
        {
            _pendingMouseMove = new RemoteMouseMoveMessage(normX, normY, monitorIndex, ++_mouseSeq);
            _hasPendingMouseMove = true;
        }
        try { _controlSendSignal.Release(); } catch { }
    }

    public void SendMouseButton(ushort normX, ushort normY, RemoteMouseButtonKind button, bool isDown, byte monitorIndex)
    {
        if (GrantedPermission != RemoteAccessPermission.Control || _disposed) return;
        lock (_mouseLock) { _hasPendingMouseMove = false; } // Button message carries exact coordinates
        EnqueueHighControl(RemoteFrameType.MouseButton,
            RemoteWireProtocol.EncodeMouseButton(new RemoteMouseButtonMessage(normX, normY, button, isDown, monitorIndex)));
    }

    public void SendMouseWheel(ushort normX, ushort normY, short deltaY, short deltaX, byte monitorIndex)
    {
        if (GrantedPermission != RemoteAccessPermission.Control || _disposed) return;
        lock (_mouseLock) { _hasPendingMouseMove = false; }
        EnqueueHighControl(RemoteFrameType.MouseWheel,
            RemoteWireProtocol.EncodeMouseWheel(new RemoteMouseWheelMessage(normX, normY, deltaY, deltaX, monitorIndex)));
    }

    public void SendKeyEvent(ushort vk, ushort scanCode, RemoteKeyFlags flags)
    {
        if (GrantedPermission != RemoteAccessPermission.Control || _disposed) return;
        EnqueueHighControl(RemoteFrameType.KeyEvent,
            RemoteWireProtocol.EncodeKeyEvent(new RemoteKeyMessage(vk, scanCode, flags)));
    }

    public void SendReleaseAllInputs()
    {
        if (_disposed) return;
        EnqueueHighControl(RemoteFrameType.ReleaseAllInputs, Array.Empty<byte>());
    }

    public void SendSpecialShortcut(RemoteSpecialShortcut shortcut)
    {
        if (GrantedPermission != RemoteAccessPermission.Control || _disposed) return;
        EnqueueHighControl(RemoteFrameType.SpecialShortcut, new[] { (byte)shortcut });
    }

    public void SwitchDisplay(int monitorIndex)
    {
        if (_disposed) return;
        EnqueueHighControl(RemoteFrameType.SwitchDisplay, new[] { (byte)Math.Max(0, monitorIndex) });
    }

    public void SetQualityPreset(RemoteQualityPreset preset, byte targetFps = 60, ushort targetBitrateMbps = 0)
    {
        if (_disposed) return;
        EnqueueHighControl(RemoteFrameType.QualityConfig,
            RemoteWireProtocol.EncodeQualityConfig(new RemoteQualityConfigMessage(preset, targetFps, targetBitrateMbps)));
    }

    public void SendClipboard(RemoteClipboardPayload payload)
    {
        if (_disposed) return;
        EnqueueHighControl(RemoteFrameType.ClipboardSync, RemoteWireProtocol.SerializeJson(payload));
    }

    public void SendLiveSubtitle(RemoteLiveSubtitlePayload payload)
    {
        if (_disposed || _cts.IsCancellationRequested || payload is null) return;
        EnqueueHighControl(RemoteFrameType.LiveSubtitleUpdate, RemoteWireProtocol.SerializeJson(payload));
    }

    public void SendClipboardFiles(IReadOnlyList<string> localPaths, Action<string>? onStatusHint = null, bool prioritizeForPaste = false)
    {
        if (_disposed || _cts.IsCancellationRequested || localPaths is null || localPaths.Count == 0)
            return;

        var oldCts = Interlocked.Exchange(ref _clipFileSendCts, new CancellationTokenSource());
        try { oldCts?.Cancel(); oldCts?.Dispose(); } catch { }
        var sendCts = _clipFileSendCts!;

        if (prioritizeForPaste)
        {
            var fastPlan = RemoteClipboardFileTransfer.TryBuildFastSmallFileBatch(localPaths);
            if (fastPlan is not null)
            {
                // Enqueue ClipboardFileStart synchronously onto high-priority queue BEFORE caller sends Ctrl+V
                // so Host's input worker opens its file-commit barrier before processing V key-down.
                EnqueueHighControl(RemoteFrameType.ClipboardFileStart, RemoteWireProtocol.SerializeJson(fastPlan.ToStartPayload()));
                bool useHigh = fastPlan.TotalBytes <= RemoteClipboardFileTransfer.FastSyncFileBytesThreshold;
                _ = Task.Run(async () =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, sendCts.Token);
                    try
                    {
                        await RemoteClipboardFileTransfer.SendBatchAsync(
                            useHigh ? EnqueueHighControlAsync : EnqueueLowControlAsync,
                            fastPlan,
                            linked.Token,
                            skipStartFrame: true).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        AppLogger.LogError("RemoteDesktopClientSession.SendClipboardFilesFast", ex);
                    }
                });
                return;
            }
        }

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

                bool useHigh = plan.TotalBytes <= RemoteClipboardFileTransfer.FastSyncFileBytesThreshold;
                await RemoteClipboardFileTransfer.SendBatchAsync(
                    useHigh ? EnqueueHighControlAsync : EnqueueLowControlAsync,
                    plan,
                    linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLogger.LogError("RemoteDesktopClientSession.SendClipboardFiles", ex);
            }
        });
    }

    public void Disconnect(string reason = "ViewerClosed")
    {
        if (Interlocked.Exchange(ref _endedFlag, 1) != 0) return;
        try
        {
            byte[] json = RemoteWireProtocol.SerializeJson(new RemoteDisconnectPayload { ReasonCode = reason });
            EnqueueHighControl(RemoteFrameType.Disconnect, json);
            for (int i = 0; i < 8 && !_highPriorityQueue.IsEmpty; i++)
                Thread.Sleep(5);
        }
        catch { }

        try { _cts.Cancel(); } catch { }
        try { _controlSendSignal.Release(); } catch { }
        try { _mediaDecodeSignal.Release(); } catch { }
        try { _controlSocket.Shutdown(SocketShutdown.Both); } catch { }
        try { _controlSocket.Close(); } catch { }
        try { _mediaSocket.Shutdown(SocketShutdown.Both); } catch { }
        try { _mediaSocket.Close(); } catch { }
        try { Disconnected?.Invoke(this, reason); } catch { }
    }

    private void EnqueueHighControl(RemoteFrameType type, byte[] payload)
    {
        if (_cts.IsCancellationRequested) return;
        _highPriorityQueue.Enqueue((type, payload));
        try { _controlSendSignal.Release(); } catch { }
    }

    private Task EnqueueHighControlAsync(RemoteFrameType type, byte[] payload, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || _cts.IsCancellationRequested) return Task.CompletedTask;
        EnqueueHighControl(type, payload);
        return Task.CompletedTask;
    }

    private Task EnqueueLowControlAsync(RemoteFrameType type, byte[] payload, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.CompletedTask;
        if (_lowPriorityQueue.Count > 32)
            return WaitAndEnqueueLowAsync(type, payload, ct);

        _lowPriorityQueue.Enqueue((type, payload));
        try { _controlSendSignal.Release(); } catch { }
        return Task.CompletedTask;
    }

    private async Task WaitAndEnqueueLowAsync(RemoteFrameType type, byte[] payload, CancellationToken ct)
    {
        while (_lowPriorityQueue.Count > 32 && !ct.IsCancellationRequested)
            await Task.Delay(5, ct).ConfigureAwait(false);
        if (!ct.IsCancellationRequested)
        {
            _lowPriorityQueue.Enqueue((type, payload));
            try { _controlSendSignal.Release(); } catch { }
        }
    }

    /// <summary>
    /// Single prioritized FIFO sender loop: guarantees keys/clicks preserve exact arrival order (Ctrl+C, Ctrl+V!),
    /// delivers coalesced mouse moves with zero Task.Delay(8) penalty, and yields file chunks strictly behind input.
    /// </summary>
    private async Task ControlSendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _controlSendSignal.WaitAsync(ct).ConfigureAwait(false);

                while (!ct.IsCancellationRequested)
                {
                    if (_highPriorityQueue.TryDequeue(out var high))
                    {
                        await _controlChannel.SendAsync(high.Type, high.Payload, ct).ConfigureAwait(false);
                        continue;
                    }

                    RemoteMouseMoveMessage move;
                    bool hasMove;
                    lock (_mouseLock)
                    {
                        hasMove = _hasPendingMouseMove;
                        move = _pendingMouseMove;
                        _hasPendingMouseMove = false;
                    }
                    if (hasMove)
                    {
                        await _controlChannel.SendAsync(RemoteFrameType.MouseMove, RemoteWireProtocol.EncodeMouseMove(move), ct).ConfigureAwait(false);
                        continue;
                    }

                    if (_lowPriorityQueue.TryDequeue(out var low))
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

    private async Task ControlReceiveLoopAsync(CancellationToken ct)
    {
        using var cancelReg = AirDropFraming.BindSocketCancellation(_controlSocket, ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await _controlChannel.ReceiveAsync(ct).ConfigureAwait(false);
                if (frame is null) break;

                switch (frame.Value.Type)
                {
                    case RemoteFrameType.DisplayTopology:
                        var topo = RemoteWireProtocol.DeserializeJson<RemoteDisplayTopologyPayload>(frame.Value.Payload, frame.Value.Length);
                        if (topo is not null)
                        {
                            Topology = topo;
                            _isForegroundElevated = topo.IsForegroundElevated;
                            _isSecureDesktop = topo.IsSecureDesktop;
                            _isSystemServiceActive = topo.IsSystemServiceActive;
                            TopologyChanged?.Invoke(this, topo);
                        }
                        break;

                    case RemoteFrameType.CursorShape:
                        var shape = RemoteWireProtocol.DecodeCursorShape(frame.Value.Payload, frame.Value.Length);
                        lock (_cursorLock)
                        {
                            if (_cursorShapes.Count >= 64)
                                _cursorShapes.Clear();
                            _cursorShapes[shape.ShapeHash] = shape;
                            _activeCursorShapeHash = shape.ShapeHash;
                        }
                        CursorShapeUpdated?.Invoke(this, shape);
                        break;

                    case RemoteFrameType.CursorMove:
                        var move = RemoteWireProtocol.DecodeCursorMove(frame.Value.Payload, frame.Value.Length);
                        lock (_cursorLock)
                        {
                            _lastCursorMove = move;
                            if (move.ShapeHash != 0 && _cursorShapes.ContainsKey(move.ShapeHash))
                                _activeCursorShapeHash = move.ShapeHash;
                        }
                        CursorMoved?.Invoke(this, move);
                        break;

                    case RemoteFrameType.PrivacyScreenState:
                        var privacyState = RemoteWireProtocol.DeserializeJson<RemotePrivacyScreenStatePayload>(frame.Value.Payload, frame.Value.Length);
                        if (privacyState is not null)
                        {
                            IsPrivacyScreenActive = privacyState.IsActive;
                            PrivacyScreenStateChanged?.Invoke(this, privacyState);
                        }
                        break;

                    case RemoteFrameType.LiveSubtitleUpdate:
                        var subtitle = RemoteWireProtocol.DeserializeJson<RemoteLiveSubtitlePayload>(frame.Value.Payload, frame.Value.Length);
                        if (subtitle is not null)
                        {
                            subtitle.SpeakerRole = RemoteSubtitleSpeakerRole.Host;
                            string text = (subtitle.Text ?? string.Empty).Trim();
                            if (text.Length > 0)
                            {
                                subtitle.Text = text.Length > 512 ? text.Substring(0, 512) : text;
                                SubtitleReceived?.Invoke(this, subtitle);
                            }
                        }
                        break;

                    case RemoteFrameType.ClipboardSync:
                        var clip = RemoteWireProtocol.DeserializeJson<RemoteClipboardPayload>(frame.Value.Payload, frame.Value.Length);
                        if (clip is not null)
                            ClipboardReceived?.Invoke(this, clip);
                        break;

                    case RemoteFrameType.ClipboardFileStart:
                        var startPayload = RemoteWireProtocol.DeserializeJson<RemoteClipboardFileBatchStartPayload>(frame.Value.Payload, frame.Value.Length);
                        if (startPayload is not null)
                            _clipFileReceiver.HandleStart(startPayload);
                        break;

                    case RemoteFrameType.ClipboardFileChunk:
                        var chunkMsg = RemoteWireProtocol.DecodeClipboardFileChunk(frame.Value.Payload, frame.Value.Length);
                        _clipFileReceiver.HandleChunk(chunkMsg);
                        break;

                    case RemoteFrameType.ClipboardFileComplete:
                        var completePayload = RemoteWireProtocol.DeserializeJson<RemoteClipboardFileBatchCompletePayload>(frame.Value.Payload, frame.Value.Length);
                        if (completePayload is not null)
                        {
                            var ready = _clipFileReceiver.HandleComplete(completePayload);
                            if (ready is not null)
                                ClipboardFilesReceived?.Invoke(this, ready);
                        }
                        break;

                    case RemoteFrameType.Pong:
                        long sentTicks = RemoteWireProtocol.DecodePingPong(frame.Value.Payload, frame.Value.Length);
                        int rtt = (int)Math.Max(0, Math.Min(9999, (DateTime.UtcNow.Ticks - sentTicks) / TimeSpan.TicksPerMillisecond));
                        Interlocked.Exchange(ref _lastRttMs, rtt);
                        break;

                    case RemoteFrameType.Disconnect:
                        var disc = RemoteWireProtocol.DeserializeJson<RemoteDisconnectPayload>(frame.Value.Payload, frame.Value.Length);
                        Disconnect(disc?.ReasonCode ?? "HostEnded");
                        return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteDesktopClientSession.ControlLoop", ex);
        }
        finally
        {
            Disconnect("ConnectionLost");
        }
    }

    private async Task MediaReceiveLoopAsync(CancellationToken ct)
    {
        using var cancelReg = AirDropFraming.BindSocketCancellation(_mediaSocket, ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await _mediaChannel.ReceiveAsync(ct).ConfigureAwait(false);
                if (frame is null) break;

                Interlocked.Add(ref _mediaBytesWindow, frame.Value.Length);
                if (frame.Value.Type is RemoteFrameType.VideoH264Frame or RemoteFrameType.SharpSettlePatch or RemoteFrameType.DirtyTilesFrame)
                {
                    _mediaDecodeQueue.Enqueue(frame.Value);
                    try { _mediaDecodeSignal.Release(); } catch { }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteDesktopClientSession.MediaLoop", ex);
        }
        finally
        {
            try { _mediaDecodeSignal.Release(); } catch { }
            Disconnect("MediaLost");
        }
    }

    private void MediaDecodeLoop(CancellationToken ct)
    {
        MfH264StreamDecoder? decoder = null;
        var sw = new Stopwatch();
        var batch = new List<RemoteDecryptedFrame>(16);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    _mediaDecodeSignal.Wait(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // Honor renderer attach/detach reset immediately even on an idle screen with zero queued frames.
                if (_decoderResetRequested)
                {
                    _decoderResetRequested = false;
                    try { decoder?.Dispose(); } catch { }
                    decoder = null;
                    SignalAndClearDecoderResetAck();
                }

                batch.Clear();
                while (_mediaDecodeQueue.TryDequeue(out var queued))
                    batch.Add(queued);
                if (batch.Count == 0)
                    continue;

                // OpenUU burst-skip: if a newer H.264 IDR keyframe is already queued behind stale frames,
                // jump straight to it so the viewer catches up immediately with zero stale backlog.
                int startIdx = 0;
                if (batch.Count > 2)
                {
                    for (int i = batch.Count - 1; i > 0; i--)
                    {
                        if (batch[i].Type == RemoteFrameType.VideoH264Frame &&
                            batch[i].Length >= 18 &&
                            ((RemoteVideoFrameFlags)batch[i].Payload[9] & RemoteVideoFrameFlags.KeyFrame) != 0)
                        {
                            startIdx = i;
                            break;
                        }
                    }
                }

                if (_decoderResetRequested)
                {
                    _decoderResetRequested = false;
                    try { decoder?.Dispose(); } catch { }
                    decoder = null;
                    SignalAndClearDecoderResetAck();
                }

                for (int i = startIdx; i < batch.Count && !ct.IsCancellationRequested; i++)
                {
                    var frame = batch[i];
                    sw.Restart();
                    switch (frame.Type)
                    {
                        case RemoteFrameType.VideoH264Frame:
                            HandleH264Frame(ref decoder, frame, sw);
                            break;

                        case RemoteFrameType.SharpSettlePatch:
                            HandleTileFrame(frame, isSharpPatch: true, sw);
                            break;

                        case RemoteFrameType.DirtyTilesFrame:
                            _activeCodec = RemoteVideoCodecKind.DirtyTilesRgb;
                            HandleTileFrame(frame, isSharpPatch: false, sw);
                            break;
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteDesktopClientSession.MediaDecodeLoop", ex);
        }
        finally
        {
            // Single-thread ownership: ALWAYS dispose decoder on the decode thread that owns it!
            try { decoder?.Dispose(); } catch { }
            SignalAndClearDecoderResetAck();
        }
    }

    private void SignalAndClearDecoderResetAck()
    {
        ManualResetEventSlim? ack;
        lock (_gpuRendererLock)
        {
            ack = _decoderResetAck;
            _decoderResetAck = null;
        }
        try { ack?.Set(); } catch { }
    }

    private void HandleH264Frame(ref MfH264StreamDecoder? decoder, RemoteDecryptedFrame frame, Stopwatch sw)
    {
        var msg = RemoteWireProtocol.DecodeH264Frame(frame.Payload, frame.Length);
        if (msg.Width < 16 || msg.Height < 16 || msg.AnnexBData.Length == 0) return;

        _activeCodec = (msg.Flags & RemoteVideoFrameFlags.HardwareEncoded) != 0
            ? RemoteVideoCodecKind.H264Hardware
            : RemoteVideoCodecKind.H264Software;

        IntPtr sharedDm;
        bool tryGpu;
        lock (_gpuRendererLock)
        {
            tryGpu = _gpuRenderer is { IsReady: true } && !_gpuDecodeDisabled;
            sharedDm = tryGpu ? _gpuRenderer!.DxgiDeviceManagerPointer : IntPtr.Zero;
        }

        if (decoder is null || decoder.Width != msg.Width || decoder.Height != msg.Height)
        {
            decoder?.Dispose();
            decoder = MfH264StreamDecoder.TryCreate(msg.Width, msg.Height, sharedDm);
            if (decoder is null && sharedDm != IntPtr.Zero)
            {
                _gpuDecodeDisabled = true;
                decoder = MfH264StreamDecoder.TryCreate(msg.Width, msg.Height, IntPtr.Zero);
            }
            if (decoder is null) return;
        }

        bool isKey = (msg.Flags & RemoteVideoFrameFlags.KeyFrame) != 0;
        bool decoded = false;
        bool presentedDirectly = false;
        bool ranGpuPath = false;

        if (tryGpu && decoder.IsHardwareAccelerated && !_gpuDecodeDisabled)
        {
            lock (_gpuRendererLock)
            {
                if (_gpuRenderer is { IsReady: true } renderer && !_gpuDecodeDisabled)
                {
                    ranGpuPath = true;
                    bool presented = false;
                    var activeDecoder = decoder;
                    decoded = activeDecoder.DecodeToGpuSurface(msg.AnnexBData, msg.Width, msg.Height, (tex, slice, w, h) =>
                    {
                        presented = renderer.PresentGpuNv12(tex, slice, w, h, activeDecoder.CropX, activeDecoder.CropY);
                    }, isKey);

                    if (decoded && presented)
                    {
                        _gpuDecodeFailStreak = 0;
                        presentedDirectly = true;
                        lock (_frameLock)
                        {
                            _frameWidth = msg.Width;
                            _frameHeight = msg.Height;
                            _hasValidDecodedFrame = true;
                        }
                    }
                    else if ((decoded && !presented) || (!decoded && !decoder.LastFailureWasNeedMoreInput))
                    {
                        _gpuDecodeFailStreak++;
                        if (_gpuDecodeFailStreak >= 3)
                        {
                            _gpuDecodeDisabled = true;
                            decoder.Dispose();
                            decoder = null;
                            GpuRendererFallbackRequested?.Invoke(this, EventArgs.Empty);
                            RequestKeyFrame();
                        }
                    }
                }
            }
        }

        if (!ranGpuPath)
        {
            lock (_frameLock)
            {
                EnsureFrameBufferLocked(msg.Width, msg.Height);
                decoded = decoder.DecodeFrame(msg.AnnexBData, msg.Width, msg.Height, _frameBgra, msg.Width * 4, isKey);
                if (decoded)
                    _hasValidDecodedFrame = true;
            }

            if (decoded)
            {
                lock (_gpuRendererLock)
                {
                    if (_gpuRenderer is { IsReady: true } cpuRenderer)
                        presentedDirectly = cpuRenderer.PresentCpuBgra(_frameBgra, msg.Width, msg.Height, msg.Width * 4);
                }
            }
        }

        ushort decodeMs = (ushort)Math.Min(ushort.MaxValue, sw.ElapsedMilliseconds);
        EnqueueHighControl(RemoteFrameType.VideoAck, RemoteWireProtocol.EncodeVideoAck(new RemoteVideoAckMessage(msg.FrameSeq, decodeMs)));

        if (decoded)
        {
            _isSharpSettled = false;
            RecordDecodedFrameTiming();
            Interlocked.Increment(ref _framesWindow);
            if (!presentedDirectly)
                FrameUpdated?.Invoke(this, new RemoteDecodedFrameEventArgs(msg.Width, msg.Height, msg.Width * 4, dirtyRects: null, isSharpSettled: false));
        }
        else
        {
            // Throttle keyframe requests (even if failed packet was marked KeyFrame, e.g. stream-change warm-up)
            RequestKeyFrame();
        }
    }

    private void HandleTileFrame(RemoteDecryptedFrame frame, bool isSharpPatch, Stopwatch sw)
    {
        var batch = RemoteWireProtocol.DecodeTileBatch(frame.Payload, frame.Length);
        if (batch.FrameWidth < 16 || batch.FrameHeight < 16) return;

        var dirty = new List<Rectangle>(batch.Tiles.Count);
        bool presentedDirectly = false;
        lock (_frameLock)
        {
            EnsureFrameBufferLocked(batch.FrameWidth, batch.FrameHeight);
            DirtyTileCodec.DecodeAndApplyBatch(batch, _frameBgra, _frameWidth, _frameHeight, _frameWidth * 4, dirty);
            if (dirty.Count > 0)
                _hasValidDecodedFrame = true;
        }

        if (dirty.Count > 0)
        {
            lock (_gpuRendererLock)
            {
                if (_gpuRenderer is { IsReady: true } renderer)
                    presentedDirectly = renderer.PresentCpuBgra(_frameBgra, _frameWidth, _frameHeight, _frameWidth * 4);
            }
        }

        ushort decodeMs = (ushort)Math.Min(ushort.MaxValue, sw.ElapsedMilliseconds);
        EnqueueHighControl(RemoteFrameType.VideoAck, RemoteWireProtocol.EncodeVideoAck(new RemoteVideoAckMessage(batch.FrameSeq, decodeMs)));

        if (dirty.Count > 0)
        {
            _isSharpSettled = true;
            if (!isSharpPatch)
            {
                RecordDecodedFrameTiming();
                Interlocked.Increment(ref _framesWindow);
            }
            if (!presentedDirectly)
                FrameUpdated?.Invoke(this, new RemoteDecodedFrameEventArgs(_frameWidth, _frameHeight, _frameWidth * 4, dirty, isSharpSettled: true));
        }
    }

    private void RecordDecodedFrameTiming()
    {
        long nowMs = _fpsClock.ElapsedMilliseconds;
        lock (_fpsLock)
        {
            if (_lastDecodedFrameMs >= 0)
            {
                long delta = nowMs - _lastDecodedFrameMs;
                if (delta >= 4 && delta <= 125)
                {
                    _activeDeltaSumMs += delta;
                    _activeDeltaCount++;
                }
            }
            _lastDecodedFrameMs = nowMs;
        }
    }

    public static (double Fps, bool IsIdle) ComputeActiveFpsTelemetry(
        int framesInWindow,
        double windowSeconds,
        int activeDeltaCount,
        double activeDeltaSumMs,
        long idleMs,
        bool hasValidFrame,
        ref double lastActiveFps)
    {
        if (activeDeltaCount >= 2 && activeDeltaSumMs > 0)
        {
            double fps = Math.Min(60.0, Math.Round((activeDeltaCount * 1000.0) / activeDeltaSumMs, 1));
            lastActiveFps = fps;
            return (fps, false);
        }

        if (framesInWindow > 0)
        {
            double fps = lastActiveFps > 0 ? lastActiveFps : Math.Round(framesInWindow / Math.Max(0.2, windowSeconds), 1);
            return (fps, false);
        }

        bool isIdle = hasValidFrame && idleMs >= 1500;
        return (isIdle ? 0.0 : lastActiveFps, isIdle);
    }

    private void EnsureFrameBufferLocked(int width, int height)
    {
        int need = width * height * 4;
        if (_frameWidth != width || _frameHeight != height || _frameBgra.Length != need)
        {
            _frameWidth = width;
            _frameHeight = height;
            _frameBgra = new byte[need];
        }
    }

    private async Task HeartbeatAndTelemetryLoopAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long lastTick = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                long now = sw.ElapsedMilliseconds;
                double dt = Math.Max(0.2, (now - lastTick) / 1000.0);
                lastTick = now;

                EnqueueHighControl(RemoteFrameType.Ping, RemoteWireProtocol.EncodePingPong(DateTime.UtcNow.Ticks));

                long bytes = Interlocked.Exchange(ref _mediaBytesWindow, 0);
                int frames = Interlocked.Exchange(ref _framesWindow, 0);
                double activeSum;
                int activeCount;
                long lastFrameMs;
                lock (_fpsLock)
                {
                    activeSum = _activeDeltaSumMs;
                    activeCount = _activeDeltaCount;
                    _activeDeltaSumMs = 0;
                    _activeDeltaCount = 0;
                    lastFrameMs = _lastDecodedFrameMs;
                }
                long idleMs = lastFrameMs >= 0 ? (_fpsClock.ElapsedMilliseconds - lastFrameMs) : long.MaxValue;
                var (fps, isIdle) = ComputeActiveFpsTelemetry(
                    frames, dt, activeCount, activeSum, idleMs, _hasValidDecodedFrame, ref _lastActiveFps);

                TelemetryUpdated?.Invoke(this, new RemoteSessionTelemetry
                {
                    Fps = fps,
                    IsIdle = isIdle,
                    RttMs = Volatile.Read(ref _lastRttMs),
                    BitrateMbps = Math.Round((bytes * 8.0) / (dt * 1_000_000.0), 2),
                    ActiveCodec = _activeCodec,
                    IsSharpSettled = _isSharpSettled,
                    IsForegroundElevated = _isForegroundElevated,
                    IsSecureDesktop = _isSecureDesktop,
                    IsSystemServiceActive = _isSystemServiceActive,
                    Width = _hasValidDecodedFrame ? _frameWidth : 0,
                    Height = _hasValidDecodedFrame ? _frameHeight : 0
                });
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnect("Disposed");
        try { _clipFileSendCts?.Cancel(); _clipFileSendCts?.Dispose(); _clipFileSendCts = null; } catch { }

        // Wait for decode thread (including decoder disposal) and worker loops BEFORE disposing channels/signals!
        try { _mediaDecodeSignal.Release(); } catch { }
        try { _mediaDecodeThread?.Join(3000); } catch { }
        _mediaDecodeThread = null;
        WaitTaskSafe(_mediaLoopTask, 1500);
        WaitTaskSafe(_controlLoopTask, 1000);
        WaitTaskSafe(_controlSendTask, 1000);
        WaitTaskSafe(_telemetryTask, 500);

        _clipFileReceiver.Dispose();
        _mediaChannel.Dispose();
        _controlChannel.Dispose();
        try { _mediaDecodeSignal.Dispose(); } catch { }
        try { _controlSendSignal.Dispose(); } catch { }
        _cts.Dispose();
    }

    private static void WaitTaskSafe(Task? task, int timeoutMs)
    {
        if (task is null) return;
        try { task.Wait(timeoutMs); } catch { }
    }
}
