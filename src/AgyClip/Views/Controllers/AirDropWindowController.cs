using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Services.RemoteDesktop;
using AgyClip.ViewModels;
using AgyClip.Views.Controls;
using ContextMenu = System.Windows.Controls.ContextMenu;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;
using MenuItem = System.Windows.Controls.MenuItem;

namespace AgyClip.Views.Controllers;

/// <summary>
/// Presentation coordinator bridging AirDropService, desktop pet avatar encoding/resolution,
/// incoming notification popups, clipboard auto-write, and drag-and-drop file staging from MainWindow.
/// </summary>
public sealed class AirDropWindowController : IDisposable
{
    private readonly Window _hostWindow;
    private readonly AirDropService _airDropService;
    private readonly KeepAwakeService _keepAwakeService;
    private readonly ClipboardCoordinatorService _clipboardCoordinator;
    private readonly IClipLibraryService _library;
    private readonly MainViewModel _viewModel;
    private readonly IGripPetCatalogService _petCatalog;
    private readonly IGripPetGrowthService _petGrowth;
    private readonly IAppSettingsStore _settingsStore;
    private readonly AirDropPanelView _panelView;
    private readonly Action<string> _showToast;
    private readonly Action _openAirDropTab;
    private readonly Action<bool>? _onModalDialogStateChanged;
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, AirDropIncomingWindow> _incomingPopups = new(StringComparer.OrdinalIgnoreCase);
    private readonly RemoteDesktopWindowController? _remoteDesktopController;
    private readonly KvmWindowController? _kvmController;
    private readonly object _idLock = new();

    private string _cachedPetId = string.Empty;
    private int _cachedPetLevel = -1;
    private AirDropLocalIdentity _cachedIdentity = new();

