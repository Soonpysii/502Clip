using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native.Kvm;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services.RemoteDesktop;

namespace AgyClip.Services.Kvm;

public sealed class KvmConnectResult
{
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Asymmetric Master/Secondary peer-to-peer Software KVM service (跨屏键鼠共享).
/// - Master (user picked Left/Right/Top/Bottom): owns edge crossing, Raw Input capture hook, and auto-reconnect.
/// - Secondary (accepted incoming connection): passively acts as Master's extended screen; never writes KvmEnabled,
///   never auto-reconnects back to Master, and never installs a local hijacking hook.
/// </summary>
public sealed class CrossScreenKvmService : IDisposable
{
    private const int AuthPromptTimeoutMs = 45_000;
    private const int PingIntervalMs = 1_000;
    private const int ActiveHeartbeatTimeoutMs = 12_000;
    private const int IdleHeartbeatTimeoutMs = 15_000;
    private const int DscpEfTos = 0xB8;

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private sealed class ActiveKvmSession : IDisposable
    {
        public readonly string SessionId;
        public readonly KvmRole Role;
        public readonly string PeerDeviceId;
        public readonly string PeerName;
        public readonly Socket Socket;
        public readonly RemoteCryptoChannel Channel;
        public readonly KvmUdpMouseChannel? UdpChannel;
        public int UdpVerified;
        public bool IsUdpActive => UdpChannel is not null && Volatile.Read(ref UdpVerified) != 0;
        public readonly AutoResetEvent UdpSendEvent = new(false);
        public Thread? UdpSendThread;
        public uint UdpTxEpoch;
        public uint UdpTxSeq;
        public int UdpTxAccX;
        public int UdpTxAccY;
        public uint LastUdpRxSeq;
        public int LastUdpAccX;
        public int LastUdpAccY;
        public uint LastUdpSenderTsMs;
        public long LastUdpInjectClockMs;
        public readonly ManualResetEventSlim SecondaryControlledEvent = new(false);
        public Task? SecondaryKeepAwakeTask;
        public readonly CancellationTokenSource Cts = new();
        public readonly ConcurrentQueue<(RemoteFrameType Type, byte[] Payload)> HighQueue = new();
        public readonly ConcurrentQueue<(RemoteFrameType Type, byte[] Payload)> LowQueue = new();
        public readonly SemaphoreSlim SendSignal = new(0);
        public int SignalPending;
        private const int DeltaRingCapacity = 4;

        private struct PendingDeltaEntry
        {
            public int Dx;
            public int Dy;
            public uint Epoch;
        }

        public readonly object DeltaLock = new();
        private readonly PendingDeltaEntry[] _deltaRing = new PendingDeltaEntry[DeltaRingCapacity];
        private int _deltaHead;
        private int _deltaCount;
        public readonly RemoteClipboardFileReceiver ClipFileReceiver = new();
        public CancellationTokenSource? ClipFileSendCts;
        public long LastActivityClockMs;
        public long LastPingSentMs;
        public int RttMs;
        public int ClosedFlag;

        public ActiveKvmSession(string sessionId, KvmRole role, string peerDeviceId, string peerName, Socket socket, RemoteCryptoChannel channel, long initialClockMs, KvmUdpMouseChannel? udpChannel = null)
        {
            SessionId = sessionId;
            Role = role;
            PeerDeviceId = peerDeviceId;
            PeerName = peerName;
            Socket = socket;
            Channel = channel;
            LastActivityClockMs = initialClockMs;
            UdpChannel = udpChannel;
        }

        private void SignalSend()
        {
            if (Interlocked.Exchange(ref SignalPending, 1) == 0)
            {
                try { SendSignal.Release(); } catch { }
            }
        }

        public void EnqueueHigh(RemoteFrameType type, byte[] payload)
        {
            if (Cts.IsCancellationRequested) return;
            HighQueue.Enqueue((type, payload));
            SignalSend();
        }

        public void EnqueueLow(RemoteFrameType type, byte[] payload)
        {
            if (Cts.IsCancellationRequested) return;
            LowQueue.Enqueue((type, payload));
            SignalSend();
        }

        public void AccumulateDelta(short dx, short dy, uint epoch)
        {
            if (Cts.IsCancellationRequested) return;
            lock (DeltaLock)
            {
                if (_deltaCount > 0 && _deltaRing[_deltaHead].Epoch != epoch)
                {
                    _deltaHead = 0;
                    _deltaCount = 0;
                }

                if (_deltaCount < DeltaRingCapacity)
                {
                    int tail = (_deltaHead + _deltaCount) % DeltaRingCapacity;
                    _deltaRing[tail] = new PendingDeltaEntry { Dx = dx, Dy = dy, Epoch = epoch };
                    _deltaCount++;
                }
                else
                {
                    int last = (_deltaHead + _deltaCount - 1) % DeltaRingCapacity;
                    _deltaRing[last].Dx += dx;
                    _deltaRing[last].Dy += dy;
                }
            }
            if (IsUdpActive)
                try { UdpSendEvent.Set(); } catch { }
            else
                SignalSend();
        }

        public bool TryDequeueDelta(out int dx, out int dy, out uint epoch)
        {
            lock (DeltaLock)
            {
                if (_deltaCount == 0)
                {
                    dx = 0;
                    dy = 0;
                    epoch = 0;
                    return false;
                }

                var entry = _deltaRing[_deltaHead];
                _deltaHead = (_deltaHead + 1) % DeltaRingCapacity;
                _deltaCount--;
                dx = entry.Dx;
                dy = entry.Dy;
                epoch = entry.Epoch;
                return true;
            }
        }

        public void ResetUdpTxEpoch(uint epoch)
        {
            lock (DeltaLock)
            {
                _deltaHead = 0;
                _deltaCount = 0;
                UdpTxEpoch = epoch;
                UdpTxSeq = 0;
                UdpTxAccX = 0;
                UdpTxAccY = 0;
            }
        }

        public void ClearPendingDelta()
        {
            lock (DeltaLock)
            {
                _deltaHead = 0;
                _deltaCount = 0;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref ClosedFlag, 1) != 0) return;
            try { Cts.Cancel(); } catch { }
            try { ClipFileSendCts?.Cancel(); ClipFileSendCts?.Dispose(); } catch { }
            try { SecondaryControlledEvent.Reset(); } catch { }
            try { UdpSendEvent.Set(); } catch { }
            try { SendSignal.Release(); } catch { }
            try { UdpSendThread?.Join(200); } catch { }
            try { SecondaryKeepAwakeTask?.Wait(200); } catch { }
            try { UdpChannel?.Dispose(); } catch { }
            try { UdpSendEvent.Dispose(); } catch { }
            try { SecondaryControlledEvent.Dispose(); } catch { }
            try { Socket.Close(); } catch { }
            try { ClipFileReceiver.Dispose(); } catch { }
            try { Channel.Dispose(); } catch { }
            try { SendSignal.Dispose(); } catch { }
            try { Cts.Dispose(); } catch { }
        }
    }

    private readonly IAppSettingsStore _settingsStore;
    private readonly AirDropService _airDropService;
    private readonly RemoteDesktopService _remoteDesktopService;
    private readonly Func<IRemoteInputInjector> _injectorFactory;
    private readonly Func<List<RemoteDisplayInfo>> _displayEnumerator;
    private readonly bool _enableInputHooks;
    private readonly bool _enableUdpFastPath;
    private readonly KvmEdgeCrossingEngine _edgeEngine = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private readonly object _sessionLock = new();
    private readonly object _secondaryInputLock = new();
    private readonly object _displayCacheLock = new();
    private int _highResTimerActive;
    private readonly ConcurrentDictionary<string, byte> _connectingPeers = new(StringComparer.OrdinalIgnoreCase);

    private ActiveKvmSession? _session;
    private IRemoteInputInjector? _activeInjector;
    private KvmInputHook? _hook;
    private System.Threading.Timer? _reconnectTimer;
    private List<RemoteDisplayInfo> _cachedDisplays = new();
    private long _lastDisplayRefreshMs = -10_000;
    private int _displayRefreshInFlight;

    private volatile KvmRole _role = KvmRole.None;
    private volatile KvmConnectionState _state = KvmConnectionState.Disconnected;
    private volatile bool _isPaused;
    private volatile bool _isSuspendedByRemoteDesktop;
    private uint _activeEpoch;
    private KvmScreenEdge _peerEdge;
    private KvmScreenEdge _remoteReturnEdge;
    private double _remoteVirtualX;
    private double _remoteVirtualY;
    private int _lastLiveCursorX;
    private int _lastLiveCursorY;
    private bool _hasLastLiveCursor;
    private bool _lastMoveWasSignificantUnclamped;
    private int _consecutiveFrozenMoves;
    private int _pendingAuthPrompts;
    private int _reconnectingFlag;
    private bool _disposed;

    public bool IsConnected => _session is not null;
    public bool IsUdpFastPathActive => _session?.IsUdpActive == true;
    public bool IsPaused => _isPaused;
    public bool IsSuspendedByRemoteDesktop => _isSuspendedByRemoteDesktop;
    public KvmRole Role => _role;
    public KvmConnectionState State => _state;
    public KvmScreenEdge PeerEdge => _peerEdge;
    public string? ActivePeerDeviceId => _session?.PeerDeviceId;
    public string? ActivePeerName => _session?.PeerName;
    public bool ShouldHoldNetworkActive =>
        _session is not null ||
        _settingsStore.Current.KvmEnabled ||
        Volatile.Read(ref _pendingAuthPrompts) > 0;

