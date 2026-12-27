using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Services.RemoteDesktop;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Tracks which clipboard content hash each remote session currently holds so echo loops are eliminated
/// without blocking intentional repeat copies or wiping pre-existing clipboards on connect.
/// </summary>
public sealed class RemoteClipboardPeerTracker
{
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _peerHoldsHash = new(StringComparer.OrdinalIgnoreCase);
    private uint _lastRemoteAppliedSeq;
    private string? _lastRemoteAppliedHash;

    public bool PeerHolds(string? sessionKey, string? hash)
    {
        if (string.IsNullOrEmpty(sessionKey) || string.IsNullOrEmpty(hash)) return false;
        lock (_lock)
        {
            return _peerHoldsHash.TryGetValue(sessionKey!, out var held) &&
                   string.Equals(held, hash, StringComparison.Ordinal);
        }
    }

    public bool ShouldSend(string? sessionKey, string? hash, uint currentSeq)
    {
        if (string.IsNullOrEmpty(sessionKey) || string.IsNullOrEmpty(hash)) return false;
        lock (_lock)
        {
            if (currentSeq != 0 && currentSeq == _lastRemoteAppliedSeq &&
                string.Equals(hash, _lastRemoteAppliedHash, StringComparison.Ordinal))
            {
                return false;
            }
            if (_peerHoldsHash.TryGetValue(sessionKey!, out var held) &&
                string.Equals(held, hash, StringComparison.Ordinal))
            {
                return false;
            }
            return true;
        }
    }

    public void MarkSent(string? sessionKey, string? hash)
    {
        if (string.IsNullOrEmpty(sessionKey) || string.IsNullOrEmpty(hash)) return;
        lock (_lock)
        {
            _peerHoldsHash[sessionKey!] = hash!;
        }
    }

    public void MarkAppliedFromPeer(string? sourceSessionKey, string? hash, uint appliedSeq)
    {
        if (string.IsNullOrEmpty(hash)) return;
        lock (_lock)
        {
            _lastRemoteAppliedSeq = appliedSeq;
            _lastRemoteAppliedHash = hash;
            if (!string.IsNullOrEmpty(sourceSessionKey))
                _peerHoldsHash[sourceSessionKey!] = hash!;
        }
    }

    public bool IsLastAppliedRemoteSequence(uint seq)
    {
        lock (_lock)
        {
            return seq != 0 && seq == _lastRemoteAppliedSeq;
        }
    }

    public void RemoveSession(string? sessionKey)
    {
        if (string.IsNullOrEmpty(sessionKey)) return;
        lock (_lock)
        {
            _peerHoldsHash.Remove(sessionKey!);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _peerHoldsHash.Clear();
            _lastRemoteAppliedSeq = 0;
            _lastRemoteAppliedHash = null;
        }
    }
}

/// <summary>
/// Presentation coordinator bridging RemoteDesktopService with Host auth popups, Host status banner,
/// Viewer windows, KeepAwake hold, elevated restart helper, and OpenUU-grade bidirectional clipboard sync.
/// </summary>
public sealed class RemoteDesktopWindowController : IDisposable
{
    private const int MaxClipboardImageBytes = 10 * 1024 * 1024;
    private const int JpegReencodeThresholdBytes = 4 * 1024 * 1024;
    private const int ClipboardRetryAttempts = 15;
    private const int ClipboardRetryDelayMs = 25;

    private readonly RemoteDesktopService _remoteService;
    private readonly AirDropService _airDropService;
    private readonly KeepAwakeService _keepAwakeService;
    private readonly ClipboardCoordinatorService _clipboardCoordinator;
    private readonly IAppSettingsStore _settingsStore;
    private readonly Func<string?, string?, (GripPetDefinition? BuiltInPet, System.Windows.Media.Imaging.BitmapSource? CustomAvatar)> _petResolver;
    private readonly Action<string> _showToast;
    private readonly Dispatcher _dispatcher;

    private readonly Dictionary<string, RemoteDesktopViewerWindow> _viewerWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RemoteDesktopClientSession> _viewerSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly RemoteClipboardPeerTracker _peerTracker = new();
    private readonly DispatcherTimer _clipboardDebounceTimer;
    private readonly DispatcherTimer _clipboardPollTimer;
    private uint _lastObservedClipSeq;
    private uint _cachedClipSeq;
    private ClipboardSnapshot? _cachedClipSnapshot;
    private string? _cachedClipHash;
    private string? _activeHostSessionKey;
    private RemoteDesktopHostBannerWindow? _hostBanner;
    private string? _lastReceivedStagingDir;
    private bool _disposed;

