using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Services.RemoteDesktop;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Presentation coordinator bridging RemoteDesktopService with Host auth popups, Host status banner,
/// Viewer windows, KeepAwake hold, elevated restart helper, and bidirectional clipboard sync.
/// </summary>
public sealed class RemoteDesktopWindowController : IDisposable
{
    private const int MaxClipboardImageBytes = 6 * 1024 * 1024;

    private readonly RemoteDesktopService _remoteService;
    private readonly AirDropService _airDropService;
    private readonly KeepAwakeService _keepAwakeService;
    private readonly ClipboardCoordinatorService _clipboardCoordinator;
    private readonly IAppSettingsStore _settingsStore;
    private readonly Func<string?, string?, (GripPetDefinition? BuiltInPet, BitmapSource? CustomAvatar)> _petResolver;
    private readonly Action<string> _showToast;
    private readonly Dispatcher _dispatcher;

    private readonly Dictionary<string, RemoteDesktopViewerWindow> _viewerWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RemoteDesktopClientSession> _viewerSessions = new(StringComparer.OrdinalIgnoreCase);
    private RemoteDesktopHostBannerWindow? _hostBanner;
    private string? _lastSuppressedClipHash;
    private DateTime _lastSuppressedClipUtc;
    private bool _disposed;

    public RemoteDesktopWindowController(
        RemoteDesktopService remoteService,
        AirDropService airDropService,
        KeepAwakeService keepAwakeService,
        ClipboardCoordinatorService clipboardCoordinator,
        IAppSettingsStore settingsStore,
        Func<string?, string?, (GripPetDefinition? BuiltInPet, BitmapSource? CustomAvatar)> petResolver,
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

        _remoteService.IncomingAuthPromptRequired += OnIncomingAuthPromptRequired;
        _remoteService.HostSessionStarted += OnHostSessionStarted;
        _remoteService.HostSessionUpdated += OnHostSessionUpdated;
        _remoteService.HostSessionEnded += OnHostSessionEnded;
        _remoteService.HostClipboardReceived += OnRemoteClipboardReceived;
        _remoteService.ActivityChanged += OnRemoteActivityChanged;
        _clipboardCoordinator.SystemClipboardChanged += OnSystemClipboardChanged;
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

        var result = await _remoteService.ConnectToPeerAsync(peer, permission, CancellationToken.None).ConfigureAwait(false);

        await _dispatcher.InvokeAsync(() =>
        {
            if (!result.Success || result.Session is null)
            {
                string msg = result.ErrorCode switch
                {
                    "Busy" => AppLocalization.T("Str_Remote_ErrBusy"),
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
            session.ClipboardReceived += OnRemoteClipboardReceived;

            var viewer = new RemoteDesktopViewerWindow(session, _airDropService, _settingsStore);
            _viewerWindows[peer.DeviceId] = viewer;
            _viewerSessions[peer.DeviceId] = session;

            viewer.Closed += (_, _) =>
            {
                session.ClipboardReceived -= OnRemoteClipboardReceived;
                _viewerWindows.Remove(peer.DeviceId);
                _viewerSessions.Remove(peer.DeviceId);
            };
            viewer.Show();
            viewer.Activate();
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
            _hostBanner = new RemoteDesktopHostBannerWindow(
                info,
                onDisconnect: () => _remoteService.DisconnectActiveHostSession("HostEnded"),
                onRevokeAndDisconnect: () =>
                {
                    _remoteService.RevokeDevice(info.ViewerDeviceId);
                    _showToast(AppLocalization.F("Str_Remote_ToastRevokedFmt", info.ViewerName));
                },
                onRestartElevated: RestartElevated);
            _hostBanner.Show();
        });

    private void OnHostSessionUpdated(object? sender, RemoteHostSessionInfo info) =>
        _dispatcher.BeginInvoke(() => _hostBanner?.UpdateSessionInfo(info));

    private void OnHostSessionEnded(object? sender, string reason) =>
        _dispatcher.BeginInvoke(() =>
        {
            CloseHostBanner();
            if (!string.Equals(reason, "Disposed", StringComparison.OrdinalIgnoreCase))
                _showToast(AppLocalization.T("Str_Remote_ToastDisconnected"));
        });

    private void OnRemoteActivityChanged(object? sender, bool active) =>
        _keepAwakeService.SetTransferHold(active || _airDropService.HasActiveTransfer);

    private void OnSystemClipboardChanged(object? sender, EventArgs e)
    {
        if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync) return;
        if (_remoteService.ActiveHostSessionInfo is null && _viewerSessions.Count == 0) return;

        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync) return;
            string? text = null;
            string? imagePngB64 = null;
            try
            {
                if (System.Windows.Clipboard.ContainsText())
                {
                    text = System.Windows.Clipboard.GetText();
                }
                else if (System.Windows.Clipboard.ContainsImage())
                {
                    var img = System.Windows.Clipboard.GetImage();
                    if (img is not null)
                    {
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(img));
                        using var ms = new MemoryStream();
                        enc.Save(ms);
                        if (ms.Length > 0 && ms.Length <= MaxClipboardImageBytes)
                            imagePngB64 = Convert.ToBase64String(ms.ToArray());
                    }
                }
            }
            catch { return; }

            if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(imagePngB64))
                return;