    public AirDropWindowController(
        Window hostWindow,
        AirDropService airDropService,
        KeepAwakeService keepAwakeService,
        ClipboardCoordinatorService clipboardCoordinator,
        IClipLibraryService library,
        MainViewModel viewModel,
        IGripPetCatalogService petCatalog,
        IGripPetGrowthService petGrowth,
        IAppSettingsStore settingsStore,
        AirDropPanelView panelView,
        Action<string> showToast,
        Action openAirDropTab,
        Action<bool>? onModalDialogStateChanged = null,
        Action<bool>? onRemoteSessionStarted = null)
    {
        _hostWindow = hostWindow;
        _airDropService = airDropService;
        _keepAwakeService = keepAwakeService;
        _clipboardCoordinator = clipboardCoordinator;
        _library = library;
        _viewModel = viewModel;
        _petCatalog = petCatalog;
        _petGrowth = petGrowth;
        _settingsStore = settingsStore;
        _panelView = panelView;
        _showToast = showToast;
        _openAirDropTab = openAirDropTab;
        _onModalDialogStateChanged = onModalDialogStateChanged;
        _dispatcher = hostWindow.Dispatcher;

        _airDropService.LocalIdentityProvider = BuildLocalIdentity;
        _panelView.Initialize(_airDropService, ResolvePeerPetVisual, _showToast);
        _panelView.DeviceNameChangedRequested += (_, name) => _settingsStore.Update(s => s.AirDropDeviceName = name);
        _panelView.SaveDirectoryChangedRequested += (_, dir) => _settingsStore.Update(s => s.AirDropSaveDirectory = dir);
        _panelView.SendCurrentClipboardRequested += OnSendCurrentClipboardRequested;
        if (onModalDialogStateChanged is not null)
            _panelView.ModalDialogStateChanged += (_, open) => onModalDialogStateChanged(open);
        if (_airDropService.RemoteDesktop is not null)
        {
            _remoteDesktopController = new RemoteDesktopWindowController(
                _airDropService.RemoteDesktop,
                _airDropService,
                _keepAwakeService,
                _clipboardCoordinator,
                _settingsStore,
                ResolvePeerPetVisual,
                _showToast,
                _dispatcher,
                onRemoteSessionStarted);
            _panelView.IsRemoteAuthorizedProvider = _remoteDesktopController.IsDeviceAuthorized;
            _panelView.RemoteControlRequested += OnRemoteControlRequested;
            _panelView.RemoteRevokeAuthRequested += OnRemoteRevokeAuthRequested;
            _panelView.RemoteHostDisconnectRequested += OnRemoteHostDisconnectRequested;
            _panelView.RemoteHostSubtitleToggleRequested += OnRemoteHostSubtitleToggleRequested;
            _panelView.RemoteHostSubtitleQuickTextRequested += OnRemoteHostSubtitleQuickTextRequested;
            _panelView.RemoteShareScopePickRequested += OnRemoteShareScopePickRequested;
            _panelView.RemoteShareScopeClearRequested += OnRemoteShareScopeClearRequested;
            _panelView.RemoteViewerDisconnectRequested += OnRemoteViewerDisconnectRequested;
            _panelView.RemoteViewerWatchRequested += OnRemoteViewerWatchRequested;
            _airDropService.RemoteDesktop.HostSessionStarted += OnRemoteHostSessionStarted;
            _airDropService.RemoteDesktop.HostSessionUpdated += OnRemoteHostSessionUpdated;
            _airDropService.RemoteDesktop.HostSessionEnded += OnRemoteHostSessionEnded;
            _airDropService.RemoteDesktop.HostShareScopeChanged += OnRemoteHostShareScopeChanged;
            _airDropService.RemoteDesktop.HostSubtitleMicStateChanged += OnRemoteHostSubtitleMicStateChanged;
            _airDropService.RemoteDesktop.ViewerSessionsChanged += OnRemoteViewerSessionsChanged;
            _panelView.UpdateRemoteHostStatus(_airDropService.RemoteDesktop.ActiveHostSessionInfo);
            _panelView.UpdateRemoteHostSubtitleMicState(_airDropService.RemoteDesktop.IsHostSubtitleMicActive);
            _panelView.UpdateRemoteShareScope(_airDropService.RemoteDesktop.CurrentHostShareScope);
            _panelView.UpdateRemoteViewerSessions(_airDropService.RemoteDesktop.GetActiveViewerSessionInfos());
        }
        if (_airDropService.Kvm is not null)
        {
            _kvmController = new KvmWindowController(
                _airDropService.Kvm,
                _keepAwakeService,
                _clipboardCoordinator,
                _settingsStore,
                ResolvePeerPetVisual,
                _showToast,
                snap => _panelView.UpdateKvmStatus(snap),
                _dispatcher);
            _panelView.IsKvmAuthorizedProvider = _kvmController.IsDeviceAuthorized;
            _panelView.KvmConnectRequested += OnKvmConnectRequested;
            _panelView.KvmDisconnectRequested += OnKvmDisconnectRequested;
            _panelView.KvmEdgeChangedRequested += OnKvmEdgeChangedRequested;
            _panelView.KvmRevokeAuthRequested += OnKvmRevokeAuthRequested;
        }

        _airDropService.EnabledChanged += OnEnabledChanged;
        _airDropService.ActiveStateChanged += OnActiveStateChanged;
        _airDropService.TransferActivityChanged += OnTransferActivityChanged;
        _airDropService.PeersChanged += OnPeersChanged;
        _airDropService.PeerAvatarUpdated += OnPeerAvatarUpdated;
        _airDropService.IncomingOfferPromptRequired += OnIncomingOfferPromptRequired;
        _airDropService.AutoAcceptedOffer += OnAutoAcceptedOffer;
        _airDropService.ProgressChanged += OnProgressChanged;
        _airDropService.SessionCompleted += OnSessionCompleted;
        _airDropService.StatusErrorOccurred += OnStatusErrorOccurred;
        _airDropService.WebDrop.ClipboardTextReceived += OnWebDropClipboardTextReceived;
        _airDropService.WebDrop.FileReceived += OnWebDropFileReceived;
        _airDropService.WebDrop.FileDownloaded += OnWebDropFileDownloaded;

        _petCatalog.CatalogChanged += OnPetCatalogChanged;

        // Wire global FileDrop on MainWindow in code (keeps MainWindow.xaml under 120-line budget)
        _hostWindow.AllowDrop = true;
        _hostWindow.PreviewDragOver += OnHostPreviewDragOver;
        _hostWindow.Drop += OnHostDrop;
        _panelView.IsVisibleChanged += OnPanelVisibleChanged;

        // Default inactive on startup: activate only when AirDrop panel actually becomes visible
        _airDropService.SetUiOpen(_panelView.IsVisible);
        SyncViewModelStatus();
        RefreshLocalIdentity();
    }

