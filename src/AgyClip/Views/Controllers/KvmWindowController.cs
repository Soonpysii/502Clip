using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;
using AgyClip.Services.Kvm;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Presentation coordinator bridging CrossScreenKvmService with UI-thread physical cursor hiding,
/// first-time authorization dialogs, bidirectional clipboard sync, KeepAwake hold, and toast feedback.
/// </summary>
public sealed class KvmWindowController : IDisposable
{
    private readonly CrossScreenKvmService _kvmService;
    private readonly KeepAwakeService _keepAwakeService;
    private readonly ClipboardCoordinatorService _clipboardCoordinator;
    private readonly IAppSettingsStore _settingsStore;
    private readonly Func<string?, string?, (GripPetDefinition? BuiltInPet, BitmapSource? CustomAvatar)> _petResolver;
    private readonly Action<string> _showToast;
    private readonly Action<KvmStatusSnapshot> _onStatusChanged;
    private readonly Dispatcher _dispatcher;

    private readonly RemotePrivacyCursorHider _cursorHider = new();
    private readonly RemoteClipboardPeerTracker _peerTracker = new();
    private readonly DispatcherTimer _cursorEnsureTimer;
    private uint _lastObservedClipSeq;
    private string? _lastReceivedStagingDir;
    private bool _disposed;

    public KvmWindowController(
        CrossScreenKvmService kvmService,
        KeepAwakeService keepAwakeService,
        ClipboardCoordinatorService clipboardCoordinator,
        IAppSettingsStore settingsStore,
        Func<string?, string?, (GripPetDefinition? BuiltInPet, BitmapSource? CustomAvatar)> petResolver,
        Action<string> showToast,
        Action<KvmStatusSnapshot> onStatusChanged,
        Dispatcher dispatcher)
    {
        _kvmService = kvmService;
        _keepAwakeService = keepAwakeService;
        _clipboardCoordinator = clipboardCoordinator;
        _settingsStore = settingsStore;
        _petResolver = petResolver;
        _showToast = showToast;
        _onStatusChanged = onStatusChanged;
        _dispatcher = dispatcher;

        _cursorEnsureTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };
        _cursorEnsureTimer.Tick += (_, _) =>
        {
            if (_kvmService.Role == KvmRole.Master && _kvmService.State == KvmConnectionState.ControllingPeer)
                _cursorHider.EnsureHidden();
            else
                RestoreCursor();
        };

        _kvmService.IncomingAuthPromptRequired += OnIncomingAuthPromptRequired;
        _kvmService.StateChanged += OnStateChanged;
        _kvmService.EdgeCrossedToPeer += OnEdgeCrossedToPeer;
        _kvmService.ReturnedFromPeer += OnReturnedFromPeer;
        _kvmService.PeerDisconnectedWhileControlling += OnPeerDisconnectedWhileControlling;
        _kvmService.EmergencyEscaped += OnEmergencyEscaped;
        _kvmService.ClipboardReceived += OnClipboardReceived;
        _kvmService.ClipboardFilesReceived += OnClipboardFilesReceived;
        _clipboardCoordinator.SystemClipboardChanged += OnSystemClipboardChanged;