    public event EventHandler<KvmIncomingAuthEventArgs>? IncomingAuthPromptRequired;
    public event EventHandler<KvmStatusSnapshot>? StateChanged;
    public event EventHandler<string>? EdgeCrossedToPeer;
    public event EventHandler<string>? ReturnedFromPeer;
    public event EventHandler<string>? PeerDisconnectedWhileControlling;
    public event EventHandler? EmergencyEscaped;
    public event EventHandler? AuthorizedDevicesChanged;
    public event EventHandler<RemoteClipboardPayload>? ClipboardReceived;
    public event EventHandler<RemoteClipboardFilesReadyEventArgs>? ClipboardFilesReceived;

    public CrossScreenKvmService(
        IAppSettingsStore settingsStore,
        AirDropService airDropService,
        RemoteDesktopService remoteDesktopService,
        Func<IRemoteInputInjector>? injectorFactory = null,
        Func<List<RemoteDisplayInfo>>? displayEnumerator = null,
        bool enableInputHooks = true,
        bool enableUdpFastPath = true)
    {
        _settingsStore = settingsStore;
        _airDropService = airDropService;
        _remoteDesktopService = remoteDesktopService;
        _injectorFactory = injectorFactory ?? (() => new Win32RemoteInputInjector());
        _displayEnumerator = displayEnumerator ?? RemoteDisplayEnumerator.EnumerateDisplays;
        _enableInputHooks = enableInputHooks;
        _enableUdpFastPath = enableUdpFastPath;
        _peerEdge = settingsStore.Current.KvmPeerEdge;

        _airDropService.Kvm = this;
        _airDropService.KvmActivityHoldProvider = () => ShouldHoldNetworkActive;
        _airDropService.AttachKvmServerHandler(HandleIncomingKvmConnectAsync);
        _airDropService.PeersChanged += OnPeersChanged;
        _remoteDesktopService.ActivityChanged += OnRemoteDesktopActivityChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;

        _reconnectTimer = new System.Threading.Timer(OnReconnectTimerTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        RaiseStateChanged();
    }

    public KvmStatusSnapshot GetStatusSnapshot()
    {
        ActiveKvmSession? s;
        lock (_sessionLock) s = _session;
        bool isMasterEnabled = _settingsStore.Current.KvmEnabled;
        return new KvmStatusSnapshot
        {
            Role = s?.Role ?? _role,
            State = _state,
            IsEnabled = isMasterEnabled,
            IsPaused = _isPaused,
            IsSuspendedByRemoteDesktop = _isSuspendedByRemoteDesktop,
            PeerDeviceId = s?.PeerDeviceId ?? (isMasterEnabled ? _settingsStore.Current.KvmPairedDeviceId : null),
            PeerName = s?.PeerName ?? (isMasterEnabled ? _settingsStore.Current.KvmPairedDeviceName : null),
            PeerEdge = _peerEdge,
            RttMs = s?.RttMs ?? 0
        };
    }

    public void StartBackgroundReconnectIfEnabled()
    {
        if (_disposed) return;
        if (!_settingsStore.Current.KvmEnabled || string.IsNullOrWhiteSpace(_settingsStore.Current.KvmPairedDeviceId))
            return;

        if (_airDropService.IsEnabled && !_airDropService.IsActive)
            _airDropService.Activate();
        UpdateReconnectTimer();
        _ = TryAutoReconnectAsync();
    }

    public void SetPeerEdge(KvmScreenEdge edge)
    {
        _peerEdge = edge;
        if (_role == KvmRole.Master || _settingsStore.Current.KvmEnabled)
            _settingsStore.Update(s => s.KvmPeerEdge = edge);

        ActiveKvmSession? s;
        lock (_sessionLock) s = _session;
        if (s is not null && s.Role == KvmRole.Master)
            s.EnqueueHigh(RemoteFrameType.KvmEdgeConfig, KvmWireProtocol.EncodeEdgeConfig(new KvmEdgeConfigMessage(edge)));

        RaiseStateChanged();
    }

    public void SetPaused(bool paused)
    {
        _isPaused = paused;
        if (paused && _state == KvmConnectionState.ControllingPeer)
            ExitControllingToLocal(sendLeave: true, notifyReturn: false);

        _hook?.SetPaused(paused || _isSuspendedByRemoteDesktop);
        RaiseStateChanged();
    }

    public void SendClipboard(RemoteClipboardPayload payload)
    {
        ActiveKvmSession? s;
        lock (_sessionLock) s = _session;
        if (s is null || !_settingsStore.Current.KvmClipboardSync) return;
        // Always use LowQueue so clipboard text/images can NEVER starve mouse deltas or KvmLeave.
        s.EnqueueLow(RemoteFrameType.ClipboardSync, RemoteWireProtocol.SerializeJson(payload));
    }

    public void SendClipboardFiles(IReadOnlyList<string> localPaths, Action<string>? onStatusHint = null)
    {
        ActiveKvmSession? s;
        lock (_sessionLock) s = _session;
        if (s is null || !_settingsStore.Current.KvmClipboardSync || localPaths is null || localPaths.Count == 0)
            return;

        var oldCts = Interlocked.Exchange(ref s.ClipFileSendCts, new CancellationTokenSource());
        try { oldCts?.Cancel(); oldCts?.Dispose(); } catch { }
        var sendCts = s.ClipFileSendCts!;

        _ = Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(s.Cts.Token, sendCts.Token);
            try
            {
                var plan = RemoteClipboardFileTransfer.BuildBatchFromPaths(localPaths);
                if (plan.TooLarge) { onStatusHint?.Invoke("TooLarge"); return; }
                if (plan.RootEntryNames.Count == 0) return;
                if (plan.TotalBytes >= 5 * 1024 * 1024)
                    onStatusHint?.Invoke($"Syncing:{plan.RootEntryNames.Count}");

                // Always stream clipboard file chunks on LowQueue so real-time mouse/key frames stay responsive.
                Func<RemoteFrameType, byte[], CancellationToken, Task> sender =
                    (t, p, _) => { s.EnqueueLow(t, p); return Task.CompletedTask; };

                await RemoteClipboardFileTransfer.SendBatchAsync(sender, plan, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AppLogger.LogError("CrossScreenKvmService.SendClipboardFiles", ex); }
        });
    }

    public Task<KvmConnectResult> ConnectToPeerAsync(AirDropPeerNode peer, KvmScreenEdge peerEdge, CancellationToken ct) =>
        ConnectToPeerCoreAsync(peer, peerEdge, isAutoReconnect: false, ct);