    private void OnPanelVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        _airDropService.SetUiOpen(_panelView.IsVisible);
        SyncViewModelStatus();
    }

    public int OnlinePeerCount => _airDropService.GetPeers().Count;
    public bool IsEnabled => _airDropService.IsEnabled;
    public RemoteDesktopService? RemoteDesktopService => _airDropService.RemoteDesktop;

    public void RefreshLocalIdentity()
    {
        lock (_idLock) { _cachedPetLevel = -1; }
        _airDropService.NotifyLocalIdentityChanged();
        _panelView.RefreshLocalIdentityUi(GetActivePetDefinition());
    }

    public void ToggleEnabled() => _airDropService.SetEnabled(!_airDropService.IsEnabled);

    private GripPetDefinition GetActivePetDefinition() =>
        _petCatalog.GetActivePet(_settingsStore.Current.GripPetId);

    private AirDropLocalIdentity BuildLocalIdentity()
    {
        var pet = GetActivePetDefinition();
        int level = GripPetGrowthService.IsGrowthSupported(pet) ? _petGrowth.GetSnapshot(pet).Level : 0;

        lock (_idLock)
        {
            if (string.Equals(_cachedPetId, pet.Id, StringComparison.OrdinalIgnoreCase) && _cachedPetLevel == level)
                return _cachedIdentity;
        }

        string petHash = string.Empty;
        byte[]? avatarPng = null;
        if (!pet.IsBuiltIn && !string.Equals(pet.Mode, "dots", StringComparison.OrdinalIgnoreCase))
        {
            avatarPng = RenderPetAvatarPng(pet);
            if (avatarPng is { Length: > 0 and <= AirDropConstants.MaxAvatarPayloadBytes })
                petHash = XxHash64.Compute(avatarPng).ToString("x8").Substring(0, 8);
            else
                avatarPng = null;
        }

        var id = new AirDropLocalIdentity
        {
            PetId = pet.Id,
            PetLevel = level,
            PetHash = petHash,
            AvatarPng = avatarPng
        };

        lock (_idLock)
        {
            _cachedPetId = pet.Id;
            _cachedPetLevel = level;
            _cachedIdentity = id;
        }
        return id;
    }

    private static byte[]? RenderPetAvatarPng(GripPetDefinition pet)
    {
        try
        {
            var frames = GripPetRenderer.RenderFrames(pet);
            if (frames.Count == 0) return null;
            var src = frames[0].Image;

            const int targetSize = 48;
            var dv = new DrawingVisual();
            using (var ctx = dv.RenderOpen())
            {
                RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.NearestNeighbor);
                double scale = Math.Min((double)targetSize / Math.Max(1, src.PixelWidth), (double)targetSize / Math.Max(1, src.PixelHeight));
                double dw = src.PixelWidth * scale;
                double dh = src.PixelHeight * scale;
                ctx.DrawImage(src, new Rect((targetSize - dw) / 2.0, (targetSize - dh) / 2.0, dw, dh));
            }

            var rtb = new RenderTargetBitmap(targetSize, targetSize, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    public (GripPetDefinition? BuiltInPet, BitmapSource? CustomAvatar) ResolvePeerPetVisual(string? petId, string? petHash)
    {
        if (!string.IsNullOrWhiteSpace(petHash) && _airDropService.TryGetCachedAvatar(petHash, out var bytes) && bytes is { Length: > 0 })
        {
            var img = ImageHelper.FromPngBytes(bytes, decodePixelWidth: 48);
            if (img is not null) return (null, img);
        }

        if (!string.IsNullOrWhiteSpace(petId))
        {
            var matched = _petCatalog.GetAllPets()
                .FirstOrDefault(p => string.Equals(p.Id, petId!.Trim(), StringComparison.OrdinalIgnoreCase));
            if (matched is not null) return (matched, null);
        }

        return (_petCatalog.GetActivePet("pixel-cat"), null);
    }

    private void OnHostPreviewDragOver(object sender, DragEventArgs e)
    {
        if (!_airDropService.IsEnabled || _viewModel.ScopeMode == ViewScopeMode.AirDrop) return;
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnHostDrop(object sender, DragEventArgs e)
    {
        if (!_airDropService.IsEnabled || _viewModel.ScopeMode == ViewScopeMode.AirDrop) return;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            e.Handled = true;
            _openAirDropTab();
            _airDropService.SetUiOpen(true);
            _panelView.StageDroppedFiles(files);
        }
    }

    private void SyncViewModelStatus()
    {
        int count = _airDropService.GetPeers().Count;
        _viewModel.SyncAirDropStatus(_airDropService.IsEnabled, _airDropService.IsActive, count);
    }

    private void OnActiveStateChanged(object? sender, bool isActive) =>
        _dispatcher.BeginInvoke(() =>
        {
            SyncViewModelStatus();
            _panelView.RefreshEnabledState(_airDropService.IsEnabled);
            if (isActive) _panelView.RefreshPeers();
        });

    private void OnTransferActivityChanged(object? sender, bool active)
    {
        _keepAwakeService.SetTransferHold(active || _airDropService.RemoteDesktop?.HasActiveSession == true);
        _dispatcher.BeginInvoke(() => GripPetActivityBus.SetTransferGlowActive(active));
    }

    private void OnRemoteControlRequested(object? sender, (AirDropPeerNode Peer, RemoteAccessPermission Permission) args)
    {
        if (_remoteDesktopController is not null)
            _ = _remoteDesktopController.ConnectToPeerAsync(args.Peer, args.Permission);
    }

    private void OnRemoteRevokeAuthRequested(object? sender, AirDropPeerNode peer) =>
        _remoteDesktopController?.RevokeDevice(peer);

    private void OnRemoteHostDisconnectRequested(object? sender, EventArgs e) =>
        _remoteDesktopController?.DisconnectActiveHostSession();

    private void OnRemoteHostSubtitleToggleRequested(object? sender, EventArgs e) =>
        _airDropService.RemoteDesktop?.RequestToggleHostSubtitleMic();

    private void OnRemoteHostSubtitleQuickTextRequested(object? sender, EventArgs e) =>
        _airDropService.RemoteDesktop?.RequestHostTypedSubtitle();

    private void OnRemoteHostSubtitleMicStateChanged(object? sender, bool active) =>
        _dispatcher.BeginInvoke(() => _panelView.UpdateRemoteHostSubtitleMicState(active));

    private void OnRemoteShareScopePickRequested(object? sender, EventArgs e)
    {
        var remote = _airDropService.RemoteDesktop;
        if (remote is not null)
            _ = RemoteShareRegionPickerWindow.PickAndApplyAsync(remote, _hostWindow, _onModalDialogStateChanged);
    }

    private void OnRemoteShareScopeClearRequested(object? sender, EventArgs e) =>
        _airDropService.RemoteDesktop?.ClearHostShareScope();

    private void OnRemoteHostShareScopeChanged(object? sender, RemoteShareScope scope) =>
        _dispatcher.BeginInvoke(() => _panelView.UpdateRemoteShareScope(scope));

    private void OnRemoteViewerDisconnectRequested(object? sender, string? hostDeviceId)
    {
        var remote = _airDropService.RemoteDesktop;
        if (remote is null) return;
        if (string.IsNullOrWhiteSpace(hostDeviceId))
            remote.DisconnectAllViewerSessions("ManualDisconnect");
        else
            remote.DisconnectViewerSession(hostDeviceId!, "ManualDisconnect");
    }

    private void OnRemoteViewerWatchRequested(object? sender, string hostDeviceId) =>
        _airDropService.RemoteDesktop?.RequestWatchWindowByHostDeviceId(hostDeviceId);

    private void OnRemoteViewerSessionsChanged(object? sender, EventArgs e) =>
        _dispatcher.BeginInvoke(() =>
            _panelView.UpdateRemoteViewerSessions(_airDropService.RemoteDesktop?.GetActiveViewerSessionInfos()));

    private void OnRemoteHostSessionStarted(object? sender, RemoteHostSessionInfo info) =>
        _dispatcher.BeginInvoke(() => _panelView.UpdateRemoteHostStatus(info));

    private void OnRemoteHostSessionUpdated(object? sender, RemoteHostSessionInfo info) =>
        _dispatcher.BeginInvoke(() => _panelView.UpdateRemoteHostStatus(info));

    private void OnRemoteHostSessionEnded(object? sender, string reason) =>
        _dispatcher.BeginInvoke(() => _panelView.UpdateRemoteHostStatus(null));

    private void OnKvmConnectRequested(object? sender, (AirDropPeerNode Peer, KvmScreenEdge Edge) args)
    {
        if (_kvmController is not null)
            _ = _kvmController.ConnectToPeerAsync(args.Peer, args.Edge);
    }

    private void OnKvmDisconnectRequested(object? sender, EventArgs e) => _kvmController?.Disconnect();
    private void OnKvmEdgeChangedRequested(object? sender, KvmScreenEdge edge) => _kvmController?.SetPeerEdge(edge);
    private void OnKvmRevokeAuthRequested(object? sender, (string DeviceId, string DeviceName) args) =>
        _kvmController?.RevokeDevice(args.DeviceId, args.DeviceName);

    private void OnEnabledChanged(object? sender, bool enabled) =>
        _dispatcher.BeginInvoke(() =>
        {
            SyncViewModelStatus();
            _panelView.RefreshEnabledState(enabled);
        });

    private void OnPeersChanged(object? sender, EventArgs e) =>
        _dispatcher.BeginInvoke(() =>
        {
            SyncViewModelStatus();
            _panelView.RefreshPeers();
        });

    private void OnPeerAvatarUpdated(object? sender, string hash) =>
        _dispatcher.BeginInvoke(() => _panelView.RefreshPeers());

    private void OnPetCatalogChanged(object? sender, EventArgs e) =>
        _dispatcher.BeginInvoke(RefreshLocalIdentity);

    private void OnIncomingOfferPromptRequired(object? sender, AirDropIncomingOfferEventArgs args)
    {
        _dispatcher.BeginInvoke(() =>
        {
            bool panelShowing = _hostWindow.IsVisible &&
                                _viewModel.DisplayMode == WindowDisplayMode.Standard &&
                                _viewModel.ScopeMode == ViewScopeMode.AirDrop;
            if (panelShowing)
            {
                _panelView.EnqueueIncomingOffer(args);
                return;
            }

            var (pet, avatar) = ResolvePeerPetVisual(args.Offer.SenderPetId, args.Offer.SenderPetHash);
            var popup = new AirDropIncomingWindow(args, _airDropService, pet, avatar);
            _incomingPopups[args.Offer.SessionId] = popup;
            popup.Closed += (_, _) => _incomingPopups.Remove(args.Offer.SessionId);
            popup.Show();
        });
    }

    private void OnAutoAcceptedOffer(object? sender, AirDropOffer offer) =>
        _dispatcher.BeginInvoke(() =>
            _showToast(AppLocalization.F("Str_AirDrop_AutoAcceptedFmt", offer.SenderName)));

    private void OnProgressChanged(object? sender, AirDropTransferProgress progress) =>
        _dispatcher.BeginInvoke(() =>
        {
            _panelView.OnTransferProgress(progress);
            if (_incomingPopups.TryGetValue(progress.SessionId, out var popup))
                popup.UpdateProgress(progress);
        });

    public void AppendClipItemAirDropMenu(ContextMenu menu, ClipItemViewModel vm)
    {
        menu.Items.Add(new System.Windows.Controls.Separator());
        var sendRoot = new MenuItem { Header = AppLocalization.T("Str_MenuAirDropSend") };

        var peers = _airDropService.GetPeers();
        foreach (var peer in peers)
        {
            var captured = peer;
            var label = string.IsNullOrWhiteSpace(captured.BestIp)
                ? captured.DeviceName
                : $"{captured.DeviceName} ({captured.BestIp})";
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => _ = SendSavedClipItemToPeerAsync(vm.Id, captured);
            sendRoot.Items.Add(item);
        }

        if (_airDropService.WebDrop.IsRunning)
        {
            var phoneItem = new MenuItem { Header = AppLocalization.T("Str_AirDrop_SendToPhoneWeb") };
            phoneItem.Click += (_, _) => SendSavedClipItemToPhoneWeb(vm.Id);
            sendRoot.Items.Add(phoneItem);
        }

        if (sendRoot.Items.Count == 0)
        {
            var discoverItem = new MenuItem { Header = AppLocalization.T("Str_AirDrop_OpenToDiscover") };
            discoverItem.Click += (_, _) => _openAirDropTab();
            sendRoot.Items.Add(discoverItem);
        }

        menu.Items.Add(sendRoot);
    }

    private void OnSendCurrentClipboardRequested(object? sender, AirDropPeerNode peer)
    {
        var formats = _clipboardCoordinator.CaptureCurrentClipboardFormats();

        // Check copied files / folders FIRST (CF_HDROP is intentionally omitted from non-file clipboard payloads)
        var dropPaths = TryCaptureClipboardFilePaths(formats);
        if (dropPaths.Count > 0)
        {
            _ = _panelView.SendPathsToPeerAsync(peer, dropPaths);
            return;
        }

        string? plainText = null;
        var unicodeFmt = formats?.FirstOrDefault(f => !f.IsCustom && f.FormatId == ClipboardFormatIds.UnicodeText);
        if (unicodeFmt is { RawData.Length: > 0 })
            plainText = ClipContentHelper.DecodeUnicodeClipboardBytes(unicodeFmt.RawData);
        if (string.IsNullOrEmpty(plainText))
        {
            try { if (System.Windows.Clipboard.ContainsText()) plainText = System.Windows.Clipboard.GetText(); } catch { }
        }

        var payloads = AirDropTransferClient.PrepareClipboardFormatsForTransfer(formats);
        if (payloads.Count == 0 && string.IsNullOrEmpty(plainText))
        {
            _showToast(AppLocalization.T("Str_ToastClipboardEmpty"));
            return;
        }

        _ = _panelView.SendClipboardItemToPeerAsync(peer, title: null, plainText, payloads);
    }

    private static List<string> TryCaptureClipboardFilePaths(List<ClipFormatData>? capturedFormats)
    {
        var paths = new List<string>();
        try
        {
            if (System.Windows.Clipboard.ContainsFileDropList())
            {
                var dropList = System.Windows.Clipboard.GetFileDropList();
                if (dropList is not null)
                {
                    foreach (string? p in dropList)
                    {
                        if (!string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                            paths.Add(p!);
                    }
                }
            }
        }
        catch { }

        if (paths.Count == 0 && capturedFormats is not null)
        {
            var dropFmt = capturedFormats.FirstOrDefault(f => !f.IsCustom && f.FormatId == ClipboardFormatIds.HDrop);
            if (dropFmt is { RawData.Length: > 0 })
            {
                foreach (var p in Win32Clipboard.ParseDropFilesBytes(dropFmt.RawData))
                {
                    if (!string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
                        paths.Add(p);
                }
            }
        }

        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task SendSavedClipItemToPeerAsync(long itemId, AirDropPeerNode peer)
    {
        var item = _library.GetItemById(itemId);
        if (item is null) return;
        var formats = _library.GetFormatsForItem(itemId);

        if (item.ContentType == ClipContentType.Files)
        {
            var dropFmt = formats.FirstOrDefault(f => !f.IsCustom && f.FormatId == ClipboardFormatIds.HDrop);
            var paths = dropFmt is null
                ? new List<string>()
                : Win32Clipboard.ParseDropFilesBytes(dropFmt.RawData)
                    .Where(p => File.Exists(p) || Directory.Exists(p))
                    .ToList();
            if (paths.Count == 0)
            {
                _showToast(AppLocalization.T("Str_AirDrop_StatusFailed"));
                return;
            }
            var fileRes = await _airDropService.SendPathsAsync(peer, paths, null, CancellationToken.None);
            _airDropService.RecordHistory(new AirDropHistoryEntry
            {
                IsSending = true,
                PeerName = peer.DeviceName,
                Summary = AppLocalization.F("Str_AirDrop_FilesCountFmt", Math.Max(1, fileRes.FileCount), ClipContentHelper.FormatBytes(fileRes.TotalBytes)),
                StatusText = AppLocalization.T(fileRes.Success ? "Str_AirDrop_StatusDone" : (fileRes.Rejected ? "Str_AirDrop_StatusRejected" : "Str_AirDrop_StatusFailed")),
                SpeedText = fileRes.AverageSpeed > 1 ? $"{ClipContentHelper.FormatBytes((long)fileRes.AverageSpeed)}/s" : string.Empty,
                TimeText = DateTime.Now.ToString("HH:mm"),
                Success = fileRes.Success,
                IsClipboard = false
            });
            _ = _dispatcher.BeginInvoke(() =>
                _showToast(fileRes.Success
                    ? AppLocalization.F("Str_AirDrop_SentDoneFmt", peer.DeviceName)
                    : (fileRes.Error ?? AppLocalization.T("Str_AirDrop_StatusFailed"))));
            return;
        }

        var payloads = AirDropTransferClient.PrepareClipboardFormatsForTransfer(formats);
        if (payloads.Count == 0 && string.IsNullOrEmpty(item.PlainText))
        {
            _showToast(AppLocalization.T("Str_ToastClipboardEmpty"));
            return;
        }

        var res = await _airDropService.SendClipboardItemAsync(peer, item.Title, item.PlainText, payloads, null, CancellationToken.None);
        _airDropService.RecordHistory(new AirDropHistoryEntry
        {
            IsSending = true,
            PeerName = peer.DeviceName,
            Summary = AppLocalization.T("Str_AirDrop_ClipboardItem"),
            StatusText = AppLocalization.T(res.Success ? "Str_AirDrop_StatusDone" : (res.Rejected ? "Str_AirDrop_StatusRejected" : "Str_AirDrop_StatusFailed")),
            TimeText = DateTime.Now.ToString("HH:mm"),
            ClipboardText = item.PlainText,
            Success = res.Success,
            IsClipboard = true
        });
        _ = _dispatcher.BeginInvoke(() =>
            _showToast(res.Success
                ? AppLocalization.F("Str_AirDrop_SentClipDoneFmt", peer.DeviceName)
                : (res.Error ?? AppLocalization.T("Str_AirDrop_StatusFailed"))));
    }

    private void SendSavedClipItemToPhoneWeb(long itemId)
    {
        var item = _library.GetItemById(itemId);
        if (item is null) return;
        if (item.ContentType == ClipContentType.Files)
        {
            var dropFmt = _library.GetFormatsForItem(itemId)
                .FirstOrDefault(f => !f.IsCustom && f.FormatId == ClipboardFormatIds.HDrop);
            var files = dropFmt is null
                ? new List<string>()
                : Win32Clipboard.ParseDropFilesBytes(dropFmt.RawData).Where(File.Exists).ToList();
            if (files.Count > 0)
            {
                int added = _airDropService.WebDrop.AddSharedFiles(files);
                if (added > 0) _showToast(AppLocalization.F("Str_AirDrop_PhoneSharedToastFmt", added));
            }
            return;
        }

        if (!string.IsNullOrEmpty(item.PlainText))
        {
            _airDropService.WebDrop.SetSharedClipboardText(item.PlainText);
            _showToast(AppLocalization.T("Str_AirDrop_PhoneClipShared"));
        }
        else
        {
            _showToast(AppLocalization.T("Str_ToastClipboardEmpty"));
        }
    }

    private void OnSessionCompleted(object? sender, AirDropTransferResult result) =>
        _dispatcher.BeginInvoke(() =>
        {
            _panelView.OnSessionCompleted(result);
            if (!string.IsNullOrEmpty(result.SessionId) && _incomingPopups.TryGetValue(result.SessionId!, out var popup))
                popup.MarkCompleted(result);

            if (result.Success && !result.IsSending &&
                !string.Equals(result.PeerInstanceId, "webdrop", StringComparison.OrdinalIgnoreCase))
            {
                if (result.IsClipboard)
                {
                    string note = AppLocalization.F("Str_AirDrop_ClipSourceNoteFmt", result.PeerName ?? string.Empty);
                    _clipboardCoordinator.SaveReceivedClipboardFormats(
                        result.ClipboardFormats,
                        result.ClipboardText,
                        result.ClipboardTitle,
                        note,
                        _viewModel.ActiveAppKey,
                        _viewModel.ActiveProfileKey);
                    _showToast(AppLocalization.F("Str_AirDrop_IncomingClipSavedFmt", result.PeerName ?? string.Empty));
                }
                else
                {
                    _showToast(AppLocalization.F("Str_AirDrop_IncomingDoneFmt", result.PeerName ?? string.Empty, Math.Max(1, result.FileCount)));
                }
            }
        });

    private void OnWebDropFileReceived(string filePath, long size) =>
        _dispatcher.BeginInvoke(() =>
            _showToast(AppLocalization.F("Str_AirDrop_PhoneFileRecvFmt", Path.GetFileName(filePath))));

    private void OnWebDropFileDownloaded(string filePath, long size) =>
        _dispatcher.BeginInvoke(() =>
            _showToast(AppLocalization.F("Str_AirDrop_PhoneFileDownloadedFmt", Path.GetFileName(filePath))));

    private void OnWebDropClipboardTextReceived(string text) =>
        _dispatcher.BeginInvoke(() =>
        {
            string peerLabel = AppLocalization.T("Str_AirDrop_PhonePeerLabel");
            _clipboardCoordinator.SaveReceivedClipboardText(
                text,
                title: null,
                note: AppLocalization.F("Str_AirDrop_ClipSourceNoteFmt", peerLabel),
                targetAppKey: _viewModel.ActiveAppKey,
                targetProfileKey: _viewModel.ActiveProfileKey);
            _airDropService.RecordHistory(new AirDropHistoryEntry
            {
                IsSending = false,
                PeerName = peerLabel,
                Summary = AppLocalization.T("Str_AirDrop_ClipboardItem"),
                StatusText = AppLocalization.T("Str_AirDrop_StatusDone"),
                TimeText = DateTime.Now.ToString("HH:mm"),
                ClipboardText = text,
                Success = true,
                IsClipboard = true
            });
            _showToast(AppLocalization.T("Str_AirDrop_PhoneClipSaved"));
        });

    private void OnStatusErrorOccurred(object? sender, string message) =>
        _dispatcher.BeginInvoke(() => _showToast(message));

    public void Dispose()
    {
        _keepAwakeService.SetTransferHold(false);
        GripPetActivityBus.SetTransferGlowActive(false);
        _airDropService.EnabledChanged -= OnEnabledChanged;
        _airDropService.ActiveStateChanged -= OnActiveStateChanged;
        _airDropService.TransferActivityChanged -= OnTransferActivityChanged;
        _airDropService.PeersChanged -= OnPeersChanged;
        _airDropService.PeerAvatarUpdated -= OnPeerAvatarUpdated;
        _airDropService.IncomingOfferPromptRequired -= OnIncomingOfferPromptRequired;
        _airDropService.AutoAcceptedOffer -= OnAutoAcceptedOffer;
        _airDropService.ProgressChanged -= OnProgressChanged;
        _airDropService.SessionCompleted -= OnSessionCompleted;
        _airDropService.StatusErrorOccurred -= OnStatusErrorOccurred;
        _airDropService.WebDrop.ClipboardTextReceived -= OnWebDropClipboardTextReceived;
        _airDropService.WebDrop.FileReceived -= OnWebDropFileReceived;
        _airDropService.WebDrop.FileDownloaded -= OnWebDropFileDownloaded;
        _panelView.SendCurrentClipboardRequested -= OnSendCurrentClipboardRequested;
        _panelView.RemoteControlRequested -= OnRemoteControlRequested;
        _panelView.RemoteRevokeAuthRequested -= OnRemoteRevokeAuthRequested;
        _panelView.RemoteHostDisconnectRequested -= OnRemoteHostDisconnectRequested;
        _panelView.RemoteHostSubtitleToggleRequested -= OnRemoteHostSubtitleToggleRequested;
        _panelView.RemoteHostSubtitleQuickTextRequested -= OnRemoteHostSubtitleQuickTextRequested;
        _panelView.RemoteShareScopePickRequested -= OnRemoteShareScopePickRequested;
        _panelView.RemoteShareScopeClearRequested -= OnRemoteShareScopeClearRequested;
        _panelView.RemoteViewerDisconnectRequested -= OnRemoteViewerDisconnectRequested;
        _panelView.RemoteViewerWatchRequested -= OnRemoteViewerWatchRequested;
        if (_airDropService.RemoteDesktop is not null)
        {
            _airDropService.RemoteDesktop.HostSessionStarted -= OnRemoteHostSessionStarted;
            _airDropService.RemoteDesktop.HostSessionUpdated -= OnRemoteHostSessionUpdated;
            _airDropService.RemoteDesktop.HostSessionEnded -= OnRemoteHostSessionEnded;
            _airDropService.RemoteDesktop.HostShareScopeChanged -= OnRemoteHostShareScopeChanged;
            _airDropService.RemoteDesktop.HostSubtitleMicStateChanged -= OnRemoteHostSubtitleMicStateChanged;
            _airDropService.RemoteDesktop.ViewerSessionsChanged -= OnRemoteViewerSessionsChanged;
        }
        _panelView.KvmConnectRequested -= OnKvmConnectRequested;
        _panelView.KvmDisconnectRequested -= OnKvmDisconnectRequested;
        _panelView.KvmEdgeChangedRequested -= OnKvmEdgeChangedRequested;
        _panelView.KvmRevokeAuthRequested -= OnKvmRevokeAuthRequested;
        _panelView.IsRemoteAuthorizedProvider = null;
        _panelView.IsKvmAuthorizedProvider = null;
        _kvmController?.Dispose();
        _remoteDesktopController?.Dispose();
        _petCatalog.CatalogChanged -= OnPetCatalogChanged;
        _hostWindow.PreviewDragOver -= OnHostPreviewDragOver;
        _hostWindow.Drop -= OnHostDrop;
        _panelView.IsVisibleChanged -= OnPanelVisibleChanged;

        foreach (var popup in _incomingPopups.Values.ToList())
        {
            try { popup.Close(); } catch { }
        }
        _incomingPopups.Clear();
    }
}
