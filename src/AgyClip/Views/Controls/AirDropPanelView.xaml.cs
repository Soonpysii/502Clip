using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Views.Controllers;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ContextMenu = System.Windows.Controls.ContextMenu;
using Cursors = System.Windows.Input.Cursors;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;
using Forms = System.Windows.Forms;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MenuItem = System.Windows.Controls.MenuItem;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using UserControl = System.Windows.Controls.UserControl;

namespace AgyClip.Views.Controls;

public partial class AirDropPanelView : UserControl
{
    private sealed class PeerOrbVisual
    {
        public AirDropPeerNode Peer = new();
        public FrameworkElement Container = null!;
        public OrbProgressRing Ring = null!;
        public Border Circle = null!;
        public GripPetControl PetControl = null!;
        public Image AvatarImg = null!;
        public TextBlock NameText = null!;
        public TextBlock MetaText = null!;
        public Brush AccentBrush = Brushes.Orange;
        public ScaleTransform Scale = null!;
        public bool Transferring;
        public bool IsSending;
        public bool WaitingAccept;
        public double SpeedBytesPerSec;
        public string SpeedText = string.Empty;
        public string RenderedPetId = string.Empty;
        public string RenderedPetHash = string.Empty;
        public bool HasCustomAvatar;
    }

    private const double OrbBoxW = 108.0;
    private const double OrbBoxH = 108.0;
    private const double OrbCenterX = 54.0;
    private const double OrbCenterY = 39.0;
    private const double SelfOrbSize = 70.0;

    private static readonly Color[] Palette =
    {
        Color.FromRgb(0x2F, 0x80, 0xED),
        Color.FromRgb(0x2F, 0x9E, 0x66),
        Color.FromRgb(0xE6, 0x7E, 0x22),
        Color.FromRgb(0x9B, 0x51, 0xE0),
        Color.FromRgb(0xD6, 0x45, 0x7A),
        Color.FromRgb(0x16, 0xA2, 0xB8)
    };

    private readonly Dictionary<string, PeerOrbVisual> _orbs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<AirDropIncomingOfferEventArgs> _incomingQueue = new();
    private readonly DispatcherTimer _animTimer;
    private readonly DispatcherTimer _nameDebounceTimer;
    private readonly DispatcherTimer _phoneProgressHideTimer;

    private AirDropService? _service;
    private Func<string?, string?, (GripPetDefinition? BuiltInPet, BitmapSource? CustomAvatar)>? _petResolver;
    private Action<string>? _showToast;
    private AirDropPeerNode? _selectedPeer;
    private AirDropPeerNode? _dragHoverPeer;
    private AirDropIncomingOfferEventArgs? _currentIncoming;
    private CancellationTokenSource? _activeSendCts;
    private List<string> _stagedFiles = new();
    private bool _sending;
    private bool _isLoadingName;
    private bool _isUpdatingKvmUi;
    private KvmStatusSnapshot _kvmStatus = new();
    private RemoteHostSessionInfo? _remoteHostSession;
    private RemoteShareScope _hostShareScope = RemoteShareScope.FullScreen;
    private IReadOnlyList<RemoteViewerSessionInfo> _remoteViewerSessions = Array.Empty<RemoteViewerSessionInfo>();
    private double _ripplePhase;
    private double _linkPhase;
    private PeerOrbVisual? _linkVisual;
    private Point _arcStart, _arcCtrl, _arcEnd;

    public bool IsMouseOverTextInput =>
        DeviceNameBox.IsMouseOver || JoinSsidBox.IsMouseOver || JoinPassBox.IsMouseOver ||
        HotspotSsidBox.IsMouseOver || HotspotPassBox.IsMouseOver || PhoneUrlBox.IsMouseOver;

    public event EventHandler<(bool Focused, UIElement? Target)>? TextInputFocusChanged;
    public event EventHandler<bool>? ModalDialogStateChanged;
    public event EventHandler<string>? DeviceNameChangedRequested;
    public event EventHandler<string>? SaveDirectoryChangedRequested;
    public event EventHandler<AirDropPeerNode>? SendCurrentClipboardRequested;
    public event EventHandler<(AirDropPeerNode Peer, RemoteAccessPermission Permission)>? RemoteControlRequested;
    public event EventHandler<AirDropPeerNode>? RemoteRevokeAuthRequested;
    public event EventHandler? RemoteHostDisconnectRequested;
    public event EventHandler? RemoteHostSubtitleToggleRequested;
    public event EventHandler? RemoteHostSubtitleQuickTextRequested;
    public event EventHandler? RemoteShareScopePickRequested;
    public event EventHandler? RemoteShareScopeClearRequested;
    public event EventHandler<string?>? RemoteViewerDisconnectRequested;
    public event EventHandler<string>? RemoteViewerWatchRequested;
    public event EventHandler<(AirDropPeerNode Peer, KvmScreenEdge Edge)>? KvmConnectRequested;
    public event EventHandler? KvmDisconnectRequested;
    public event EventHandler<KvmScreenEdge>? KvmEdgeChangedRequested;
    public event EventHandler<(string DeviceId, string DeviceName)>? KvmRevokeAuthRequested;
    public Func<string?, bool>? IsRemoteAuthorizedProvider { get; set; }
    public Func<string?, bool>? IsKvmAuthorizedProvider { get; set; }

    public AirDropPanelView()
    {
        InitializeComponent();
        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _animTimer.Tick += OnAnimTick;
        _nameDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _nameDebounceTimer.Tick += (_, _) => { _nameDebounceTimer.Stop(); ApplyDeviceName(); };
        _phoneProgressHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        _phoneProgressHideTimer.Tick += (_, _) => { _phoneProgressHideTimer.Stop(); PhoneTransferProgressCard.Visibility = Visibility.Collapsed; };

        IsVisibleChanged += (_, _) =>
        {
            UpdateTimerState();
            if (IsVisible) { UpdateLocalUi(); RefreshPeers(); }
            else
            {
                _nameDebounceTimer.Stop();
                ApplyDeviceName(restoreIfEmpty: true);
                if (IsKeyboardFocusWithin) TextInputFocusChanged?.Invoke(this, (false, null));
            }
        };
        Loaded += (_, _) => { UpdateLocalUi(); RefreshPeers(); UpdateTimerState(); };
        Unloaded += (_, _) => _animTimer.Stop();
    }

    public void Initialize(
        AirDropService service,
        Func<string?, string?, (GripPetDefinition? BuiltInPet, BitmapSource? CustomAvatar)> petResolver,
        Action<string> showToast)
    {
        _service = service;
        _petResolver = petResolver;
        _showToast = showToast;
        _service.WifiDirect.StatusMessageChanged += msg =>
            Dispatcher.BeginInvoke(() => { SetStatusText(WifiHostStatusText, msg); UpdateHotspotButtons(); });
        _service.WebDrop.SharedItemsChanged += () =>
            Dispatcher.BeginInvoke(RefreshPhoneSharedList);
        _service.WebDrop.TransferProgressChanged += p =>
            Dispatcher.BeginInvoke(() => OnPhoneTransferProgress(p));
        _service.WebDrop.ReceivedItemsChanged += () =>
            Dispatcher.BeginInvoke(RefreshPhoneReceivedList);

        UpdateLocalUi();
        RefreshEnabledState(_service.IsEnabled);
        RefreshPeers();
    }

    public void RefreshLocalIdentityUi(GripPetDefinition activePet)
    {
        SelfPetControl.Pet = activePet;
        UpdateLocalUi();
    }

    public void RefreshEnabledState(bool enabled)
    {
        _isLoadingName = true;
        try
        {
            AirDropEnabledToggle.IsChecked = enabled;
            PowerDot.Fill = (Brush)FindResource(enabled ? "SuccessBrush" : "TextMutedBrush");
            PowerLabel.Text = AppLocalization.T(enabled ? "Str_AirDrop_EnabledShort" : "Str_AirDrop_DisabledShort");
            DisabledOverlay.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        }
        finally { _isLoadingName = false; }

        if (!enabled)
        {
            PhoneQrCard.Visibility = Visibility.Collapsed;
            OfflineWifiCard.Visibility = Visibility.Collapsed;
            KvmConfigCard.Visibility = Visibility.Collapsed;
            HistoryPanel.Visibility = Visibility.Collapsed;
            _service?.WebDrop.Stop();
        }
        SyncOverlayCanvasVisibility();
        UpdateTimerState();
        UpdateLocalUi();
    }

    public void StageDroppedFiles(IEnumerable<string> paths)
    {
        _stagedFiles = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        UpdateStagedBanner();
    }

