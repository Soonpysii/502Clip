using System.Diagnostics;
using System.IO;
using System.Linq;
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
    private readonly RemoteDesktopService _remoteService;
    private readonly AirDropService _airDropService;
    private readonly KeepAwakeService _keepAwakeService;
    private readonly ClipboardCoordinatorService _clipboardCoordinator;
    private readonly IAppSettingsStore _settingsStore;
    private readonly Func<string?, string?, (GripPetDefinition? BuiltInPet, System.Windows.Media.Imaging.BitmapSource? CustomAvatar)> _petResolver;
    private readonly Action<string> _showToast;
    private readonly Dispatcher _dispatcher;
    private readonly Action<bool>? _onRemoteSessionStarted;

    private readonly Dictionary<string, RemoteDesktopViewerWindow> _viewerWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RemoteDesktopClientSession> _viewerSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly RemoteClipboardPeerTracker _peerTracker = new();
    private readonly DispatcherTimer _clipboardDebounceTimer;
    private readonly DispatcherTimer _clipboardPollTimer;
    private uint _lastObservedClipSeq;
    private uint _cachedClipSeq;
    private SharedClipboardSnapshot? _cachedClipSnapshot;
    private string? _cachedClipHash;
    private string? _activeHostSessionKey;
    private RemoteDesktopHostBannerManager? _hostBanner;
    private RemoteDesktopPrivacyOverlayManager? _privacyOverlay;
    private RemoteShareBorderOverlayManager? _shareBorderOverlay;
    private RemoteSubtitleOverlayManager? _hostSubtitleOverlay;
    private RemoteLiveSubtitleSession? _hostSubtitleSession;
    private RemoteSubtitleQuickInputWindow? _hostSubtitleQuickInput;
    private CancellationTokenSource? _hostSubtitleDownloadCts;
    private bool _isHostSubtitleDownloading;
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
        Dispatcher dispatcher,
        Action<bool>? onRemoteSessionStarted = null)
    {
        _remoteService = remoteService;
        _airDropService = airDropService;
        _keepAwakeService = keepAwakeService;
        _clipboardCoordinator = clipboardCoordinator;
        _settingsStore = settingsStore;
        _petResolver = petResolver;
        _showToast = showToast;
        _dispatcher = dispatcher;
        _onRemoteSessionStarted = onRemoteSessionStarted;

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
        _remoteService.HostShareScopeChanged += OnHostShareScopeChanged;
        _remoteService.WatchWindowRequested += OnWatchWindowRequested;
        _remoteService.HostClipboardCommitReceived += OnHostClipboardCommitReceived;
        _remoteService.HostClipboardFilesCommitReceived += OnHostClipboardFilesCommitReceived;
        _remoteService.HostPrivacyScreenRequested += OnHostPrivacyScreenRequested;
        _remoteService.HostSubtitleReceived += OnHostSubtitleReceived;
        _remoteService.HostSubtitleMicToggleRequested += OnHostSubtitleMicToggleRequested;
        _remoteService.HostTypedSubtitleRequested += OnHostTypedSubtitleRequested;
        _remoteService.HostRemoteCopyShortcutInjected += OnHostRemoteCopyShortcutInjected;
        _remoteService.ActivityChanged += OnRemoteActivityChanged;
        _clipboardCoordinator.SystemClipboardChanged += OnSystemClipboardChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;
        RemoteShareRegionPickerWindow.PickerOpenStateChanged += OnScopePickerOpenStateChanged;

        if (_remoteService.CurrentHostShareScope.IsLocked)
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                ApplySelfWindowsCaptureExclusion(true);
                _shareBorderOverlay ??= new RemoteShareBorderOverlayManager(_dispatcher);
                _shareBorderOverlay.UpdateScope(_remoteService.CurrentHostShareScope);
            });
        }
    }

    public bool IsDeviceAuthorized(string? deviceId) => _remoteService.IsDeviceAuthorized(deviceId);

    public void DisconnectActiveHostSession() => _remoteService.DisconnectActiveHostSession("HostEnded");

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
            viewer.RecordingSaved += (_, msg) => _showToast(msg);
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
            try { _onRemoteSessionStarted?.Invoke(false); } catch { }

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
            _hostBanner = new RemoteDesktopHostBannerManager(_dispatcher);
            _hostBanner.Show(info, callbacks: BuildHostBannerCallbacks());
            _remoteService.SetBeforeRemotePointerHook((px, py) => _hostBanner?.NotifyRemotePointerAt(px, py));

            CloseHostSubtitles();
            _hostSubtitleOverlay = new RemoteSubtitleOverlayManager(_dispatcher, excludeFromCapture: true)
            {
                IsSuppressedByUser = !_settingsStore.Current.RemoteDesktopLiveSubtitlesEnabled
            };
            _hostSubtitleSession = new RemoteLiveSubtitleSession(
                RemoteSubtitleSpeakerRole.Host,
                () => string.IsNullOrWhiteSpace(_settingsStore.Current.AirDropDeviceName) ? Environment.MachineName : _settingsStore.Current.AirDropDeviceName!,
                () => _settingsStore.Current.RemoteDesktopSubtitleLowCpuMode,
                payload =>
                {
                    _hostSubtitleOverlay?.PushSubtitle(payload);
                    _remoteService.SendSubtitleToActiveHostViewer(payload);
                });
            _hostSubtitleSession.SetContextHint(info.ViewerName);
            _hostSubtitleSession.MicStateChanged += (_, active) => _dispatcher.BeginInvoke(() =>
            {
                _hostBanner?.SetVoiceActive(active);
                _remoteService.NotifyHostSubtitleMicState(active);
            });
            _hostSubtitleSession.StatusHint += (_, code) => _dispatcher.BeginInvoke(() => NotifyHostSubtitleHint(code));
            _hostBanner?.SetVoiceActive(false);
            _remoteService.NotifyHostSubtitleMicState(false);

            try { _onRemoteSessionStarted?.Invoke(true); } catch { }

            // Record baseline WITHOUT overwriting the viewer's clipboard on connect!
            _lastObservedClipSeq = Win32Clipboard.GetClipboardSequenceNumber();
            UpdateClipboardPollTimer();
            _ = WarmLocalClipboardCacheAsync();
        });

    private RemoteHostBannerCallbacks BuildHostBannerCallbacks() => new()
    {
        OnToggleVoice = ToggleHostSubtitleMicAsync,
        OnSendTypedSubtitle = OpenHostTypedSubtitleWindow,
        OnToggleShareScope = () =>
        {
            if (_disposed) return;
            if (_remoteService.CurrentHostShareScope.IsLocked)
                _remoteService.ClearHostShareScope();
            else
                _ = RemoteShareRegionPickerWindow.PickAndApplyAsync(_remoteService);
        },
        OnRepickShareScope = () =>
        {
            if (_disposed) return;
            _ = RemoteShareRegionPickerWindow.PickAndApplyAsync(_remoteService);
        },
        OnDisconnect = () => _remoteService.DisconnectActiveHostSession("HostEnded")
    };

    private void OnHostSessionUpdated(object? sender, RemoteHostSessionInfo info) =>
        _dispatcher.BeginInvoke(() => _hostBanner?.UpdateSessionInfo(info));

    private void OnHostSessionEnded(object? sender, string reason) =>
        _dispatcher.BeginInvoke(() =>
        {
            _privacyOverlay?.Disable();
            _remoteService.SetBeforeRemotePointerHook(null);
            _peerTracker.RemoveSession(_activeHostSessionKey);
            _activeHostSessionKey = null;
            CloseHostSubtitles();
            CloseHostBanner();
            UpdateClipboardPollTimer();
            if (!string.Equals(reason, "Disposed", StringComparison.OrdinalIgnoreCase))
                _showToast(AppLocalization.T("Str_Remote_ToastDisconnected"));
        });

    private void OnHostPrivacyScreenRequested(object? sender, RemotePrivacyScreenRequestEventArgs e) =>
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed ||
                _remoteService.ActiveHostSessionInfo is not { } info ||
                !string.Equals(info.SessionId, e.SessionId, StringComparison.OrdinalIgnoreCase))
            {
                _privacyOverlay?.Disable();
                e.Complete(false, "Disconnected");
                return;
            }

            if (_remoteService.CurrentHostShareScope.IsLocked && e.Enable)
            {
                e.Complete(false, "ScopeLocked");
                return;
            }

            if (_privacyOverlay is null)
            {
                _privacyOverlay = new RemoteDesktopPrivacyOverlayManager(_dispatcher);
                _privacyOverlay.LocalEscapeTriggered += (_, _) =>
                {
                    _remoteService.NotifyHostPrivacyScreenState(false, "LocalEscape");
                    if (_remoteService.ActiveHostSessionInfo is not null)
                    {
                        _hostBanner?.SetSuppressedByPrivacyScreen(false);
                        _hostSubtitleOverlay?.SetSuppressedByPrivacyScreen(false);
                    }
                };
            }

            var (active, reason) = _privacyOverlay.SetEnabled(e.Enable);
            if (active)
            {
                var quickInput = _hostSubtitleQuickInput;
                _hostSubtitleQuickInput = null;
                try { quickInput?.Close(); } catch { }
            }
            _hostBanner?.SetSuppressedByPrivacyScreen(active);
            _hostSubtitleOverlay?.SetSuppressedByPrivacyScreen(active);
            e.Complete(active, reason);
        });

    private void OnScopePickerOpenStateChanged(object? sender, bool isOpen) =>
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            if (isOpen)
            {
                var quickInput = _hostSubtitleQuickInput;
                _hostSubtitleQuickInput = null;
                try { quickInput?.Close(); } catch { }
            }
            _shareBorderOverlay?.SetTemporarilyHidden(isOpen);
            _hostBanner?.SetTemporarilyHidden(isOpen);
        });

    private void OnHostShareScopeChanged(object? sender, RemoteShareScope scope) =>
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            if (scope.IsLocked && _privacyOverlay?.IsActive == true)
            {
                _privacyOverlay.Disable();
                _remoteService.NotifyHostPrivacyScreenState(false, "ScopeLocked");
                _hostBanner?.SetSuppressedByPrivacyScreen(false);
                _hostSubtitleOverlay?.SetSuppressedByPrivacyScreen(false);
            }

            ApplySelfWindowsCaptureExclusion(scope.IsLocked);
            _shareBorderOverlay ??= new RemoteShareBorderOverlayManager(_dispatcher);
            _shareBorderOverlay.UpdateScope(scope);

            if (!scope.IsLocked && _remoteService.LastScopeChangeWasAutoCleared)
                return;

            string toast = scope.Mode switch
            {
                RemoteShareScopeMode.LockedWindow => AppLocalization.F("Str_Remote_ScopeToastLockedWindowFmt", scope.DisplayLabel),
                RemoteShareScopeMode.FixedRegion => AppLocalization.F("Str_Remote_ScopeToastLockedRegionFmt", scope.DisplayLabel),
                _ => AppLocalization.T("Str_Remote_ScopeToastCleared")
            };
            _showToast(toast);
        });

    private static void ApplySelfWindowsCaptureExclusion(bool exclude)
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;
        foreach (Window win in app.Windows)
        {
            if (win is RemoteDesktopViewerWindow or RemoteDesktopFullscreenBarWindow or RemoteShareRegionPickerWindow)
                continue;
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
                if (hwnd != IntPtr.Zero)
                    Win32ScreenCapture.TrySetExcludeFromCapture(hwnd, exclude);
            }
            catch { }
        }
    }

    private void OnSettingsChanged(object? sender, AppSettings settings) =>
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            _lastObservedClipSeq = Win32Clipboard.GetClipboardSequenceNumber();
            UpdateClipboardPollTimer();
            _hostBanner?.RefreshVisuals();
            if (_hostSubtitleOverlay is not null)
                _hostSubtitleOverlay.IsSuppressedByUser = !settings.RemoteDesktopLiveSubtitlesEnabled;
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
        var (snapshot, privacyExcluded) = RemoteClipboardSyncHelper.TryReadSnapshotSync(maxAttempts: 3, retryDelayMs: 6);
        if (privacyExcluded || snapshot is null) return;

        uint readSeq = Win32Clipboard.GetClipboardSequenceNumber();
        string hash = RemoteClipboardSyncHelper.ComputeSnapshotHash(snapshot.Value);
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
        var (snapshot, privacyExcluded) = await RemoteClipboardSyncHelper.TryReadSnapshotAsync(_dispatcher);
        if (privacyExcluded || snapshot is null || _disposed) return;

        uint seq = Win32Clipboard.GetClipboardSequenceNumber();
        string hash = RemoteClipboardSyncHelper.ComputeSnapshotHash(snapshot.Value);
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

        var (snapshot, privacyExcluded) = await RemoteClipboardSyncHelper.TryReadSnapshotAsync(_dispatcher);
        if (privacyExcluded || snapshot is null || _disposed) return;

        uint seq = Win32Clipboard.GetClipboardSequenceNumber();
        string hash = RemoteClipboardSyncHelper.ComputeSnapshotHash(snapshot.Value);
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

    private void SendSnapshotToViewerSession(RemoteDesktopClientSession session, SharedClipboardSnapshot snapshot, bool prioritizeForPaste)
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

    private bool IsReceivedStagingEcho(SharedClipboardSnapshot snapshot, uint seq)
    {
        if (snapshot.FilePaths is not { Count: > 0 } paths) return false;
        if (string.IsNullOrEmpty(_lastReceivedStagingDir)) return false;
        if (!_peerTracker.IsLastAppliedRemoteSequence(seq)) return false;
        return paths.Any(p => p.StartsWith(_lastReceivedStagingDir!, StringComparison.OrdinalIgnoreCase));
    }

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

        string hash = RemoteClipboardSyncHelper.ComputeClipHash(payload.PlainText, payload.ImagePngBase64);
        var snapshot = new SharedClipboardSnapshot(null, payload.PlainText, payload.ImagePngBase64);

        _ = RemoteClipboardSyncHelper.TryWriteWithRetryAsync(_dispatcher, _clipboardCoordinator, () =>
        {
            RemoteClipboardSyncHelper.WritePayloadOnUiThread(payload);
            _clipboardCoordinator.MarkRemoteWriteSequence();
            _clipboardCoordinator.MarkSelfWriteSequence();
            uint newSeq = Win32Clipboard.GetClipboardSequenceNumber();
            _lastObservedClipSeq = newSeq;
            _cachedClipSeq = newSeq;
            _cachedClipSnapshot = snapshot;
            _cachedClipHash = hash;
            _peerTracker.MarkAppliedFromPeer(sourceSessionKey, hash, newSeq);
        }, "RemoteDesktopWindowController.ApplyClipboard", onCompleted);
    }

    private void ApplyRemoteClipboardFiles(RemoteClipboardFilesReadyEventArgs args, string? sourceSessionKey, Action? onCompleted)
    {
        if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync || args.LocalPaths.Count == 0)
        {
            onCompleted?.Invoke();
            return;
        }

        string hash = RemoteClipboardSyncHelper.ComputeFileListHash(args.LocalPaths);
        _lastReceivedStagingDir = args.StagingDirectory;
        var existingPaths = args.LocalPaths
            .Where(p => File.Exists(p) || Directory.Exists(p))
            .ToList();
        if (existingPaths.Count == 0)
        {
            onCompleted?.Invoke();
            return;
        }
        var snapshot = new SharedClipboardSnapshot(existingPaths, null, null);

        _ = RemoteClipboardSyncHelper.TryWriteWithRetryAsync(_dispatcher, _clipboardCoordinator, () =>
        {
            int count = RemoteClipboardSyncHelper.WriteFilesOnUiThread(existingPaths);
            _clipboardCoordinator.MarkRemoteWriteSequence();
            _clipboardCoordinator.MarkSelfWriteSequence();
            uint newSeq = Win32Clipboard.GetClipboardSequenceNumber();
            _lastObservedClipSeq = newSeq;
            _cachedClipSeq = newSeq;
            _cachedClipSnapshot = snapshot;
            _cachedClipHash = hash;
            _peerTracker.MarkAppliedFromPeer(sourceSessionKey, hash, newSeq);
            string toastMsg = AppLocalization.F("Str_Remote_ToastFilesSyncedFmt", count);
            _showToast(toastMsg);
            if (!string.IsNullOrEmpty(sourceSessionKey))
            {
                string viewerKey = _viewerSessions
                    .FirstOrDefault(kv => string.Equals(kv.Value.SessionId, sourceSessionKey, StringComparison.OrdinalIgnoreCase))
                    .Key;
                if (!string.IsNullOrEmpty(viewerKey) && _viewerWindows.TryGetValue(viewerKey, out var viewerWin))
                    viewerWin.ShowViewerToast(toastMsg);
            }
        }, "RemoteDesktopWindowController.ApplyClipboardFiles", onCompleted);
    }

    private void OnHostSubtitleReceived(object? sender, RemoteLiveSubtitlePayload payload)
    {
        if (_disposed || payload is null) return;
        _hostSubtitleOverlay?.PushSubtitle(payload);
    }

    private void OnHostSubtitleMicToggleRequested(object? sender, EventArgs e) =>
        _dispatcher.BeginInvoke(ToggleHostSubtitleMicAsync);

    private void OnHostTypedSubtitleRequested(object? sender, EventArgs e) =>
        _dispatcher.BeginInvoke(OpenHostTypedSubtitleWindow);

    private void OpenHostTypedSubtitleWindow()
    {
        if (_disposed || _hostSubtitleSession is null || _remoteService.ActiveHostSessionInfo is null)
            return;

        if (_hostSubtitleQuickInput is { IsVisible: true } existing)
        {
            existing.FocusInput();
            return;
        }

        var input = new RemoteSubtitleQuickInputWindow(
            text =>
            {
                if (_hostSubtitleOverlay is not null && _hostSubtitleOverlay.IsSuppressedByUser)
                    _hostSubtitleOverlay.IsSuppressedByUser = false;
                _hostSubtitleSession?.SendTypedSubtitle(text);
            },
            excludeFromCapture: true);
        _hostSubtitleQuickInput = input;
        input.Closed += (_, _) =>
        {
            if (ReferenceEquals(_hostSubtitleQuickInput, input))
                _hostSubtitleQuickInput = null;
        };
        input.Show();
    }

    private async void ToggleHostSubtitleMicAsync()
    {
        if (_disposed || _hostSubtitleSession is null || _remoteService.ActiveHostSessionInfo is null || _isHostSubtitleDownloading)
            return;

        if (_hostSubtitleSession.IsMicRunning)
        {
            _hostSubtitleSession.StopMic();
            _remoteService.NotifyHostSubtitleMicState(false);
            _showToast(AppLocalization.T("Str_Remote_SubToastMicOff"));
            return;
        }

        if (_hostSubtitleOverlay is not null && _hostSubtitleOverlay.IsSuppressedByUser)
            _hostSubtitleOverlay.IsSuppressedByUser = false;

        var install = TinyAsrModelManager.InspectInstallation();
        if (!install.HasNativeDll)
        {
            _showToast(AppLocalization.T("Str_Remote_SubModelMissingDll"));
            return;
        }

        if (!install.IsReady)
        {
            _isHostSubtitleDownloading = true;
            _hostBanner?.SetVoiceDownloading(true);
            _showToast(AppLocalization.T("Str_Remote_SubToastDownloading"));
            _hostSubtitleDownloadCts?.Cancel();
            _hostSubtitleDownloadCts?.Dispose();
            _hostSubtitleDownloadCts = new CancellationTokenSource();
            var (ok, err, _) = await TinyAsrModelManager.DownloadAndInstallAsync(null, _hostSubtitleDownloadCts.Token);
            _isHostSubtitleDownloading = false;
            _hostBanner?.SetVoiceDownloading(false);
            if (_disposed || _hostSubtitleSession is null) return;
            if (!ok)
            {
                _showToast(AppLocalization.F("Str_Remote_SubToastDownloadFailFmt", err ?? "Error"));
                return;
            }
            _showToast(AppLocalization.T("Str_Remote_SubToastDownloadDone"));
        }

        var (started, errCode) = await _hostSubtitleSession.StartMicAsync();
        if (_disposed) return;
        _remoteService.NotifyHostSubtitleMicState(started);
        if (started)
            _showToast(AppLocalization.T("Str_Remote_SubToastMicOn"));
        else
            NotifyHostSubtitleHint(errCode ?? "EngineError");
    }

    private void NotifyHostSubtitleHint(string code)
    {
        if (_disposed) return;
        string msg = code switch
        {
            "NoMicrophone" => AppLocalization.T("Str_Remote_SubToastNoMic"),
            "ModelMissing" => AppLocalization.T("Str_Remote_SubModelMissing"),
            "MissingDll" => AppLocalization.T("Str_Remote_SubModelMissingDll"),
            _ => AppLocalization.T("Str_Remote_SubToastEngineError")
        };
        _showToast(msg);
    }

    private void CloseHostSubtitles()
    {
        var quickInput = _hostSubtitleQuickInput;
        _hostSubtitleQuickInput = null;
        try { quickInput?.Close(); } catch { }
        _hostSubtitleDownloadCts?.Cancel();
        _hostSubtitleDownloadCts?.Dispose();
        _hostSubtitleDownloadCts = null;
        _isHostSubtitleDownloading = false;
        _hostSubtitleSession?.Dispose();
        _hostSubtitleSession = null;
        _hostSubtitleOverlay?.Dispose();
        _hostSubtitleOverlay = null;
        _remoteService.NotifyHostSubtitleMicState(false);
        TinyAsrEngine.ReleaseIdleModels();
    }

    private void CloseHostBanner()
    {
        if (_hostBanner is not null)
        {
            try { _hostBanner.Dispose(); } catch { }
            _hostBanner = null;
        }
    }

    private void OnWatchWindowRequested(object? sender, RemoteDesktopClientSession session)
    {
        if (_disposed || session is null || session.IsDisposedOrEnded) return;
        _dispatcher.BeginInvoke(() => AttachWatchWindow(session));
    }

    private void AttachWatchWindow(RemoteDesktopClientSession session)
    {
        if (_disposed || session.IsDisposedOrEnded) return;
        if (_viewerWindows.TryGetValue(session.HostDeviceId, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        // Watch window for headless Agent CLI session: intentionally does NOT attach local clipboard sync,
        // and closing the window (X) detaches back to headless mode while Disconnect still terminates the session.
        var viewer = new RemoteDesktopViewerWindow(session, _airDropService, _settingsStore, keepSessionAliveOnClose: true);
        _viewerWindows[session.HostDeviceId] = viewer;
        viewer.RecordingSaved += (_, msg) => _showToast(msg);
        viewer.Closed += (_, _) =>
        {
            _viewerWindows.Remove(session.HostDeviceId);
        };
        viewer.Show();
        viewer.Activate();
        session.RequestKeyFrame();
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
        _remoteService.HostShareScopeChanged -= OnHostShareScopeChanged;
        _remoteService.WatchWindowRequested -= OnWatchWindowRequested;
        _remoteService.HostClipboardCommitReceived -= OnHostClipboardCommitReceived;
        _remoteService.HostClipboardFilesCommitReceived -= OnHostClipboardFilesCommitReceived;
        _remoteService.HostPrivacyScreenRequested -= OnHostPrivacyScreenRequested;
        _remoteService.HostSubtitleReceived -= OnHostSubtitleReceived;
        _remoteService.HostSubtitleMicToggleRequested -= OnHostSubtitleMicToggleRequested;
        _remoteService.HostTypedSubtitleRequested -= OnHostTypedSubtitleRequested;
        _remoteService.HostRemoteCopyShortcutInjected -= OnHostRemoteCopyShortcutInjected;
        _remoteService.ActivityChanged -= OnRemoteActivityChanged;
        _clipboardCoordinator.SystemClipboardChanged -= OnSystemClipboardChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        RemoteShareRegionPickerWindow.PickerOpenStateChanged -= OnScopePickerOpenStateChanged;
        _peerTracker.Clear();

        ApplySelfWindowsCaptureExclusion(false);
        _remoteService.SetBeforeRemotePointerHook(null);
        CloseHostSubtitles();
        _shareBorderOverlay?.Dispose();
        _shareBorderOverlay = null;
        _privacyOverlay?.Dispose();
        _privacyOverlay = null;
        CloseHostBanner();
        foreach (var w in _viewerWindows.Values.ToList())
        {
            try { w.Close(); } catch { }
        }
        _viewerWindows.Clear();
        _viewerSessions.Clear();
    }
}
