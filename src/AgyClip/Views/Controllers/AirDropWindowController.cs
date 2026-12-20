using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.ViewModels;
using AgyClip.Views.Controls;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;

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
    private readonly MainViewModel _viewModel;
    private readonly IGripPetCatalogService _petCatalog;
    private readonly IGripPetGrowthService _petGrowth;
    private readonly IAppSettingsStore _settingsStore;
    private readonly AirDropPanelView _panelView;
    private readonly Action<string> _showToast;
    private readonly Action _openAirDropTab;
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, AirDropIncomingWindow> _incomingPopups = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _idLock = new();

    private string _cachedPetId = string.Empty;
    private int _cachedPetLevel = -1;
    private AirDropLocalIdentity _cachedIdentity = new();

    public AirDropWindowController(
        Window hostWindow,
        AirDropService airDropService,
        KeepAwakeService keepAwakeService,
        MainViewModel viewModel,
        IGripPetCatalogService petCatalog,
        IGripPetGrowthService petGrowth,
        IAppSettingsStore settingsStore,
        AirDropPanelView panelView,
        Action<string> showToast,
        Action openAirDropTab)
    {
        _hostWindow = hostWindow;
        _airDropService = airDropService;
        _keepAwakeService = keepAwakeService;
        _viewModel = viewModel;
        _petCatalog = petCatalog;
        _petGrowth = petGrowth;
        _settingsStore = settingsStore;
        _panelView = panelView;
        _showToast = showToast;
        _openAirDropTab = openAirDropTab;
        _dispatcher = hostWindow.Dispatcher;

        _airDropService.LocalIdentityProvider = BuildLocalIdentity;
        _panelView.Initialize(_airDropService, ResolvePeerPetVisual, _showToast);
        _panelView.DeviceNameChangedRequested += (_, name) => _settingsStore.Update(s => s.AirDropDeviceName = name);
        _panelView.SaveDirectoryChangedRequested += (_, dir) => _settingsStore.Update(s => s.AirDropSaveDirectory = dir);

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
        _keepAwakeService.SetTransferHold(active);
        _dispatcher.BeginInvoke(() => GripPetActivityBus.SetTransferGlowActive(active));
    }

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

    private void OnSessionCompleted(object? sender, AirDropTransferResult result) =>
        _dispatcher.BeginInvoke(() =>
        {
            _panelView.OnSessionCompleted(result);
            if (!string.IsNullOrEmpty(result.SessionId) && _incomingPopups.TryGetValue(result.SessionId!, out var popup))
                popup.MarkCompleted(result);

            if (result.Success && !result.IsSending)
            {
                if (result.IsClipboard && result.ClipboardText is not null)
                {
                    try { System.Windows.Clipboard.SetText(result.ClipboardText); } catch { }
                    _showToast(AppLocalization.F("Str_AirDrop_IncomingClipDoneFmt", result.PeerName ?? string.Empty));
                }
                else
                {
                    _showToast(AppLocalization.F("Str_AirDrop_IncomingDoneFmt", result.PeerName ?? string.Empty, Math.Max(1, result.FileCount)));
                }
            }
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