    public RemoteDesktopWindowController(
        RemoteDesktopService remoteService,
        AirDropService airDropService,
        KeepAwakeService keepAwakeService,
        ClipboardCoordinatorService clipboardCoordinator,
        IAppSettingsStore settingsStore,
        Func<string?, string?, (GripPetDefinition? BuiltInPet, System.Windows.Media.Imaging.BitmapSource? CustomAvatar)> petResolver,
        Action<string> showToast,
        Dispatcher dispatcher)
    {
        _remoteService = remoteService;
        _airDropService = airDropService;
        _keepAwakeService = keepAwakeService;
        _clipboardCoordinator = clipboardCoordinator;
        _settingsStore = settingsStore;
        _petResolver = petResolver;
        _showToast = showToast;
        _dispatcher = dispatcher;

        _clipboardDebounceTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(25)
        };
        _clipboardDebounceTimer.Tick += (_, _) =>
        {
            _clipboardDebounceTimer.Stop();
            _ = SyncCurrentLocalClipboardAsync();
        };

        // Fast low-cost sequence-number fallback active ONLY during an open remote session
        // so copies are never missed even when Windows drops WM_CLIPBOARDUPDATE or MainWindow is hidden.
        _clipboardPollTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _clipboardPollTimer.Tick += (_, _) =>
        {
            if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync) return;
            if (_remoteService.ActiveHostSessionInfo is null && _viewerSessions.Count == 0)
            {
                _clipboardPollTimer.Stop();
                return;
            }
            uint seq = Win32Clipboard.GetClipboardSequenceNumber();
            if (seq != 0 && seq != _lastObservedClipSeq)
            {
                _lastObservedClipSeq = seq;
                ScheduleClipboardSync();
            }
        };

        _remoteService.IncomingAuthPromptRequired += OnIncomingAuthPromptRequired;
        _remoteService.HostSessionStarted += OnHostSessionStarted;
        _remoteService.HostSessionUpdated += OnHostSessionUpdated;
        _remoteService.HostSessionEnded += OnHostSessionEnded;
        _remoteService.HostClipboardCommitReceived += OnHostClipboardCommitReceived;
        _remoteService.HostClipboardFilesCommitReceived += OnHostClipboardFilesCommitReceived;
        _remoteService.HostRemoteCopyShortcutInjected += OnHostRemoteCopyShortcutInjected;
        _remoteService.ActivityChanged += OnRemoteActivityChanged;
        _clipboardCoordinator.SystemClipboardChanged += OnSystemClipboardChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;
    }

    public bool IsDeviceAuthorized(string? deviceId) => _remoteService.IsDeviceAuthorized(deviceId);

    public void RevokeDevice(AirDropPeerNode peer)
    {
        if (_remoteService.RevokeDevice(peer.DeviceId))
            _showToast(AppLocalization.F("Str_Remote_ToastRevokedFmt", peer.DeviceName));
    }

    public async Task ConnectToPeerAsync(AirDropPeerNode peer, RemoteAccessPermission permission)
    {
        if (_disposed || peer is null) return;

        if (_viewerWindows.TryGetValue(peer.DeviceId, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        _showToast(AppLocalization.F("Str_Remote_WaitingAuthFmt", peer.DeviceName));

        // autoStart: false so RemoteDesktopViewerWindow attaches its DirectX HwndHost renderer BEFORE Frame-0 arrives!
        var result = await _remoteService.ConnectToPeerAsync(peer, permission, CancellationToken.None, autoStart: false).ConfigureAwait(false);

        await _dispatcher.InvokeAsync(() =>
        {
            if (!result.Success || result.Session is null)
            {
                string msg = result.ErrorCode switch
                {
                    "Busy" => AppLocalization.T("Str_Remote_ErrBusy"),
                    "MutualLoop" => AppLocalization.T("Str_Remote_ErrMutualLoop"),
                    "SelfConnect" => AppLocalization.T("Str_Remote_ErrSelfConnect"),
                    "Rejected" => AppLocalization.T("Str_Remote_ErrRejected"),
                    "Timeout" => AppLocalization.T("Str_Remote_ErrTimeout"),
                    _ => string.IsNullOrWhiteSpace(result.ErrorMessage)
                        ? AppLocalization.T("Str_Remote_ErrFailed")
                        : $"{AppLocalization.T("Str_Remote_ErrFailed")}: {result.ErrorMessage}"
                };
                _showToast(msg);
                return;
            }

            var session = result.Session;
            void HandleViewerClip(object? s, RemoteClipboardPayload payload) =>
                ApplyRemoteClipboardPayload(payload, session.SessionId, onCompleted: null);
            void HandleViewerFiles(object? s, RemoteClipboardFilesReadyEventArgs files) =>
                ApplyRemoteClipboardFiles(files, session.SessionId, onCompleted: null);

            session.ClipboardReceived += HandleViewerClip;
            session.ClipboardFilesReceived += HandleViewerFiles;

            var viewer = new RemoteDesktopViewerWindow(session, _airDropService, _settingsStore);
            _viewerWindows[peer.DeviceId] = viewer;
            _viewerSessions[peer.DeviceId] = session;

            viewer.ViewerActivatedForClipboardSync += (_, _) => FlushLocalClipboardIfChanged();
            viewer.BeforePasteShortcut += (_, _) => SyncLocalClipboardBeforePaste(session);
            viewer.Closed += (_, _) =>
            {
                session.ClipboardReceived -= HandleViewerClip;
                session.ClipboardFilesReceived -= HandleViewerFiles;
                _peerTracker.RemoveSession(session.SessionId);
                _viewerWindows.Remove(peer.DeviceId);
                _viewerSessions.Remove(peer.DeviceId);
                UpdateClipboardPollTimer();
            };
            viewer.Show();
            viewer.Activate();

            // Record baseline WITHOUT blasting old clipboard to peer (prevents mutual wipeout on connect).
            // Warm the local cache so pre-existing content pushes synchronously on the user's first Ctrl+V.
            _lastObservedClipSeq = Win32Clipboard.GetClipboardSequenceNumber();
            UpdateClipboardPollTimer();
            _ = WarmLocalClipboardCacheAsync();
        });
    }

    private void OnIncomingAuthPromptRequired(object? sender, RemoteIncomingAuthEventArgs args) =>
        _dispatcher.BeginInvoke(() =>
        {
            var (pet, avatar) = _petResolver(args.Request.ViewerPetId, args.Request.ViewerPetHash);
            var dlg = new RemoteDesktopIncomingWindow(args, pet, avatar);
            dlg.Show();
            dlg.Activate();
        });

    private void OnHostSessionStarted(object? sender, RemoteHostSessionInfo info) =>
        _dispatcher.BeginInvoke(() =>
        {
            CloseHostBanner();
            _activeHostSessionKey = "host:" + info.SessionId;
            _hostBanner = new RemoteDesktopHostBannerWindow(
                info,
                onDisconnect: () => _remoteService.DisconnectActiveHostSession("HostEnded"),
                onRestartElevated: RestartElevated);
            _hostBanner.Show();

            // Record baseline WITHOUT overwriting the viewer's clipboard on connect!
            _lastObservedClipSeq = Win32Clipboard.GetClipboardSequenceNumber();
            UpdateClipboardPollTimer();
            _ = WarmLocalClipboardCacheAsync();
        });

    private void OnHostSessionUpdated(object? sender, RemoteHostSessionInfo info) =>
        _dispatcher.BeginInvoke(() => _hostBanner?.UpdateSessionInfo(info));

    private void OnHostSessionEnded(object? sender, string reason) =>
        _dispatcher.BeginInvoke(() =>
        {
            _peerTracker.RemoveSession(_activeHostSessionKey);
            _activeHostSessionKey = null;
            CloseHostBanner();
            UpdateClipboardPollTimer();
            if (!string.Equals(reason, "Disposed", StringComparison.OrdinalIgnoreCase))
                _showToast(AppLocalization.T("Str_Remote_ToastDisconnected"));
        });

    private void OnSettingsChanged(object? sender, AppSettings settings) =>
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _lastObservedClipSeq = Win32Clipboard.GetClipboardSequenceNumber();
            UpdateClipboardPollTimer();
        });

    private void UpdateClipboardPollTimer()
    {
        if (_disposed) return;
        bool active = _remoteService.ActiveHostSessionInfo is not null || _viewerSessions.Count > 0;
        if (active && _settingsStore.Current.RemoteDesktopClipboardSync)
        {
            if (!_clipboardPollTimer.IsEnabled)
                _clipboardPollTimer.Start();
        }
        else if (_clipboardPollTimer.IsEnabled)
        {
            _clipboardPollTimer.Stop();
        }
    }

    public void FlushLocalClipboardIfChanged()
    {
        if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync) return;
        if (_remoteService.ActiveHostSessionInfo is null && _viewerSessions.Count == 0) return;

        uint seq = Win32Clipboard.GetClipboardSequenceNumber();
        if (seq != 0 && seq != _lastObservedClipSeq)
        {
            _lastObservedClipSeq = seq;
            _clipboardDebounceTimer.Stop();
            _ = SyncCurrentLocalClipboardAsync();
        }
    }

    private void SyncLocalClipboardBeforePaste(RemoteDesktopClientSession session)
    {
        if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync) return;
        if (session.GrantedPermission != RemoteAccessPermission.Control) return;

        uint seq = Win32Clipboard.GetClipboardSequenceNumber();
        if (seq != 0 && seq == _cachedClipSeq && _cachedClipSnapshot is { } cached && !string.IsNullOrEmpty(_cachedClipHash))
        {
            if (_peerTracker.PeerHolds(session.SessionId, _cachedClipHash!))
                return;
            if (IsReceivedStagingEcho(cached, seq))
                return;

            SendSnapshotToViewerSession(session, cached, prioritizeForPaste: true);
            _peerTracker.MarkSent(session.SessionId, _cachedClipHash!);
            return;
        }

        _clipboardDebounceTimer.Stop();
        var (snapshot, privacyExcluded) = TryReadClipboardSnapshotSync(maxAttempts: 3, retryDelayMs: 6);
        if (privacyExcluded || snapshot is null) return;

        uint readSeq = Win32Clipboard.GetClipboardSequenceNumber();
        string hash = ComputeSnapshotHash(snapshot.Value);
        if (string.IsNullOrEmpty(hash)) return;

        _lastObservedClipSeq = readSeq;
        _cachedClipSeq = readSeq;
        _cachedClipSnapshot = snapshot.Value;
        _cachedClipHash = hash;

        if (!_peerTracker.ShouldSend(session.SessionId, hash, readSeq) || IsReceivedStagingEcho(snapshot.Value, readSeq))
            return;

        SendSnapshotToViewerSession(session, snapshot.Value, prioritizeForPaste: true);
        _peerTracker.MarkSent(session.SessionId, hash);
    }

    private void OnHostRemoteCopyShortcutInjected(object? sender, EventArgs e)
    {
        if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync) return;
        if (_activeHostSessionKey is null) return;

        SchedulePostCopyProbe(25);
        SchedulePostCopyProbe(90);
        SchedulePostCopyProbe(220);
    }

    private void SchedulePostCopyProbe(int delayMs)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync) return;
                await _dispatcher.InvokeAsync(() =>
                {
                    if (_disposed || _activeHostSessionKey is null) return;
                    uint seq = Win32Clipboard.GetClipboardSequenceNumber();
                    if (seq != 0 && seq != _lastObservedClipSeq)
                    {
                        _lastObservedClipSeq = seq;
                        _clipboardDebounceTimer.Stop();
                        _ = SyncCurrentLocalClipboardAsync();
                    }
                });
            }
            catch { }
        });
    }

    private void OnRemoteActivityChanged(object? sender, bool active) =>
        _keepAwakeService.SetTransferHold(active || _airDropService.HasActiveTransfer);

    private void OnSystemClipboardChanged(object? sender, EventArgs e) => ScheduleClipboardSync();

    private void ScheduleClipboardSync()
    {
        if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync) return;
        if (_remoteService.ActiveHostSessionInfo is null && _viewerSessions.Count == 0) return;

        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _clipboardDebounceTimer.Stop();
            _clipboardDebounceTimer.Start();
        });
    }

    private async Task WarmLocalClipboardCacheAsync()
    {
        if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync) return;
        var (snapshot, privacyExcluded) = await TryReadClipboardSnapshotAsync();
        if (privacyExcluded || snapshot is null || _disposed) return;

        uint seq = Win32Clipboard.GetClipboardSequenceNumber();
        string hash = ComputeSnapshotHash(snapshot.Value);
        if (string.IsNullOrEmpty(hash)) return;

        _cachedClipSeq = seq;
        _cachedClipSnapshot = snapshot.Value;
        _cachedClipHash = hash;
        _lastObservedClipSeq = seq;
    }

    private async Task SyncCurrentLocalClipboardAsync()
    {
        if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync) return;
        if (_remoteService.ActiveHostSessionInfo is null && _viewerSessions.Count == 0) return;

        var (snapshot, privacyExcluded) = await TryReadClipboardSnapshotAsync();
        if (privacyExcluded || snapshot is null || _disposed) return;

        uint seq = Win32Clipboard.GetClipboardSequenceNumber();
        string hash = ComputeSnapshotHash(snapshot.Value);
        if (string.IsNullOrEmpty(hash)) return;

        _lastObservedClipSeq = seq;
        _cachedClipSeq = seq;
        _cachedClipSnapshot = snapshot.Value;
        _cachedClipHash = hash;

        if (IsReceivedStagingEcho(snapshot.Value, seq))
            return;

        if (snapshot.Value.FilePaths is { Count: > 0 } paths)
        {
            if (_activeHostSessionKey is not null &&
                _remoteService.ActiveHostSessionInfo is not null &&
                _peerTracker.ShouldSend(_activeHostSessionKey, hash, seq))
            {
                _peerTracker.MarkSent(_activeHostSessionKey, hash);
                _remoteService.SendClipboardFilesToActiveHostViewer(paths, HandleFileHint);
            }

            foreach (var kv in _viewerSessions.ToList())
            {
                if (_viewerWindows.TryGetValue(kv.Key, out var win) &&
                    win.IsClipboardSyncEnabled &&
                    _peerTracker.ShouldSend(kv.Value.SessionId, hash, seq))
                {
                    _peerTracker.MarkSent(kv.Value.SessionId, hash);
                    kv.Value.SendClipboardFiles(paths, HandleFileHint);
                }
            }
            return;
        }

        string? text = snapshot.Value.Text;
        string? imageB64 = snapshot.Value.ImageB64;
        if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(imageB64))
            return;

        var payload = new RemoteClipboardPayload
        {
            OriginNonce = Guid.NewGuid().ToString("N").Substring(0, 8),
            PlainText = text,
            ImagePngBase64 = imageB64
        };

        if (_activeHostSessionKey is not null &&
            _remoteService.ActiveHostSessionInfo is not null &&
            _peerTracker.ShouldSend(_activeHostSessionKey, hash, seq))
        {
            _peerTracker.MarkSent(_activeHostSessionKey, hash);
            _remoteService.SendClipboardToActiveHostViewer(payload);
        }

        foreach (var kv in _viewerSessions.ToList())
        {
            if (_viewerWindows.TryGetValue(kv.Key, out var win) &&
                win.IsClipboardSyncEnabled &&
                _peerTracker.ShouldSend(kv.Value.SessionId, hash, seq))
            {
                _peerTracker.MarkSent(kv.Value.SessionId, hash);
                kv.Value.SendClipboard(payload);
            }
        }
    }

    private void SendSnapshotToViewerSession(RemoteDesktopClientSession session, ClipboardSnapshot snapshot, bool prioritizeForPaste)
    {
        if (snapshot.FilePaths is { Count: > 0 } paths)
        {
            session.SendClipboardFiles(paths, HandleFileHint, prioritizeForPaste);
            return;
        }

        if (string.IsNullOrEmpty(snapshot.Text) && string.IsNullOrEmpty(snapshot.ImageB64))
            return;

        var payload = new RemoteClipboardPayload
        {
            OriginNonce = Guid.NewGuid().ToString("N").Substring(0, 8),
            PlainText = snapshot.Text,
            ImagePngBase64 = snapshot.ImageB64
        };
        session.SendClipboard(payload);
    }

    private void HandleFileHint(string hint)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (string.Equals(hint, "TooLarge", StringComparison.Ordinal))
                _showToast(AppLocalization.T("Str_Remote_ToastFilesTooLarge"));
            else if (hint.StartsWith("Syncing:", StringComparison.Ordinal) &&
                     int.TryParse(hint.Substring("Syncing:".Length), out int cnt))
                _showToast(AppLocalization.F("Str_Remote_ToastFilesSyncingFmt", cnt));
        });
    }

    private bool IsReceivedStagingEcho(ClipboardSnapshot snapshot, uint seq)
    {
        if (snapshot.FilePaths is not { Count: > 0 } paths) return false;
        if (string.IsNullOrEmpty(_lastReceivedStagingDir)) return false;
        if (!_peerTracker.IsLastAppliedRemoteSequence(seq)) return false;
        return paths.Any(p => p.StartsWith(_lastReceivedStagingDir!, StringComparison.OrdinalIgnoreCase));
    }

    private readonly struct ClipboardSnapshot
    {
        public readonly List<string>? FilePaths;
        public readonly string? Text;
        public readonly string? ImageB64;

        public ClipboardSnapshot(List<string>? files, string? text, string? imageB64)
        {
            FilePaths = files;
            Text = text;
            ImageB64 = imageB64;
        }
    }

    private (ClipboardSnapshot? Snapshot, bool PrivacyExcluded) TryReadClipboardSnapshotSync(int maxAttempts, int retryDelayMs)
    {
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            var (snapshot, privacyExcluded, shouldRetry) = TryReadClipboardSnapshotOnUiThread();
            if (privacyExcluded) return (null, true);
            if (snapshot is not null) return (snapshot, false);
            if (!shouldRetry || attempt + 1 >= maxAttempts) return (null, false);
            Thread.Sleep(retryDelayMs);
        }
        return (null, false);
    }

    private async Task<(ClipboardSnapshot? Snapshot, bool PrivacyExcluded)> TryReadClipboardSnapshotAsync()
    {
        for (int attempt = 0; attempt < ClipboardRetryAttempts; attempt++)
        {
            ClipboardSnapshot? result = null;
            bool privacyExcluded = false;
            bool retry = false;

            await _dispatcher.InvokeAsync(() =>
            {
                (result, privacyExcluded, retry) = TryReadClipboardSnapshotOnUiThread();
            });

            if (privacyExcluded) return (null, true);
            if (result is not null) return (result, false);
            if (!retry && attempt >= 2) return (null, false);
            await Task.Delay(ClipboardRetryDelayMs).ConfigureAwait(false);
        }
        return (null, false);
    }

    private static (ClipboardSnapshot? Snapshot, bool PrivacyExcluded, bool Retry) TryReadClipboardSnapshotOnUiThread()
    {
        try
        {
            if (System.Windows.Forms.Clipboard.ContainsData("ExcludeClipboardContentFromMonitorProcessing") ||
                System.Windows.Forms.Clipboard.ContainsData("Clipboard Viewer Ignore"))
            {
                return (null, true, false);
            }

            if (System.Windows.Forms.Clipboard.ContainsFileDropList())
            {
                var dropList = System.Windows.Forms.Clipboard.GetFileDropList();
                var paths = new List<string>();
                if (dropList is not null)
                {
                    foreach (string? p in dropList)
                    {
                        if (!string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                            paths.Add(p!);
                    }
                }
                if (paths.Count > 0)
                    return (new ClipboardSnapshot(paths, null, null), false, false);
            }

            if (System.Windows.Forms.Clipboard.ContainsText(System.Windows.Forms.TextDataFormat.UnicodeText))
            {
                string text = System.Windows.Forms.Clipboard.GetText(System.Windows.Forms.TextDataFormat.UnicodeText);
                if (!string.IsNullOrEmpty(text))
                    return (new ClipboardSnapshot(null, text, null), false, false);
            }
            else if (System.Windows.Forms.Clipboard.ContainsText())
            {
                string text = System.Windows.Forms.Clipboard.GetText();
                if (!string.IsNullOrEmpty(text))
                    return (new ClipboardSnapshot(null, text, null), false, false);
            }

            string? win32Text = Win32Clipboard.TryReadUnicodeText(IntPtr.Zero);
            if (!string.IsNullOrEmpty(win32Text))
                return (new ClipboardSnapshot(null, win32Text, null), false, false);

            byte[]? imageBytes = TryReadClipboardImageBytes();
            if (imageBytes is { Length: > 0 } && imageBytes.Length <= MaxClipboardImageBytes)
                return (new ClipboardSnapshot(null, null, Convert.ToBase64String(imageBytes)), false, false);

            return (null, false, false);
        }
        catch (COMException)
        {
            return (null, false, true);
        }
        catch (ExternalException)
        {
            return (null, false, true);
        }
        catch
        {
            return (null, false, false);
        }
    }

    private static byte[]? TryReadClipboardImageBytes()
    {
        byte[]? pngBytes = TryGetRawPngBytes();
        if (pngBytes is { Length: > 0 })
        {
            if (pngBytes.Length <= JpegReencodeThresholdBytes)
                return pngBytes;

            using var ms = new MemoryStream(pngBytes);
            using var img = Image.FromStream(ms);
            byte[]? jpeg = TryEncodeJpeg(img, 90L);
            return jpeg is { Length: > 0 } && jpeg.Length < pngBytes.Length ? jpeg : pngBytes;
        }

        if (!System.Windows.Forms.Clipboard.ContainsImage())
            return null;

        using var clipImg = System.Windows.Forms.Clipboard.GetImage();
        if (clipImg is null) return null;

        using var pngStream = new MemoryStream();
        clipImg.Save(pngStream, ImageFormat.Png);
        byte[] encodedPng = pngStream.ToArray();
        if (encodedPng.Length <= JpegReencodeThresholdBytes)
            return encodedPng;

        byte[]? encodedJpeg = TryEncodeJpeg(clipImg, 90L);
        return encodedJpeg is { Length: > 0 } && encodedJpeg.Length < encodedPng.Length ? encodedJpeg : encodedPng;
    }

    private static byte[]? TryGetRawPngBytes()
    {
        try
        {
            var dataObj = System.Windows.Forms.Clipboard.GetDataObject();
            if (dataObj is null || !dataObj.GetDataPresent("PNG", autoConvert: false))
                return null;

            object? raw = dataObj.GetData("PNG", autoConvert: false);
            if (raw is byte[] bytes && bytes.Length > 0)
                return bytes;

            if (raw is MemoryStream ms)
            {
                if (ms.CanSeek) ms.Position = 0;
                return ms.ToArray();
            }

            if (raw is Stream stream)
            {
                if (stream.CanSeek) stream.Position = 0;
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                return copy.ToArray();
            }
        }
        catch { }
        return null;
    }

    private static byte[]? TryEncodeJpeg(Image image, long quality)
    {
        try
        {
            var codec = ImageCodecInfo.GetImageEncoders()
                .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            if (codec is null) return null;

            using var encParams = new EncoderParameters(1);
            encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            using var ms = new MemoryStream();
            image.Save(ms, codec, encParams);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPngBytes(byte[] bytes) =>
        bytes.Length >= 8 &&
        bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;

    private void OnHostClipboardCommitReceived(object? sender, RemoteClipboardReceivedEventArgs e)
    {
        ApplyRemoteClipboardPayload(e.Payload, _activeHostSessionKey, e.CommitToken.Complete);
    }

    private void OnHostClipboardFilesCommitReceived(object? sender, RemoteClipboardFilesCommitEventArgs e)
    {
        ApplyRemoteClipboardFiles(e.Files, _activeHostSessionKey, e.CommitToken.Complete);
    }

    private void ApplyRemoteClipboardPayload(RemoteClipboardPayload payload, string? sourceSessionKey, Action? onCompleted)
    {
        if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync ||
            (string.IsNullOrEmpty(payload.PlainText) && string.IsNullOrEmpty(payload.ImagePngBase64)))
        {
            onCompleted?.Invoke();
            return;
        }

        string hash = ComputeClipHash(payload.PlainText, payload.ImagePngBase64);
        var snapshot = new ClipboardSnapshot(null, payload.PlainText, payload.ImagePngBase64);

        _ = TryWriteClipboardWithRetryAsync(() =>
        {
            if (!string.IsNullOrEmpty(payload.PlainText))
            {
                try
                {
                    System.Windows.Forms.Clipboard.SetText(payload.PlainText!, System.Windows.Forms.TextDataFormat.UnicodeText);
                }
                catch
                {
                    if (!Win32Clipboard.WriteUnicodeText(IntPtr.Zero, payload.PlainText!))
                        throw;
                }
            }
            else if (!string.IsNullOrEmpty(payload.ImagePngBase64))
            {
                byte[] bytes = Convert.FromBase64String(payload.ImagePngBase64!);
                if (IsPngBytes(bytes))
                {
                    bool wroteWin32 = Win32Clipboard.WriteFormatsToClipboard(IntPtr.Zero, new[]
                    {
                        new ClipFormatData
                        {
                            FormatName = "PNG",
                            IsCustom = true,
                            RawData = bytes
                        }
                    });

                    if (!wroteWin32)
                    {
                        using var imgStream = new MemoryStream(bytes);
                        using var img = Image.FromStream(imgStream);
                        using var bmp = new Bitmap(img);
                        using var pngStream = new MemoryStream(bytes);
                        var dataObj = new System.Windows.Forms.DataObject();
                        dataObj.SetImage(bmp);
                        dataObj.SetData("PNG", false, pngStream);
                        System.Windows.Forms.Clipboard.SetDataObject(dataObj, true);
                    }
                }
                else
                {
                    using var ms = new MemoryStream(bytes);
                    using var img = Image.FromStream(ms);
                    using var bmp = new Bitmap(img);
                    System.Windows.Forms.Clipboard.SetImage(bmp);
                }
            }

            _clipboardCoordinator.MarkRemoteWriteSequence();
            _clipboardCoordinator.MarkSelfWriteSequence();
            uint newSeq = Win32Clipboard.GetClipboardSequenceNumber();
            _lastObservedClipSeq = newSeq;
            _cachedClipSeq = newSeq;
            _cachedClipSnapshot = snapshot;
            _cachedClipHash = hash;
            _peerTracker.MarkAppliedFromPeer(sourceSessionKey, hash, newSeq);
        }, "ApplyClipboard", onCompleted);
    }

    private void ApplyRemoteClipboardFiles(RemoteClipboardFilesReadyEventArgs args, string? sourceSessionKey, Action? onCompleted)
    {
        if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync || args.LocalPaths.Count == 0)
        {
            onCompleted?.Invoke();
            return;
        }

        string hash = ComputeFileListHash(args.LocalPaths);
        _lastReceivedStagingDir = args.StagingDirectory;
        var existingPaths = args.LocalPaths
            .Where(p => File.Exists(p) || Directory.Exists(p))
            .ToList();
        if (existingPaths.Count == 0)
        {
            onCompleted?.Invoke();
            return;
        }
        var snapshot = new ClipboardSnapshot(existingPaths, null, null);

        _ = TryWriteClipboardWithRetryAsync(() =>
        {
            var sc = new StringCollection();
            foreach (var p in existingPaths)
                sc.Add(p);

            System.Windows.Forms.Clipboard.SetFileDropList(sc);
            _clipboardCoordinator.MarkRemoteWriteSequence();
            _clipboardCoordinator.MarkSelfWriteSequence();
            uint newSeq = Win32Clipboard.GetClipboardSequenceNumber();
            _lastObservedClipSeq = newSeq;
            _cachedClipSeq = newSeq;
            _cachedClipSnapshot = snapshot;
            _cachedClipHash = hash;
            _peerTracker.MarkAppliedFromPeer(sourceSessionKey, hash, newSeq);
            string toastMsg = AppLocalization.F("Str_Remote_ToastFilesSyncedFmt", sc.Count);
            _showToast(toastMsg);
            if (!string.IsNullOrEmpty(sourceSessionKey))
            {
                string viewerKey = _viewerSessions
                    .FirstOrDefault(kv => string.Equals(kv.Value.SessionId, sourceSessionKey, StringComparison.OrdinalIgnoreCase))
                    .Key;
                if (!string.IsNullOrEmpty(viewerKey) && _viewerWindows.TryGetValue(viewerKey, out var viewerWin))
                    viewerWin.ShowViewerToast(toastMsg);
            }
        }, "ApplyClipboardFiles", onCompleted);
    }

    private async Task TryWriteClipboardWithRetryAsync(Action writeAction, string contextTag, Action? onCompleted = null)
    {
        Exception? lastEx = null;
        try
        {
            for (int attempt = 0; attempt < ClipboardRetryAttempts; attempt++)
            {
                bool ok = false;
                bool retry = false;

                await _dispatcher.InvokeAsync(() =>
                {
                    using var _ = _clipboardCoordinator.SuspendAutoCapture();
                    try
                    {
                        writeAction();
                        ok = true;
                    }
                    catch (COMException ex)
                    {
                        lastEx = ex;
                        retry = true;
                    }
                    catch (ExternalException ex)
                    {
                        lastEx = ex;
                        retry = true;
                    }
                    catch (Exception ex)
                    {
                        lastEx = ex;
                        AppLogger.LogError("RemoteDesktopWindowController." + contextTag, ex);
                    }
                });

                if (ok) return;
                if (!retry) return;
                await Task.Delay(ClipboardRetryDelayMs).ConfigureAwait(false);
            }
            if (lastEx is not null)
                AppLogger.LogError("RemoteDesktopWindowController." + contextTag, lastEx);
        }
        finally
        {
            onCompleted?.Invoke();
        }
    }

    private static string ComputeSnapshotHash(ClipboardSnapshot snapshot)
    {
        if (snapshot.FilePaths is { Count: > 0 } paths)
            return ComputeFileListHash(paths);
        if (string.IsNullOrEmpty(snapshot.Text) && string.IsNullOrEmpty(snapshot.ImageB64))
            return string.Empty;
        return ComputeClipHash(snapshot.Text, snapshot.ImageB64);
    }

    private static string ComputeClipHash(string? text, string? imageB64)
    {
        string raw = (text ?? string.Empty) + "|" + (imageB64 ?? string.Empty);
        return XxHash64.Compute(Encoding.UTF8.GetBytes(raw)).ToString("x16");
    }

    private static string ComputeFileListHash(IReadOnlyList<string> paths)
    {
        var sb = new StringBuilder();
        foreach (var p in paths.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(p))
                {
                    var fi = new FileInfo(p);
                    sb.Append(fi.Name).Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append(';');
                }
                else if (Directory.Exists(p))
                {
                    var di = new DirectoryInfo(p);
                    sb.Append("D:").Append(di.Name).Append('|').Append(di.LastWriteTimeUtc.Ticks).Append(';');
                }
            }
            catch { }
        }
        return "F:" + XxHash64.Compute(Encoding.UTF8.GetBytes(sb.ToString())).ToString("x16");
    }

    private void RestartElevated()
    {
        try
        {
            string exePath = Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return;

            _remoteService.DisconnectAllSessions("RestartAdmin");
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas"
            });
            System.Windows.Application.Current?.Shutdown();
        }
        catch { }
    }

    private void CloseHostBanner()
    {
        if (_hostBanner is not null)
        {
            try { _hostBanner.Close(); } catch { }
            _hostBanner = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clipboardDebounceTimer.Stop();
        _clipboardPollTimer.Stop();
        _remoteService.IncomingAuthPromptRequired -= OnIncomingAuthPromptRequired;
        _remoteService.HostSessionStarted -= OnHostSessionStarted;
        _remoteService.HostSessionUpdated -= OnHostSessionUpdated;
        _remoteService.HostSessionEnded -= OnHostSessionEnded;
        _remoteService.HostClipboardCommitReceived -= OnHostClipboardCommitReceived;
        _remoteService.HostClipboardFilesCommitReceived -= OnHostClipboardFilesCommitReceived;
        _remoteService.HostRemoteCopyShortcutInjected -= OnHostRemoteCopyShortcutInjected;
        _remoteService.ActivityChanged -= OnRemoteActivityChanged;
        _clipboardCoordinator.SystemClipboardChanged -= OnSystemClipboardChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _peerTracker.Clear();

        CloseHostBanner();
        foreach (var w in _viewerWindows.Values.ToList())
        {
            try { w.Close(); } catch { }
        }
        _viewerWindows.Clear();
        _viewerSessions.Clear();
    }
}