    private void UpdateStagedBanner()
    {
        if (_stagedFiles.Count == 0)
        {
            StagedFilesBanner.Visibility = Visibility.Collapsed;
            return;
        }
        StagedFilesBanner.Visibility = Visibility.Visible;
        StagedFilesText.Text = AppLocalization.F("Str_AirDrop_StagedFilesFmt", _stagedFiles.Count);
        SendStagedBtn.Visibility = _selectedPeer is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateLocalUi()
    {
        if (_service is null) return;
        _isLoadingName = true;
        try
        {
            if (!DeviceNameBox.IsFocused)
                DeviceNameBox.Text = _service.GetEffectiveDeviceName();
            var eps = _service.GetLocalEndpoints();
            SelfIpText.Text = eps.Count > 0 ? eps[0].Ip : "127.0.0.1";
        }
        finally { _isLoadingName = false; }
        UpdateRemoteHostStatusUi();
        UpdateRemoteShareScopeUi();
        UpdateRemoteViewerStatusUi();
    }

    private void UpdateTimerState()
    {
        bool shouldRun = IsVisible && _service?.IsEnabled == true;
        if (shouldRun && !_animTimer.IsEnabled) _animTimer.Start();
        else if (!shouldRun && _animTimer.IsEnabled) _animTimer.Stop();
    }

    public void RefreshPeers()
    {
        if (_service is null) return;
        var peers = _service.GetPeers();
        var alive = new HashSet<string>(peers.Select(p => p.InstanceId), StringComparer.OrdinalIgnoreCase);

        foreach (var id in _orbs.Keys.ToList())
        {
            if (alive.Contains(id)) continue;
            OrbCanvas.Children.Remove(_orbs[id].Container);
            _orbs.Remove(id);
            if (_selectedPeer?.InstanceId.Equals(id, StringComparison.OrdinalIgnoreCase) == true) _selectedPeer = null;
            if (_dragHoverPeer?.InstanceId.Equals(id, StringComparison.OrdinalIgnoreCase) == true) _dragHoverPeer = null;
        }

        bool hadNew = false;
        foreach (var peer in peers)
        {
            if (_orbs.TryGetValue(peer.InstanceId, out var vis))
            {
                vis.Peer = peer;
                if (_selectedPeer?.InstanceId.Equals(peer.InstanceId, StringComparison.OrdinalIgnoreCase) == true)
                    _selectedPeer = peer;
            }
            else
            {
                vis = CreatePeerOrb(peer);
                _orbs[peer.InstanceId] = vis;
                OrbCanvas.Children.Add(vis.Container);
                hadNew = true;
            }
            UpdatePeerOrbContent(vis);
            ApplySelectionStyle(vis);
        }

        if (hadNew && OfflineWifiCard.Visibility == Visibility.Visible)
        {
            OfflineWifiCard.Visibility = Visibility.Collapsed;
            _showToast?.Invoke(AppLocalization.F("Str_AirDrop_PeerFoundFmt", peers[0].DeviceName));
        }

        SyncOverlayCanvasVisibility();
        UpdateStagedBanner();
        UpdateHotspotButtons();
        UpdateKvmPanelUi();
        ApplyCanvasLayout();
        UpdateStatusText();
    }

    private PeerOrbVisual CreatePeerOrb(AirDropPeerNode peer)
    {
        Color color = Palette[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(peer.DeviceId) % (uint)Palette.Length];
        var accent = new SolidColorBrush(color);
        accent.Freeze();
        var tint = new SolidColorBrush(Color.FromArgb(26, color.R, color.G, color.B));
        tint.Freeze();

        var container = new Grid { Width = OrbBoxW, Height = OrbBoxH, Background = Brushes.Transparent, Cursor = Cursors.Hand, RenderTransformOrigin = new Point(0.5, 0.4) };
        var scale = new ScaleTransform(1, 1);
        container.RenderTransform = scale;

        var ring = new OrbProgressRing { Width = 78, Height = 78, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, StrokeThickness = 2.5, RingBrush = accent };
        ring.SetResourceReference(OrbProgressRing.TrackBrushProperty, "BorderSubtleBrush");

        var circle = new Border
        {
            Width = 68, Height = 68, CornerRadius = new CornerRadius(34),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 5, 0, 0), Background = tint, BorderBrush = accent, BorderThickness = new Thickness(1.6)
        };

        var petHost = new Grid { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var petControl = new GripPetControl { IsHorizontalGrip = false, PetSize = 36, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var avatarImg = new Image { Width = 36, Height = 36, Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(avatarImg, BitmapScalingMode.NearestNeighbor);
        petHost.Children.Add(petControl);
        petHost.Children.Add(avatarImg);
        circle.Child = petHost;

        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 78, 0, 0), Width = OrbBoxW };
        var nameText = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = OrbBoxW - 4 };
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var metaText = new TextBlock { FontSize = 9.5, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = OrbBoxW - 4 };
        metaText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        labels.Children.Add(nameText);
        labels.Children.Add(metaText);

        container.Children.Add(ring);
        container.Children.Add(circle);
        container.Children.Add(labels);

        var vis = new PeerOrbVisual
        {
            Peer = peer, Container = container, Ring = ring, Circle = circle,
            PetControl = petControl, AvatarImg = avatarImg, NameText = nameText,
            MetaText = metaText, AccentBrush = accent, Scale = scale
        };

        container.AllowDrop = true;
        container.MouseLeftButtonDown += (_, e) =>
        {
            _selectedPeer = vis.Peer;
            foreach (var v in _orbs.Values) ApplySelectionStyle(v);
            UpdateStagedBanner();
            UpdateStatusText();
            UpdateLinkLine();
            if (e.ClickCount == 2)
                PickAndSendFilesToPeer(vis.Peer);
            else if (_stagedFiles.Count > 0)
            {
                var files = _stagedFiles.ToList();
                _stagedFiles.Clear();
                UpdateStagedBanner();
                _ = SendPathsToPeerAsync(vis.Peer, files);
            }
            e.Handled = true;
        };
        container.MouseRightButtonUp += (_, e) =>
        {
            _selectedPeer = vis.Peer;
            foreach (var v in _orbs.Values) ApplySelectionStyle(v);
            UpdateLinkLine();
            ShowPeerContextMenu(container, vis.Peer);
            e.Handled = true;
        };
        container.DragEnter += (_, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) { _dragHoverPeer = vis.Peer; vis.Scale.ScaleX = vis.Scale.ScaleY = 1.08; e.Effects = DragDropEffects.Copy; UpdateLinkLine(); e.Handled = true; } };
        container.DragOver += (_, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.Copy; e.Handled = true; } };
        container.DragLeave += (_, _) => { if (_dragHoverPeer?.InstanceId == vis.Peer.InstanceId) { _dragHoverPeer = null; vis.Scale.ScaleX = vis.Scale.ScaleY = 1.0; UpdateLinkLine(); } };
        container.Drop += (_, e) =>
        {
            _dragHoverPeer = null;
            vis.Scale.ScaleX = vis.Scale.ScaleY = 1.0;
            if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                _selectedPeer = vis.Peer;
                _stagedFiles.Clear();
                UpdateStagedBanner();
                _ = SendPathsToPeerAsync(vis.Peer, files);
                e.Handled = true;
            }
            UpdateLinkLine();
        };
        return vis;
    }

    private void ShowPeerContextMenu(UIElement target, AirDropPeerNode peer)
    {
        if (_service is null) return;
        var menu = new ContextMenu();
        ContextMenuDismissHelper.AttachOutsideClickDismiss(menu);

        var sendFiles = new MenuItem { Header = AppLocalization.T("Str_AirDrop_PeerSendFiles") };
        sendFiles.Click += (_, _) => PickAndSendFilesToPeer(peer);
        menu.Items.Add(sendFiles);

        var sendClip = new MenuItem { Header = AppLocalization.T("Str_AirDrop_PeerSendClipboard") };
        sendClip.Click += (_, _) => SendClipboardToPeer(peer);
        menu.Items.Add(sendClip);

        menu.Items.Add(new Separator());

        bool isRemoteHostPeer = _remoteHostSession is not null &&
                                string.Equals(_remoteHostSession.ViewerDeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase);
        var activeViewer = FindActiveViewerSession(peer.DeviceId);
        if (isRemoteHostPeer)
        {
            var disconnectRemote = new MenuItem { Header = AppLocalization.T("Str_Remote_MenuDisconnectHost") };
            disconnectRemote.Click += (_, _) => RemoteHostDisconnectRequested?.Invoke(this, EventArgs.Empty);
            menu.Items.Add(disconnectRemote);
        }
        else if (activeViewer is not null)
        {
            var watchRemote = new MenuItem { Header = AppLocalization.T("Str_Remote_MenuWatchViewer") };
            watchRemote.Click += (_, _) => RemoteViewerWatchRequested?.Invoke(this, peer.DeviceId);
            menu.Items.Add(watchRemote);

            var disconnectViewer = new MenuItem { Header = AppLocalization.T("Str_Remote_MenuDisconnectViewer") };
            disconnectViewer.Click += (_, _) => RemoteViewerDisconnectRequested?.Invoke(this, peer.DeviceId);
            menu.Items.Add(disconnectViewer);
        }
        else
        {
            var remoteCtrl = new MenuItem { Header = AppLocalization.T("Str_Remote_MenuControl") };
            remoteCtrl.Click += (_, _) => RemoteControlRequested?.Invoke(this, (peer, RemoteAccessPermission.Control));
            menu.Items.Add(remoteCtrl);

            var remoteView = new MenuItem { Header = AppLocalization.T("Str_Remote_MenuViewOnly") };
            remoteView.Click += (_, _) => RemoteControlRequested?.Invoke(this, (peer, RemoteAccessPermission.ViewOnly));
            menu.Items.Add(remoteView);
        }

        if (IsRemoteAuthorizedProvider?.Invoke(peer.DeviceId) == true)
        {
            var revokeRemote = new MenuItem { Header = AppLocalization.T("Str_Remote_MenuRevokeAuth") };
            revokeRemote.Click += (_, _) => RemoteRevokeAuthRequested?.Invoke(this, peer);
            menu.Items.Add(revokeRemote);
        }

        bool isKvmPaired = _kvmStatus.State != KvmConnectionState.Disconnected &&
                           string.Equals(_kvmStatus.PeerDeviceId, peer.DeviceId, StringComparison.OrdinalIgnoreCase);
        var kvmItem = new MenuItem { Header = AppLocalization.T(isKvmPaired ? "Str_Kvm_MenuDisconnect" : "Str_Kvm_MenuConnect") };
        kvmItem.Click += (_, _) =>
        {
            if (isKvmPaired)
            {
                KvmDisconnectRequested?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                _selectedPeer = peer;
                foreach (var v in _orbs.Values) ApplySelectionStyle(v);
                PhoneQrCard.Visibility = Visibility.Collapsed;
                OfflineWifiCard.Visibility = Visibility.Collapsed;
                HistoryPanel.Visibility = Visibility.Collapsed;
                KvmConfigCard.Visibility = Visibility.Visible;
                UpdateKvmPanelUi();
                SyncOverlayCanvasVisibility();
            }
        };
        menu.Items.Add(kvmItem);

        if (IsKvmAuthorizedProvider?.Invoke(peer.DeviceId) == true)
        {
            var revokeKvm = new MenuItem { Header = AppLocalization.T("Str_Kvm_MenuRevokeAuth") };
            revokeKvm.Click += (_, _) => KvmRevokeAuthRequested?.Invoke(this, (peer.DeviceId, peer.DeviceName));
            menu.Items.Add(revokeKvm);
        }

        menu.Items.Add(new Separator());

        var trustItem = new MenuItem { Header = AppLocalization.T("Str_AirDrop_PeerTrust"), IsCheckable = true, IsChecked = _service.IsDeviceTrusted(peer.DeviceId) };
        trustItem.Click += (_, _) =>
        {
            if (trustItem.IsChecked) _service.TrustDevice(peer.DeviceId);
            else _service.UntrustDevice(peer.DeviceId);
        };
        menu.Items.Add(trustItem);

        menu.PlacementTarget = target;
        menu.IsOpen = true;
    }

    private void UpdatePeerOrbContent(PeerOrbVisual vis)
    {
        vis.NameText.Text = vis.Peer.DeviceName;
        string link = vis.Peer.IsLoopbackSameMachine ? AppLocalization.T("Str_AirDrop_LinkLoopback")
            : vis.Peer.IsWifi ? AppLocalization.T("Str_AirDrop_LinkWifi")
            : AppLocalization.T("Str_AirDrop_LinkWired");
        string ip = vis.Peer.IsLoopbackSameMachine
            ? $"127.0.0.1:{vis.Peer.TcpPort}"
            : (!string.IsNullOrWhiteSpace(vis.Peer.BestIp) ? vis.Peer.BestIp : vis.Peer.IpLabel);
        bool isRemoteHostPeer = _remoteHostSession is not null &&
                                string.Equals(_remoteHostSession.ViewerDeviceId, vis.Peer.DeviceId, StringComparison.OrdinalIgnoreCase);
        var activeViewer = FindActiveViewerSession(vis.Peer.DeviceId);
        bool isKvmPeer = _kvmStatus.State is KvmConnectionState.ConnectedIdle or KvmConnectionState.ControllingPeer or KvmConnectionState.ControlledByPeer &&
                         string.Equals(_kvmStatus.PeerDeviceId, vis.Peer.DeviceId, StringComparison.OrdinalIgnoreCase);
        if (activeViewer is not null)
        {
            vis.MetaText.Text = AppLocalization.T(activeViewer.Permission == RemoteAccessPermission.Control
                ? "Str_Remote_OrbControlling"
                : "Str_Remote_OrbViewing");
            vis.MetaText.SetResourceReference(TextBlock.ForegroundProperty, "BrandOrangeBrush");
        }
        else if (isRemoteHostPeer)
        {
            vis.MetaText.Text = AppLocalization.T("Str_Remote_OrbControllingHost");
            vis.MetaText.SetResourceReference(TextBlock.ForegroundProperty, "BrandOrangeBrush");
        }
        else
        {
            vis.MetaText.Text = isKvmPeer
                ? $"{FormatEdgeArrow(_kvmStatus.PeerEdge)} {AppLocalization.T("Str_Kvm_OrbTag")}"
                : ip;
            vis.MetaText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        }
        ApplySelectionStyle(vis);
        string spd = AirDropPeerNode.FormatSpeed(vis.Peer.LinkSpeedMbps);
        vis.Container.ToolTip = string.IsNullOrEmpty(spd)
            ? $"{vis.Peer.DeviceName}\n{ip} · {link}"
            : $"{vis.Peer.DeviceName}\n{ip} · {spd} {link}";

        if (_petResolver is not null)
        {
            bool needsPetRefresh = vis.RenderedPetId != vis.Peer.PetId || vis.RenderedPetHash != vis.Peer.PetHash || (!string.IsNullOrEmpty(vis.Peer.PetHash) && !vis.HasCustomAvatar);
            if (needsPetRefresh)
            {
                var (builtIn, custom) = _petResolver(vis.Peer.PetId, vis.Peer.PetHash);
                vis.RenderedPetId = vis.Peer.PetId;
                vis.RenderedPetHash = vis.Peer.PetHash;
                if (custom is not null)
                {
                    vis.PetControl.Visibility = Visibility.Collapsed;
                    vis.AvatarImg.Source = custom;
                    vis.AvatarImg.Visibility = Visibility.Visible;
                    vis.HasCustomAvatar = true;
                }
                else if (builtIn is not null)
                {
                    vis.AvatarImg.Visibility = Visibility.Collapsed;
                    vis.PetControl.Pet = builtIn;
                    vis.PetControl.Visibility = Visibility.Visible;
                    vis.HasCustomAvatar = false;
                }
            }
        }
    }

    private void ApplySelectionStyle(PeerOrbVisual vis)
    {
        bool sel = _selectedPeer?.InstanceId.Equals(vis.Peer.InstanceId, StringComparison.OrdinalIgnoreCase) == true;
        bool isRemoteActive = IsPeerInActiveRemoteSession(vis.Peer.DeviceId);
        if (isRemoteActive)
            vis.Circle.SetResourceReference(Border.BorderBrushProperty, "BrandOrangeBrush");
        else
            vis.Circle.BorderBrush = vis.AccentBrush;
        vis.Circle.BorderThickness = new Thickness(sel || isRemoteActive ? 2.4 : 1.5);
    }

    private RemoteViewerSessionInfo? FindActiveViewerSession(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || _remoteViewerSessions.Count == 0)
            return null;
        for (int i = 0; i < _remoteViewerSessions.Count; i++)
        {
            if (string.Equals(_remoteViewerSessions[i].HostDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                return _remoteViewerSessions[i];
        }
        return null;
    }

    private bool IsPeerInActiveRemoteSession(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;
        if (_remoteHostSession is not null &&
            string.Equals(_remoteHostSession.ViewerDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            return true;
        return FindActiveViewerSession(deviceId) is not null;
    }

    private void ApplyCanvasLayout()
    {
        double w = OrbCanvas.ActualWidth;
        double h = OrbCanvas.ActualHeight;
        if (w <= 10 || h <= 10) return;

        double cx = w / 2.0;
        double cy = h / 2.0;
        Canvas.SetLeft(SelfOrbGroup, cx - SelfOrbGroup.Width / 2.0);
        Canvas.SetTop(SelfOrbGroup, cy - SelfOrbSize / 2.0);
        Canvas.SetLeft(SelfRipple1, cx - SelfRipple1.Width / 2.0);
        Canvas.SetTop(SelfRipple1, cy - SelfRipple1.Height / 2.0);
        Canvas.SetLeft(SelfRipple2, cx - SelfRipple2.Width / 2.0);
        Canvas.SetTop(SelfRipple2, cy - SelfRipple2.Height / 2.0);

        double rx = Math.Max(68, w / 2.0 - 56);
        double ry = Math.Max(62, h / 2.0 - 62);
        SetEllipse(OrbitRingOuter, cx, cy, rx, ry);
        SetEllipse(OrbitRingInner, cx, cy, rx * 0.62, ry * 0.62);

        var list = _orbs.Values.ToList();
        for (int i = 0; i < list.Count; i++)
        {
            double angle = -90.0 + i * 360.0 / list.Count;
            double rad = angle * Math.PI / 180.0;
            double x = Net48Compat.Clamp(cx + rx * Math.Cos(rad), OrbCenterX, Math.Max(OrbCenterX, w - OrbCenterX));
            double y = Net48Compat.Clamp(cy + ry * Math.Sin(rad), OrbCenterY + 2, Math.Max(OrbCenterY + 2, h - (OrbBoxH - OrbCenterY) - 4));
            Canvas.SetLeft(list[i].Container, x - OrbCenterX);
            Canvas.SetTop(list[i].Container, y - OrbCenterY);
        }
        UpdateLinkLine();
    }

    private static void SetEllipse(System.Windows.Shapes.Ellipse el, double cx, double cy, double rx, double ry)
    {
        el.Width = rx * 2;
        el.Height = ry * 2;
        Canvas.SetLeft(el, cx - rx);
        Canvas.SetTop(el, cy - ry);
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        if (!IsVisible || _service?.IsEnabled != true) return;
        _ripplePhase = (_ripplePhase + 0.009) % 1.0;
        SetRipple(SelfRipple1, SelfRippleScale1, _ripplePhase);
        SetRipple(SelfRipple2, SelfRippleScale2, (_ripplePhase + 0.5) % 1.0);
        if (_linkVisual is { Transferring: true })
        {
            _linkPhase = (_linkPhase + 0.022) % 1.0;
            UpdateLinkLine();
        }
    }

    private static void SetRipple(System.Windows.Shapes.Ellipse el, ScaleTransform sc, double phase)
    {
        double s = 1.0 + phase * 0.72;
        sc.ScaleX = sc.ScaleY = s;
        el.Opacity = (1.0 - phase) * 0.22;
    }

    private void UpdateLinkLine()
    {
        double w = OrbCanvas.ActualWidth;
        double h = OrbCanvas.ActualHeight;
        var target = _dragHoverPeer ?? _orbs.Values.FirstOrDefault(v => v.Transferring)?.Peer ?? _selectedPeer;
        if (w <= 10 || h <= 10 || target is null || !_orbs.TryGetValue(target.InstanceId, out var vis))
        {
            LinkArcTrack.Visibility = LinkArcHalo.Visibility = LinkComet0.Visibility = LinkComet1.Visibility = LinkBadge.Visibility = Visibility.Collapsed;
            _linkVisual = null;
            return;
        }

        double cx = w / 2.0, cy = h / 2.0;
        double px = Canvas.GetLeft(vis.Container) + OrbCenterX;
        double py = Canvas.GetTop(vis.Container) + OrbCenterY;
        double dx = px - cx, dy = py - cy;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 76)
        {
            LinkArcTrack.Visibility = LinkArcHalo.Visibility = LinkComet0.Visibility = LinkComet1.Visibility = LinkBadge.Visibility = Visibility.Collapsed;
            return;
        }

        double ux = dx / dist, uy = dy / dist;
        _arcStart = new Point(cx + ux * 37, cy + uy * 37);
        _arcEnd = new Point(px - ux * 40, py - uy * 40);
        _arcCtrl = new Point((_arcStart.X + _arcEnd.X) / 2.0 - uy * 14, (_arcStart.Y + _arcEnd.Y) / 2.0 + ux * 14);
        var geom = BuildQuadratic(_arcStart, _arcCtrl, _arcEnd);
        LinkArcTrack.Data = LinkArcHalo.Data = geom;
        _linkVisual = vis;

        var okBrush = (Brush)FindResource("SuccessBrush");
        if (_dragHoverPeer is not null)
        {
            LinkArcTrack.Stroke = vis.AccentBrush; LinkArcTrack.StrokeThickness = 1.8; LinkArcTrack.Opacity = 0.85;
            LinkArcHalo.Stroke = vis.AccentBrush; LinkArcHalo.Visibility = Visibility.Visible;
            LinkComet0.Visibility = LinkComet1.Visibility = Visibility.Collapsed;
            PlaceBadge("↗", AppLocalization.T("Str_AirDrop_BadgeDropToSend"), vis.AccentBrush);
        }
        else if (vis.Transferring && vis.WaitingAccept)
        {
            LinkArcTrack.Stroke = vis.AccentBrush; LinkArcTrack.StrokeThickness = 1.5; LinkArcTrack.Opacity = 0.6;
            LinkArcHalo.Visibility = LinkComet0.Visibility = LinkComet1.Visibility = Visibility.Collapsed;
            PlaceBadge(vis.IsSending ? "↗" : "↙", AppLocalization.T(vis.IsSending ? "Str_AirDrop_BadgeWaiting" : "Str_AirDrop_BadgeConfirm"), vis.AccentBrush);
        }
        else if (vis.Transferring)
        {
            LinkArcTrack.Stroke = vis.AccentBrush; LinkArcTrack.StrokeThickness = 1.2; LinkArcTrack.Opacity = 0.3;
            LinkArcHalo.Stroke = vis.AccentBrush; LinkArcHalo.Visibility = Visibility.Visible;
            UpdateComet(LinkComet0, _linkPhase, vis.IsSending, vis.AccentBrush);
            UpdateComet(LinkComet1, (_linkPhase + 0.5) % 1.0, vis.IsSending, vis.AccentBrush);
            string label = string.IsNullOrEmpty(vis.SpeedText) ? AppLocalization.T("Str_AirDrop_BadgeTransferring") : $"{vis.SpeedText} · {Math.Round(vis.Ring.Progress * 100):0}%";
            PlaceBadge(vis.IsSending ? "↑" : "↓", label, vis.AccentBrush);
        }
        else
        {
            LinkArcTrack.Stroke = okBrush; LinkArcTrack.StrokeThickness = 1.5; LinkArcTrack.Opacity = 0.6;
            LinkArcHalo.Visibility = LinkComet0.Visibility = LinkComet1.Visibility = Visibility.Collapsed;
            PlaceBadge("✓", AppLocalization.T("Str_AirDrop_BadgeSelected"), okBrush);
        }
        LinkArcTrack.Visibility = Visibility.Visible;
    }

    private void PlaceBadge(string glyph, string text, Brush accent)
    {
        LinkGlyphText.Text = glyph;
        LinkGlyphText.Foreground = accent;
        LinkBadgeText.Text = text;
        LinkBadge.Visibility = Visibility.Visible;
        LinkBadge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var mid = EvalQuadratic(_arcStart, _arcCtrl, _arcEnd, 0.5);
        Canvas.SetLeft(LinkBadge, Net48Compat.Clamp(mid.X - LinkBadge.DesiredSize.Width / 2.0, 4, Math.Max(4, OrbCanvas.ActualWidth - LinkBadge.DesiredSize.Width - 4)));
        Canvas.SetTop(LinkBadge, Net48Compat.Clamp(mid.Y - LinkBadge.DesiredSize.Height / 2.0, 4, Math.Max(4, OrbCanvas.ActualHeight - LinkBadge.DesiredSize.Height - 4)));
    }

    private void UpdateComet(System.Windows.Shapes.Path path, double rawHead, bool isSending, Brush accent)
    {
        double head = isSending ? rawHead : 1.0 - rawHead;
        double t0 = Math.Max(0, Math.Min(1, isSending ? head - 0.24 : head));
        double t1 = Math.Max(0, Math.Min(1, isSending ? head : head + 0.24));
        if (t1 - t0 < 0.02) { path.Visibility = Visibility.Collapsed; return; }
        var p0 = EvalQuadratic(_arcStart, _arcCtrl, _arcEnd, t0);
        var p1 = EvalQuadratic(_arcStart, _arcCtrl, _arcEnd, t1);
        var ctrl = EvalQuadratic(_arcStart, _arcCtrl, _arcEnd, (t0 + t1) / 2.0);
        path.Data = BuildQuadratic(p0, ctrl, p1);
        path.Stroke = accent;
        path.Opacity = 0.85 * Math.Sin(Math.PI * rawHead) + 0.1;
        path.Visibility = Visibility.Visible;
    }

    private static StreamGeometry BuildQuadratic(Point p0, Point ctrl, Point p1)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open()) { ctx.BeginFigure(p0, false, false); ctx.QuadraticBezierTo(ctrl, p1, true, false); }
        g.Freeze();
        return g;
    }

    private static Point EvalQuadratic(Point p0, Point p1, Point p2, double t)
    {
        double u = 1.0 - t;
        return new Point(u * u * p0.X + 2 * u * t * p1.X + t * t * p2.X, u * u * p0.Y + 2 * u * t * p1.Y + t * t * p2.Y);
    }

    public void OnTransferProgress(AirDropTransferProgress p)
    {
        if (!_orbs.TryGetValue(p.PeerInstanceId, out var vis)) return;
        vis.IsSending = p.IsSending;
        vis.WaitingAccept = p.State == AirDropTransferState.WaitingForAccept;
        vis.Transferring = p.State is AirDropTransferState.Preparing or AirDropTransferState.WaitingForAccept or AirDropTransferState.Transferring;
        vis.Ring.IsIndeterminate = p.State is AirDropTransferState.Preparing or AirDropTransferState.WaitingForAccept;
        vis.Ring.Progress = p.Progress;
        vis.SpeedBytesPerSec = p.SpeedBytesPerSec;
        vis.SpeedText = p.SpeedBytesPerSec > 1 ? $"{ClipContentHelper.FormatBytes((long)p.SpeedBytesPerSec)}/s" : string.Empty;
        bool active = vis.Transferring || _sending || _orbs.Values.Any(v => v.Transferring);
        TransferStatusRow.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        CancelTransferBtn.Visibility = _sending ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = vis.Transferring
            ? $"{p.PeerName} · {(string.IsNullOrEmpty(vis.SpeedText) ? AppLocalization.T("Str_AirDrop_BadgeTransferring") : vis.SpeedText)} · {Math.Round(p.Progress * 100):0}%"
            : string.Empty;
        UpdateLinkLine();
    }

    public void OnSessionCompleted(AirDropTransferResult r)
    {
        if (!string.IsNullOrEmpty(r.PeerInstanceId) && _orbs.TryGetValue(r.PeerInstanceId!, out var vis))
        {
            vis.Transferring = false;
            vis.WaitingAccept = false;
            vis.Ring.IsIndeterminate = false;
            vis.Ring.Progress = r.Success ? 1.0 : 0.0;
        }
        UpdateLinkLine();
        UpdateStatusText();
        if (HistoryPanel.Visibility == Visibility.Visible) RefreshHistoryList();
    }

    public void EnqueueIncomingOffer(AirDropIncomingOfferEventArgs args)
    {
        _incomingQueue.Enqueue(args);
        ShowNextIncomingIfIdle();
    }

    private void ShowNextIncomingIfIdle()
    {
        if (_currentIncoming is not null || _incomingQueue.Count == 0) return;
        _currentIncoming = _incomingQueue.Dequeue();
        var o = _currentIncoming.Offer;
        if (_petResolver is not null)
        {
            var (pet, avatar) = _petResolver(o.SenderPetId, o.SenderPetHash);
            if (avatar is not null) { IncomingPetControl.Visibility = Visibility.Collapsed; IncomingAvatarImg.Source = avatar; IncomingAvatarImg.Visibility = Visibility.Visible; }
            else if (pet is not null) { IncomingAvatarImg.Visibility = Visibility.Collapsed; IncomingPetControl.Pet = pet; IncomingPetControl.Visibility = Visibility.Visible; }
        }
        IncomingTitleText.Text = string.IsNullOrWhiteSpace(_currentIncoming.RemoteIp)
            ? AppLocalization.F("Str_AirDrop_IncomingFromFmt", o.SenderName)
            : $"{AppLocalization.F("Str_AirDrop_IncomingFromFmt", o.SenderName)} · {_currentIncoming.RemoteIp}";
        if (o.IsClipboard)
        {
            bool hasImage = o.ClipboardFormats?.Any(f =>
                string.Equals(f.FormatName, "PNG", StringComparison.OrdinalIgnoreCase) ||
                f.FormatId is 8 or 17) == true;
            if (!string.IsNullOrWhiteSpace(o.ClipboardText))
            {
                var p = o.ClipboardText!.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (p.Length > 48) p = p.Substring(0, 48) + "…";
                IncomingDetailText.Text = $"{AppLocalization.T("Str_AirDrop_ClipboardItem")}: {p}";
            }
            else if (!string.IsNullOrWhiteSpace(o.ClipboardTitle))
            {
                IncomingDetailText.Text = $"{AppLocalization.T("Str_AirDrop_ClipboardItem")}: {o.ClipboardTitle!.Trim()}";
            }
            else
            {
                IncomingDetailText.Text = AppLocalization.T(hasImage ? "Str_AirDrop_ClipImageItem" : "Str_AirDrop_ClipboardItem");
            }
        }
        else
        {
            IncomingDetailText.Text = AppLocalization.F("Str_AirDrop_FilesCountFmt", o.FileCount, ClipContentHelper.FormatBytes(o.TotalBytes));
        }
        IncomingAcceptAsBtn.Visibility = o.IsClipboard ? Visibility.Collapsed : Visibility.Visible;
        IncomingTrustCheck.IsChecked = false;
        IncomingCard.Visibility = Visibility.Visible;
        _currentIncoming.Expired += _ => Dispatcher.BeginInvoke(() => { IncomingCard.Visibility = Visibility.Collapsed; _currentIncoming = null; ShowNextIncomingIfIdle(); });
    }

    private void PickAndSendFilesToPeer(AirDropPeerNode peer)
    {
        var owner = Window.GetWindow(this);
        IntPtr ownerHwnd = owner is not null ? new WindowInteropHelper(owner).Handle : IntPtr.Zero;
        string[] picked;
        ModalDialogStateChanged?.Invoke(this, true);
        try
        {
            picked = Win32FileOrFolderDialog.ShowPickFilesOrFolders(
                ownerHwnd,
                AppLocalization.T("Str_AirDrop_PickTitle"),
                AppLocalization.T("Str_AirDrop_PickOkBtn"));
        }
        finally
        {
            ModalDialogStateChanged?.Invoke(this, false);
        }
        if (picked.Length > 0)
            _ = SendPathsToPeerAsync(peer, picked);
    }

    public Task SendClipboardItemToPeerAsync(
        AirDropPeerNode peer,
        string? title,
        string? plainText,
        IReadOnlyList<AirDropClipboardFormatPayload>? formats)
    {
        if (_service is null || _sending) return Task.CompletedTask;
        return RunSendAsync(peer, (p, ct) => _service.SendClipboardItemAsync(peer, title, plainText, formats, p, ct));
    }

    private void SendClipboardToPeer(AirDropPeerNode peer)
    {
        if (_service is null || _sending) return;
        if (SendCurrentClipboardRequested is not null)
        {
            SendCurrentClipboardRequested.Invoke(this, peer);
            return;
        }
        string text = string.Empty;
        try { if (System.Windows.Clipboard.ContainsText()) text = System.Windows.Clipboard.GetText(); } catch { }
        if (string.IsNullOrEmpty(text)) { _showToast?.Invoke(AppLocalization.T("Str_ToastClipboardEmpty")); return; }
        _ = RunSendAsync(peer, (p, ct) => _service.SendClipboardTextAsync(peer, text, p, ct));
    }

    public Task SendPathsToPeerAsync(AirDropPeerNode peer, IEnumerable<string> paths)
    {
        if (_service is null || _sending) return Task.CompletedTask;
        return RunSendAsync(peer, (p, ct) => _service.SendPathsAsync(peer, paths, p, ct));
    }

    private async Task RunSendAsync(AirDropPeerNode peer, Func<Action<AirDropTransferProgress>, CancellationToken, Task<AirDropTransferResult>> runner)
    {
        _sending = true;
        _activeSendCts = new CancellationTokenSource();
        TransferStatusRow.Visibility = Visibility.Visible;
        StatusText.Text = AppLocalization.T("Str_AirDrop_BadgeWaiting");
        CancelTransferBtn.Visibility = Visibility.Visible;
        try
        {
            var res = await runner(p => Dispatcher.BeginInvoke(() => OnTransferProgress(p)), _activeSendCts.Token);
            _service?.RecordHistory(new AirDropHistoryEntry
            {
                IsSending = true, PeerName = peer.DeviceName,
                Summary = res.IsClipboard ? AppLocalization.T("Str_AirDrop_ClipboardItem") : AppLocalization.F("Str_AirDrop_FilesCountFmt", Math.Max(1, res.FileCount), ClipContentHelper.FormatBytes(res.TotalBytes)),
                StatusText = res.Success ? AppLocalization.T("Str_AirDrop_StatusDone") : (res.Canceled ? AppLocalization.T("Str_AirDrop_StatusCanceled") : (res.Rejected ? AppLocalization.T("Str_AirDrop_StatusRejected") : (res.Error ?? AppLocalization.T("Str_AirDrop_StatusFailed")))),
                SpeedText = res.AverageSpeed > 1 ? $"{ClipContentHelper.FormatBytes((long)res.AverageSpeed)}/s" : string.Empty,
                TimeText = DateTime.Now.ToString("HH:mm"), Success = res.Success, IsClipboard = res.IsClipboard
            });
            OnSessionCompleted(res);
            _showToast?.Invoke(res.Success ? AppLocalization.F("Str_AirDrop_SentDoneFmt", peer.DeviceName) : (res.Error ?? AppLocalization.T("Str_AirDrop_StatusFailed")));
        }
        finally
        {
            _sending = false;
            _activeSendCts?.Dispose();
            _activeSendCts = null;
            CancelTransferBtn.Visibility = Visibility.Collapsed;
            UpdateStatusText();
        }
    }

    private void UpdateStatusText()
    {
        bool active = _sending || _orbs.Values.Any(v => v.Transferring);
        TransferStatusRow.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (!active) StatusText.Text = string.Empty;
    }

    private void RefreshHistoryList()
    {
        HistoryListPanel.Children.Clear();
        var items = _service?.GetHistory() ?? Array.Empty<AirDropHistoryEntry>();
        if (items.Count == 0)
        {
            var empty = new TextBlock { Text = AppLocalization.T("Str_AirDrop_HistoryEmpty"), FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 24, 0, 0) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            HistoryListPanel.Children.Add(empty);
            return;
        }
        foreach (var h in items)
        {
            var card = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 5), BorderThickness = new Thickness(1), Cursor = Cursors.Hand };
            card.SetResourceReference(Border.BackgroundProperty, "BgPrimaryBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
            var sp = new StackPanel();
            var title = new TextBlock { Text = $"{AppLocalization.T(h.IsSending ? "Str_AirDrop_HistorySentPrefix" : "Str_AirDrop_HistoryRecvPrefix")} {h.PeerName} · {h.TimeText}", FontSize = 11, FontWeight = FontWeights.SemiBold };
            title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            var sub = new TextBlock { Text = $"{h.Summary} · {h.StatusText}" + (string.IsNullOrEmpty(h.SpeedText) ? "" : $" ({h.SpeedText})"), FontSize = 10.5 };
            sub.SetResourceReference(TextBlock.ForegroundProperty, h.Success ? "SuccessBrush" : "TextSecondaryBrush");
            sp.Children.Add(title); sp.Children.Add(sub); card.Child = sp;
            card.MouseLeftButtonUp += (_, _) =>
            {
                if (h.IsClipboard && !string.IsNullOrEmpty(h.ClipboardText)) { try { System.Windows.Clipboard.SetText(h.ClipboardText); _showToast?.Invoke(AppLocalization.T("Str_ToastCopied")); } catch { } }
                else if (!string.IsNullOrEmpty(h.LocalPath)) OpenPath(h.LocalPath!);
            };
            HistoryListPanel.Children.Add(card);
        }
    }

    private void UpdateHotspotButtons()
    {
        bool running = _service?.WifiDirect.IsRunning == true;
        ToggleHotspotBtn.Content = AppLocalization.T(running ? "Str_AirDrop_WifiStopBtn" : "Str_AirDrop_WifiStartBtn");
        HotspotInfoBox.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        CopyHotspotBtn.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        HostActionButtonsGrid.Columns = running ? 2 : 1;
        ToggleHotspotBtn.Margin = running ? new Thickness(4, 0, 0, 0) : new Thickness(0);
        if (running)
        {
            HotspotSsidBox.Text = _service!.WifiDirect.CurrentSsid ?? string.Empty;
            HotspotPassBox.Text = _service!.WifiDirect.CurrentPassword ?? AirDropWifiDirectService.DefaultPassword;
            HotspotIpText.Text = AirDropWifiDirectService.FindWifiDirectIpv4() ?? string.Empty;
        }
    }

    private void SyncOverlayCanvasVisibility()
    {
        bool overlayOpen = PhoneQrCard.Visibility == Visibility.Visible ||
                           OfflineWifiCard.Visibility == Visibility.Visible ||
                           KvmConfigCard.Visibility == Visibility.Visible ||
                           HistoryPanel.Visibility == Visibility.Visible;
        OrbCanvas.Visibility = overlayOpen ? Visibility.Collapsed : Visibility.Visible;
        EmptyHintText.Visibility = !overlayOpen && _orbs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void UpdateRemoteHostStatus(RemoteHostSessionInfo? info)
    {
        _remoteHostSession = info;
        UpdateRemoteHostStatusUi();
        foreach (var vis in _orbs.Values)
            UpdatePeerOrbContent(vis);
    }

    private void UpdateRemoteHostStatusUi()
    {
        if (_remoteHostSession is null)
        {
            RemoteHostStatusStrip.Visibility = Visibility.Collapsed;
            return;
        }

        string viewerName = string.IsNullOrWhiteSpace(_remoteHostSession.ViewerName) ? "PC" : _remoteHostSession.ViewerName;
        RemoteHostStripText.Text = _remoteHostSession.Permission == RemoteAccessPermission.Control
            ? AppLocalization.F("Str_Remote_HostControllingFmt", viewerName)
            : AppLocalization.F("Str_Remote_HostViewingFmt", viewerName);
        RemoteHostStatusStrip.Visibility = Visibility.Visible;
    }

    private void RemoteHostDisconnect_Click(object sender, RoutedEventArgs e) =>
        RemoteHostDisconnectRequested?.Invoke(this, EventArgs.Empty);

    public void UpdateRemoteHostSubtitleMicState(bool active)
    {
        RemoteHostSubtitleBtn.Content = AppLocalization.T(active ? "Str_Remote_SubBtnOn" : "Str_Remote_SubBtnShort");
        if (active)
        {
            RemoteHostSubtitleBtn.SetResourceReference(BackgroundProperty, "BrandOrangeSoftBrush");
            RemoteHostSubtitleBtn.SetResourceReference(BorderBrushProperty, "BrandOrangeBrush");
            RemoteHostSubtitleBtn.SetResourceReference(ForegroundProperty, "BrandOrangeBrush");
            RemoteHostSubtitleBtn.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            RemoteHostSubtitleBtn.ClearValue(BackgroundProperty);
            RemoteHostSubtitleBtn.ClearValue(BorderBrushProperty);
            RemoteHostSubtitleBtn.ClearValue(ForegroundProperty);
            RemoteHostSubtitleBtn.FontWeight = FontWeights.Normal;
        }
    }

    private void RemoteHostSubtitle_Click(object sender, RoutedEventArgs e) =>
        RemoteHostSubtitleToggleRequested?.Invoke(this, EventArgs.Empty);

    private void RemoteHostSubtitle_RightClick(object sender, MouseButtonEventArgs e)
    {
        var menu = new ContextMenu();
        ContextMenuDismissHelper.AttachOutsideClickDismiss(menu);
        var textItem = new MenuItem { Header = AppLocalization.T("Str_Remote_SubMenuQuickText") };
        textItem.Click += (_, _) => RemoteHostSubtitleQuickTextRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(textItem);
        menu.PlacementTarget = RemoteHostSubtitleBtn;
        menu.IsOpen = true;
        e.Handled = true;
    }

    public void UpdateRemoteShareScope(RemoteShareScope? scope)
    {
        _hostShareScope = scope ?? RemoteShareScope.FullScreen;
        UpdateRemoteShareScopeUi();
    }

    private void UpdateRemoteShareScopeUi()
    {
        if (!_hostShareScope.IsLocked)
        {
            RemoteShareScopeStrip.Visibility = Visibility.Collapsed;
            RemoteHostScopeBtn.Visibility = Visibility.Visible;
            return;
        }

        RemoteShareScopeStripText.Text = _hostShareScope.Mode == RemoteShareScopeMode.LockedWindow
            ? AppLocalization.F("Str_Remote_ScopeStripWindowFmt", _hostShareScope.DisplayLabel)
            : AppLocalization.F("Str_Remote_ScopeStripRegionFmt", _hostShareScope.DisplayLabel);
        RemoteShareScopeStrip.Visibility = Visibility.Visible;
        RemoteHostScopeBtn.Visibility = Visibility.Collapsed;
    }

    private void PickRemoteShareScope_Click(object sender, RoutedEventArgs e) =>
        RemoteShareScopePickRequested?.Invoke(this, EventArgs.Empty);

    private void ClearRemoteShareScope_Click(object sender, RoutedEventArgs e) =>
        RemoteShareScopeClearRequested?.Invoke(this, EventArgs.Empty);

    private void SelfOrb_Click(object sender, MouseButtonEventArgs e)
    {
        if (_hostShareScope.IsLocked)
            OpenSelfOrbMenu();
        else
            RemoteShareScopePickRequested?.Invoke(this, EventArgs.Empty);
        e.Handled = true;
    }

    private void SelfOrb_RightClick(object sender, MouseButtonEventArgs e)
    {
        OpenSelfOrbMenu();
        e.Handled = true;
    }

    private void OpenSelfOrbMenu()
    {
        var menu = new ContextMenu();
        ContextMenuDismissHelper.AttachOutsideClickDismiss(menu);
        var pickItem = new MenuItem
        {
            Header = AppLocalization.T(_hostShareScope.IsLocked ? "Str_TrayChangeRemoteScope" : "Str_TrayLockRemoteScope")
        };
        pickItem.Click += (_, _) => RemoteShareScopePickRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(pickItem);

        if (_hostShareScope.IsLocked)
        {
            var clearItem = new MenuItem
            {
                Header = AppLocalization.F("Str_TrayClearRemoteScopeFmt", _hostShareScope.DisplayLabel)
            };
            clearItem.Click += (_, _) => RemoteShareScopeClearRequested?.Invoke(this, EventArgs.Empty);
            menu.Items.Add(clearItem);
        }

        if (_hostShareScope.IsLocked)
        {
            menu.Opened += (_, _) =>
            {
                try
                {
                    if (PresentationSource.FromVisual(menu) is HwndSource src && src.Handle != IntPtr.Zero)
                        Win32ScreenCapture.TrySetExcludeFromCapture(src.Handle, true);
                }
                catch { }
            };
        }

        menu.PlacementTarget = SelfOrbGroup;
        menu.IsOpen = true;
    }

    public void UpdateRemoteViewerSessions(IReadOnlyList<RemoteViewerSessionInfo>? sessions)
    {
        _remoteViewerSessions = sessions is { Count: > 0 } ? sessions.ToList() : Array.Empty<RemoteViewerSessionInfo>();
        UpdateRemoteViewerStatusUi();
        foreach (var vis in _orbs.Values)
            UpdatePeerOrbContent(vis);
    }

    private void UpdateRemoteViewerStatusUi()
    {
        if (_remoteViewerSessions.Count == 0)
        {
            RemoteViewerStatusStrip.Visibility = Visibility.Collapsed;
            return;
        }

        var first = _remoteViewerSessions[0];
        string firstName = string.IsNullOrWhiteSpace(first.HostName) ? "PC" : first.HostName;
        if (_remoteViewerSessions.Count == 1)
        {
            RemoteViewerStripText.Text = first.Permission == RemoteAccessPermission.Control
                ? AppLocalization.F("Str_Remote_ViewerControllingFmt", firstName)
                : AppLocalization.F("Str_Remote_ViewerViewingFmt", firstName);
        }
        else
        {
            RemoteViewerStripText.Text = AppLocalization.F("Str_Remote_ViewerMultiFmt", firstName, _remoteViewerSessions.Count - 1);
        }
        RemoteViewerWatchBtn.Visibility = Visibility.Visible;
        RemoteViewerStatusStrip.Visibility = Visibility.Visible;
    }

    private void RemoteViewerWatch_Click(object sender, RoutedEventArgs e)
    {
        var target = (_selectedPeer is not null ? FindActiveViewerSession(_selectedPeer.DeviceId) : null)
                     ?? (_remoteViewerSessions.Count > 0 ? _remoteViewerSessions[0] : null);
        if (target is not null)
            RemoteViewerWatchRequested?.Invoke(this, target.HostDeviceId);
    }

    private void RemoteViewerDisconnect_Click(object sender, RoutedEventArgs e)
    {
        var selectedActive = _selectedPeer is not null ? FindActiveViewerSession(_selectedPeer.DeviceId) : null;
        if (selectedActive is not null)
            RemoteViewerDisconnectRequested?.Invoke(this, selectedActive.HostDeviceId);
        else if (_remoteViewerSessions.Count == 1)
            RemoteViewerDisconnectRequested?.Invoke(this, _remoteViewerSessions[0].HostDeviceId);
        else
            RemoteViewerDisconnectRequested?.Invoke(this, null);
    }

    public void UpdateKvmStatus(KvmStatusSnapshot status)
    {
        _kvmStatus = status;
        UpdateKvmPanelUi();
        foreach (var vis in _orbs.Values)
            UpdatePeerOrbContent(vis);
    }

    private static string FormatEdgeArrow(KvmScreenEdge edge) => edge switch
    {
        KvmScreenEdge.Left => "←",
        KvmScreenEdge.Right => "→",
        KvmScreenEdge.Top => "↑",
        KvmScreenEdge.Bottom => "↓",
        _ => "→"
    };

    private AirDropPeerNode? ResolveKvmTargetPeer()
    {
        if (_selectedPeer is not null) return _selectedPeer;
        if (!string.IsNullOrWhiteSpace(_kvmStatus.PeerDeviceId))
        {
            var matched = _orbs.Values.FirstOrDefault(v =>
                string.Equals(v.Peer.DeviceId, _kvmStatus.PeerDeviceId, StringComparison.OrdinalIgnoreCase))?.Peer;
            if (matched is not null) return matched;
        }
        return _orbs.Count == 1 ? _orbs.Values.First().Peer : null;
    }

    private void UpdateKvmPanelUi()
    {
        _isUpdatingKvmUi = true;
        try
        {
            bool isSecondaryActive = _kvmStatus.Role == KvmRole.Secondary &&
                                     _kvmStatus.State != KvmConnectionState.Disconnected;
            if (isSecondaryActive)
            {
                KvmMasterConfigPanel.Visibility = Visibility.Collapsed;
                KvmSecondaryInfoPanel.Visibility = Visibility.Visible;
                string masterName = string.IsNullOrWhiteSpace(_kvmStatus.PeerName) ? "PC" : _kvmStatus.PeerName!;
                KvmPanelPeerText.Text = masterName;
                KvmPanelStateText.Text = AppLocalization.T("Str_Kvm_StateControlled");
                KvmPanelStatusDot.Fill = (Brush)FindResource("SuccessBrush");
                KvmSecondaryDescText.Text = AppLocalization.F("Str_Kvm_SecondaryDescFmt", masterName);

                KvmStatusStrip.Visibility = Visibility.Visible;
                KvmStripDot.Fill = (Brush)FindResource("SuccessBrush");
                KvmStripText.Text = AppLocalization.F("Str_Kvm_SecondaryStripFmt", masterName);
                return;
            }

            KvmMasterConfigPanel.Visibility = Visibility.Visible;
            KvmSecondaryInfoPanel.Visibility = Visibility.Collapsed;

            bool isMasterActive = _kvmStatus.Role == KvmRole.Master &&
                                  _kvmStatus.State != KvmConnectionState.Disconnected;
            bool isConnected = isMasterActive &&
                               _kvmStatus.State is KvmConnectionState.ConnectedIdle or KvmConnectionState.ControllingPeer;

            if (!isMasterActive)
            {
                KvmEdgeSelfRadio.IsChecked = true;
                KvmEdgeLeftRadio.IsChecked = false;
                KvmEdgeRightRadio.IsChecked = false;
                KvmEdgeTopRadio.IsChecked = false;
                KvmEdgeBottomRadio.IsChecked = false;

                var candidate = ResolveKvmTargetPeer();
                KvmPanelPeerText.Text = candidate?.DeviceName ?? AppLocalization.T("Str_Kvm_NoPeer");
                KvmPanelStateText.Text = AppLocalization.T("Str_Kvm_StateOff");
                KvmPanelStatusDot.Fill = (Brush)FindResource("TextMutedBrush");
                KvmHintText.Text = AppLocalization.T("Str_Kvm_HintOff");
                KvmStatusStrip.Visibility = Visibility.Collapsed;
                return;
            }

            KvmEdgeSelfRadio.IsChecked = false;
            KvmEdgeLeftRadio.IsChecked = _kvmStatus.PeerEdge == KvmScreenEdge.Left;
            KvmEdgeRightRadio.IsChecked = _kvmStatus.PeerEdge == KvmScreenEdge.Right;
            KvmEdgeTopRadio.IsChecked = _kvmStatus.PeerEdge == KvmScreenEdge.Top;
            KvmEdgeBottomRadio.IsChecked = _kvmStatus.PeerEdge == KvmScreenEdge.Bottom;

            string peerName = _kvmStatus.PeerName ?? ResolveKvmTargetPeer()?.DeviceName ?? "PC";
            KvmPanelPeerText.Text = peerName;

            string stateKey = _kvmStatus.State switch
            {
                KvmConnectionState.Connecting => "Str_Kvm_StateConnecting",
                KvmConnectionState.ControllingPeer => "Str_Kvm_StateControlling",
                KvmConnectionState.ConnectedIdle when _kvmStatus.IsSuspendedByRemoteDesktop => "Str_Kvm_StateSuspended",
                _ => "Str_Kvm_StateActive"
            };
            KvmPanelStateText.Text = AppLocalization.T(stateKey);
            var dotBrush = (Brush)FindResource(isConnected && !_kvmStatus.IsSuspendedByRemoteDesktop
                ? "SuccessBrush"
                : "BrandOrangeBrush");
            KvmPanelStatusDot.Fill = dotBrush;
            KvmHintText.Text = AppLocalization.T("Str_Kvm_Hint");

            KvmStatusStrip.Visibility = Visibility.Visible;
            KvmStripDot.Fill = dotBrush;
            KvmStripText.Text = $"{peerName} · {FormatEdgeArrow(_kvmStatus.PeerEdge)} {AppLocalization.T(stateKey)}";
        }
        finally { _isUpdatingKvmUi = false; }
    }

    private void ToggleKvmPanel_Click(object sender, RoutedEventArgs e)
    {
        PhoneQrCard.Visibility = Visibility.Collapsed;
        OfflineWifiCard.Visibility = Visibility.Collapsed;
        HistoryPanel.Visibility = Visibility.Collapsed;
        bool open = KvmConfigCard.Visibility != Visibility.Visible;
        KvmConfigCard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) UpdateKvmPanelUi();
        SyncOverlayCanvasVisibility();
    }

    private void CloseKvmPanel_Click(object sender, RoutedEventArgs e)
    {
        KvmConfigCard.Visibility = Visibility.Collapsed;
        SyncOverlayCanvasVisibility();
    }

    private void KvmDirectionTile_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingKvmUi) return;

        if (ReferenceEquals(sender, KvmEdgeSelfRadio))
        {
            if (_kvmStatus.State != KvmConnectionState.Disconnected || _kvmStatus.IsEnabled)
                KvmDisconnectRequested?.Invoke(this, EventArgs.Empty);
            else
                UpdateKvmPanelUi();
            return;
        }

        KvmScreenEdge edge = sender == KvmEdgeLeftRadio ? KvmScreenEdge.Left
            : sender == KvmEdgeTopRadio ? KvmScreenEdge.Top
            : sender == KvmEdgeBottomRadio ? KvmScreenEdge.Bottom
            : KvmScreenEdge.Right;

        if (_kvmStatus.Role == KvmRole.Master &&
            _kvmStatus.State is KvmConnectionState.ConnectedIdle or KvmConnectionState.ControllingPeer)
        {
            KvmEdgeChangedRequested?.Invoke(this, edge);
            return;
        }

        var target = ResolveKvmTargetPeer();
        if (target is null)
        {
            _showToast?.Invoke(AppLocalization.T("Str_AirDrop_SelectPeerFirst"));
            UpdateKvmPanelUi();
            return;
        }

        _selectedPeer = target;
        foreach (var v in _orbs.Values) ApplySelectionStyle(v);
        KvmConnectRequested?.Invoke(this, (target, edge));
    }

    private void KvmDisconnect_Click(object sender, RoutedEventArgs e) => KvmDisconnectRequested?.Invoke(this, EventArgs.Empty);

    private void KvmRevokeActive_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_kvmStatus.PeerDeviceId))
            KvmRevokeAuthRequested?.Invoke(this, (_kvmStatus.PeerDeviceId!, _kvmStatus.PeerName ?? _kvmStatus.PeerDeviceId!));
    }

    private static void SetStatusText(TextBlock tb, string? message)
    {
        tb.Text = message ?? string.Empty;
        tb.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyDeviceName(bool restoreIfEmpty = false, bool showSavedToast = false)
    {
        if (_service is null || _isLoadingName) return;
        string name = (DeviceNameBox.Text ?? string.Empty).Trim();
        string current = _service.GetEffectiveDeviceName();
        if (string.IsNullOrEmpty(name))
        {
            if (restoreIfEmpty)
            {
                _isLoadingName = true;
                try { DeviceNameBox.Text = current; }
                finally { _isLoadingName = false; }
            }
            return;
        }
        if (string.Equals(name, current, StringComparison.Ordinal)) return;
        DeviceNameChangedRequested?.Invoke(this, name);
        if (showSavedToast) _showToast?.Invoke(AppLocalization.T("Str_AirDrop_DeviceNameSaved"));
    }

    private void TextInput_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        TextInputFocusChanged?.Invoke(this, (true, sender as UIElement));

    private void TextInput_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is System.Windows.Controls.Primitives.TextBoxBase) return;
        TextInputFocusChanged?.Invoke(this, (false, null));
    }

    private void EnabledToggle_Click(object sender, RoutedEventArgs e) => _service?.SetEnabled(AirDropEnabledToggle.IsChecked == true);
    private void EnableFromOverlay_Click(object sender, RoutedEventArgs e) => _service?.SetEnabled(true);
    private void DeviceNameBox_TextChanged(object sender, TextChangedEventArgs e) { if (!_isLoadingName) { _nameDebounceTimer.Stop(); _nameDebounceTimer.Start(); } }
    private void DeviceNameBox_LostFocus(object sender, RoutedEventArgs e) { _nameDebounceTimer.Stop(); ApplyDeviceName(restoreIfEmpty: true); }
    private void DeviceNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _nameDebounceTimer.Stop();
            ApplyDeviceName(restoreIfEmpty: true, showSavedToast: true);
            Keyboard.ClearFocus();
            TextInputFocusChanged?.Invoke(this, (false, null));
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _nameDebounceTimer.Stop();
            if (_service is not null)
            {
                _isLoadingName = true;
                try { DeviceNameBox.Text = _service.GetEffectiveDeviceName(); }
                finally { _isLoadingName = false; }
            }
            Keyboard.ClearFocus();
            TextInputFocusChanged?.Invoke(this, (false, null));
            e.Handled = true;
        }
    }
    private void OrbCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyCanvasLayout();
    private void OrbCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_orbs.Count == 0) { _service?.RefreshNetworkAndAnnounce(); return; }
        if (_selectedPeer is not null)
        {
            _selectedPeer = null;
            foreach (var v in _orbs.Values) ApplySelectionStyle(v);
            UpdateStagedBanner();
            UpdateLinkLine();
        }
    }
    private void OrbCanvas_DragOver(object sender, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.Copy; e.Handled = true; } }
    private void OrbCanvas_DragLeave(object sender, DragEventArgs e) { }
    private void OrbCanvas_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        if (_selectedPeer is not null) _ = SendPathsToPeerAsync(_selectedPeer, files);
        else StageDroppedFiles(files);
        e.Handled = true;
    }

    private void SendStaged_Click(object sender, RoutedEventArgs e) { if (_selectedPeer is null || _stagedFiles.Count == 0) return; var files = _stagedFiles.ToList(); _stagedFiles.Clear(); UpdateStagedBanner(); _ = SendPathsToPeerAsync(_selectedPeer, files); }
    private void ClearStaged_Click(object sender, RoutedEventArgs e) { _stagedFiles.Clear(); UpdateStagedBanner(); }
    private void SendFiles_Click(object sender, RoutedEventArgs e) { if (_selectedPeer is null) { _showToast?.Invoke(AppLocalization.T("Str_AirDrop_SelectPeerFirst")); return; } PickAndSendFilesToPeer(_selectedPeer); }
    private void SendClipboard_Click(object sender, RoutedEventArgs e) { if (_selectedPeer is null) { _showToast?.Invoke(AppLocalization.T("Str_AirDrop_SelectPeerFirst")); return; } SendClipboardToPeer(_selectedPeer); }
    private void RemoteDesktop_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedPeer is null) { _showToast?.Invoke(AppLocalization.T("Str_AirDrop_SelectPeerFirst")); return; }
        if (FindActiveViewerSession(_selectedPeer.DeviceId) is not null)
        {
            RemoteViewerWatchRequested?.Invoke(this, _selectedPeer.DeviceId);
            return;
        }
        RemoteControlRequested?.Invoke(this, (_selectedPeer, RemoteAccessPermission.Control));
    }
    private void CancelTransfer_Click(object sender, RoutedEventArgs e) => _activeSendCts?.Cancel();

    private void TogglePhoneQr_Click(object sender, RoutedEventArgs e)
    {
        if (_service is null) return;
        bool open = PhoneQrCard.Visibility != Visibility.Visible;
        if (open)
        {
            OfflineWifiCard.Visibility = Visibility.Collapsed;
            KvmConfigCard.Visibility = Visibility.Collapsed;
            HistoryPanel.Visibility = Visibility.Collapsed;
            PhoneQrCard.Visibility = Visibility.Visible;
            EnsurePhoneQrStartedAndRendered();
            RefreshPhoneSharedList();
            RefreshPhoneReceivedList();
        }
        else
        {
            PhoneQrCard.Visibility = Visibility.Collapsed;
            StopWebDropIfIdle();
        }
        SyncOverlayCanvasVisibility();
    }

    private void ClosePhoneQr_Click(object sender, RoutedEventArgs e)
    {
        PhoneQrCard.Visibility = Visibility.Collapsed;
        StopWebDropIfIdle();
        SyncOverlayCanvasVisibility();
    }

    private void StopWebDropIfIdle()
    {
        if (_service is null || _service.WebDrop.HasActiveTransfer) return;
        _service.WebDrop.Stop();
    }

    private void EnsurePhoneQrStartedAndRendered()
    {
        if (_service is null) return;
        var eps = _service.GetLocalEndpoints();
        if (eps.Count == 0)
        {
            PhoneQrImage.Source = null;
            PhoneQrFrame.Visibility = Visibility.Collapsed;
            PhoneUrlBox.Text = string.Empty;
            PhoneQrHintText.Text = AppLocalization.T("Str_AirDrop_PhoneNoLanIp");
            return;
        }

        try
        {
            _service.WebDrop.UpdateConfig(_service.GetEffectiveDeviceName(), _service.GetEffectiveSaveDirectory());
            if (!_service.WebDrop.IsRunning)
                _service.WebDrop.Start();
            string url = _service.WebDrop.BuildUrl(eps[0].Ip);
            PhoneUrlBox.Text = url;
            PhoneQrHintText.Text = AppLocalization.T("Str_AirDrop_PhoneHint");
            PhoneQrImage.Source = RenderQrBitmap(url);
            PhoneQrFrame.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            PhoneQrImage.Source = null;
            PhoneQrFrame.Visibility = Visibility.Collapsed;
            PhoneQrHintText.Text = ex.Message;
        }
    }

    private static BitmapSource RenderQrBitmap(string url)
    {
        bool[,] matrix = QrCodeEncoder.Encode(url);
        int size = matrix.GetLength(0);
        const int quiet = 4;
        int dim = size + quiet * 2;
        const int scale = 4;
        int px = dim * scale;
        int stride = px * 4;
        byte[] pixels = new byte[stride * px];

        // Fill white background
        for (int i = 0; i < pixels.Length; i++) pixels[i] = 255;

        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                if (!matrix[r, c]) continue;
                int y0 = (r + quiet) * scale;
                int x0 = (c + quiet) * scale;
                for (int dy = 0; dy < scale; dy++)
                {
                    int rowBase = (y0 + dy) * stride;
                    for (int dx = 0; dx < scale; dx++)
                    {
                        int off = rowBase + (x0 + dx) * 4;
                        pixels[off] = 0;
                        pixels[off + 1] = 0;
                        pixels[off + 2] = 0;
                        pixels[off + 3] = 255;
                    }
                }
            }
        }

        var wb = new WriteableBitmap(px, px, 96, 96, PixelFormats.Bgr32, null);
        wb.WritePixels(new Int32Rect(0, 0, px, px), pixels, stride, 0);
        wb.Freeze();
        return wb;
    }

    private void CopyPhoneUrl_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(PhoneUrlBox.Text)) return;
        try
        {
            System.Windows.Clipboard.SetText(PhoneUrlBox.Text);
            _showToast?.Invoke(AppLocalization.T("Str_AirDrop_PhoneUrlCopied"));
        }
        catch { }
    }

    private void AddPhoneFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_service is null) return;
        var dlg = new OpenFileDialog { Multiselect = true };
        bool? ok;
        ModalDialogStateChanged?.Invoke(this, true);
        try { ok = dlg.ShowDialog(); }
        finally { ModalDialogStateChanged?.Invoke(this, false); }
        if (ok == true && dlg.FileNames.Length > 0)
        {
            int added = _service.WebDrop.AddSharedFiles(dlg.FileNames);
            if (added > 0)
                _showToast?.Invoke(AppLocalization.F("Str_AirDrop_PhoneSharedToastFmt", added));
        }
    }

    private void SharePhoneClip_Click(object sender, RoutedEventArgs e)
    {
        if (_service is null) return;
        string text = string.Empty;
        try { if (System.Windows.Clipboard.ContainsText()) text = System.Windows.Clipboard.GetText(); } catch { }
        if (string.IsNullOrEmpty(text))
        {
            _showToast?.Invoke(AppLocalization.T("Str_ToastClipboardEmpty"));
            return;
        }
        _service.WebDrop.SetSharedClipboardText(text);
        _showToast?.Invoke(AppLocalization.T("Str_AirDrop_PhoneClipShared"));
    }

    private void PhoneQrCard_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void PhoneQrCard_Drop(object sender, DragEventArgs e)
    {
        if (_service is null || !e.Data.GetDataPresent(DataFormats.FileDrop) ||
            e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        int added = _service.WebDrop.AddSharedFiles(files);
        if (added > 0)
            _showToast?.Invoke(AppLocalization.F("Str_AirDrop_PhoneSharedToastFmt", added));
        e.Handled = true;
    }

    private void RefreshPhoneSharedList()
    {
        if (_service is null) return;
        PhoneSharedListPanel.Children.Clear();
        var files = _service.WebDrop.GetSharedFiles();
        PhoneSharedCountText.Text = files.Count == 0
            ? AppLocalization.T("Str_AirDrop_PhoneDropHint")
            : AppLocalization.F("Str_AirDrop_PhoneSharedCountFmt", files.Count);

        foreach (var f in files)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(8, 4, 4, 4),
                Margin = new Thickness(0, 0, 0, 4),
                BorderThickness = new Thickness(1)
            };
            row.SetResourceReference(Border.BackgroundProperty, "BgPrimaryBrush");
            row.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock
            {
                Text = $"{f.Name} · {ClipContentHelper.FormatBytes(f.Size)}",
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            Grid.SetColumn(name, 0);

            grid.Children.Add(name);

            if (f.DownloadedCount > 0)
            {
                var doneTag = new TextBlock
                {
                    Text = AppLocalization.T("Str_AirDrop_PhoneDownloadedTag"),
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(5, 0, 2, 0)
                };
                doneTag.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
                Grid.SetColumn(doneTag, 1);
                grid.Children.Add(doneTag);
            }

            var removeBtn = new System.Windows.Controls.Button
            {
                Width = 20,
                Height = 20,
                Content = "×",
                FontSize = 12,
                Padding = new Thickness(0),
                Style = (Style)FindResource("IconButtonStyle")
            };
            string id = f.Id;
            removeBtn.Click += (_, _) => _service?.WebDrop.RemoveSharedItem(id);
            Grid.SetColumn(removeBtn, 2);

            grid.Children.Add(removeBtn);
            row.Child = grid;
            PhoneSharedListPanel.Children.Add(row);
        }
    }

    private void OnPhoneTransferProgress(WebDropTransferProgress p)
    {
        _phoneProgressHideTimer.Stop();
        PhoneTransferProgressCard.Visibility = Visibility.Visible;
        double pct = Math.Round(p.Progress * 100.0);
        PhoneTransferProgressBar.Value = pct;
        string speed = p.SpeedBytesPerSec > 1 ? $" · {ClipContentHelper.FormatBytes((long)p.SpeedBytesPerSec)}/s" : string.Empty;

        if (p.IsFailed)
        {
            PhoneProgressTitleText.Text = AppLocalization.F("Str_AirDrop_PhoneTransferFailedFmt", p.FileName);
            PhoneProgressMetaText.Text = $"{pct:0}%";
            PhoneTransferProgressBar.SetResourceReference(System.Windows.Controls.Primitives.RangeBase.ForegroundProperty, "DangerBrush");
            PhoneProgressMetaText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            _phoneProgressHideTimer.Start();
        }
        else if (p.IsCompleted)
        {
            PhoneProgressTitleText.Text = AppLocalization.F(
                p.IsUploadFromPhone ? "Str_AirDrop_PhoneUploadDoneFmt" : "Str_AirDrop_PhoneDownloadDoneFmt",
                p.FileName);
            PhoneProgressMetaText.Text = $"100%{speed}";
            PhoneTransferProgressBar.Value = 100;
            PhoneTransferProgressBar.SetResourceReference(System.Windows.Controls.Primitives.RangeBase.ForegroundProperty, "SuccessBrush");
            PhoneProgressMetaText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
            _phoneProgressHideTimer.Start();
        }
        else
        {
            PhoneProgressTitleText.Text = AppLocalization.F(
                p.IsUploadFromPhone ? "Str_AirDrop_PhoneUploadingFmt" : "Str_AirDrop_PhoneDownloadingFmt",
                p.FileName);
            PhoneProgressMetaText.Text = $"{pct:0}%{speed}";
            PhoneTransferProgressBar.SetResourceReference(System.Windows.Controls.Primitives.RangeBase.ForegroundProperty, "BrandOrangeBrush");
            PhoneProgressMetaText.SetResourceReference(TextBlock.ForegroundProperty, "BrandOrangeBrush");
        }
    }

    private void RefreshPhoneReceivedList()
    {
        if (_service is null) return;
        PhoneReceivedListPanel.Children.Clear();
        var items = _service.WebDrop.GetReceivedItems();
        if (items.Count == 0)
        {
            PhoneReceivedSection.Visibility = Visibility.Collapsed;
            return;
        }

        PhoneReceivedSection.Visibility = Visibility.Visible;
        PhoneReceivedHeaderText.Text = AppLocalization.F("Str_AirDrop_PhoneReceivedTitleFmt", items.Count);

        foreach (var item in items)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(0, 0, 0, 4),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };
            card.SetResourceReference(Border.BackgroundProperty, "BgPrimaryBrush");
            card.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var check = new TextBlock
            {
                Text = "✓",
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            check.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
            Grid.SetColumn(check, 0);

            string titleStr = item.IsText
                ? $"[{AppLocalization.T("Str_AirDrop_PhoneTextBadge")}] {item.Title}"
                : item.Title;
            var name = new TextBlock
            {
                Text = titleStr,
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Grid.SetColumn(name, 1);

            string metaStr = item.IsText
                ? item.TimeText
                : $"{ClipContentHelper.FormatBytes(item.Size)} · {item.TimeText}";
            var meta = new TextBlock
            {
                Text = metaStr,
                FontSize = 9.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            meta.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            Grid.SetColumn(meta, 2);

            grid.Children.Add(check);
            grid.Children.Add(name);
            grid.Children.Add(meta);
            card.Child = grid;

            var captured = item;
            card.MouseLeftButtonUp += (_, _) =>
            {
                if (captured.IsText && !string.IsNullOrEmpty(captured.TextContent))
                {
                    try { System.Windows.Clipboard.SetText(captured.TextContent); _showToast?.Invoke(AppLocalization.T("Str_ToastCopied")); } catch { }
                }
                else if (!string.IsNullOrEmpty(captured.FilePath))
                {
                    OpenPath(captured.FilePath!);
                }
            };
            PhoneReceivedListPanel.Children.Add(card);
        }
    }

    private void OpenWifiDirect_Click(object sender, RoutedEventArgs e)
    {
        PhoneQrCard.Visibility = Visibility.Collapsed;
        KvmConfigCard.Visibility = Visibility.Collapsed;
        HistoryPanel.Visibility = Visibility.Collapsed;
        bool open = OfflineWifiCard.Visibility != Visibility.Visible;
        OfflineWifiCard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
            WifiTunNoticeBox.Visibility = AirDropWifiDirectService.HasActiveTunOrVpnAdapter() ? Visibility.Visible : Visibility.Collapsed;
        SyncOverlayCanvasVisibility();
        UpdateHotspotButtons();
    }
    private void CloseWifiDirect_Click(object sender, RoutedEventArgs e) { OfflineWifiCard.Visibility = Visibility.Collapsed; SyncOverlayCanvasVisibility(); }
    private void WifiTabMode_Checked(object sender, RoutedEventArgs e)
    {
        if (PanelWifiHost is null || PanelWifiJoin is null) return;
        bool isHost = WifiTabHostRadio.IsChecked == true;
        PanelWifiHost.Visibility = isHost ? Visibility.Visible : Visibility.Collapsed;
        PanelWifiJoin.Visibility = isHost ? Visibility.Collapsed : Visibility.Visible;
    }
    private async void ToggleHotspot_Click(object sender, RoutedEventArgs e)
    {
        if (_service is null) return;
        if (_service.WifiDirect.IsRunning)
        {
            ToggleHotspotBtn.IsEnabled = false;
            SetStatusText(WifiHostStatusText, AppLocalization.T("Str_AirDrop_WifiStopping"));
            await _service.WifiDirect.StopAsync();
            ToggleHotspotBtn.IsEnabled = true;
            SetStatusText(WifiHostStatusText, string.Empty);
            UpdateHotspotButtons();
            _service.RefreshNetworkAndAnnounce();
            return;
        }
        if (AirDropWifiDirectService.HasActiveTunOrVpnAdapter())
        {
            var confirm = System.Windows.MessageBox.Show(
                AppLocalization.T("Str_AirDrop_WifiTunConfirmMsg"),
                AppLocalization.T("Str_PromptTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes)
                return;
        }
        ToggleHotspotBtn.IsEnabled = false;
        SetStatusText(WifiHostStatusText, AppLocalization.T("Str_AirDrop_WifiStarting"));
        var res = await _service.WifiDirect.StartAsync(_service.GetEffectiveDeviceName(), CancellationToken.None);
        ToggleHotspotBtn.IsEnabled = true;
        if (res.Success)
        {
            string msg = _service.WifiDirect.ReusedExistingHotspot
                ? AppLocalization.T("Str_AirDrop_WifiExistingReused")
                : AppLocalization.F("Str_AirDrop_WifiStartedFmt", res.LocalIp ?? "192.168.137.1");
            SetStatusText(WifiHostStatusText, msg);
            _service.RefreshNetworkAndAnnounce();
        }
        else
        {
            SetStatusText(WifiHostStatusText, res.Error ?? AppLocalization.T("Str_AirDrop_WifiErrGeneric"));
        }
        UpdateHotspotButtons();
    }
    private void CopyHotspot_Click(object sender, RoutedEventArgs e) { try { System.Windows.Clipboard.SetText($"SSID: {HotspotSsidBox.Text}\nPassword: {HotspotPassBox.Text}"); _showToast?.Invoke(AppLocalization.T("Str_AirDrop_WifiCopied")); } catch { } }
    private async void ScanHotspots_Click(object sender, RoutedEventArgs e)
    {
        ScanHotspotsBtn.IsEnabled = false; SetStatusText(WifiJoinStatusText, AppLocalization.T("Str_AirDrop_WifiScanning"));
        var list = await AirDropWifiDirectService.ScanNearbyHotspotsAsync(CancellationToken.None);
        NearbyHotspotsCombo.ItemsSource = list;
        if (list.Count > 0) NearbyHotspotsCombo.SelectedIndex = 0;
        SetStatusText(WifiJoinStatusText, list.Count == 0 ? AppLocalization.T("Str_AirDrop_WifiScanNone") : AppLocalization.F("Str_AirDrop_WifiScanFoundFmt", list.Count));
        ScanHotspotsBtn.IsEnabled = true;
    }
    private void NearbyHotspots_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (NearbyHotspotsCombo.SelectedItem is AirDropWifiNetworkEntry entry) JoinSsidBox.Text = entry.Ssid; }
    private async void ConnectHotspot_Click(object sender, RoutedEventArgs e)
    {
        ConnectHotspotBtn.IsEnabled = false; SetStatusText(WifiJoinStatusText, AppLocalization.T("Str_AirDrop_WifiConnecting"));
        var (ok, val) = await AirDropWifiDirectService.ConnectToHotspotAsync(JoinSsidBox.Text, JoinPassBox.Text, CancellationToken.None);
        ConnectHotspotBtn.IsEnabled = true;
        SetStatusText(WifiJoinStatusText, ok ? AppLocalization.F("Str_AirDrop_WifiConnectedFmt", string.IsNullOrEmpty(val) ? "Wi-Fi" : val) : val);
        RestoreWifiBtn.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        if (ok) _service?.RefreshNetworkAndAnnounce();
    }
    private async void RestoreWifi_Click(object sender, RoutedEventArgs e)
    {
        RestoreWifiBtn.IsEnabled = false;
        SetStatusText(WifiJoinStatusText, AppLocalization.T("Str_AirDrop_WifiRestoring"));
        var (ok, msg) = await AirDropWifiDirectService.DisconnectAndRestoreWifiAsync(
            AirDropWifiDirectService.LastJoinedHotspotSsid,
            AirDropWifiDirectService.LastConnectedPreviousSsid,
            CancellationToken.None);
        RestoreWifiBtn.IsEnabled = true;
        RestoreWifiBtn.Visibility = Visibility.Collapsed;
        SetStatusText(WifiJoinStatusText, ok
            ? (string.IsNullOrEmpty(msg) ? AppLocalization.T("Str_AirDrop_WifiDisconnected") : AppLocalization.F("Str_AirDrop_WifiRestoredFmt", msg))
            : msg);
        _service?.RefreshNetworkAndAnnounce();
    }

    private void AcceptIncoming_Click(object sender, RoutedEventArgs e) { if (_currentIncoming is null || _service is null) return; if (IncomingTrustCheck.IsChecked == true) _service.TrustDevice(_currentIncoming.Offer.SenderDeviceId); _currentIncoming.Complete(AirDropOfferDecision.Accept(_service.GetEffectiveSaveDirectory())); IncomingCard.Visibility = Visibility.Collapsed; _currentIncoming = null; ShowNextIncomingIfIdle(); }
    private void AcceptAsIncoming_Click(object sender, RoutedEventArgs e)
    {
        if (_currentIncoming is null || _service is null) return;
        using var dlg = new Forms.FolderBrowserDialog { SelectedPath = _service.GetEffectiveSaveDirectory() };
        Forms.DialogResult result;
        ModalDialogStateChanged?.Invoke(this, true);
        try { result = dlg.ShowDialog(); }
        finally { ModalDialogStateChanged?.Invoke(this, false); }
        if (result != Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath)) return;
        if (IncomingTrustCheck.IsChecked == true) _service.TrustDevice(_currentIncoming.Offer.SenderDeviceId);
        _currentIncoming.Complete(AirDropOfferDecision.Accept(dlg.SelectedPath));
        IncomingCard.Visibility = Visibility.Collapsed;
        _currentIncoming = null;
        ShowNextIncomingIfIdle();
    }
    private void RejectIncoming_Click(object sender, RoutedEventArgs e) { if (_currentIncoming is null) return; _currentIncoming.Complete(AirDropOfferDecision.Reject(AppLocalization.T("Str_AirDrop_StatusRejected"))); IncomingCard.Visibility = Visibility.Collapsed; _currentIncoming = null; ShowNextIncomingIfIdle(); }

    private void ToggleHistory_Click(object sender, RoutedEventArgs e) { PhoneQrCard.Visibility = Visibility.Collapsed; OfflineWifiCard.Visibility = Visibility.Collapsed; KvmConfigCard.Visibility = Visibility.Collapsed; bool show = HistoryPanel.Visibility != Visibility.Visible; HistoryPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed; SyncOverlayCanvasVisibility(); if (show) RefreshHistoryList(); }
    private void CloseHistory_Click(object sender, RoutedEventArgs e) { HistoryPanel.Visibility = Visibility.Collapsed; SyncOverlayCanvasVisibility(); }
    private void PickSaveDir_Click(object sender, RoutedEventArgs e)
    {
        if (_service is null) return;
        using var dlg = new Forms.FolderBrowserDialog { SelectedPath = _service.GetEffectiveSaveDirectory() };
        Forms.DialogResult result;
        ModalDialogStateChanged?.Invoke(this, true);
        try { result = dlg.ShowDialog(); }
        finally { ModalDialogStateChanged?.Invoke(this, false); }
        if (result == Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
            SaveDirectoryChangedRequested?.Invoke(this, dlg.SelectedPath);
    }
    private void OpenSaveDir_Click(object sender, RoutedEventArgs e) { if (_service is not null) OpenPath(_service.GetEffectiveSaveDirectory()); }
    private static void OpenPath(string path)
    {
        try
        {
            if (File.Exists(path)) Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{path}\"", UseShellExecute = true });
            else if (Directory.Exists(path)) Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{path}\"", UseShellExecute = true });
        }
        catch { }
    }
}
