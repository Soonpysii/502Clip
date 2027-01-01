using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;

namespace AgyClip.Services.RemoteDesktop;

public sealed class RemoteConnectResult
{
    public bool Success { get; set; }
    public RemoteDesktopClientSession? Session { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Application-lifetime LAN Remote Desktop coordinator built directly atop AirDropService's
/// LAN discovery, TCP port, and physical-NIC routing (VPN/TUN bypass).
/// Authorization policy:
/// - Zero passwords, popup-only on first connection per Viewer DeviceId.
/// - Once granted (Control or ViewOnly), permanently remembered in AppSettings until manually revoked.
/// </summary>
public sealed class RemoteDesktopService : IDisposable
{
    private const int AuthPromptTimeoutMs = 45_000;

    private readonly IAppSettingsStore _settingsStore;
    private readonly AirDropService _airDropService;
    private readonly Func<IRemoteInputInjector> _injectorFactory;
    private readonly Func<List<RemoteDisplayInfo>> _displayEnumerator;
    private readonly Func<RemoteDisplayInfo, IRemoteScreenCapturer>? _capturerFactory;

    private readonly object _hostLock = new();
    private readonly ConcurrentDictionary<string, RemoteDesktopClientSession> _viewerSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _connectingPeers = new(StringComparer.OrdinalIgnoreCase);
    private RemoteDesktopHostSession? _activeHostSession;
    private volatile Action<int, int>? _beforeRemotePointerHook;
    private RemoteShareScope _hostShareScope = RemoteShareScope.FullScreen;
    private volatile bool _lastScopeChangeWasAutoCleared;
    private int _pendingAuthPrompts;
    private bool _disposed;

    public RemoteShareScope CurrentHostShareScope
    {
        get { lock (_hostLock) return _hostShareScope; }
    }

    public bool LastScopeChangeWasAutoCleared => _lastScopeChangeWasAutoCleared;

    public bool HasActiveSession =>
        _activeHostSession is not null ||
        Volatile.Read(ref _pendingAuthPrompts) > 0 ||
        !_viewerSessions.IsEmpty;

    public bool IsHostSubtitleMicActive { get; private set; }
    public RemoteHostSessionInfo? ActiveHostSessionInfo => _activeHostSession?.BuildInfo();

    public event EventHandler<RemoteIncomingAuthEventArgs>? IncomingAuthPromptRequired;
    public event EventHandler<RemoteHostSessionInfo>? HostSessionStarted;
    public event EventHandler<RemoteHostSessionInfo>? HostSessionUpdated;
    public event EventHandler<string>? HostSessionEnded;
    public event EventHandler<RemoteShareScope>? HostShareScopeChanged;
    public event EventHandler<RemoteClipboardPayload>? HostClipboardReceived;
    public event EventHandler<RemoteClipboardFilesReadyEventArgs>? HostClipboardFilesReceived;
    public event EventHandler<RemoteClipboardReceivedEventArgs>? HostClipboardCommitReceived;
    public event EventHandler<RemoteClipboardFilesCommitEventArgs>? HostClipboardFilesCommitReceived;
    public event EventHandler<RemotePrivacyScreenRequestEventArgs>? HostPrivacyScreenRequested;
    public event EventHandler<RemoteLiveSubtitlePayload>? HostSubtitleReceived;
    public event EventHandler<bool>? HostSubtitleMicStateChanged;
    public event EventHandler? HostSubtitleMicToggleRequested;
    public event EventHandler? HostTypedSubtitleRequested;
    public event EventHandler? HostRemoteCopyShortcutInjected;
    public event EventHandler? AuthorizedDevicesChanged;
    public event EventHandler<bool>? ActivityChanged;
    public event EventHandler? ViewerSessionsChanged;
    public event EventHandler<RemoteDesktopClientSession>? WatchWindowRequested;

    public void RequestWatchWindow(RemoteDesktopClientSession session) =>
        WatchWindowRequested?.Invoke(this, session);

    public bool RequestWatchWindowByHostDeviceId(string hostDeviceId)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceId))
            return false;
        var session = _viewerSessions.Values.FirstOrDefault(s =>
            string.Equals(s.HostDeviceId, hostDeviceId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (session is null)
            return false;
        RequestWatchWindow(session);
        return true;
    }

    public IReadOnlyList<RemoteDesktopClientSession> GetActiveViewerSessions() =>
        _viewerSessions.Values.ToList();

    public IReadOnlyList<RemoteViewerSessionInfo> GetActiveViewerSessionInfos() =>
        _viewerSessions.Values.Select(s => new RemoteViewerSessionInfo
        {
            SessionId = s.SessionId,
            HostDeviceId = s.HostDeviceId,
            HostName = s.HostName,
            HostIp = s.Peer.BestIp ?? string.Empty,
            Permission = s.GrantedPermission
        }).ToList();

    public bool DisconnectViewerSession(string hostDeviceId, string reason = "ManualDisconnect")
    {
        if (string.IsNullOrWhiteSpace(hostDeviceId))
            return false;
        var targets = _viewerSessions.Values
            .Where(s => string.Equals(s.HostDeviceId, hostDeviceId.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (targets.Count == 0)
            return false;
        foreach (var s in targets)
        {
            _viewerSessions.TryRemove(s.SessionId, out _);
            try { s.Disconnect(reason); } catch { }
        }
        NotifyViewerSessionsChanged();
        NotifyActivityChanged();
        return true;
    }

    public void DisconnectAllViewerSessions(string reason = "ManualDisconnect")
    {
        var list = _viewerSessions.Values.ToList();
        if (list.Count == 0)
            return;
        _viewerSessions.Clear();
        foreach (var s in list)
        {
            try { s.Disconnect(reason); } catch { }
        }
        NotifyViewerSessionsChanged();
        NotifyActivityChanged();
    }

    public RemoteDesktopService(
        IAppSettingsStore settingsStore,
        AirDropService airDropService,
        Func<IRemoteInputInjector>? injectorFactory = null,
        Func<List<RemoteDisplayInfo>>? displayEnumerator = null,
        Func<RemoteDisplayInfo, IRemoteScreenCapturer>? capturerFactory = null)
    {
        _settingsStore = settingsStore;
        _airDropService = airDropService;
        _injectorFactory = injectorFactory ?? (() => new Win32RemoteInputInjector());
        _displayEnumerator = displayEnumerator ?? RemoteDisplayEnumerator.EnumerateDisplays;
        _capturerFactory = capturerFactory;

        _airDropService.RemoteDesktop = this;
        _airDropService.ExternalActivityHoldProvider = () => HasActiveSession;
        _airDropService.AttachRemoteServerHandlers(HandleIncomingControlRequestAsync, HandleIncomingMediaOpenAsync);
        _settingsStore.SettingsChanged += OnSettingsChanged;
        _airDropService.StartIfEnabled();
        _ = Task.Run(() => RemoteClipboardFileReceiver.CleanupStaleCache());
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        if (_disposed) return;
        RemoteDesktopHostSession? toStop = null;
        lock (_hostLock)
        {
            if (_activeHostSession is not null)
            {
                bool stillAuthorized = settings.RemoteDesktopAuthorizedDevices
                    .Any(d => string.Equals(d.DeviceId, _activeHostSession.ViewerDeviceId, StringComparison.OrdinalIgnoreCase));
                if (!stillAuthorized)
                    toStop = _activeHostSession;
            }
        }
        toStop?.Stop("Revoked");
    }

    public IReadOnlyList<RemoteAuthorizedDevice> GetAuthorizedDevices() =>
        _settingsStore.Current.RemoteDesktopAuthorizedDevices.ToList();

    public RemoteAccessPermission GetAuthorizedPermission(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return RemoteAccessPermission.None;
        var found = _settingsStore.Current.RemoteDesktopAuthorizedDevices
            .FirstOrDefault(d => string.Equals(d.DeviceId, deviceId!.Trim(), StringComparison.OrdinalIgnoreCase));
        return found?.Permission ?? RemoteAccessPermission.None;
    }

    public bool IsDeviceAuthorized(string? deviceId) =>
        GetAuthorizedPermission(deviceId) != RemoteAccessPermission.None;

    public void AuthorizeDevice(string deviceId, string deviceName, RemoteAccessPermission permission)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || permission == RemoteAccessPermission.None)
            return;

        string id = deviceId.Trim();
        string name = string.IsNullOrWhiteSpace(deviceName) ? id : deviceName.Trim();
        _settingsStore.Update(s =>
        {
            s.RemoteDesktopAuthorizedDevices.RemoveAll(d => string.Equals(d.DeviceId, id, StringComparison.OrdinalIgnoreCase));
            s.RemoteDesktopAuthorizedDevices.Add(new RemoteAuthorizedDevice
            {
                DeviceId = id,
                DeviceName = name,
                Permission = permission,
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
            removed = s.RemoteDesktopAuthorizedDevices.RemoveAll(d => string.Equals(d.DeviceId, id, StringComparison.OrdinalIgnoreCase)) > 0;
        });

        // Immediately terminate active host session if it belongs to the revoked peer
        RemoteDesktopHostSession? toStop = null;
        lock (_hostLock)
        {
            if (_activeHostSession is not null &&
                string.Equals(_activeHostSession.ViewerDeviceId, id, StringComparison.OrdinalIgnoreCase))
            {
                toStop = _activeHostSession;
            }
        }
        toStop?.Stop("Revoked");

        if (removed)
            AuthorizedDevicesChanged?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    public void ClearAuthorizedDevices()
    {
        _settingsStore.Update(s => s.RemoteDesktopAuthorizedDevices.Clear());
        DisconnectActiveHostSession("Revoked");
        AuthorizedDevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void DisconnectActiveHostSession(string reason = "HostEnded")
    {
        RemoteDesktopHostSession? host;
        lock (_hostLock) host = _activeHostSession;
        host?.Stop(reason);
    }

    public void SetHostShareScope(RemoteShareScope? scope)
    {
        var effective = scope ?? RemoteShareScope.FullScreen;
        if (effective.Mode == RemoteShareScopeMode.LockedWindow &&
            effective.WindowProcessId == (uint)System.Diagnostics.Process.GetCurrentProcess().Id)
        {
            return;
        }

        RemoteDesktopHostSession? host;
        lock (_hostLock)
        {
            _hostShareScope = effective;
            _lastScopeChangeWasAutoCleared = false;
            host = _activeHostSession;
        }
        host?.SetShareScope(effective);
        HostShareScopeChanged?.Invoke(this, effective);
    }

    public void ClearHostShareScope() => SetHostShareScope(RemoteShareScope.FullScreen);

    public void SendClipboardToActiveHostViewer(RemoteClipboardPayload payload)
    {
        RemoteDesktopHostSession? host;
        lock (_hostLock) host = _activeHostSession;
        host?.SendClipboardUpdate(payload);
    }

    public void SetBeforeRemotePointerHook(Action<int, int>? hook)
    {
        _beforeRemotePointerHook = hook;
        RemoteDesktopHostSession? host;
        lock (_hostLock) host = _activeHostSession;
        host?.SetBeforeRemotePointerHook(hook);
    }

    public void NotifyHostPrivacyScreenState(bool isActive, string reasonCode)
    {
        RemoteDesktopHostSession? host;
        lock (_hostLock) host = _activeHostSession;
        host?.SendPrivacyScreenState(isActive, reasonCode);
    }

    public void NotifyHostSubtitleMicState(bool active)
    {
        if (IsHostSubtitleMicActive == active) return;
        IsHostSubtitleMicActive = active;
        HostSubtitleMicStateChanged?.Invoke(this, active);
    }

    public void RequestToggleHostSubtitleMic() => HostSubtitleMicToggleRequested?.Invoke(this, EventArgs.Empty);

    public void RequestHostTypedSubtitle() => HostTypedSubtitleRequested?.Invoke(this, EventArgs.Empty);

    public void SendSubtitleToActiveHostViewer(RemoteLiveSubtitlePayload payload)
    {
        RemoteDesktopHostSession? host;
        lock (_hostLock) host = _activeHostSession;
        host?.SendLiveSubtitle(payload);
    }

    public void SendClipboardFilesToActiveHostViewer(IReadOnlyList<string> paths, Action<string>? onStatusHint = null)
    {
        RemoteDesktopHostSession? host;
        lock (_hostLock) host = _activeHostSession;
        host?.SendClipboardFiles(paths, onStatusHint);
    }

    public void DisconnectAllSessions(string reason = "AppClosing")
    {
        DisconnectActiveHostSession(reason);
        DisconnectAllViewerSessions(reason);
    }

    /// <summary>
    /// Initiates a dual-channel encrypted LAN Remote Desktop connection to the specified AirDrop peer.
    /// </summary>
    public async Task<RemoteConnectResult> ConnectToPeerAsync(
        AirDropPeerNode peer,
        RemoteAccessPermission requestedPermission,
        CancellationToken ct,
        bool autoStart = true)
    {
        if (_disposed)
            return new RemoteConnectResult { Success = false, ErrorCode = "Disposed" };

        if (peer is null || string.IsNullOrWhiteSpace(peer.BestIp) || peer.TcpPort <= 0)
            return new RemoteConnectResult { Success = false, ErrorCode = "InvalidPeer" };

        if (string.Equals(peer.DeviceId, _airDropService.DeviceId, StringComparison.OrdinalIgnoreCase))
            return new RemoteConnectResult { Success = false, ErrorCode = "SelfConnect" };

        // Strict A <-> B mutual exclusion: cannot control a peer who is currently controlling us!
        lock (_hostLock)
        {
            if (_activeHostSession is not null &&
                string.Equals(_activeHostSession.ViewerDeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                return new RemoteConnectResult { Success = false, ErrorCode = "MutualLoop" };
            }
        }

        if (_viewerSessions.Values.Any(s => string.Equals(s.HostDeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase)))
            return new RemoteConnectResult { Success = false, ErrorCode = "AlreadyConnected" };

        if (!_connectingPeers.TryAdd(peer.DeviceId, 0))
            return new RemoteConnectResult { Success = false, ErrorCode = "AlreadyConnected" };

        if (_airDropService.IsEnabled && !_airDropService.IsActive)
            _airDropService.Activate();

        Socket? ctrlSocket = null;
        Socket? mediaSocket = null;
        RemoteCryptoChannel? ctrlCrypto = null;
        RemoteCryptoChannel? mediaCrypto = null;

        try
        {
            if (!IPAddress.TryParse(peer.BestIp, out var targetAddr))
                return new RemoteConnectResult { Success = false, ErrorCode = "InvalidIp" };

            using var ecdh = new RemoteEcdhKeyPair();
            byte[] clientNonce = RemoteEcdhKeyPair.CreateRandomNonce(16);
            string sessionId = Guid.NewGuid().ToString("N").Substring(0, 12);
            var localId = _airDropService.GetCurrentLocalIdentity();

            // 1. Connect TCP #1 (Control & Input channel, pinned to physical LAN NIC)
            ctrlSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            ConfigureControlSocket(ctrlSocket);
            AirDropFraming.TryBindPhysicalLanInterface(ctrlSocket, targetAddr, _airDropService.GetLocalEndpoints(), bindLocalEndpoint: true);

            using (AirDropFraming.BindSocketCancellation(ctrlSocket, ct))
            {
                await ctrlSocket.ConnectAsync(targetAddr, peer.TcpPort).ConfigureAwait(false);
            }

            var ctrlStream = new NetworkStream(ctrlSocket, ownsSocket: false);
            var request = new RemoteControlRequestPayload
            {
                ProtocolVersion = 1,
                SessionId = sessionId,
                ViewerInstanceId = _airDropService.DeviceId,
                ViewerDeviceId = _airDropService.DeviceId,
                ViewerName = _airDropService.GetEffectiveDeviceName(),
                ViewerPetId = localId.PetId,
                ViewerPetHash = localId.PetHash,
                RequestedPermission = requestedPermission,
                PreferredQuality = _settingsStore.Current.RemoteDesktopQualityPreset,
                PreferredBitrateMbps = 0, // Always Auto high-bitrate + bandwidth-adaptive
                PublicKeyBase64 = ecdh.PublicKeyBase64,
                ClientNonceBase64 = Convert.ToBase64String(clientNonce)
            };

            await AirDropFraming.WriteJsonFrameAsync(ctrlStream, AirDropCommand.RemoteControlRequest, request, ct).ConfigureAwait(false);

            var header = new byte[AirDropConstants.HeaderSize];
            if (!await AirDropFraming.ReadFrameHeaderAsync(ctrlStream, header, ct).ConfigureAwait(false))
                return new RemoteConnectResult { Success = false, ErrorCode = "Closed" };

            var respCmd = AirDropFraming.GetCommand(header);
            int respLen = AirDropFraming.GetPayloadLength(header);

            if (respCmd == AirDropCommand.RemoteControlReject)
            {
                var rej = await AirDropFraming.ReadJsonPayloadAsync<RemoteControlRejectPayload>(ctrlStream, respLen, ct).ConfigureAwait(false);
                ctrlSocket.Close();
                return new RemoteConnectResult
                {
                    Success = false,
                    ErrorCode = rej?.ReasonCode ?? "Rejected",
                    ErrorMessage = rej?.Message
                };
            }

            if (respCmd != AirDropCommand.RemoteControlAccept)
            {
                ctrlSocket.Close();
                return new RemoteConnectResult { Success = false, ErrorCode = "ProtocolError" };
            }

            var accept = await AirDropFraming.ReadJsonPayloadAsync<RemoteControlAcceptPayload>(ctrlStream, respLen, ct).ConfigureAwait(false);
            if (accept is null || string.IsNullOrWhiteSpace(accept.PublicKeyBase64) || string.IsNullOrWhiteSpace(accept.ServerNonceBase64))
            {
                ctrlSocket.Close();
                return new RemoteConnectResult { Success = false, ErrorCode = "ProtocolError" };
            }

            byte[] sharedSecret = ecdh.DeriveSharedSecret(accept.PublicKeyBase64);
            byte[] serverNonce = Convert.FromBase64String(accept.ServerNonceBase64);
            var ctrlKeys = RemoteSessionKeys.Derive(sharedSecret, clientNonce, serverNonce, "ctrl");
            var mediaKeys = RemoteSessionKeys.Derive(sharedSecret, clientNonce, serverNonce, "media");
            ctrlCrypto = new RemoteCryptoChannel(ctrlStream, ctrlKeys, isHost: false);

            // 2. Connect TCP #2 (Dedicated Low-Buffer Media channel)
            mediaSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            ConfigureMediaSocket(mediaSocket);
            AirDropFraming.TryBindPhysicalLanInterface(mediaSocket, targetAddr, _airDropService.GetLocalEndpoints(), bindLocalEndpoint: true);

            using (AirDropFraming.BindSocketCancellation(mediaSocket, ct))
            {
                await mediaSocket.ConnectAsync(targetAddr, peer.TcpPort).ConfigureAwait(false);
            }

            var mediaStream = new NetworkStream(mediaSocket, ownsSocket: false);
            var openPayload = new RemoteMediaOpenPayload { SessionId = accept.SessionId, MediaToken = accept.MediaToken };
            await AirDropFraming.WriteJsonFrameAsync(mediaStream, AirDropCommand.RemoteMediaOpen, openPayload, ct).ConfigureAwait(false);

            mediaCrypto = new RemoteCryptoChannel(mediaStream, mediaKeys, isHost: false);

            var session = new RemoteDesktopClientSession(
                accept.SessionId,
                peer,
                accept,
                ctrlSocket,
                ctrlCrypto,
                mediaSocket,
                mediaCrypto);

            ctrlSocket = null;
            mediaSocket = null;
            ctrlCrypto = null;
            mediaCrypto = null;

            _viewerSessions[session.SessionId] = session;
            session.Disconnected += (_, _) =>
            {
                if (_viewerSessions.TryRemove(session.SessionId, out _))
                    NotifyViewerSessionsChanged();
                NotifyActivityChanged();
            };
            if (autoStart)
                session.Start();
            NotifyViewerSessionsChanged();
            NotifyActivityChanged();

            return new RemoteConnectResult { Success = true, Session = session };
        }
        catch (OperationCanceledException)
        {
            return new RemoteConnectResult { Success = false, ErrorCode = "Canceled" };
        }
        catch (Exception ex)
        {
            AppLogger.LogError("RemoteDesktopService.ConnectToPeerAsync", ex);
            return new RemoteConnectResult { Success = false, ErrorCode = "ConnectFailed", ErrorMessage = ex.Message };
        }
        finally
        {
            _connectingPeers.TryRemove(peer.DeviceId, out _);
            try { mediaCrypto?.Dispose(); } catch { }
            try { ctrlCrypto?.Dispose(); } catch { }
            try { mediaSocket?.Close(); } catch { }
            try { ctrlSocket?.Close(); } catch { }
        }
    }

    private async Task HandleIncomingControlRequestAsync(Socket socket, Stream stream, int len, string remoteIp, CancellationToken ct)
    {
        var req = await AirDropFraming.ReadJsonPayloadAsync<RemoteControlRequestPayload>(stream, len, ct).ConfigureAwait(false);
        if (req is null || string.IsNullOrWhiteSpace(req.SessionId) || string.IsNullOrWhiteSpace(req.ViewerDeviceId) || string.IsNullOrWhiteSpace(req.PublicKeyBase64))
        {
            await SendRejectSafeAsync(stream, req?.SessionId ?? string.Empty, "InvalidRequest", ct).ConfigureAwait(false);
            return;
        }

        // Only 1 active controller allowed on Host at a time
        bool isBusy;
        lock (_hostLock) isBusy = _activeHostSession is not null;
        if (isBusy)
        {
            await SendRejectSafeAsync(stream, req.SessionId, "Busy", ct).ConfigureAwait(false);
            return;
        }

        // Strict A <-> B mutual exclusion: reject reverse control while we are already viewing that peer
        if (_viewerSessions.Values.Any(s => string.Equals(s.HostDeviceId, req.ViewerDeviceId, StringComparison.OrdinalIgnoreCase)))
        {
            await SendRejectSafeAsync(stream, req.SessionId, "MutualLoop", ct).ConfigureAwait(false);
            return;
        }

        // Simultaneous handshake tie-breaker: lower DeviceId wins outbound initiation
        if (_connectingPeers.ContainsKey(req.ViewerDeviceId) &&
            string.Compare(_airDropService.DeviceId, req.ViewerDeviceId, StringComparison.OrdinalIgnoreCase) <= 0)
        {
            await SendRejectSafeAsync(stream, req.SessionId, "MutualLoop", ct).ConfigureAwait(false);
            return;
        }

        // Check permanent authorization store first (zero-password remembered device)
        RemoteAccessPermission grantedPerm = GetAuthorizedPermission(req.ViewerDeviceId);
        if (grantedPerm != RemoteAccessPermission.None)
        {
            // Honor downgrade if viewer only requested ViewOnly
            if (req.RequestedPermission == RemoteAccessPermission.ViewOnly)
                grantedPerm = RemoteAccessPermission.ViewOnly;
        }
        else
        {
            // First-time connection: must be approved via Host popup (no password!)
            var prompt = IncomingAuthPromptRequired;
            if (prompt is null)
            {
                await SendRejectSafeAsync(stream, req.SessionId, "Rejected", ct).ConfigureAwait(false);
                return;
            }

            Interlocked.Increment(ref _pendingAuthPrompts);
            NotifyActivityChanged();
            try
            {
                var args = new RemoteIncomingAuthEventArgs(req, remoteIp);
                prompt.Invoke(this, args);

                var completed = await Task.WhenAny(args.Decision, Task.Delay(AuthPromptTimeoutMs, ct)).ConfigureAwait(false);
                if (completed != args.Decision)
                {
                    args.MarkExpired("Timeout");
                    await SendRejectSafeAsync(stream, req.SessionId, "Timeout", ct).ConfigureAwait(false);
                    return;
                }

                var decision = await args.Decision.ConfigureAwait(false);
                if (!decision.Allow || decision.Permission == RemoteAccessPermission.None)
                {
                    await SendRejectSafeAsync(stream, req.SessionId, decision.ReasonCode ?? "Rejected", ct).ConfigureAwait(false);
                    return;
                }

                grantedPerm = decision.Permission;
                // Permanently remember this device's authorization until manually revoked!
                AuthorizeDevice(req.ViewerDeviceId, req.ViewerName, grantedPerm);
            }
            finally
            {
                Interlocked.Decrement(ref _pendingAuthPrompts);
                NotifyActivityChanged();
            }
        }

        // Double-check busy & mutual loop after async prompt
        if (_viewerSessions.Values.Any(s => string.Equals(s.HostDeviceId, req.ViewerDeviceId, StringComparison.OrdinalIgnoreCase)))
        {
            await SendRejectSafeAsync(stream, req.SessionId, "MutualLoop", ct).ConfigureAwait(false);
            return;
        }

        ConfigureControlSocket(socket);

        using var hostEcdh = new RemoteEcdhKeyPair();
        byte[] sharedSecret = hostEcdh.DeriveSharedSecret(req.PublicKeyBase64);
        byte[] clientNonce = Convert.FromBase64String(req.ClientNonceBase64);
        byte[] serverNonce = RemoteEcdhKeyPair.CreateRandomNonce(16);

        var ctrlKeys = RemoteSessionKeys.Derive(sharedSecret, clientNonce, serverNonce, "ctrl");
        var mediaKeys = RemoteSessionKeys.Derive(sharedSecret, clientNonce, serverNonce, "media");
        string mediaToken = Guid.NewGuid().ToString("N");
        var displays = _displayEnumerator();
        var injector = _injectorFactory();
        var ctrlCrypto = new RemoteCryptoChannel(stream, ctrlKeys, isHost: true);
        RemoteShareScope initialScope;
        lock (_hostLock) initialScope = _hostShareScope;

        var hostSession = new RemoteDesktopHostSession(
            req.SessionId,
            mediaToken,
            req.ViewerDeviceId,
            string.IsNullOrWhiteSpace(req.ViewerName) ? remoteIp : req.ViewerName,
            remoteIp,
            grantedPerm,
            req.PreferredQuality,
            req.PreferredBitrateMbps,
            socket,
            ctrlCrypto,
            mediaKeys,
            injector,
            displays,
            _displayEnumerator,
            _capturerFactory,
            initialShareScope: initialScope);

        bool busyAfterLock = false;
        lock (_hostLock)
        {
            if (_activeHostSession is not null)
                busyAfterLock = true;
            else
            {
                hostSession.SetBeforeRemotePointerHook(_beforeRemotePointerHook);
                _activeHostSession = hostSession;
            }
        }
        if (busyAfterLock)
        {
            hostSession.Dispose();
            await SendRejectSafeAsync(stream, req.SessionId, "Busy", ct).ConfigureAwait(false);
            return;
        }

        var acceptPayload = new RemoteControlAcceptPayload
        {
            ProtocolVersion = 2,
            SessionId = req.SessionId,
            MediaToken = mediaToken,
            HostDeviceId = _airDropService.DeviceId,
            HostName = _airDropService.GetEffectiveDeviceName(),
            GrantedPermission = grantedPerm,
            InitialCodec = req.PreferredQuality == RemoteQualityPreset.CrispRgb
                ? RemoteVideoCodecKind.DirtyTilesRgb
                : RemoteVideoCodecKind.H264Software,
            PublicKeyBase64 = hostEcdh.PublicKeyBase64,
            ServerNonceBase64 = Convert.ToBase64String(serverNonce),
            Topology = hostSession.BuildTopologyPayload()
        };

        await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.RemoteControlAccept, acceptPayload, ct).ConfigureAwait(false);

        hostSession.SessionInfoUpdated += (_, info) => HostSessionUpdated?.Invoke(this, info);
        hostSession.ClipboardReceived += (_, clip) => HostClipboardReceived?.Invoke(this, clip);
        hostSession.ClipboardFilesReceived += (_, files) => HostClipboardFilesReceived?.Invoke(this, files);
        hostSession.ClipboardCommitReceived += (_, e) => HostClipboardCommitReceived?.Invoke(this, e);
        hostSession.ClipboardFilesCommitReceived += (_, e) => HostClipboardFilesCommitReceived?.Invoke(this, e);
        hostSession.PrivacyScreenRequested += (_, e) => HostPrivacyScreenRequested?.Invoke(this, e);
        hostSession.SubtitleReceived += (_, p) => HostSubtitleReceived?.Invoke(this, p);
        hostSession.RemoteCopyShortcutInjected += (_, _) => HostRemoteCopyShortcutInjected?.Invoke(this, EventArgs.Empty);
        hostSession.Ended += (_, reason) =>
        {
            bool autoClearedScope = false;
            lock (_hostLock)
            {
                if (ReferenceEquals(_activeHostSession, hostSession))
                {
                    _activeHostSession = null;
                    if (_hostShareScope.IsLocked)
                    {
                        _hostShareScope = RemoteShareScope.FullScreen;
                        _lastScopeChangeWasAutoCleared = true;
                        autoClearedScope = true;
                    }
                }
            }
            if (autoClearedScope)
                HostShareScopeChanged?.Invoke(this, RemoteShareScope.FullScreen);
            HostSessionEnded?.Invoke(this, reason);
            NotifyActivityChanged();
        };

        HostSessionStarted?.Invoke(this, hostSession.BuildInfo());
        NotifyActivityChanged();

        // Keep TCP #1 open for the full lifetime of the session
        await hostSession.RunAsync(ct).ConfigureAwait(false);
    }

    private async Task HandleIncomingMediaOpenAsync(Socket socket, Stream stream, int len, string remoteIp, CancellationToken ct)
    {
        var open = await AirDropFraming.ReadJsonPayloadAsync<RemoteMediaOpenPayload>(stream, len, ct).ConfigureAwait(false);
        if (open is null || string.IsNullOrWhiteSpace(open.SessionId) || string.IsNullOrWhiteSpace(open.MediaToken))
            return;

        RemoteDesktopHostSession? host;
        lock (_hostLock) host = _activeHostSession;

        if (host is null ||
            !string.Equals(host.SessionId, open.SessionId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(host.MediaToken, open.MediaToken, StringComparison.Ordinal))
        {
            return;
        }

        ConfigureMediaSocket(socket);
        var mediaCrypto = new RemoteCryptoChannel(stream, host.MediaKeys, isHost: true);
        if (!host.AttachMediaChannel(socket, mediaCrypto))
        {
            mediaCrypto.Dispose();
            return;
        }

        // Keep TCP #2 alive inside HandleClientAsync until the host session finishes
        using var reg = AirDropFraming.BindSocketCancellation(socket, ct);
        await host.SessionEndedTask.ConfigureAwait(false);
    }

    private static Task SendRejectSafeAsync(Stream stream, string sessionId, string reasonCode, CancellationToken ct)
    {
        try
        {
            return AirDropFraming.WriteJsonFrameAsync(
                stream,
                AirDropCommand.RemoteControlReject,
                new RemoteControlRejectPayload { SessionId = sessionId, ReasonCode = reasonCode },
                ct);
        }
        catch { return Task.CompletedTask; }
    }

    private static void ConfigureControlSocket(Socket socket)
    {
        try { socket.NoDelay = true; } catch { }
        try { socket.SendBufferSize = 64 * 1024; } catch { }
        try { socket.ReceiveBufferSize = 64 * 1024; } catch { }
        try { socket.SendTimeout = 10_000; } catch { }
        try { socket.ReceiveTimeout = 15_000; } catch { }
    }

    private static void ConfigureMediaSocket(Socket socket)
    {
        try { socket.NoDelay = true; } catch { }
        // Generous LAN media buffers (1 MB send / 4 MB recv) keep 40-100 Mbps Moonlight-grade motion bursts
        // from stalling on TCP window limits while closed-loop VideoAck pacing prevents queue buildup.
        try { socket.SendBufferSize = 1024 * 1024; } catch { }
        try { socket.ReceiveBufferSize = 4 * 1024 * 1024; } catch { }
        try { socket.SendTimeout = 10_000; } catch { }
        try { socket.ReceiveTimeout = 15_000; } catch { }
    }

    private void NotifyViewerSessionsChanged()
    {
        try { ViewerSessionsChanged?.Invoke(this, EventArgs.Empty); } catch { }
    }

    private void NotifyActivityChanged()
    {
        _airDropService.NotifyExternalActivityChanged();
        ActivityChanged?.Invoke(this, HasActiveSession);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        DisconnectAllSessions("Disposed");
        _airDropService.ExternalActivityHoldProvider = null;
        _airDropService.AttachRemoteServerHandlers(null, null);
        if (ReferenceEquals(_airDropService.RemoteDesktop, this))
            _airDropService.RemoteDesktop = null;
    }
}
