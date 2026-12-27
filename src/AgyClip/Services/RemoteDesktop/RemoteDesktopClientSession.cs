using System.Diagnostics;
using System.Drawing;
using System.Net.Sockets;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;

namespace AgyClip.Services.RemoteDesktop;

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
/// Owns dual encrypted TCP channels (Control + Media), H.264/DirtyTile decoding into a thread-safe BGRA framebuffer,
/// 120Hz mouse-move coalescing, closed-loop VideoAck pacing, heartbeat RTT measurement, and clipboard sync.
/// </summary>
public sealed class RemoteDesktopClientSession : IDisposable
{
    private readonly Socket _controlSocket;
    private readonly Socket _mediaSocket;
    private readonly RemoteCryptoChannel _controlChannel;
    private readonly RemoteCryptoChannel _mediaChannel;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _frameLock = new();
    private readonly object _mouseLock = new();

    private readonly RemoteClipboardFileReceiver _clipFileReceiver = new();
    private CancellationTokenSource? _clipFileSendCts;
    private byte[] _frameBgra = Array.Empty<byte>();
    private int _frameWidth;
    private int _frameHeight;
    private MfH264StreamDecoder? _h264Decoder;

    private bool _hasPendingMouseMove;
    private RemoteMouseMoveMessage _pendingMouseMove;
    private uint _mouseSeq;
    private long _mediaBytesWindow;
    private int _framesWindow;
    private int _lastRttMs;
    private volatile bool _isSharpSettled;
    private volatile RemoteVideoCodecKind _activeCodec;
    private volatile bool _isForegroundElevated;
    private int _endedFlag;
    private bool _disposed;

    public string SessionId { get; }
    public AirDropPeerNode Peer { get; }
    public string HostDeviceId { get; }
    public string HostName { get; }
    public RemoteAccessPermission GrantedPermission { get; private set; }
    public RemoteDisplayTopologyPayload Topology { get; private set; }

