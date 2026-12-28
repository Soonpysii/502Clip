using System.Collections.Concurrent;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// Application-lifetime coordinator for 502Clip LAN AirDrop: manages background discovery/server
/// lifecycle, Wi-Fi Direct hotspot cleanup, remote custom-pet avatar LRU cache, trust list, and history.
/// </summary>
public sealed class AirDropService : IDisposable
{
    private const int MaxAvatarCacheEntries = 64;
    private const int MaxHistoryEntries = 50;

    private readonly IAppSettingsStore _settingsStore;
    private readonly string _instanceId = Guid.NewGuid().ToString("N").Substring(0, 12);
    private readonly object _lifecycleLock = new();
    private readonly object _historyLock = new();
    private readonly List<AirDropHistoryEntry> _history = new();
    private readonly ConcurrentDictionary<string, byte[]> _avatarCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _avatarCacheOrder = new();
    private readonly ConcurrentDictionary<string, byte> _pendingAvatarFetches = new(StringComparer.OrdinalIgnoreCase);

    private AirDropTransferServer? _server;
    private AirDropDiscoveryService? _discovery;
    private AirDropTransferClient? _client;
    private readonly AirDropWifiDirectService _wifiDirect = new();
    private readonly AirDropWebDropService _webDrop = new();
    private CancellationTokenSource _transferCancelCts = new();
    private System.Threading.Timer? _idleTimer;
    private bool _isUiOpen;
    private int _activeSendCount;
    private int _wasTransferActiveFlag;
    private bool _disposed;
    private int _netRefreshScheduled;

    private Func<Socket, Stream, int, string, CancellationToken, Task>? _remoteControlHandler;
    private Func<Socket, Stream, int, string, CancellationToken, Task>? _remoteMediaHandler;
    private Func<Socket, Stream, int, string, CancellationToken, Task>? _kvmConnectHandler;

    public TimeSpan IdleDeactivateTimeout { get; set; } = TimeSpan.FromMinutes(5);
    public Func<AirDropLocalIdentity>? LocalIdentityProvider { get; set; }
    public Func<bool>? ExternalActivityHoldProvider { get; set; }
    public Func<bool>? KvmActivityHoldProvider { get; set; }

    public bool IsActive => _server?.IsRunning == true;
    public bool IsRunning => IsActive;
    public bool IsEnabled => _settingsStore.Current.AirDropEnabled;
    public bool HasActiveTransfer =>
        Volatile.Read(ref _activeSendCount) > 0 ||
        (_server?.HasActiveTransfers == true) ||
        _webDrop.HasActiveTransfer;
    public int ListeningPort => _server?.ListeningPort ?? 0;
    public AirDropWifiDirectService WifiDirect => _wifiDirect;
    public AirDropWebDropService WebDrop => _webDrop;
    public RemoteDesktop.RemoteDesktopService? RemoteDesktop { get; internal set; }
    public Kvm.CrossScreenKvmService? Kvm { get; internal set; }
    public string DeviceId => _settingsStore.Current.AirDropDeviceId ?? _instanceId;

    public event EventHandler<bool>? EnabledChanged;
    public event EventHandler<bool>? ActiveStateChanged;
    public event EventHandler<bool>? TransferActivityChanged;
    public event EventHandler? PeersChanged;
    public event EventHandler<string>? PeerAvatarUpdated;
    public event EventHandler<AirDropIncomingOfferEventArgs>? IncomingOfferPromptRequired;
    public event EventHandler<AirDropOffer>? AutoAcceptedOffer;
    public event EventHandler<AirDropTransferProgress>? ProgressChanged;
    public event EventHandler<AirDropTransferResult>? SessionCompleted;
    public event EventHandler<string>? StatusErrorOccurred;

    public AirDropService(IAppSettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
        _settingsStore.SettingsChanged += OnSettingsChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        _wifiDirect.StatusMessageChanged += _ => { if (!_wifiDirect.IsRunning) ScheduleIdleDeactivateIfEligible(); };
        _webDrop.UpdateConfig(GetEffectiveDeviceName(), GetEffectiveSaveDirectory());
        _webDrop.LocalEndpointsProvider = () => GetLocalEndpoints();
        _webDrop.TransferActivityChanged += OnWebDropTransferActivityChanged;
        _webDrop.FileReceived += OnWebDropFileReceived;
        _webDrop.FileDownloaded += OnWebDropFileDownloaded;
    }