        _onStatusChanged(_kvmService.GetStatusSnapshot());
    }

    public KvmStatusSnapshot CurrentStatus => _kvmService.GetStatusSnapshot();

    public async Task ConnectToPeerAsync(AirDropPeerNode peer, KvmScreenEdge edge)
    {
        if (_disposed || peer is null) return;
        _showToast(AppLocalization.F("Str_Kvm_ConnectingFmt", peer.DeviceName));
        var res = await _kvmService.ConnectToPeerAsync(peer, edge, CancellationToken.None).ConfigureAwait(false);
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (res.Success)
                _showToast(AppLocalization.F("Str_Kvm_ConnectedFmt", peer.DeviceName));
            else
                _showToast(res.ErrorCode switch
                {
                    "Rejected" => AppLocalization.T("Str_Kvm_ErrRejected"),
                    "Busy" => AppLocalization.T("Str_Kvm_ErrBusy"),
                    "Timeout" => AppLocalization.T("Str_Kvm_ErrTimeout"),
                    "SelfConnect" => AppLocalization.T("Str_Remote_ErrSelfConnect"),
                    _ => AppLocalization.T("Str_Kvm_ErrFailed")
                });
        });
    }

    public void SetPeerEdge(KvmScreenEdge edge) => _kvmService.SetPeerEdge(edge);
    public void Disconnect() => _kvmService.Disconnect(disableAutoReconnect: true);
    public bool IsDeviceAuthorized(string? deviceId) => _kvmService.IsDeviceAuthorized(deviceId);

    public void RevokeDevice(string? deviceId, string? deviceName)
    {
        if (_kvmService.RevokeDevice(deviceId))
            _showToast(AppLocalization.F("Str_Kvm_ToastRevokedFmt", string.IsNullOrWhiteSpace(deviceName) ? (deviceId ?? "PC") : deviceName!));
    }

    private void OnIncomingAuthPromptRequired(object? sender, KvmIncomingAuthEventArgs args) =>
        _dispatcher.BeginInvoke(() =>
        {
            var (pet, avatar) = _petResolver(args.Request.RequesterPetId, args.Request.RequesterPetHash);
            var dlg = new RemoteDesktopIncomingWindow(args, pet, avatar);
            dlg.Show();
            dlg.Activate();
        });

    private void OnStateChanged(object? sender, KvmStatusSnapshot snap) =>
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            if (_kvmService.Role == KvmRole.Master && _kvmService.State == KvmConnectionState.ControllingPeer)
            {
                _cursorHider.Hide();
                if (!_cursorEnsureTimer.IsEnabled)
                    _cursorEnsureTimer.Start();
            }
            else
            {
                RestoreCursor();
            }

            if (snap.State == KvmConnectionState.Disconnected)
                _peerTracker.RemoveSession(snap.PeerDeviceId);

            _keepAwakeService.SetTransferHold(snap.State is KvmConnectionState.ControllingPeer or KvmConnectionState.ControlledByPeer);
            _onStatusChanged(snap);
        });

    private void OnEdgeCrossedToPeer(object? sender, string peerName)
    {
        if (!_settingsStore.Current.KvmClipboardSync) return;
        _ = SyncLocalClipboardAsync(forceSendOnCross: true);
    }

    private void OnReturnedFromPeer(object? sender, string peerName) =>
        _dispatcher.BeginInvoke(() => _showToast(AppLocalization.T("Str_Kvm_ToastReturned")));

    private void OnPeerDisconnectedWhileControlling(object? sender, string peerName) =>
        _dispatcher.BeginInvoke(() =>
        {
            RestoreCursor();
            _showToast(AppLocalization.T("Str_Kvm_ToastPeerDisconnected"));
        });

    private void OnEmergencyEscaped(object? sender, EventArgs e) =>
        _dispatcher.BeginInvoke(() =>
        {
            RestoreCursor();
            _showToast(AppLocalization.T("Str_Kvm_ToastEscaped"));
        });

    private void OnSystemClipboardChanged(object? sender, EventArgs e)
    {
        if (_disposed || !_kvmService.IsConnected || !_settingsStore.Current.KvmClipboardSync)
            return;
        _ = SyncLocalClipboardAsync(forceSendOnCross: false);
    }

    private async Task SyncLocalClipboardAsync(bool forceSendOnCross)
    {
        string? peerId = _kvmService.ActivePeerDeviceId;
        if (string.IsNullOrEmpty(peerId) || _disposed || !_kvmService.IsConnected)
            return;

        var (snapshot, privacyExcluded) = await RemoteClipboardSyncHelper.TryReadSnapshotAsync(_dispatcher).ConfigureAwait(false);
        if (privacyExcluded || snapshot is null || _disposed || !_kvmService.IsConnected)
            return;

        uint seq = Win32Clipboard.GetClipboardSequenceNumber();
        string hash = RemoteClipboardSyncHelper.ComputeSnapshotHash(snapshot.Value);
        if (string.IsNullOrEmpty(hash)) return;

        if (!forceSendOnCross && seq == _lastObservedClipSeq)
            return;
        _lastObservedClipSeq = seq;

        if (snapshot.Value.FilePaths is { Count: > 0 } paths)
        {
            if (!string.IsNullOrEmpty(_lastReceivedStagingDir) &&
                _peerTracker.IsLastAppliedRemoteSequence(seq) &&
                paths.Any(p => p.StartsWith(_lastReceivedStagingDir!, StringComparison.OrdinalIgnoreCase)))
                return;

            if (_peerTracker.ShouldSend(peerId, hash, seq))
            {
                _peerTracker.MarkSent(peerId, hash);
                _kvmService.SendClipboardFiles(paths);
            }
            return;
        }

        if (!_peerTracker.ShouldSend(peerId, hash, seq))
            return;

        _peerTracker.MarkSent(peerId, hash);
        _kvmService.SendClipboard(new RemoteClipboardPayload
        {
            OriginNonce = Guid.NewGuid().ToString("N").Substring(0, 8),
            PlainText = snapshot.Value.Text,
            ImagePngBase64 = snapshot.Value.ImageB64
        });
    }

    private void OnClipboardReceived(object? sender, RemoteClipboardPayload payload)
    {
        if (_disposed || !_settingsStore.Current.KvmClipboardSync) return;
        string? peerId = _kvmService.ActivePeerDeviceId;
        string hash = RemoteClipboardSyncHelper.ComputeClipHash(payload.PlainText, payload.ImagePngBase64);

        _ = RemoteClipboardSyncHelper.TryWriteWithRetryAsync(
            _dispatcher,
            _clipboardCoordinator,
            () =>
            {
                RemoteClipboardSyncHelper.WritePayloadOnUiThread(payload);
                _clipboardCoordinator.MarkRemoteWriteSequence();
                _clipboardCoordinator.MarkSelfWriteSequence();
                uint newSeq = Win32Clipboard.GetClipboardSequenceNumber();
                _lastObservedClipSeq = newSeq;
                _peerTracker.MarkAppliedFromPeer(peerId, hash, newSeq);
            },
            "KvmWindowController.ApplyClipboard");
    }

    private void OnClipboardFilesReceived(object? sender, RemoteClipboardFilesReadyEventArgs args)
    {
        if (_disposed || !_settingsStore.Current.KvmClipboardSync || args.LocalPaths.Count == 0) return;
        var existing = args.LocalPaths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        if (existing.Count == 0) return;

        string? peerId = _kvmService.ActivePeerDeviceId;
        string hash = RemoteClipboardSyncHelper.ComputeFileListHash(existing);
        _lastReceivedStagingDir = args.StagingDirectory;

        _ = RemoteClipboardSyncHelper.TryWriteWithRetryAsync(
            _dispatcher,
            _clipboardCoordinator,
            () =>
            {
                int count = RemoteClipboardSyncHelper.WriteFilesOnUiThread(existing);
                _clipboardCoordinator.MarkRemoteWriteSequence();
                _clipboardCoordinator.MarkSelfWriteSequence();
                uint newSeq = Win32Clipboard.GetClipboardSequenceNumber();
                _lastObservedClipSeq = newSeq;
                _peerTracker.MarkAppliedFromPeer(peerId, hash, newSeq);
                _showToast(AppLocalization.F("Str_Remote_ToastFilesSyncedFmt", count));
            },
            "KvmWindowController.ApplyClipboardFiles");
    }

    private void RestoreCursor()
    {
        _cursorEnsureTimer.Stop();
        try { _cursorHider.Restore(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RestoreCursor();
        _cursorHider.Dispose();
        _kvmService.IncomingAuthPromptRequired -= OnIncomingAuthPromptRequired;
        _kvmService.StateChanged -= OnStateChanged;
        _kvmService.EdgeCrossedToPeer -= OnEdgeCrossedToPeer;
        _kvmService.ReturnedFromPeer -= OnReturnedFromPeer;
        _kvmService.PeerDisconnectedWhileControlling -= OnPeerDisconnectedWhileControlling;
        _kvmService.EmergencyEscaped -= OnEmergencyEscaped;
        _kvmService.ClipboardReceived -= OnClipboardReceived;
        _kvmService.ClipboardFilesReceived -= OnClipboardFilesReceived;
        _clipboardCoordinator.SystemClipboardChanged -= OnSystemClipboardChanged;
        _peerTracker.Clear();
    }
}