    private async Task<KvmConnectResult> ConnectToPeerCoreAsync(AirDropPeerNode peer, KvmScreenEdge peerEdge, bool isAutoReconnect, CancellationToken ct)
    {
        if (_disposed)
            return new KvmConnectResult { Success = false, ErrorCode = "Disposed" };

        if (peer is null || string.IsNullOrWhiteSpace(peer.BestIp) || peer.TcpPort <= 0)
            return new KvmConnectResult { Success = false, ErrorCode = "InvalidPeer" };

        if (string.Equals(peer.DeviceId, _airDropService.DeviceId, StringComparison.OrdinalIgnoreCase))
            return new KvmConnectResult { Success = false, ErrorCode = "SelfConnect" };

        ActiveKvmSession? existing;
        lock (_sessionLock) existing = _session;
        if (existing is not null &&
            existing.Role == KvmRole.Master &&
            string.Equals(existing.PeerDeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            _peerEdge = peerEdge;
            if (!isAutoReconnect)
                _settingsStore.Update(s => s.KvmPeerEdge = peerEdge);
            existing.EnqueueHigh(RemoteFrameType.KvmEdgeConfig, KvmWireProtocol.EncodeEdgeConfig(new KvmEdgeConfigMessage(peerEdge)));
            RaiseStateChanged();
            return new KvmConnectResult { Success = true };
        }

        if (!_connectingPeers.TryAdd(peer.DeviceId, 0))
            return new KvmConnectResult { Success = false, ErrorCode = "AlreadyConnecting" };

        Socket? socket = null;
        Socket? masterUdpSocket = null;
        RemoteCryptoChannel? crypto = null;
        try
        {
            lock (_sessionLock) existing = _session;
            if (existing is not null)
            {
                if (existing.Role == KvmRole.Master &&
                    string.Equals(existing.PeerDeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    _peerEdge = peerEdge;
                    if (!isAutoReconnect)
                        _settingsStore.Update(s => s.KvmPeerEdge = peerEdge);
                    existing.EnqueueHigh(RemoteFrameType.KvmEdgeConfig, KvmWireProtocol.EncodeEdgeConfig(new KvmEdgeConfigMessage(peerEdge)));
                    RaiseStateChanged();
                    return new KvmConnectResult { Success = true };
                }
                Disconnect(disableAutoReconnect: false, reason: "SwitchPeer");
            }

            if (_airDropService.IsEnabled && !_airDropService.IsActive)
                _airDropService.Activate();

            _peerEdge = peerEdge;
            _role = KvmRole.Master;
            _state = KvmConnectionState.Connecting;
            RaiseStateChanged();
            _airDropService.NotifyExternalActivityChanged();

            if (!IPAddress.TryParse(peer.BestIp, out var targetAddr))
                return new KvmConnectResult { Success = false, ErrorCode = "InvalidIp" };

            using var ecdh = new RemoteEcdhKeyPair();
            byte[] clientNonce = RemoteEcdhKeyPair.CreateRandomNonce(16);
            string sessionId = Guid.NewGuid().ToString("N").Substring(0, 12);
            var localId = _airDropService.GetCurrentLocalIdentity();

            socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            ConfigureSocket(socket);
            AirDropFraming.TryBindPhysicalLanInterface(socket, targetAddr, _airDropService.GetLocalEndpoints(), bindLocalEndpoint: true);

            using (AirDropFraming.BindSocketCancellation(socket, ct))
            {
                await socket.ConnectAsync(targetAddr, peer.TcpPort).ConfigureAwait(false);
            }

            int masterUdpPort = 0;
            if (_enableUdpFastPath)
            {
                try
                {
                    var bindAddr = (socket.LocalEndPoint as IPEndPoint)?.Address ?? IPAddress.Any;
                    masterUdpSocket = KvmUdpMouseChannel.CreateBoundUdpSocket(bindAddr);
                    masterUdpPort = ((IPEndPoint)masterUdpSocket.LocalEndPoint!).Port;
                }
                catch (Exception ex)
                {
                    AppLogger.LogError("CrossScreenKvmService.PreBindMasterUdp", ex);
                    try { masterUdpSocket?.Close(); } catch { }
                    masterUdpSocket = null;
                }
            }

            var stream = new NetworkStream(socket, ownsSocket: false);
            var req = new KvmConnectRequestPayload
            {
                ProtocolVersion = 1,
                SessionId = sessionId,
                RequesterDeviceId = _airDropService.DeviceId,
                RequesterName = _airDropService.GetEffectiveDeviceName(),
                RequesterPetId = localId.PetId,
                RequesterPetHash = localId.PetHash,
                RequesterEdgeOfPeer = peerEdge,
                PublicKeyBase64 = ecdh.PublicKeyBase64,
                ClientNonceBase64 = Convert.ToBase64String(clientNonce),
                UdpMousePort = masterUdpPort
            };

            await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.KvmConnectRequest, req, ct).ConfigureAwait(false);

            var header = new byte[AirDropConstants.HeaderSize];
            if (!await AirDropFraming.ReadFrameHeaderAsync(stream, header, ct).ConfigureAwait(false))
                return new KvmConnectResult { Success = false, ErrorCode = "Closed" };

            var cmd = AirDropFraming.GetCommand(header);
            int len = AirDropFraming.GetPayloadLength(header);

            if (cmd == AirDropCommand.KvmConnectReject)
            {
                var rej = await AirDropFraming.ReadJsonPayloadAsync<KvmConnectRejectPayload>(stream, len, ct).ConfigureAwait(false);
                return new KvmConnectResult { Success = false, ErrorCode = rej?.ReasonCode ?? "Rejected", ErrorMessage = rej?.Message };
            }
            if (cmd != AirDropCommand.KvmConnectAccept)
                return new KvmConnectResult { Success = false, ErrorCode = "ProtocolError" };

            var accept = await AirDropFraming.ReadJsonPayloadAsync<KvmConnectAcceptPayload>(stream, len, ct).ConfigureAwait(false);
            if (accept is null || string.IsNullOrWhiteSpace(accept.PublicKeyBase64) || string.IsNullOrWhiteSpace(accept.ServerNonceBase64))
                return new KvmConnectResult { Success = false, ErrorCode = "ProtocolError" };

            byte[] shared = ecdh.DeriveSharedSecret(accept.PublicKeyBase64);
            byte[] serverNonce = Convert.FromBase64String(accept.ServerNonceBase64);
            var keys = RemoteSessionKeys.Derive(shared, clientNonce, serverNonce, "kvm");
            crypto = new RemoteCryptoChannel(stream, keys, isHost: false);

            KvmUdpMouseChannel? udpChannel = null;
            if (_enableUdpFastPath && masterUdpSocket is not null && accept.UdpMousePort > 0)
            {
                try
                {
                    var udpKeys = RemoteSessionKeys.Derive(shared, clientNonce, serverNonce, "kvm-udp");
                    udpChannel = new KvmUdpMouseChannel(masterUdpSocket, new IPEndPoint(targetAddr, accept.UdpMousePort), udpKeys, isSecondary: false);
                    masterUdpSocket = null;
                }
                catch (Exception ex)
                {
                    AppLogger.LogError("CrossScreenKvmService.InitMasterUdp", ex);
                    try { udpChannel?.Dispose(); } catch { }
                    udpChannel = null;
                }
            }

            string peerName = string.IsNullOrWhiteSpace(accept.AccepterName) ? peer.DeviceName : accept.AccepterName;
            var session = new ActiveKvmSession(
                accept.SessionId,
                KvmRole.Master,
                peer.DeviceId,
                peerName,
                socket,
                crypto,
                _clock.ElapsedMilliseconds,
                udpChannel);
            socket = null;
            crypto = null;

            if (!isAutoReconnect)
            {
                _settingsStore.Update(s =>
                {
                    s.KvmEnabled = true;
                    s.KvmPairedDeviceId = peer.DeviceId;
                    s.KvmPairedDeviceName = peerName;
                    s.KvmPeerEdge = peerEdge;
                });
            }

            StartSession(session);
            return new KvmConnectResult { Success = true };
        }
        catch (OperationCanceledException)
        {
            return new KvmConnectResult { Success = false, ErrorCode = "Canceled" };
        }
        catch (Exception ex)
        {
            AppLogger.LogError("CrossScreenKvmService.ConnectToPeerAsync", ex);
            return new KvmConnectResult { Success = false, ErrorCode = "ConnectFailed", ErrorMessage = ex.Message };
        }
        finally
        {
            _connectingPeers.TryRemove(peer.DeviceId, out _);
            try { masterUdpSocket?.Close(); } catch { }
            try { crypto?.Dispose(); } catch { }
            try { socket?.Close(); } catch { }

            bool resetState = false;
            lock (_sessionLock)
            {
                if (_session is null && _state == KvmConnectionState.Connecting)
                {
                    _role = KvmRole.None;
                    _state = KvmConnectionState.Disconnected;
                    resetState = true;
                }
            }
            if (resetState)
                RaiseStateChanged();
            UpdateReconnectTimer();
        }
    }

    public IReadOnlyList<RemoteAuthorizedDevice> GetAuthorizedDevices() =>
        _settingsStore.Current.KvmAuthorizedDevices.ToList();

    public bool IsDeviceAuthorized(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        return _settingsStore.Current.KvmAuthorizedDevices
            .Any(d => string.Equals(d.DeviceId, deviceId!.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public void AuthorizeDevice(string deviceId, string deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        string id = deviceId.Trim();
        string name = string.IsNullOrWhiteSpace(deviceName) ? id : deviceName.Trim();
        _settingsStore.Update(s =>
        {
            s.KvmAuthorizedDevices.RemoveAll(d => string.Equals(d.DeviceId, id, StringComparison.OrdinalIgnoreCase));
            s.KvmAuthorizedDevices.Add(new RemoteAuthorizedDevice
            {
                DeviceId = id,
                DeviceName = name,
                Permission = RemoteAccessPermission.Control,
                AuthorizedAtUtcTicks = DateTime.UtcNow.Ticks
            });
        });
        AuthorizedDevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool RevokeDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        string id = deviceId!.Trim();
        bool removed = false;
        _settingsStore.Update(s =>
        {
            removed = s.KvmAuthorizedDevices.RemoveAll(d => string.Equals(d.DeviceId, id, StringComparison.OrdinalIgnoreCase)) > 0;
        });

        ActiveKvmSession? toStop = null;
        lock (_sessionLock)
        {
            if (_session is { Role: KvmRole.Secondary } sec &&
                string.Equals(sec.PeerDeviceId, id, StringComparison.OrdinalIgnoreCase))
            {
                toStop = sec;
            }
        }
        if (toStop is not null)
            Disconnect(disableAutoReconnect: false, reason: "Revoked");

        if (removed)
            AuthorizedDevicesChanged?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    public void ClearAuthorizedDevices()
    {
        _settingsStore.Update(s => s.KvmAuthorizedDevices.Clear());
        ActiveKvmSession? toStop = null;
        lock (_sessionLock)
        {
            if (_session?.Role == KvmRole.Secondary)
                toStop = _session;
        }
        if (toStop is not null)
            Disconnect(disableAutoReconnect: false, reason: "Revoked");
        AuthorizedDevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Disconnect(bool disableAutoReconnect = true, string reason = "UserDisconnected")
    {
        ActiveKvmSession? toClose;
        IRemoteInputInjector? prevInjector;
        bool wasControlling;
        lock (_sessionLock)
        {
            toClose = _session;
            prevInjector = _activeInjector;
            wasControlling = _state == KvmConnectionState.ControllingPeer;
            _session = null;
            _activeInjector = null;
            _role = KvmRole.None;
            _state = KvmConnectionState.Disconnected;
        }

        bool wasMasterControlling = toClose?.Role == KvmRole.Master && wasControlling;
        string effectiveReason = reason;
        if (string.Equals(reason, "UserDisconnected", StringComparison.Ordinal) && toClose?.Role == KvmRole.Secondary)
            effectiveReason = "SecondaryEnded";

        if (disableAutoReconnect)
        {
            _settingsStore.Update(s => s.KvmEnabled = false);
            _isPaused = false;
        }

        if (wasControlling)
            _hook?.ExitControllingPeer();

        SetHighResolutionTimer(false);
        try { _hook?.Dispose(); } catch { }
        _hook = null;

        if (wasMasterControlling)
            RestoreMasterCursorToLocalDisplay(prevInjector);

        if (toClose is not null)
        {
            try
            {
                toClose.EnqueueHigh(RemoteFrameType.Disconnect, RemoteWireProtocol.SerializeJson(new RemoteDisconnectPayload { ReasonCode = effectiveReason }));
                for (int i = 0; i < 16 && !toClose.HighQueue.IsEmpty; i++)
                    Thread.Sleep(5);
                Thread.Sleep(15);
            }
            catch { }
            toClose.Dispose();
        }

        try { prevInjector?.ReleaseAllInputs(); } catch { }
        _edgeEngine.ResetLocalPush();
        RaiseStateChanged();
        UpdateReconnectTimer();
        _airDropService.NotifyExternalActivityChanged();
    }

    private async Task HandleIncomingKvmConnectAsync(Socket socket, Stream stream, int len, string remoteIp, CancellationToken ct)
    {
        var req = await AirDropFraming.ReadJsonPayloadAsync<KvmConnectRequestPayload>(stream, len, ct).ConfigureAwait(false);
        if (req is null || string.IsNullOrWhiteSpace(req.SessionId) || string.IsNullOrWhiteSpace(req.RequesterDeviceId) || string.IsNullOrWhiteSpace(req.PublicKeyBase64))
        {
            await SendRejectSafeAsync(stream, req?.SessionId ?? string.Empty, "InvalidRequest", ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(req.RequesterDeviceId, _airDropService.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            await SendRejectSafeAsync(stream, req.SessionId, "SelfConnect", ct).ConfigureAwait(false);
            return;
        }

        if (_connectingPeers.ContainsKey(req.RequesterDeviceId) &&
            string.Compare(_airDropService.DeviceId, req.RequesterDeviceId, StringComparison.OrdinalIgnoreCase) <= 0)
        {
            await SendRejectSafeAsync(stream, req.SessionId, "Glare", ct).ConfigureAwait(false);
            return;
        }

        // Dedicated KVM authorization check (independent of Remote Desktop)
        bool authorized = IsDeviceAuthorized(req.RequesterDeviceId);
        if (!authorized)
        {
            var prompt = IncomingAuthPromptRequired;
            if (prompt is null)
            {
                await SendRejectSafeAsync(stream, req.SessionId, "Rejected", ct).ConfigureAwait(false);
                return;
            }

            Interlocked.Increment(ref _pendingAuthPrompts);
            _airDropService.NotifyExternalActivityChanged();
            try
            {
                var args = new KvmIncomingAuthEventArgs(req, remoteIp);
                prompt.Invoke(this, args);
                var winner = await Task.WhenAny(args.Decision, Task.Delay(AuthPromptTimeoutMs, ct)).ConfigureAwait(false);
                if (winner != args.Decision)
                {
                    args.MarkExpired("Timeout");
                    await SendRejectSafeAsync(stream, req.SessionId, "Timeout", ct).ConfigureAwait(false);
                    return;
                }

                var decision = await args.Decision.ConfigureAwait(false);
                if (!decision.Allow || decision.Permission != RemoteAccessPermission.Control)
                {
                    await SendRejectSafeAsync(stream, req.SessionId, decision.ReasonCode ?? "Rejected", ct).ConfigureAwait(false);
                    return;
                }

                AuthorizeDevice(req.RequesterDeviceId, req.RequesterName);
            }
            finally
            {
                Interlocked.Decrement(ref _pendingAuthPrompts);
                _airDropService.NotifyExternalActivityChanged();
            }
        }

        // Accepting incoming KVM cancels any outgoing Master KVM session on this PC and returns cursor locally.
        ActiveKvmSession? existing;
        lock (_sessionLock) existing = _session;
        if (existing is not null)
        {
            if (existing.Role == KvmRole.Master)
            {
                Disconnect(disableAutoReconnect: true, reason: "UserDisconnected");
            }
            else if (string.Equals(existing.PeerDeviceId, req.RequesterDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                Disconnect(disableAutoReconnect: false, reason: "Replaced");
            }
            else
            {
                await SendRejectSafeAsync(stream, req.SessionId, "Busy", ct).ConfigureAwait(false);
                return;
            }
        }
        else if (_settingsStore.Current.KvmEnabled)
        {
            _settingsStore.Update(s => s.KvmEnabled = false);
            UpdateReconnectTimer();
        }

        ConfigureSocket(socket);
        using var ecdh = new RemoteEcdhKeyPair();
        byte[] shared = ecdh.DeriveSharedSecret(req.PublicKeyBase64);
        byte[] clientNonce = Convert.FromBase64String(req.ClientNonceBase64);
        byte[] serverNonce = RemoteEcdhKeyPair.CreateRandomNonce(16);
        var keys = RemoteSessionKeys.Derive(shared, clientNonce, serverNonce, "kvm");
        var crypto = new RemoteCryptoChannel(stream, keys, isHost: true);

        KvmUdpMouseChannel? udpChannel = null;
        int udpPort = 0;
        if (_enableUdpFastPath)
        {
            try
            {
                var bindAddr = (socket.LocalEndPoint as IPEndPoint)?.Address ?? IPAddress.Any;
                IPEndPoint? peerUdpEp = null;
                if (req.UdpMousePort > 0 && IPAddress.TryParse(remoteIp, out var remAddr))
                {
                    if (remAddr.IsIPv4MappedToIPv6) remAddr = remAddr.MapToIPv4();
                    if (remAddr.AddressFamily == AddressFamily.InterNetwork)
                        peerUdpEp = new IPEndPoint(remAddr, req.UdpMousePort);
                }
                var udpKeys = RemoteSessionKeys.Derive(shared, clientNonce, serverNonce, "kvm-udp");
                udpChannel = new KvmUdpMouseChannel(bindAddr, peerUdpEp, udpKeys, isSecondary: true);
                udpPort = udpChannel.LocalPort;
            }
            catch (Exception ex)
            {
                AppLogger.LogError("CrossScreenKvmService.InitSecondaryUdp", ex);
                try { udpChannel?.Dispose(); } catch { }
                udpChannel = null;
                udpPort = 0;
            }
        }

        // Secondary NEVER writes KvmEnabled / KvmPairedDeviceId / KvmPeerEdge into AppSettings!
        _peerEdge = KvmEdgeHelper.Opposite(req.RequesterEdgeOfPeer);
        string peerName = string.IsNullOrWhiteSpace(req.RequesterName) ? remoteIp : req.RequesterName;

        var accept = new KvmConnectAcceptPayload
        {
            ProtocolVersion = 1,
            SessionId = req.SessionId,
            AccepterDeviceId = _airDropService.DeviceId,
            AccepterName = _airDropService.GetEffectiveDeviceName(),
            PublicKeyBase64 = ecdh.PublicKeyBase64,
            ServerNonceBase64 = Convert.ToBase64String(serverNonce),
            UdpMousePort = udpPort
        };
        await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.KvmConnectAccept, accept, ct).ConfigureAwait(false);

        var session = new ActiveKvmSession(req.SessionId, KvmRole.Secondary, req.RequesterDeviceId, peerName, socket, crypto, _clock.ElapsedMilliseconds, udpChannel);
        StartSession(session);

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Cts.Token);
            using var reg = AirDropFraming.BindSocketCancellation(socket, linked.Token);
            await Task.Delay(Timeout.Infinite, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    private void StartSession(ActiveKvmSession session)
    {
        lock (_sessionLock)
        {
            _session = session;
            _role = session.Role;
            _activeInjector = _injectorFactory();
            _state = KvmConnectionState.ConnectedIdle;
            _isSuspendedByRemoteDesktop = _remoteDesktopService.HasActiveSession;
        }

        _edgeEngine.ResetLocalPush();
        RefreshDisplaysIfNeeded(force: true);

        // ONLY Master installs the local Raw Input / edge-crossing hook.
        // Secondary acts passively and can NEVER hijack Master.
        if (_enableInputHooks && session.Role == KvmRole.Master)
        {
            var hook = new KvmInputHook();
            hook.LocalPhysicalMouseDeltaObserved += OnLocalPhysicalMouseDeltaObserved;
            hook.RemoteMouseDeltaCaptured += OnRemoteMouseDeltaCaptured;
            hook.RemoteMouseButtonCaptured += OnRemoteMouseButtonCaptured;
            hook.RemoteMouseWheelCaptured += OnRemoteMouseWheelCaptured;
            hook.RemoteKeyCaptured += OnRemoteKeyCaptured;
            hook.EmergencyEscapeRequested += OnEmergencyEscapeRequested;
            hook.SetPaused(_isPaused || _isSuspendedByRemoteDesktop);
            hook.Start();
            _hook = hook;
        }

        if (session.UdpChannel is not null)
        {
            session.UdpChannel.StartReceiving((pkt, ep) => HandleUdpPacket(session, pkt, ep));
            if (session.Role == KvmRole.Master)
            {
                var udpThread = new Thread(() => UdpMouseSendLoop(session))
                {
                    IsBackground = true,
                    Name = "502Clip-KvmUdpTx",
                    Priority = ThreadPriority.AboveNormal
                };
                session.UdpSendThread = udpThread;
                udpThread.Start();
            }
            else if (session.Role == KvmRole.Secondary)
            {
                session.SecondaryKeepAwakeTask = Task.Run(() => SecondaryUdpKeepAwakeLoopAsync(session));
            }

            // Bidirectional UDP hole-punching: both Master and Secondary send outbound probes.
            _ = Task.Run(async () =>
            {
                int[] delaysMs = { 20, 20, 40, 70, 0 }; // cumulative 0, 20, 40, 80, 150ms
                for (uint i = 1; i <= 5 && !session.Cts.IsCancellationRequested && !session.IsUdpActive; i++)
                {
                    session.UdpChannel.SendProbe(i);
                    int waitMs = delaysMs[i - 1];
                    if (waitMs <= 0) break;
                    try { await Task.Delay(waitMs, session.Cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            });
        }

        _ = Task.Run(() => SendLoopAsync(session));
        _ = Task.Run(() => ReceiveLoopAsync(session));
        _ = Task.Run(() => HeartbeatLoopAsync(session));

        RaiseStateChanged();
        UpdateReconnectTimer();
        _airDropService.NotifyExternalActivityChanged();
    }

    private async Task SendLoopAsync(ActiveKvmSession session)
    {
        var ct = session.Cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await session.SendSignal.WaitAsync(ct).ConfigureAwait(false);
                Volatile.Write(ref session.SignalPending, 0);
                while (!ct.IsCancellationRequested)
                {
                    if (session.HighQueue.TryDequeue(out var hi))
                    {
                        await session.Channel.SendAsync(hi.Type, hi.Payload, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (!session.IsUdpActive && session.TryDequeueDelta(out int dx, out int dy, out uint deltaEpoch) && (dx != 0 || dy != 0))
                    {
                        short sdx = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, dx));
                        short sdy = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, dy));
                        await session.Channel.SendAsync(
                            RemoteFrameType.KvmMouseDelta,
                            KvmWireProtocol.EncodeMouseDelta(new KvmMouseDeltaMessage(sdx, sdy, deltaEpoch)),
                            ct).ConfigureAwait(false);
                        continue;
                    }

                    if (session.LowQueue.TryDequeue(out var lo))
                    {
                        await session.Channel.SendAsync(lo.Type, lo.Payload, ct).ConfigureAwait(false);
                        continue;
                    }

                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (Volatile.Read(ref session.ClosedFlag) == 0)
                AppLogger.LogError("CrossScreenKvmService.SendLoop", ex);
            TearDownSessionIfActive(session, "SendError");
        }
    }

    private async Task ReceiveLoopAsync(ActiveKvmSession session)
    {
        var ct = session.Cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await session.Channel.ReceiveAsync(ct).ConfigureAwait(false);
                if (frame is null) break;

                Interlocked.Exchange(ref session.LastActivityClockMs, _clock.ElapsedMilliseconds);
                HandleFrame(session, frame.Value);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (Volatile.Read(ref session.ClosedFlag) == 0)
                AppLogger.LogError("CrossScreenKvmService.ReceiveLoop", ex);
        }
        finally
        {
            TearDownSessionIfActive(session, "Disconnected");
        }
    }

    private async Task HeartbeatLoopAsync(ActiveKvmSession session)
    {
        var ct = session.Cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(PingIntervalMs, ct).ConfigureAwait(false);
                long nowMs = _clock.ElapsedMilliseconds;
                Volatile.Write(ref session.LastPingSentMs, nowMs);
                session.EnqueueHigh(RemoteFrameType.Ping, RemoteWireProtocol.EncodePingPong(nowMs));

                long elapsed = nowMs - Interlocked.Read(ref session.LastActivityClockMs);
                int timeoutMs = _state is KvmConnectionState.ControllingPeer or KvmConnectionState.ControlledByPeer
                    ? ActiveHeartbeatTimeoutMs
                    : IdleHeartbeatTimeoutMs;
                if (elapsed > timeoutMs)
                {
                    TearDownSessionIfActive(session, "HeartbeatTimeout");
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void HandleFrame(ActiveKvmSession session, RemoteDecryptedFrame frame)
    {
        switch (frame.Type)
        {
            case RemoteFrameType.KvmEnter:
            {
                if (session.Role != KvmRole.Secondary)
                    break;

                var msg = KvmWireProtocol.DecodeEnter(frame.Payload, frame.Length);
                var displays = RefreshDisplaysIfNeeded(force: true);
                var (sx, sy) = KvmEdgeCrossingEngine.ComputeEntryLandingPoint(displays, msg.EntryEdge, msg.EntryRatio);
                lock (_secondaryInputLock)
                {
                    _activeEpoch = msg.Epoch;
                    _remoteReturnEdge = msg.EntryEdge;
                    _remoteVirtualX = sx;
                    _remoteVirtualY = sy;
                    _hasLastLiveCursor = false;
                    _lastMoveWasSignificantUnclamped = false;
                    _consecutiveFrozenMoves = 0;
                    session.LastUdpRxSeq = 0;
                    session.LastUdpAccX = 0;
                    session.LastUdpAccY = 0;
                    session.LastUdpSenderTsMs = 0;
                    session.LastUdpInjectClockMs = 0;
                    _edgeEngine.ResetRemotePush(_clock.ElapsedMilliseconds);
                    _activeInjector?.InjectAbsolutePixelMove(sx, sy);
                    _activeInjector?.WakeCursorVisibility();
                    _state = KvmConnectionState.ControlledByPeer;
                }
                try { session.SecondaryControlledEvent.Set(); } catch (ObjectDisposedException) { }
                SetHighResolutionTimer(true);
                RaiseStateChanged();
                break;
            }

            case RemoteFrameType.KvmLeave:
            {
                var msg = KvmWireProtocol.DecodeLeave(frame.Payload, frame.Length);
                if (msg.Epoch != _activeEpoch)
                    break;

                if (session.Role == KvmRole.Master && _state == KvmConnectionState.ControllingPeer)
                {
                    var displays = RefreshDisplaysIfNeeded(force: false);
                    var (rx, ry) = _edgeEngine.ComputeReturnLandingPoint(displays, _peerEdge, msg.ExitRatio, _clock.ElapsedMilliseconds);
                    session.ClearPendingDelta();
                    _hook?.ExitControllingPeer(rx, ry);
                    _state = KvmConnectionState.ConnectedIdle;
                    SetHighResolutionTimer(false);
                    ReturnedFromPeer?.Invoke(this, session.PeerName);
                    RaiseStateChanged();
                }
                else if (session.Role == KvmRole.Secondary)
                {
                    bool changed = false;
                    lock (_secondaryInputLock)
                    {
                        if (_state == KvmConnectionState.ControlledByPeer && msg.Epoch == _activeEpoch)
                        {
                            try { _activeInjector?.ReleaseAllInputs(); } catch { }
                            _hasLastLiveCursor = false;
                            _lastMoveWasSignificantUnclamped = false;
                            _consecutiveFrozenMoves = 0;
                            _state = KvmConnectionState.ConnectedIdle;
                            changed = true;
                        }
                    }
                    if (changed)
                    {
                        try { session.SecondaryControlledEvent.Reset(); } catch (ObjectDisposedException) { }
                        SetHighResolutionTimer(false);
                        RaiseStateChanged();
                    }
                }
                break;
            }

            case RemoteFrameType.KvmMouseDelta:
            {
                var msg = KvmWireProtocol.DecodeMouseDelta(frame.Payload, frame.Length);
                bool returned;
                lock (_secondaryInputLock)
                {
                    if (session.Role != KvmRole.Secondary || _state != KvmConnectionState.ControlledByPeer || msg.Epoch != _activeEpoch)
                        break;
                    returned = !HandleIncomingMouseDeltaLocked(session, msg.Dx, msg.Dy);
                }
                if (returned)
                {
                    SetHighResolutionTimer(false);
                    RaiseStateChanged();
                }
                break;
            }

            case RemoteFrameType.KvmMouseButton:
            {
                var msg = KvmWireProtocol.DecodeMouseButton(frame.Payload, frame.Length);
                if (session.Role == KvmRole.Secondary && _state == KvmConnectionState.ControlledByPeer && msg.Epoch == _activeEpoch)
                    _activeInjector?.InjectCurrentMouseButton(msg.Button, msg.IsDown);
                break;
            }

            case RemoteFrameType.KvmMouseWheel:
            {
                var msg = KvmWireProtocol.DecodeMouseWheel(frame.Payload, frame.Length);
                if (session.Role == KvmRole.Secondary && _state == KvmConnectionState.ControlledByPeer && msg.Epoch == _activeEpoch)
                    _activeInjector?.InjectCurrentMouseWheel(msg.DeltaY, msg.DeltaX);
                break;
            }

            case RemoteFrameType.KeyEvent:
            {
                if (session.Role == KvmRole.Secondary && _state == KvmConnectionState.ControlledByPeer)
                {
                    var key = RemoteWireProtocol.DecodeKeyEvent(frame.Payload, frame.Length);
                    _activeInjector?.InjectKey(key.VirtualKey, key.ScanCode, key.Flags);
                }
                break;
            }

            case RemoteFrameType.ReleaseAllInputs:
                try { _activeInjector?.ReleaseAllInputs(); } catch { }
                break;

            case RemoteFrameType.KvmEdgeConfig:
            {
                if (session.Role == KvmRole.Secondary)
                {
                    var cfg = KvmWireProtocol.DecodeEdgeConfig(frame.Payload, frame.Length);
                    _peerEdge = KvmEdgeHelper.Opposite(cfg.SenderEdgeOfPeer);
                    RaiseStateChanged();
                }
                break;
            }

            case RemoteFrameType.ClipboardSync:
            {
                if (!_settingsStore.Current.KvmClipboardSync) break;
                var clip = RemoteWireProtocol.DeserializeJson<RemoteClipboardPayload>(frame.Payload, frame.Length);
                if (clip is not null)
                    ClipboardReceived?.Invoke(this, clip);
                break;
            }

            case RemoteFrameType.ClipboardFileStart:
            {
                if (!_settingsStore.Current.KvmClipboardSync) break;
                var start = RemoteWireProtocol.DeserializeJson<RemoteClipboardFileBatchStartPayload>(frame.Payload, frame.Length);
                if (start is not null)
                    session.ClipFileReceiver.HandleStart(start);
                break;
            }

            case RemoteFrameType.ClipboardFileChunk:
            {
                if (!_settingsStore.Current.KvmClipboardSync) break;
                var chunk = RemoteWireProtocol.DecodeClipboardFileChunk(frame.Payload, frame.Length);
                session.ClipFileReceiver.HandleChunk(chunk);
                break;
            }

            case RemoteFrameType.ClipboardFileComplete:
            {
                if (!_settingsStore.Current.KvmClipboardSync) break;
                var complete = RemoteWireProtocol.DeserializeJson<RemoteClipboardFileBatchCompletePayload>(frame.Payload, frame.Length);
                if (complete is not null)
                {
                    var ready = session.ClipFileReceiver.HandleComplete(complete);
                    if (ready is not null)
                        ClipboardFilesReceived?.Invoke(this, ready);
                }
                break;
            }

            case RemoteFrameType.Ping:
            {
                long ts = RemoteWireProtocol.DecodePingPong(frame.Payload, frame.Length);
                session.EnqueueHigh(RemoteFrameType.Pong, RemoteWireProtocol.EncodePingPong(ts));
                break;
            }

            case RemoteFrameType.Pong:
            {
                long ts = RemoteWireProtocol.DecodePingPong(frame.Payload, frame.Length);
                int rtt = (int)Math.Max(0, Math.Min(9999, _clock.ElapsedMilliseconds - ts));
                session.RttMs = rtt;
                break;
            }

            case RemoteFrameType.Disconnect:
            {
                var disc = RemoteWireProtocol.DeserializeJson<RemoteDisconnectPayload>(frame.Payload, frame.Length);
                string reason = disc?.ReasonCode ?? "PeerClosed";
                bool disableAutoReconnect = session.Role == KvmRole.Master &&
                                            reason is "UserDisconnected" or "SecondaryEnded" or "Disabled" or "Revoked";
                TearDownSessionIfActive(session, reason, disableAutoReconnect);
                break;
            }
        }
    }

    private void OnLocalPhysicalMouseDeltaObserved(int cursorX, int cursorY, int rawDx, int rawDy)
    {
        if (_role != KvmRole.Master || _state != KvmConnectionState.ConnectedIdle || _isPaused || _isSuspendedByRemoteDesktop)
            return;

        ActiveKvmSession? s;
        lock (_sessionLock) s = _session;
        if (s is null || s.Role != KvmRole.Master) return;

        var displays = RefreshDisplaysIfNeeded(force: false);
        if (_edgeEngine.EvaluateLocalEdgePush(cursorX, cursorY, rawDx, rawDy, _peerEdge, displays, _clock.ElapsedMilliseconds, out float entryRatio))
            EnterControllingPeer(s, entryRatio, displays);
    }

    public bool TryTriggerEdgeCrossingForTest(float entryRatio)
    {
        ActiveKvmSession? s;
        lock (_sessionLock) s = _session;
        if (s is null || s.Role != KvmRole.Master || _state != KvmConnectionState.ConnectedIdle) return false;
        EnterControllingPeer(s, entryRatio, RefreshDisplaysIfNeeded(force: false));
        return true;
    }

    public void SimulateLocalMouseDeltaForTest(int cursorX, int cursorY, int rawDx, int rawDy) =>
        OnLocalPhysicalMouseDeltaObserved(cursorX, cursorY, rawDx, rawDy);

    public void SendMouseDeltaForTest(short dx, short dy) => OnRemoteMouseDeltaCaptured(dx, dy);
    public void SendMouseButtonForTest(RemoteMouseButtonKind btn, bool down) => OnRemoteMouseButtonCaptured(btn, down);
    public void SendMouseWheelForTest(short dy, short dx) => OnRemoteMouseWheelCaptured(dy, dx);
    public void SendKeyForTest(ushort vk, ushort scan, RemoteKeyFlags flags) => OnRemoteKeyCaptured(vk, scan, flags);
    public void TriggerEmergencyEscapeForTest() => OnEmergencyEscapeRequested();

    private void EnterControllingPeer(ActiveKvmSession session, float entryRatio, List<RemoteDisplayInfo> displays)
    {
        var primary = displays.FirstOrDefault(d => d.IsPrimary) ?? displays.FirstOrDefault();
        int parkX = primary is not null ? primary.Left + primary.Width / 2 : 500;
        int parkY = primary is not null ? primary.Top + primary.Height / 2 : 500;

        uint epoch = ++_activeEpoch;
        _state = KvmConnectionState.ControllingPeer;
        session.ResetUdpTxEpoch(epoch);
        SetHighResolutionTimer(true);
        var entryEdge = KvmEdgeHelper.Opposite(_peerEdge);
        session.EnqueueHigh(RemoteFrameType.KvmEnter, KvmWireProtocol.EncodeEnter(new KvmEnterMessage(entryEdge, entryRatio, epoch)));
        _hook?.EnterControllingPeer(parkX, parkY);

        string peerName = session.PeerName;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { EdgeCrossedToPeer?.Invoke(this, peerName); } catch { }
            try { RaiseStateChanged(); } catch { }
        });
    }

    private void ExitControllingToLocal(bool sendLeave, bool notifyReturn)
    {
        ActiveKvmSession? s;
        lock (_sessionLock) s = _session;
        var displays = RefreshDisplaysIfNeeded(force: false);
        var primary = displays.FirstOrDefault(d => d.IsPrimary) ?? displays.FirstOrDefault();
        int cx = primary is not null ? primary.Left + primary.Width / 2 : 500;
        int cy = primary is not null ? primary.Top + primary.Height / 2 : 500;

        s?.ClearPendingDelta();
        _hook?.ExitControllingPeer(cx, cy);
        _edgeEngine.StartReturnCooldown(_clock.ElapsedMilliseconds);
        _state = s is not null ? KvmConnectionState.ConnectedIdle : KvmConnectionState.Disconnected;
        SetHighResolutionTimer(false);

        if (sendLeave && s is not null)
        {
            s.EnqueueHigh(RemoteFrameType.ReleaseAllInputs, Array.Empty<byte>());
            s.EnqueueHigh(RemoteFrameType.KvmLeave, KvmWireProtocol.EncodeLeave(new KvmLeaveMessage(0.5f, _activeEpoch)));
        }

        if (notifyReturn && s is not null)
            ReturnedFromPeer?.Invoke(this, s.PeerName);
        RaiseStateChanged();
    }

    private void OnRemoteMouseDeltaCaptured(short dx, short dy)
    {
        if (_role != KvmRole.Master || _state != KvmConnectionState.ControllingPeer) return;
        ActiveKvmSession? s;
        lock (_sessionLock) s = _session;
        s?.AccumulateDelta(dx, dy, _activeEpoch);
    }

    private void OnRemoteMouseButtonCaptured(RemoteMouseButtonKind button, bool isDown)
    {
        if (_role != KvmRole.Master || _state != KvmConnectionState.ControllingPeer) return;
        ActiveKvmSession? s;
        lock (_sessionLock) s = _session;
        s?.EnqueueHigh(RemoteFrameType.KvmMouseButton, KvmWireProtocol.EncodeMouseButton(new KvmMouseButtonMessage(button, isDown, _activeEpoch)));
    }

    private void OnRemoteMouseWheelCaptured(short deltaY, short deltaX)
    {
        if (_role != KvmRole.Master || _state != KvmConnectionState.ControllingPeer) return;
        ActiveKvmSession? s;
        lock (_sessionLock) s = _session;
        s?.EnqueueHigh(RemoteFrameType.KvmMouseWheel, KvmWireProtocol.EncodeMouseWheel(new KvmMouseWheelMessage(deltaY, deltaX, _activeEpoch)));
    }

    private void OnRemoteKeyCaptured(ushort vk, ushort scan, RemoteKeyFlags flags)
    {
        if (_role != KvmRole.Master || _state != KvmConnectionState.ControllingPeer) return;
        ActiveKvmSession? s;
        lock (_sessionLock) s = _session;
        s?.EnqueueHigh(RemoteFrameType.KeyEvent, RemoteWireProtocol.EncodeKeyEvent(new RemoteKeyMessage(vk, scan, flags)));
    }

    private void OnEmergencyEscapeRequested()
    {
        if (_role != KvmRole.Master || _state != KvmConnectionState.ControllingPeer) return;
        ExitControllingToLocal(sendLeave: true, notifyReturn: false);
        EmergencyEscaped?.Invoke(this, EventArgs.Empty);
    }

    private void RestoreMasterCursorToLocalDisplay(IRemoteInputInjector? injector)
    {
        var displays = RefreshDisplaysIfNeeded(force: false);
        var primary = displays.FirstOrDefault(d => d.IsPrimary) ?? displays.FirstOrDefault();
        int cx = primary is not null ? primary.Left + primary.Width / 2 : 500;
        int cy = primary is not null ? primary.Top + primary.Height / 2 : 500;
        try { injector?.InjectAbsolutePixelMove(cx, cy); } catch { }
        try { injector?.WakeCursorVisibility(); } catch { }
    }

    private void TearDownSessionIfActive(ActiveKvmSession session, string reason, bool disableAutoReconnect = false)
    {
        bool owned;
        bool wasControlling;
        IRemoteInputInjector? prevInjector = null;
        lock (_sessionLock)
        {
            owned = ReferenceEquals(_session, session);
            wasControlling = owned && _state == KvmConnectionState.ControllingPeer;
            if (owned)
            {
                prevInjector = _activeInjector;
                _session = null;
                _activeInjector = null;
                _role = KvmRole.None;
                _state = KvmConnectionState.Disconnected;
            }
        }

        session.Dispose();
        if (!owned) return;

        if (disableAutoReconnect)
        {
            _settingsStore.Update(s => s.KvmEnabled = false);
            _isPaused = false;
        }

        bool wasMasterControlling = session.Role == KvmRole.Master && wasControlling;
        if (wasControlling)
            _hook?.ExitControllingPeer();

        SetHighResolutionTimer(false);
        try { _hook?.Dispose(); } catch { }
        _hook = null;

        if (wasMasterControlling)
            RestoreMasterCursorToLocalDisplay(prevInjector);

        try { prevInjector?.ReleaseAllInputs(); } catch { }
        _edgeEngine.ResetLocalPush();
        if (wasMasterControlling)
            PeerDisconnectedWhileControlling?.Invoke(this, session.PeerName);
        RaiseStateChanged();
        UpdateReconnectTimer(immediateFirst: !disableAutoReconnect);
        _airDropService.NotifyExternalActivityChanged();
    }

    private void OnPeersChanged(object? sender, EventArgs e) => _ = TryAutoReconnectAsync();

    private void OnRemoteDesktopActivityChanged(object? sender, bool active)
    {
        _isSuspendedByRemoteDesktop = active;
        if (active && _state == KvmConnectionState.ControllingPeer)
            ExitControllingToLocal(sendLeave: true, notifyReturn: false);
        _hook?.SetPaused(_isPaused || active);
        RaiseStateChanged();
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        if (_disposed) return;
        if (_role == KvmRole.Master)
            _peerEdge = settings.KvmPeerEdge;
        if (!settings.KvmEnabled && _session?.Role == KvmRole.Master)
            Disconnect(disableAutoReconnect: false, reason: "Disabled");
        else if (_session is { Role: KvmRole.Secondary } sec &&
                 !settings.KvmAuthorizedDevices.Any(d => string.Equals(d.DeviceId, sec.PeerDeviceId, StringComparison.OrdinalIgnoreCase)))
            Disconnect(disableAutoReconnect: false, reason: "Revoked");
        else if (settings.KvmEnabled && _session is null)
            UpdateReconnectTimer();
    }

    private void OnReconnectTimerTick(object? state) => _ = TryAutoReconnectAsync();

    private void UpdateReconnectTimer(bool immediateFirst = false)
    {
        if (_disposed) return;
        bool shouldPoll = _settingsStore.Current.KvmEnabled &&
                          !string.IsNullOrWhiteSpace(_settingsStore.Current.KvmPairedDeviceId) &&
                          _session is null;
        int dueMs = immediateFirst ? 500 : 2_500;
        try
        {
            _reconnectTimer?.Change(
                shouldPoll ? TimeSpan.FromMilliseconds(dueMs) : Timeout.InfiniteTimeSpan,
                shouldPoll ? TimeSpan.FromMilliseconds(2_500) : Timeout.InfiniteTimeSpan);
        }
        catch { }
    }

    private async Task TryAutoReconnectAsync()
    {
        if (_disposed || _session is not null || !_settingsStore.Current.KvmEnabled)
            return;

        string? pairedId = _settingsStore.Current.KvmPairedDeviceId;
        if (string.IsNullOrWhiteSpace(pairedId)) return;
        if (Interlocked.Exchange(ref _reconnectingFlag, 1) != 0) return;

        try
        {
            var peer = _airDropService.GetPeers()
                .FirstOrDefault(p => string.Equals(p.DeviceId, pairedId, StringComparison.OrdinalIgnoreCase));
            if (peer is null) return;
            await ConnectToPeerCoreAsync(peer, _settingsStore.Current.KvmPeerEdge, isAutoReconnect: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _reconnectingFlag, 0);
        }
    }

    private List<RemoteDisplayInfo> RefreshDisplaysIfNeeded(bool force)
    {
        long nowMs = _clock.ElapsedMilliseconds;
        List<RemoteDisplayInfo> cached;
        bool stale;
        lock (_displayCacheLock)
        {
            cached = _cachedDisplays;
            stale = (nowMs - _lastDisplayRefreshMs) >= 3000;
        }

        if (!force && cached.Count > 0)
        {
            if (stale && Interlocked.CompareExchange(ref _displayRefreshInFlight, 1, 0) == 0)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        var list = _displayEnumerator();
                        lock (_displayCacheLock)
                        {
                            if (list is { Count: > 0 })
                                _cachedDisplays = list;
                            _lastDisplayRefreshMs = _clock.ElapsedMilliseconds;
                        }
                    }
                    catch { }
                    finally
                    {
                        Volatile.Write(ref _displayRefreshInFlight, 0);
                    }
                });
            }
            return cached;
        }

        lock (_displayCacheLock)
        {
            if (force || _cachedDisplays.Count == 0 || (nowMs - _lastDisplayRefreshMs) >= 3000)
            {
                try
                {
                    var list = _displayEnumerator();
                    if (list is { Count: > 0 })
                        _cachedDisplays = list;
                }
                catch { }
                _lastDisplayRefreshMs = _clock.ElapsedMilliseconds;
            }
            return _cachedDisplays;
        }
    }

    private void UdpMouseSendLoop(ActiveKvmSession session)
    {
        var ct = session.Cts.Token;
        while (!ct.IsCancellationRequested && Volatile.Read(ref session.ClosedFlag) == 0)
        {
            try
            {
                session.UdpSendEvent.WaitOne(100);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            if (ct.IsCancellationRequested || !session.IsUdpActive)
                continue;

            while (!ct.IsCancellationRequested && session.IsUdpActive && session.TryDequeueDelta(out int dx, out int dy, out uint epoch))
            {
                if (dx == 0 && dy == 0) continue;
                uint seq;
                int accX, accY;
                lock (session.DeltaLock)
                {
                    if (epoch != session.UdpTxEpoch) continue;
                    seq = ++session.UdpTxSeq;
                    session.UdpTxAccX += dx;
                    session.UdpTxAccY += dy;
                    accX = session.UdpTxAccX;
                    accY = session.UdpTxAccY;
                }

                short sdx = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, dx));
                short sdy = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, dy));
                session.UdpChannel!.SendMouseDelta(epoch, seq, sdx, sdy, accX, accY, unchecked((uint)_clock.ElapsedMilliseconds));
            }
        }
    }

    private async Task SecondaryUdpKeepAwakeLoopAsync(ActiveKvmSession session)
    {
        var ct = session.Cts.Token;
        uint seq = 0;
        try
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref session.ClosedFlag) == 0)
            {
                session.SecondaryControlledEvent.Wait(ct);
                while (!ct.IsCancellationRequested &&
                       Volatile.Read(ref session.ClosedFlag) == 0 &&
                       session.SecondaryControlledEvent.IsSet)
                {
                    if (session.IsUdpActive)
                        session.UdpChannel!.SendKeepAwake(_activeEpoch, ++seq);
                    await Task.Delay(40, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private void HandleUdpPacket(ActiveKvmSession session, KvmUdpPacket pkt, IPEndPoint remoteEp)
    {
        if (Volatile.Read(ref session.ClosedFlag) != 0) return;

        switch (pkt.Type)
        {
            case KvmUdpPacketType.Probe:
                session.UdpChannel?.UpdateRemoteEndPoint(remoteEp);
                session.UdpChannel?.SendProbeAck(remoteEp, pkt.Seq);
                break;

            case KvmUdpPacketType.ProbeAck:
                session.UdpChannel?.UpdateRemoteEndPoint(remoteEp);
                Interlocked.Exchange(ref session.UdpVerified, 1);
                if (session.Role == KvmRole.Master)
                    try { session.UdpSendEvent.Set(); } catch { }
                break;

            case KvmUdpPacketType.KeepAwake:
                if (session.Role == KvmRole.Master)
                {
                    Interlocked.Exchange(ref session.LastActivityClockMs, _clock.ElapsedMilliseconds);
                    Interlocked.Exchange(ref session.UdpVerified, 1);
                }
                break;

            case KvmUdpPacketType.MouseDelta:
            {
                bool returned = false;
                lock (_secondaryInputLock)
                {
                    if (session.Role != KvmRole.Secondary || _state != KvmConnectionState.ControlledByPeer || pkt.Epoch != _activeEpoch)
                        return;

                    long nowMs = _clock.ElapsedMilliseconds;
                    Interlocked.Exchange(ref session.LastActivityClockMs, nowMs);
                    if (pkt.Seq <= session.LastUdpRxSeq)
                        return;

                    uint prevTs = session.LastUdpSenderTsMs;
                    long prevInjectMs = session.LastUdpInjectClockMs;
                    int senderGap = prevTs == 0 ? 0 : unchecked((int)(pkt.TimestampMs - prevTs));
                    if (prevInjectMs != 0 &&
                        senderGap >= 5 && senderGap <= 80 &&
                        (nowMs - prevInjectMs) < 2 &&
                        session.UdpChannel!.AvailableBytes < 300)
                    {
                        Thread.Sleep(3);
                    }

                    uint missed = pkt.Seq - session.LastUdpRxSeq - 1;
                    session.LastUdpRxSeq = pkt.Seq;
                    if (missed == 0)
                    {
                        session.LastUdpAccX = pkt.AccX;
                        session.LastUdpAccY = pkt.AccY;
                        returned = !HandleIncomingMouseDeltaLocked(session, pkt.Dx, pkt.Dy);
                    }
                    else
                    {
                        int remDx = pkt.AccX - session.LastUdpAccX;
                        int remDy = pkt.AccY - session.LastUdpAccY;
                        session.LastUdpAccX = pkt.AccX;
                        session.LastUdpAccY = pkt.AccY;
                        int steps = (int)Math.Min(missed + 1, 4);
                        var parts = SplitRecoveredDelta(remDx, remDy, steps);
                        for (int i = 0; i < parts.Length; i++)
                        {
                            if (i > 0)
                                Thread.Sleep(2);
                            if (!HandleIncomingMouseDeltaLocked(session, parts[i].Dx, parts[i].Dy))
                            {
                                returned = true;
                                break;
                            }
                        }
                    }

                    session.LastUdpSenderTsMs = pkt.TimestampMs;
                    session.LastUdpInjectClockMs = _clock.ElapsedMilliseconds;
                    Interlocked.Exchange(ref session.LastActivityClockMs, session.LastUdpInjectClockMs);
                }
                if (returned)
                {
                    SetHighResolutionTimer(false);
                    RaiseStateChanged();
                }
                break;
            }
        }
    }

    private bool HandleIncomingMouseDeltaLocked(ActiveKvmSession session, int dx, int dy)
    {
        var displays = RefreshDisplaysIfNeeded(force: false);
        double curX = _remoteVirtualX;
        double curY = _remoteVirtualY;

        bool inUnprivilegedSecureDesktop = _activeInjector is not null &&
                                           _activeInjector.IsSecureDesktopActive() &&
                                           !_activeInjector.IsSystemElevationActive();

        int liveX = 0, liveY = 0;
        bool hasLive = !inUnprivilegedSecureDesktop &&
                       _activeInjector is not null &&
                       _activeInjector.TryGetCursorPosition(out liveX, out liveY);

        if (hasLive)
        {
            if (_hasLastLiveCursor && _lastMoveWasSignificantUnclamped)
            {
                if (liveX == _lastLiveCursorX && liveY == _lastLiveCursorY)
                    _consecutiveFrozenMoves++;
                else
                    _consecutiveFrozenMoves = 0;
            }
            else if (_hasLastLiveCursor && (liveX != _lastLiveCursorX || liveY != _lastLiveCursorY))
            {
                _consecutiveFrozenMoves = 0;
            }
        }

        // If UIPI or Secure Desktop freezes GetCursorPos(), keep integrating _remoteVirtualX/Y
        // so the Master cursor NEVER gets trapped on the Secondary PC.
        bool cursorFrozenByUipi = inUnprivilegedSecureDesktop || !hasLive || _consecutiveFrozenMoves >= 2;
        if (hasLive && !cursorFrozenByUipi)
        {
            curX = liveX;
            curY = liveY;
        }

        _edgeEngine.EvaluateRemoteMoveAndReturn(
            curX,
            curY,
            dx,
            dy,
            _remoteReturnEdge,
            displays,
            _clock.ElapsedMilliseconds,
            out double cx,
            out double cy,
            out bool shouldReturn,
            out float exitRatio);

        if (shouldReturn)
        {
            try { _activeInjector?.ReleaseAllInputs(); } catch { }
            _hasLastLiveCursor = false;
            _lastMoveWasSignificantUnclamped = false;
            _consecutiveFrozenMoves = 0;
            _state = KvmConnectionState.ConnectedIdle;
            try { session.SecondaryControlledEvent.Reset(); } catch (ObjectDisposedException) { }
            session.EnqueueHigh(RemoteFrameType.KvmLeave, KvmWireProtocol.EncodeLeave(new KvmLeaveMessage(exitRatio, _activeEpoch)));
            return false;
        }

        if (hasLive)
        {
            _lastLiveCursorX = liveX;
            _lastLiveCursorY = liveY;
            _hasLastLiveCursor = true;
            _lastMoveWasSignificantUnclamped = (Math.Abs(dx) + Math.Abs(dy)) >= 2 &&
                                               (Math.Abs(cx - curX) >= 1.0 || Math.Abs(cy - curY) >= 1.0);
        }
        else
        {
            _hasLastLiveCursor = false;
            _lastMoveWasSignificantUnclamped = false;
        }

        _remoteVirtualX = cx;
        _remoteVirtualY = cy;
        _activeInjector?.InjectRelativeMouseMove(dx, dy);
        return true;
    }

    public static (int Dx, int Dy)[] SplitRecoveredDelta(int totalDx, int totalDy, int steps)
    {
        int n = Math.Max(1, Math.Min(4, steps));
        var result = new (int Dx, int Dy)[n];
        int remX = totalDx;
        int remY = totalDy;
        for (int i = 0; i < n; i++)
        {
            if (i == n - 1)
            {
                result[i] = (remX, remY);
            }
            else
            {
                int sx = totalDx / n;
                int sy = totalDy / n;
                result[i] = (sx, sy);
                remX -= sx;
                remY -= sy;
            }
        }
        return result;
    }

    private void SetHighResolutionTimer(bool enable)
    {
        if (enable)
        {
            if (Interlocked.CompareExchange(ref _highResTimerActive, 1, 0) == 0)
            {
                try { _ = timeBeginPeriod(1); } catch { }
            }
        }
        else
        {
            if (Interlocked.Exchange(ref _highResTimerActive, 0) == 1)
            {
                try { _ = timeEndPeriod(1); } catch { }
            }
        }
    }

    private static void ConfigureSocket(Socket socket)
    {
        try { socket.NoDelay = true; } catch { }
        try { socket.SendBufferSize = 64 * 1024; } catch { }
        try { socket.ReceiveBufferSize = 64 * 1024; } catch { }
        try { socket.SendTimeout = 10_000; } catch { }
        try { socket.ReceiveTimeout = 15_000; } catch { }
        try { socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, DscpEfTos); } catch { }
        try
        {
            // Enable Win32 TCP KeepAlive: probe after 3s idle, retry every 1s.
            var keepAlive = new byte[12];
            BitConverter.GetBytes((uint)1).CopyTo(keepAlive, 0);
            BitConverter.GetBytes((uint)3000).CopyTo(keepAlive, 4);
            BitConverter.GetBytes((uint)1000).CopyTo(keepAlive, 8);
            socket.IOControl(IOControlCode.KeepAliveValues, keepAlive, null);
        }
        catch { }
    }

    private static Task SendRejectSafeAsync(Stream stream, string sessionId, string reasonCode, CancellationToken ct)
    {
        try
        {
            return AirDropFraming.WriteJsonFrameAsync(
                stream,
                AirDropCommand.KvmConnectReject,
                new KvmConnectRejectPayload { SessionId = sessionId, ReasonCode = reasonCode },
                ct);
        }
        catch { return Task.CompletedTask; }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, GetStatusSnapshot());

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _reconnectTimer?.Dispose(); } catch { }
        _reconnectTimer = null;
        _airDropService.PeersChanged -= OnPeersChanged;
        _remoteDesktopService.ActivityChanged -= OnRemoteDesktopActivityChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        Disconnect(disableAutoReconnect: false, reason: "Disposed");
        SetHighResolutionTimer(false);
        _airDropService.KvmActivityHoldProvider = null;
        _airDropService.AttachKvmServerHandler(null);
        if (ReferenceEquals(_airDropService.Kvm, this))
            _airDropService.Kvm = null;
    }
}