    public string GetEffectiveDeviceName() =>
        !string.IsNullOrWhiteSpace(_settingsStore.Current.AirDropDeviceName)
            ? _settingsStore.Current.AirDropDeviceName!.Trim()
            : Environment.MachineName;

    public string GetEffectiveSaveDirectory()
    {
        var configured = _settingsStore.Current.AirDropSaveDirectory;
        if (!string.IsNullOrWhiteSpace(configured)) return configured!.Trim();
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "502Clip");
    }

    public IReadOnlyList<AirDropPeerNode> GetPeers() =>
        _discovery?.GetPeers() ?? new List<AirDropPeerNode>();

    public IReadOnlyList<AirDropEndpointInfo> GetLocalEndpoints() =>
        _discovery?.GetLocalEndpoints() ?? new List<AirDropEndpointInfo>();

    public IReadOnlyList<AirDropHistoryEntry> GetHistory()
    {
        lock (_historyLock) return _history.ToList();
    }

    public bool TryGetCachedAvatar(string? petHash, out byte[]? pngBytes)
    {
        pngBytes = null;
        if (string.IsNullOrWhiteSpace(petHash)) return false;
        return _avatarCache.TryGetValue(petHash!.Trim(), out pngBytes);
    }

    public bool IsDeviceTrusted(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        return _settingsStore.Current.AirDropTrustedDeviceIds
            .Any(id => string.Equals(id, deviceId!.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public void TrustDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        string trimmed = deviceId!.Trim();
        _settingsStore.Update(s =>
        {
            if (!s.AirDropTrustedDeviceIds.Any(id => string.Equals(id, trimmed, StringComparison.OrdinalIgnoreCase)))
                s.AirDropTrustedDeviceIds.Add(trimmed);
        });
    }

    public void UntrustDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        string trimmed = deviceId!.Trim();
        _settingsStore.Update(s =>
            s.AirDropTrustedDeviceIds.RemoveAll(id => string.Equals(id, trimmed, StringComparison.OrdinalIgnoreCase)));
    }

    public void ClearTrustedDevices() =>
        _settingsStore.Update(s => s.AirDropTrustedDeviceIds.Clear());

    public void AttachRemoteServerHandlers(
        Func<Socket, Stream, int, string, CancellationToken, Task>? controlHandler,
        Func<Socket, Stream, int, string, CancellationToken, Task>? mediaHandler)
    {
        lock (_lifecycleLock)
        {
            _remoteControlHandler = controlHandler;
            _remoteMediaHandler = mediaHandler;
            if (_server is not null)
            {
                _server.RemoteControlRequestHandler = controlHandler;
                _server.RemoteMediaOpenHandler = mediaHandler;
            }
        }
    }

    public void AttachKvmServerHandler(Func<Socket, Stream, int, string, CancellationToken, Task>? kvmHandler)
    {
        lock (_lifecycleLock)
        {
            _kvmConnectHandler = kvmHandler;
            if (_server is not null)
                _server.KvmConnectRequestHandler = kvmHandler;
        }
    }

    public void NotifyExternalActivityChanged()
    {
        if (IsExternallyHeld)
        {
            CancelIdleTimer();
            if (_settingsStore.Current.AirDropEnabled && !IsActive)
                Activate();
        }
        else
        {
            ScheduleIdleDeactivateIfEligible();
        }
    }

    private bool IsExternallyHeld =>
        _settingsStore.Current.RemoteDesktopAllowBackgroundStandby ||
        (ExternalActivityHoldProvider?.Invoke() == true) ||
        (KvmActivityHoldProvider?.Invoke() == true);

    public AirDropLocalIdentity GetCurrentLocalIdentity() => GetLocalIdentitySafe();

    public void StartIfEnabled()
    {
        // Standby by default on app startup unless UI is open or Remote Desktop background standby is enabled.
        if (_disposed) return;
        if (_settingsStore.Current.AirDropEnabled && (_isUiOpen || IsExternallyHeld))
            Activate();
    }

    public void SetUiOpen(bool isOpen)
    {
        bool shouldActivate = false;
        lock (_lifecycleLock)
        {
            _isUiOpen = isOpen;
            if (isOpen && _settingsStore.Current.AirDropEnabled)
            {
                CancelIdleTimerLocked();
                shouldActivate = true;
            }
        }

        if (shouldActivate)
            Activate();
        else
            ScheduleIdleDeactivateIfEligible();
    }

    public void Activate()
    {
        if (_disposed || !_settingsStore.Current.AirDropEnabled) return;
        CancelIdleTimer();
        bool started = StartCore();
        if (started)
            ActiveStateChanged?.Invoke(this, true);
    }

    public void Deactivate()
    {
        CancelIdleTimer();
        bool stopped = StopCore();
        if (stopped)
            ActiveStateChanged?.Invoke(this, false);
    }

    public void SetEnabled(bool enabled)
    {
        if (_settingsStore.Current.AirDropEnabled != enabled)
            _settingsStore.Update(s => s.AirDropEnabled = enabled);

        if (enabled)
        {
            if (_isUiOpen || IsExternallyHeld)
                Activate();
        }
        else
        {
            CancelAllTransfers();
            Deactivate();
        }

        EnabledChanged?.Invoke(this, enabled);
    }

    public void CancelAllTransfers()
    {
        CancellationTokenSource oldCts;
        lock (_lifecycleLock)
        {
            oldCts = _transferCancelCts;
            _transferCancelCts = new CancellationTokenSource();
        }
        try { oldCts.Cancel(); } catch { }
        try { oldCts.Dispose(); } catch { }
        _server?.CancelAllTransfers("Quit");
    }

    public void NotifyLocalIdentityChanged()
    {
        var id = GetLocalIdentitySafe();
        string name = GetEffectiveDeviceName();
        _server?.UpdateDeviceName(name);
        _client?.UpdateLocalIdentity(name, id.PetId, id.PetHash);
        _discovery?.UpdateLocalIdentity(name, id.PetId, id.PetLevel, id.PetHash);
        _webDrop.UpdateConfig(name, GetEffectiveSaveDirectory());
    }

    public void RefreshNetworkAndAnnounce() => _discovery?.RejoinAndAnnounce();

    public Task<AirDropPeerNode> ProbePeerAsync(string host, int port, CancellationToken ct)
    {
        var discovery = _discovery ?? throw new InvalidOperationException("AirDrop is disabled.");
        return discovery.ProbePeerAsync(host, port, ct);
    }

    public bool RemovePeer(string? instanceId) => _discovery?.RemovePeer(instanceId) == true;

    public async Task<AirDropTransferResult> SendPathsAsync(
        AirDropPeerNode target,
        IEnumerable<string> paths,
        Action<AirDropTransferProgress>? onProgress,
        CancellationToken ct)
    {
        if (IsEnabled && !IsActive) Activate();
        var client = _client ?? throw new InvalidOperationException("AirDrop is disabled.");
        CancellationTokenSource linked;
        lock (_lifecycleLock)
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _transferCancelCts.Token);

        Interlocked.Increment(ref _activeSendCount);
        NotifyTransferActivityChanged();
        try
        {
            return await client.SendPathsAsync(target, paths, _settingsStore.Current.AirDropMaxStreams, onProgress, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            linked.Dispose();
            Interlocked.Decrement(ref _activeSendCount);
            NotifyTransferActivityChanged();
            ScheduleIdleDeactivateIfEligible();
        }
    }

    public Task<AirDropTransferResult> SendClipboardTextAsync(
        AirDropPeerNode target,
        string text,
        Action<AirDropTransferProgress>? onProgress,
        CancellationToken ct) =>
        SendClipboardItemAsync(target, title: null, plainText: text, formats: null, onProgress, ct);

    public async Task<AirDropTransferResult> SendClipboardItemAsync(
        AirDropPeerNode target,
        string? title,
        string? plainText,
        IReadOnlyList<AirDropClipboardFormatPayload>? formats,
        Action<AirDropTransferProgress>? onProgress,
        CancellationToken ct)
    {
        if (IsEnabled && !IsActive) Activate();
        var client = _client ?? throw new InvalidOperationException("AirDrop is disabled.");
        CancellationTokenSource linked;
        lock (_lifecycleLock)
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _transferCancelCts.Token);

        Interlocked.Increment(ref _activeSendCount);
        NotifyTransferActivityChanged();
        try
        {
            return await client.SendClipboardItemAsync(target, title, plainText, formats, onProgress, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            linked.Dispose();
            Interlocked.Decrement(ref _activeSendCount);
            NotifyTransferActivityChanged();
            ScheduleIdleDeactivateIfEligible();
        }
    }

    private void NotifyTransferActivityChanged()
    {
        int cur = HasActiveTransfer ? 1 : 0;
        if (cur == 1) CancelIdleTimer();
        if (Interlocked.Exchange(ref _wasTransferActiveFlag, cur) != cur)
            TransferActivityChanged?.Invoke(this, cur != 0);
    }

    private void CancelIdleTimer()
    {
        lock (_lifecycleLock) CancelIdleTimerLocked();
    }

    private void CancelIdleTimerLocked()
    {
        _idleTimer?.Dispose();
        _idleTimer = null;
    }

    private void ScheduleIdleDeactivateIfEligible()
    {
        lock (_lifecycleLock)
        {
            CancelIdleTimerLocked();
            if (_disposed || _server is null || _isUiOpen || HasActiveTransfer || _wifiDirect.IsRunning || _webDrop.IsRunning || IsExternallyHeld)
                return;
            _idleTimer = new System.Threading.Timer(OnIdleTimerElapsed, null, IdleDeactivateTimeout, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnIdleTimerElapsed(object? _)
    {
        if (_disposed || !IsActive || _isUiOpen || HasActiveTransfer || _wifiDirect.IsRunning || _webDrop.IsRunning || IsExternallyHeld)
            return;
        Deactivate();
    }

    public void RecordHistory(AirDropHistoryEntry entry)
    {
        lock (_historyLock)
        {
            _history.Insert(0, entry);
            if (_history.Count > MaxHistoryEntries)
                _history.RemoveAt(_history.Count - 1);
        }
    }

    public void StopWifiHotspot() => _wifiDirect.Stop();

    private bool StartCore()
    {
        bool started = false;
        lock (_lifecycleLock)
        {
            if (_disposed || _server is not null) return false;
            var id = GetLocalIdentitySafe();
            string name = GetEffectiveDeviceName();
            string deviceId = DeviceId;

            var server = new AirDropTransferServer(_instanceId, name)
            {
                BeaconProvider = () => _discovery?.BuildBeacon() ?? new AirDropBeacon
                {
                    InstanceId = _instanceId,
                    DeviceId = deviceId,
                    DeviceName = name,
                    PetId = id.PetId,
                    PetLevel = id.PetLevel,
                    PetHash = id.PetHash,
                    TcpPort = _server?.ListeningPort ?? 0
                },
                AvatarProvider = reqHash =>
                {
                    var cur = GetLocalIdentitySafe();
                    return string.Equals(cur.PetHash, reqHash, StringComparison.OrdinalIgnoreCase)
                        ? cur.AvatarPng
                        : null;
                },
                LocalEndpointsProvider = () => GetLocalEndpoints(),
                RemoteControlRequestHandler = _remoteControlHandler,
                RemoteMediaOpenHandler = _remoteMediaHandler,
                KvmConnectRequestHandler = _kvmConnectHandler
            };
            server.OfferReceived += OnServerOfferReceived;
            server.ProgressChanged += OnServerProgressChanged;
            server.SessionCompleted += OnServerSessionCompleted;
            server.ActiveTransfersChanged += OnServerActiveTransfersChanged;

            int port;
            try
            {
                port = server.Start();
            }
            catch (Exception ex)
            {
                server.Dispose();
                StatusErrorOccurred?.Invoke(this, ex.Message);
                return false;
            }

            var client = new AirDropTransferClient(_instanceId, name, deviceId)
            {
                LocalEndpointsProvider = () => GetLocalEndpoints()
            };
            client.UpdateLocalIdentity(name, id.PetId, id.PetHash);

            var discovery = new AirDropDiscoveryService(
                _instanceId, name, port, AirDropConstants.DiscoveryPort, deviceId,
                id.PetId, id.PetLevel, id.PetHash);
            discovery.PeersChanged += OnDiscoveryPeersChanged;

            _server = server;
            _client = client;
            _discovery = discovery;
            started = true;

            try
            {
                discovery.Start();
            }
            catch (Exception ex)
            {
                StatusErrorOccurred?.Invoke(this, ex.Message);
            }
        }
        PeersChanged?.Invoke(this, EventArgs.Empty);
        return started;
    }

    private void OnServerActiveTransfersChanged(bool _)
    {
        NotifyTransferActivityChanged();
        if (!HasActiveTransfer)
            ScheduleIdleDeactivateIfEligible();
    }

    private bool StopCore()
    {
        AirDropDiscoveryService? discovery;
        AirDropTransferServer? server;
        lock (_lifecycleLock)
        {
            if (_server is null && _discovery is null) return false;
            discovery = _discovery;
            server = _server;
            _discovery = null;
            _server = null;
            _client = null;
        }

        _wifiDirect.Stop();
        _webDrop.Stop();

        if (discovery is not null)
        {
            discovery.PeersChanged -= OnDiscoveryPeersChanged;
            discovery.Dispose();
        }
        if (server is not null)
        {
            server.OfferReceived -= OnServerOfferReceived;
            server.ProgressChanged -= OnServerProgressChanged;
            server.SessionCompleted -= OnServerSessionCompleted;
            server.ActiveTransfersChanged -= OnServerActiveTransfersChanged;
            server.Dispose();
        }

        NotifyTransferActivityChanged();
        PeersChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private AirDropLocalIdentity GetLocalIdentitySafe()
    {
        try
        {
            return LocalIdentityProvider?.Invoke() ?? new AirDropLocalIdentity();
        }
        catch
        {
            return new AirDropLocalIdentity();
        }
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        if (_disposed) return;
        if (!settings.AirDropEnabled && IsActive)
        {
            CancelAllTransfers();
            Deactivate();
            EnabledChanged?.Invoke(this, false);
        }
        else if (settings.AirDropEnabled && (_isUiOpen || IsExternallyHeld) && !IsActive)
        {
            Activate();
            EnabledChanged?.Invoke(this, true);
        }
        else if (settings.AirDropEnabled && IsActive)
        {
            NotifyLocalIdentityChanged();
            if (!IsExternallyHeld && !_isUiOpen)
                ScheduleIdleDeactivateIfEligible();
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (_disposed || _discovery is null) return;
        if (Interlocked.Exchange(ref _netRefreshScheduled, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(600).ConfigureAwait(false);
                _discovery?.RejoinAndAnnounce();
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _netRefreshScheduled, 0);
            }
        });
    }

    private void OnDiscoveryPeersChanged()
    {
        foreach (var peer in GetPeers())
            EnsurePeerAvatarFetched(peer);
        PeersChanged?.Invoke(this, EventArgs.Empty);
    }

    private void EnsurePeerAvatarFetched(AirDropPeerNode peer)
    {
        if (string.IsNullOrWhiteSpace(peer.PetHash)) return;
        string hash = peer.PetHash.Trim();
        if (_avatarCache.ContainsKey(hash)) return;
        if (!_pendingAvatarFetches.TryAdd(hash, 1)) return;

        var client = _client;
        if (client is null)
        {
            _pendingAvatarFetches.TryRemove(hash, out _);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                byte[]? bytes = await client.FetchPeerAvatarAsync(peer, hash, CancellationToken.None).ConfigureAwait(false);
                if (bytes is not null && bytes.Length > 0 && bytes.Length <= AirDropConstants.MaxAvatarPayloadBytes)
                {
                    CacheAvatar(hash, bytes);
                    PeerAvatarUpdated?.Invoke(this, hash);
                }
            }
            catch { }
            finally
            {
                _pendingAvatarFetches.TryRemove(hash, out _);
            }
        });
    }

    private void CacheAvatar(string hash, byte[] bytes)
    {
        if (_avatarCache.TryAdd(hash, bytes))
        {
            _avatarCacheOrder.Enqueue(hash);
            while (_avatarCache.Count > MaxAvatarCacheEntries && _avatarCacheOrder.TryDequeue(out var oldest))
                _avatarCache.TryRemove(oldest, out _);
        }
        else
        {
            _avatarCache[hash] = bytes;
        }
    }

    private void OnServerOfferReceived(AirDropIncomingOfferEventArgs args)
    {
        if (IsDeviceTrusted(args.Offer.SenderDeviceId))
        {
            args.Complete(AirDropOfferDecision.Accept(GetEffectiveSaveDirectory()));
            AutoAcceptedOffer?.Invoke(this, args.Offer);
            return;
        }
        IncomingOfferPromptRequired?.Invoke(this, args);
    }

    private void OnServerProgressChanged(AirDropTransferProgress progress) =>
        ProgressChanged?.Invoke(this, progress);

    private void OnWebDropTransferActivityChanged(bool _)
    {
        NotifyTransferActivityChanged();
        if (!HasActiveTransfer)
            ScheduleIdleDeactivateIfEligible();
    }

    private void OnWebDropFileReceived(string filePath, long size)
    {
        var result = new AirDropTransferResult
        {
            SessionId = "webdrop-" + Guid.NewGuid().ToString("N").Substring(0, 8),
            PeerInstanceId = "webdrop",
            PeerName = AppLocalization.T("Str_AirDrop_PhonePeerLabel"),
            IsSending = false,
            Success = true,
            SaveDirectory = Path.GetDirectoryName(filePath),
            FileCount = 1,
            TotalBytes = size,
            FilePaths = new List<string> { filePath }
        };
        OnServerSessionCompleted(result);
    }

    private void OnWebDropFileDownloaded(string filePath, long size)
    {
        var result = new AirDropTransferResult
        {
            SessionId = "webdrop-dl-" + Guid.NewGuid().ToString("N").Substring(0, 8),
            PeerInstanceId = "webdrop",
            PeerName = AppLocalization.T("Str_AirDrop_PhonePeerLabel"),
            IsSending = true,
            Success = true,
            SaveDirectory = Path.GetDirectoryName(filePath),
            FileCount = 1,
            TotalBytes = size,
            FilePaths = new List<string> { filePath }
        };
        OnServerSessionCompleted(result);
    }

    private void OnServerSessionCompleted(AirDropTransferResult result)
    {
        string summary = result.IsClipboard
            ? AppLocalization.T("Str_AirDrop_ClipboardItem")
            : AppLocalization.F("Str_AirDrop_FilesCountFmt", Math.Max(1, result.FileCount), ClipContentHelper.FormatBytes(result.TotalBytes));
        RecordHistory(new AirDropHistoryEntry
        {
            IsSending = result.IsSending,
            PeerName = result.PeerName ?? string.Empty,
            Summary = summary,
            StatusText = result.Success
                ? AppLocalization.T("Str_AirDrop_StatusDone")
                : (result.Canceled ? AppLocalization.T("Str_AirDrop_StatusCanceled") : (result.Error ?? AppLocalization.T("Str_AirDrop_StatusFailed"))),
            SpeedText = result.AverageSpeed > 1 ? $"{ClipContentHelper.FormatBytes((long)result.AverageSpeed)}/s" : string.Empty,
            TimeText = DateTime.Now.ToString("HH:mm"),
            LocalPath = result.FilePaths.FirstOrDefault() ?? result.SaveDirectory,
            ClipboardText = result.ClipboardText,
            Success = result.Success,
            IsClipboard = result.IsClipboard
        });
        SessionCompleted?.Invoke(this, result);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _webDrop.TransferActivityChanged -= OnWebDropTransferActivityChanged;
        _webDrop.FileReceived -= OnWebDropFileReceived;
        _webDrop.FileDownloaded -= OnWebDropFileDownloaded;
        CancelIdleTimer();
        CancelAllTransfers();
        StopCore();
        _transferCancelCts.Dispose();
        _wifiDirect.Dispose();
        _webDrop.Dispose();
    }
}