    public event EventHandler<RemoteDecodedFrameEventArgs>? FrameUpdated;
    public event EventHandler<RemoteDisplayTopologyPayload>? TopologyChanged;
    public event EventHandler<RemoteCursorShapeMessage>? CursorShapeUpdated;
    public event EventHandler<RemoteCursorMoveMessage>? CursorMoved;
    public event EventHandler<RemoteClipboardPayload>? ClipboardReceived;
    public event EventHandler<RemoteClipboardFilesReadyEventArgs>? ClipboardFilesReceived;
    public event EventHandler<RemoteSessionTelemetry>? TelemetryUpdated;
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
        GrantedPermission = accept.GrantedPermission;
        _activeCodec = accept.InitialCodec;
        Topology = accept.Topology ?? new RemoteDisplayTopologyPayload();
        _isForegroundElevated = Topology.IsForegroundElevated;
        _controlSocket = controlSocket;
        _controlChannel = controlChannel;
        _mediaSocket = mediaSocket;
        _mediaChannel = mediaChannel;
    }

    public void Start()
    {
        var ct = _cts.Token;
        _ = Task.Run(() => ControlReceiveLoopAsync(ct), ct);
        _ = Task.Run(() => MediaReceiveLoopAsync(ct), ct);
        _ = Task.Run(() => MouseCoalesceLoopAsync(ct), ct);
        _ = Task.Run(() => HeartbeatAndTelemetryLoopAsync(ct), ct);
    }

    public bool TryGetLatestFrameSize(out int width, out int height)
    {
        lock (_frameLock)
        {
            width = _frameWidth;
            height = _frameHeight;
            return _frameWidth >= 16 && _frameHeight >= 16 && _frameBgra.Length >= _frameWidth * _frameHeight * 4;
        }
    }

    public void RequestKeyFrame()
    {
        if (_disposed) return;
        SendControlFireAndForget(RemoteFrameType.RequestKeyFrame, new byte[] { 1 });
    }

    /// <summary>
    /// Copies the latest decoded BGRA frame (or specific dirty rects) into a WPF WriteableBitmap backbuffer under lock.
    /// </summary>
    public bool CopyFrameToUnmanaged(IntPtr dstBackBuffer, int dstStride, int expectedWidth, int expectedHeight, IReadOnlyList<Rectangle>? dirtyRects)
    {
        lock (_frameLock)
        {
            if (_frameWidth != expectedWidth || _frameHeight != expectedHeight || _frameBgra.Length < expectedWidth * expectedHeight * 4)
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

    public void EnqueueMouseMove(ushort normX, ushort normY, byte monitorIndex)
    {
        if (GrantedPermission != RemoteAccessPermission.Control || _disposed) return;
        lock (_mouseLock)
        {
            _pendingMouseMove = new RemoteMouseMoveMessage(normX, normY, monitorIndex, ++_mouseSeq);
            _hasPendingMouseMove = true;
        }
    }

    public void SendMouseButton(ushort normX, ushort normY, RemoteMouseButtonKind button, bool isDown, byte monitorIndex)
    {
        if (GrantedPermission != RemoteAccessPermission.Control || _disposed) return;
        SendControlFireAndForget(RemoteFrameType.MouseButton,
            RemoteWireProtocol.EncodeMouseButton(new RemoteMouseButtonMessage(normX, normY, button, isDown, monitorIndex)));
    }

    public void SendMouseWheel(ushort normX, ushort normY, short deltaY, short deltaX, byte monitorIndex)
    {
        if (GrantedPermission != RemoteAccessPermission.Control || _disposed) return;
        SendControlFireAndForget(RemoteFrameType.MouseWheel,
            RemoteWireProtocol.EncodeMouseWheel(new RemoteMouseWheelMessage(normX, normY, deltaY, deltaX, monitorIndex)));
    }

    public void SendKeyEvent(ushort vk, ushort scanCode, RemoteKeyFlags flags)
    {
        if (GrantedPermission != RemoteAccessPermission.Control || _disposed) return;
        SendControlFireAndForget(RemoteFrameType.KeyEvent,
            RemoteWireProtocol.EncodeKeyEvent(new RemoteKeyMessage(vk, scanCode, flags)));
    }

    public void SendReleaseAllInputs()
    {
        if (_disposed) return;
        SendControlFireAndForget(RemoteFrameType.ReleaseAllInputs, Array.Empty<byte>());
    }

    public void SendSpecialShortcut(RemoteSpecialShortcut shortcut)
    {
        if (GrantedPermission != RemoteAccessPermission.Control || _disposed) return;
        SendControlFireAndForget(RemoteFrameType.SpecialShortcut, new[] { (byte)shortcut });
    }

    public void SwitchDisplay(int monitorIndex)
    {
        if (_disposed) return;
        SendControlFireAndForget(RemoteFrameType.SwitchDisplay, new[] { (byte)Math.Max(0, monitorIndex) });
    }

    public void SetQualityPreset(RemoteQualityPreset preset, byte targetFps = 60, ushort targetBitrateMbps = 0)
    {
        if (_disposed) return;
        SendControlFireAndForget(RemoteFrameType.QualityConfig,
            RemoteWireProtocol.EncodeQualityConfig(new RemoteQualityConfigMessage(preset, targetFps, targetBitrateMbps)));
    }

    public void SendClipboard(RemoteClipboardPayload payload)
    {
        if (_disposed) return;
        SendControlFireAndForget(RemoteFrameType.ClipboardSync, RemoteWireProtocol.SerializeJson(payload));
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

    public void Disconnect(string reason = "ViewerClosed")
    {
        if (Interlocked.Exchange(ref _endedFlag, 1) != 0) return;
        try
        {
            byte[] json = RemoteWireProtocol.SerializeJson(new RemoteDisconnectPayload { ReasonCode = reason });
            _ = _controlChannel.SendAsync(RemoteFrameType.Disconnect, json, CancellationToken.None);
        }
        catch { }

        try { _cts.Cancel(); } catch { }
        try { _controlSocket.Close(); } catch { }
        try { _mediaSocket.Close(); } catch { }
        try { Disconnected?.Invoke(this, reason); } catch { }
    }

    private void SendControlFireAndForget(RemoteFrameType type, byte[] payload)
    {
        if (_cts.IsCancellationRequested) return;
        _ = Task.Run(async () =>
        {
            try { await _controlChannel.SendAsync(type, payload, _cts.Token).ConfigureAwait(false); }
            catch { }
        });
    }

    private async Task MouseCoalesceLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(8, ct).ConfigureAwait(false); // 125 Hz coalesced mouse updates
                RemoteMouseMoveMessage msg;
                bool send;
                lock (_mouseLock)
                {
                    send = _hasPendingMouseMove;
                    msg = _pendingMouseMove;
                    _hasPendingMouseMove = false;
                }
                if (send)
                    await _controlChannel.SendAsync(RemoteFrameType.MouseMove, RemoteWireProtocol.EncodeMouseMove(msg), ct).ConfigureAwait(false);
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
                            TopologyChanged?.Invoke(this, topo);
                        }
                        break;

                    case RemoteFrameType.CursorShape:
                        var shape = RemoteWireProtocol.DecodeCursorShape(frame.Value.Payload, frame.Value.Length);
                        CursorShapeUpdated?.Invoke(this, shape);
                        break;

                    case RemoteFrameType.CursorMove:
                        var move = RemoteWireProtocol.DecodeCursorMove(frame.Value.Payload, frame.Value.Length);
                        CursorMoved?.Invoke(this, move);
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
        var sw = new Stopwatch();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await _mediaChannel.ReceiveAsync(ct).ConfigureAwait(false);
                if (frame is null) break;

                Interlocked.Add(ref _mediaBytesWindow, frame.Value.Length);
                sw.Restart();

                switch (frame.Value.Type)
                {
                    case RemoteFrameType.VideoH264Frame:
                        HandleH264Frame(frame.Value, sw, ct);
                        break;

                    case RemoteFrameType.SharpSettlePatch:
                        HandleTileFrame(frame.Value, isSharpPatch: true, sw, ct);
                        break;

                    case RemoteFrameType.DirtyTilesFrame:
                        _activeCodec = RemoteVideoCodecKind.DirtyTilesRgb;
                        HandleTileFrame(frame.Value, isSharpPatch: false, sw, ct);
                        break;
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
            Disconnect("MediaLost");
        }
    }

    private void HandleH264Frame(RemoteDecryptedFrame frame, Stopwatch sw, CancellationToken ct)
    {
        var msg = RemoteWireProtocol.DecodeH264Frame(frame.Payload, frame.Length);
        if (msg.Width < 16 || msg.Height < 16 || msg.AnnexBData.Length == 0) return;

        _activeCodec = (msg.Flags & RemoteVideoFrameFlags.HardwareEncoded) != 0
            ? RemoteVideoCodecKind.H264Hardware
            : RemoteVideoCodecKind.H264Software;

        if (_h264Decoder is null || _h264Decoder.Width != msg.Width || _h264Decoder.Height != msg.Height)
        {
            _h264Decoder?.Dispose();
            _h264Decoder = MfH264StreamDecoder.TryCreate(msg.Width, msg.Height);
            if (_h264Decoder is null) return;
        }

        bool decoded;
        lock (_frameLock)
        {
            EnsureFrameBufferLocked(msg.Width, msg.Height);
            decoded = _h264Decoder.DecodeFrame(msg.AnnexBData, msg.Width, msg.Height, _frameBgra, msg.Width * 4);
        }

        ushort decodeMs = (ushort)Math.Min(ushort.MaxValue, sw.ElapsedMilliseconds);
        SendControlFireAndForget(RemoteFrameType.VideoAck, RemoteWireProtocol.EncodeVideoAck(new RemoteVideoAckMessage(msg.FrameSeq, decodeMs)));

        if (decoded)
        {
            _isSharpSettled = false;
            Interlocked.Increment(ref _framesWindow);
            FrameUpdated?.Invoke(this, new RemoteDecodedFrameEventArgs(msg.Width, msg.Height, msg.Width * 4, dirtyRects: null, isSharpSettled: false));
        }
        else if ((msg.Flags & RemoteVideoFrameFlags.KeyFrame) == 0)
        {
            SendControlFireAndForget(RemoteFrameType.RequestKeyFrame, new byte[] { 1 });
        }
    }

    private void HandleTileFrame(RemoteDecryptedFrame frame, bool isSharpPatch, Stopwatch sw, CancellationToken ct)
    {
        var batch = RemoteWireProtocol.DecodeTileBatch(frame.Payload, frame.Length);
        if (batch.FrameWidth < 16 || batch.FrameHeight < 16) return;

        var dirty = new List<Rectangle>(batch.Tiles.Count);
        lock (_frameLock)
        {
            EnsureFrameBufferLocked(batch.FrameWidth, batch.FrameHeight);
            DirtyTileCodec.DecodeAndApplyBatch(batch, _frameBgra, _frameWidth, _frameHeight, _frameWidth * 4, dirty);
        }

        ushort decodeMs = (ushort)Math.Min(ushort.MaxValue, sw.ElapsedMilliseconds);
        SendControlFireAndForget(RemoteFrameType.VideoAck, RemoteWireProtocol.EncodeVideoAck(new RemoteVideoAckMessage(batch.FrameSeq, decodeMs)));

        if (dirty.Count > 0)
        {
            _isSharpSettled = true;
            if (!isSharpPatch) Interlocked.Increment(ref _framesWindow);
            FrameUpdated?.Invoke(this, new RemoteDecodedFrameEventArgs(_frameWidth, _frameHeight, _frameWidth * 4, dirty, isSharpSettled: true));
        }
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

                // Send Ping
                await _controlChannel.SendAsync(RemoteFrameType.Ping, RemoteWireProtocol.EncodePingPong(DateTime.UtcNow.Ticks), ct)
                    .ConfigureAwait(false);

                long bytes = Interlocked.Exchange(ref _mediaBytesWindow, 0);
                int frames = Interlocked.Exchange(ref _framesWindow, 0);

                TelemetryUpdated?.Invoke(this, new RemoteSessionTelemetry
                {
                    Fps = Math.Round(frames / dt, 1),
                    RttMs = Volatile.Read(ref _lastRttMs),
                    BitrateMbps = Math.Round((bytes * 8.0) / (dt * 1_000_000.0), 2),
                    ActiveCodec = _activeCodec,
                    IsSharpSettled = _isSharpSettled,
                    IsForegroundElevated = _isForegroundElevated,
                    Width = _frameWidth,
                    Height = _frameHeight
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
        _clipFileReceiver.Dispose();
        _h264Decoder?.Dispose();
        _mediaChannel.Dispose();
        _controlChannel.Dispose();
        _cts.Dispose();
    }
}