            string hash = ComputeClipHash(text, imagePngB64);
            if (IsSuppressed(hash)) return;

            var payload = new RemoteClipboardPayload
            {
                OriginNonce = Guid.NewGuid().ToString("N").Substring(0, 8),
                PlainText = text,
                ImagePngBase64 = imagePngB64
            };

            if (_remoteService.ActiveHostSessionInfo is not null)
                _remoteService.SendClipboardToActiveHostViewer(payload);

            foreach (var kv in _viewerSessions.ToList())
            {
                if (_viewerWindows.TryGetValue(kv.Key, out var win) && win.IsClipboardSyncEnabled)
                    kv.Value.SendClipboard(payload);
            }
        });
    }

    private void OnRemoteClipboardReceived(object? sender, RemoteClipboardPayload payload)
    {
        if (_disposed || !_settingsStore.Current.RemoteDesktopClipboardSync) return;
        if (string.IsNullOrEmpty(payload.PlainText) && string.IsNullOrEmpty(payload.ImagePngBase64)) return;

        string hash = ComputeClipHash(payload.PlainText, payload.ImagePngBase64);
        _lastSuppressedClipHash = hash;
        _lastSuppressedClipUtc = DateTime.UtcNow;

        _dispatcher.BeginInvoke(() =>
        {
            using var _ = _clipboardCoordinator.SuspendAutoCapture();
            try
            {
                if (!string.IsNullOrEmpty(payload.PlainText))
                {
                    System.Windows.Clipboard.SetText(payload.PlainText);
                    _clipboardCoordinator.MarkSelfWriteSequence();
                }
                else if (!string.IsNullOrEmpty(payload.ImagePngBase64))
                {
                    byte[] bytes = Convert.FromBase64String(payload.ImagePngBase64);
                    var bmp = new BitmapImage();
                    using (var ms = new MemoryStream(bytes))
                    {
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.StreamSource = ms;
                        bmp.EndInit();
                    }
                    bmp.Freeze();
                    System.Windows.Clipboard.SetImage(bmp);
                    _clipboardCoordinator.MarkSelfWriteSequence();
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("RemoteDesktopWindowController.ApplyClipboard", ex);
            }
        });
    }

    private bool IsSuppressed(string hash) =>
        string.Equals(_lastSuppressedClipHash, hash, StringComparison.Ordinal) &&
        (DateTime.UtcNow - _lastSuppressedClipUtc).TotalSeconds < 3.0;

    private static string ComputeClipHash(string? text, string? pngB64)
    {
        string raw = (text ?? string.Empty) + "|" + (pngB64 ?? string.Empty);
        return XxHash64.Compute(System.Text.Encoding.UTF8.GetBytes(raw)).ToString("x16");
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
        catch
        {
            // User declined UAC prompt
        }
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
        _remoteService.IncomingAuthPromptRequired -= OnIncomingAuthPromptRequired;
        _remoteService.HostSessionStarted -= OnHostSessionStarted;
        _remoteService.HostSessionUpdated -= OnHostSessionUpdated;
        _remoteService.HostSessionEnded -= OnHostSessionEnded;
        _remoteService.HostClipboardReceived -= OnRemoteClipboardReceived;
        _remoteService.ActivityChanged -= OnRemoteActivityChanged;
        _clipboardCoordinator.SystemClipboardChanged -= OnSystemClipboardChanged;

        CloseHostBanner();
        foreach (var w in _viewerWindows.Values.ToList())
        {
            try { w.Close(); } catch { }
        }
        _viewerWindows.Clear();
        _viewerSessions.Clear();
    }
}
