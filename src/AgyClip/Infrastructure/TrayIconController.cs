using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using Forms = System.Windows.Forms;
using WpfContextMenu = System.Windows.Controls.ContextMenu;

namespace AgyClip.Infrastructure;

public sealed class TrayMenuSnapshot
{
    public string? ActiveRemoteViewerName { get; set; }
    public bool IsHostSubtitleMicActive { get; set; }
    public string? ActiveRemoteShareScopeLabel { get; set; }
    public string? ActiveRemoteControlledPeerName { get; set; }
    public string? ActiveKvmPeerName { get; set; }
    public string TranslateHotkey { get; set; } = string.Empty;
    public bool AutoCapture { get; set; }
    public bool AutoPaste { get; set; }
    public bool AirDropEnabled { get; set; }
    public bool KeepAwake { get; set; }
    public WindowDisplayMode DisplayMode { get; set; } = WindowDisplayMode.Standard;
    public int OnlineAirDropPeers { get; set; }
}

public sealed class TrayMenuCallbacks
{
    public Action OnToggleShow { get; set; } = static () => { };
    public Action OnQuickSave { get; set; } = static () => { };
    public Action OnScreenshot { get; set; } = static () => { };
    public Action OnTranslate { get; set; } = static () => { };
    public Action OnOpenAirDrop { get; set; } = static () => { };
    public Action<bool> OnToggleAirDrop { get; set; } = static _ => { };
    public Action OnUnpinAllWindows { get; set; } = static () => { };
    public Action<bool> OnToggleKeepAwake { get; set; } = static _ => { };
    public Action<WindowDisplayMode> OnSwitchDisplayMode { get; set; } = static _ => { };
    public Action<bool> OnToggleAutoCapture { get; set; } = static _ => { };
    public Action<bool> OnToggleAutoPaste { get; set; } = static _ => { };
    public Action OnOpenSettings { get; set; } = static () => { };
    public Action OnOpenDataFolder { get; set; } = static () => { };
    public Action OnExit { get; set; } = static () => { };
    public Action? OnDisconnectRemote { get; set; }
    public Action? OnDisconnectRemoteViewer { get; set; }
    public Action? OnDisconnectKvm { get; set; }
    public Action? OnConfigureRemoteShareScope { get; set; }
    public Action? OnClearRemoteShareScope { get; set; }
    public Action? OnToggleHostSubtitleMic { get; set; }
    public Action? OnSendHostTypedSubtitle { get; set; }
}

/// <summary>
/// Manages the 502Clip Windows system tray icon and delegates themed WPF context menu construction.
/// </summary>
public sealed class TrayIconController : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Icon _defaultTrayIcon;
    private Icon? _customTrayIcon;
    private readonly Func<WindowDisplayMode>? _getCurrentDisplayMode;
    private readonly Func<int>? _getOnlineAirDropPeers;
    private readonly Func<TrayMenuSnapshot, TrayMenuCallbacks, WpfContextMenu>? _buildContextMenu;
    private readonly TrayMenuCallbacks _callbacks;
    private WpfContextMenu? _activeContextMenu;

    private string? _activeRemoteViewerName;
    private bool _isHostSubtitleMicActive;
    private string? _activeRemoteShareScopeLabel;
    private string? _activeRemoteControlledPeerName;
    private string? _activeKvmPeerName;
    private string _translateHotkey;
    private bool _autoCapture;
    private bool _autoPaste;
    private bool _airDropEnabled;
    private bool _keepAwake;

    public TrayIconController(
        bool initialAutoCapture,
        bool initialAutoPaste,
        bool initialAirDropEnabled,
        bool initialKeepAwake,
        string initialTranslateHotkey,
        Func<string> getDatabasePath,
        Action onShowOrExpand,
        Action onToggleShow,
        Action onQuickSave,
        Action onScreenshot,
        Action onTranslate,
        Action onOpenAirDrop,
        Action<bool> onToggleAirDrop,
        Action onUnpinAllWindows,
        Action<bool> onToggleKeepAwake,
        Action<WindowDisplayMode> onSwitchDisplayMode,
        Action<bool> onToggleAutoCapture,
        Action<bool> onToggleAutoPaste,
        Action onOpenSettings,
        Action onExit,
        Action? onDisconnectRemote = null,
        Action? onDisconnectKvm = null,
        Func<WindowDisplayMode>? getCurrentDisplayMode = null,
        Func<int>? getOnlineAirDropPeers = null,
        Func<TrayMenuSnapshot, TrayMenuCallbacks, WpfContextMenu>? buildContextMenu = null,
        Action? onDisconnectRemoteViewer = null,
        Action? onConfigureRemoteShareScope = null,
        Action? onClearRemoteShareScope = null,
        Action? onToggleHostSubtitleMic = null,
        Action? onSendHostTypedSubtitle = null)
    {
        _defaultTrayIcon = LoadAppIcon();
        _autoCapture = initialAutoCapture;
        _autoPaste = initialAutoPaste;
        _airDropEnabled = initialAirDropEnabled;
        _keepAwake = initialKeepAwake;
        _translateHotkey = initialTranslateHotkey;
        _getCurrentDisplayMode = getCurrentDisplayMode;
        _getOnlineAirDropPeers = getOnlineAirDropPeers;
        _buildContextMenu = buildContextMenu;

        _callbacks = new TrayMenuCallbacks
        {
            OnToggleShow = onToggleShow,
            OnQuickSave = onQuickSave,
            OnScreenshot = onScreenshot,
            OnTranslate = onTranslate,
            OnOpenAirDrop = onOpenAirDrop,
            OnToggleAirDrop = onToggleAirDrop,
            OnUnpinAllWindows = onUnpinAllWindows,
            OnToggleKeepAwake = onToggleKeepAwake,
            OnSwitchDisplayMode = onSwitchDisplayMode,
            OnToggleAutoCapture = onToggleAutoCapture,
            OnToggleAutoPaste = onToggleAutoPaste,
            OnOpenSettings = onOpenSettings,
            OnOpenDataFolder = () =>
            {
                var dbPath = getDatabasePath();
                if (!string.IsNullOrEmpty(dbPath) && File.Exists(dbPath))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select,\"{dbPath}\"",
                        UseShellExecute = true
                    });
                }
            },
            OnExit = onExit,
            OnDisconnectRemote = onDisconnectRemote,
            OnDisconnectRemoteViewer = onDisconnectRemoteViewer,
            OnDisconnectKvm = onDisconnectKvm,
            OnConfigureRemoteShareScope = onConfigureRemoteShareScope,
            OnClearRemoteShareScope = onClearRemoteShareScope,
            OnToggleHostSubtitleMic = onToggleHostSubtitleMic,
            OnSendHostTypedSubtitle = onSendHostTypedSubtitle
        };

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _defaultTrayIcon,
            Text = "502Clip",
            Visible = true
        };
        _notifyIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                onShowOrExpand();
        };
        _notifyIcon.MouseUp += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Right)
                System.Windows.Application.Current?.Dispatcher.BeginInvoke((Action)OpenContextMenu);
        };
    }

    private void OpenContextMenu()
    {
        if (_buildContextMenu is null)
            return;

        if (_activeContextMenu is { IsOpen: true } prev)
            prev.IsOpen = false;

        var snapshot = new TrayMenuSnapshot
        {
            ActiveRemoteViewerName = _activeRemoteViewerName,
            IsHostSubtitleMicActive = _isHostSubtitleMicActive,
            ActiveRemoteShareScopeLabel = _activeRemoteShareScopeLabel,
            ActiveRemoteControlledPeerName = _activeRemoteControlledPeerName,
            ActiveKvmPeerName = _activeKvmPeerName,
            TranslateHotkey = _translateHotkey,
            AutoCapture = _autoCapture,
            AutoPaste = _autoPaste,
            AirDropEnabled = _airDropEnabled,
            KeepAwake = _keepAwake,
            DisplayMode = _getCurrentDisplayMode?.Invoke() ?? WindowDisplayMode.Standard,
            OnlineAirDropPeers = _getOnlineAirDropPeers?.Invoke() ?? 0
        };

        var menu = _buildContextMenu(snapshot, _callbacks);
        if (!string.IsNullOrWhiteSpace(_activeRemoteShareScopeLabel))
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
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeContextMenu, menu))
                _activeContextMenu = null;
        };
        _activeContextMenu = menu;
        menu.IsOpen = true;
    }

    public void SyncAutoCaptureChecked(bool enabled) => _autoCapture = enabled;
    public void SyncAutoPasteChecked(bool enabled) => _autoPaste = enabled;
    public void SyncAirDropEnabledChecked(bool enabled) => _airDropEnabled = enabled;
    public void SyncKeepAwakeChecked(bool enabled) => _keepAwake = enabled;
    public void SyncTranslateHotkey(string hotkeyText) => _translateHotkey = hotkeyText;

    public void SyncRemoteHostSession(RemoteHostSessionInfo? info)
    {
        _activeRemoteViewerName = info?.ViewerName;
        if (info is null) _isHostSubtitleMicActive = false;
    }

    public void SyncHostSubtitleMicActive(bool active) =>
        _isHostSubtitleMicActive = active;

    public void SyncRemoteShareScope(RemoteShareScope? scope) =>
        _activeRemoteShareScopeLabel = scope is { IsLocked: true } ? scope.DisplayLabel : null;

    public void SyncRemoteViewerSessions(IReadOnlyList<RemoteViewerSessionInfo>? sessions)
    {
        if (sessions is null || sessions.Count == 0)
        {
            _activeRemoteControlledPeerName = null;
            return;
        }
        string first = string.IsNullOrWhiteSpace(sessions[0].HostName) ? "PC" : sessions[0].HostName;
        _activeRemoteControlledPeerName = sessions.Count == 1 ? first : $"{first} +{sessions.Count - 1}";
    }

    public void SyncKvmStatus(KvmStatusSnapshot? status)
    {
        bool active = status is not null && status.State != KvmConnectionState.Disconnected;
        _activeKvmPeerName = active ? (status?.PeerName ?? "PC") : null;
    }

    public void SetCustomIcon(Icon? customIcon, string? tooltipSuffix = null)
    {
        var previous = _customTrayIcon;
        _customTrayIcon = customIcon;
        _notifyIcon.Icon = customIcon ?? _defaultTrayIcon;

        var tip = string.IsNullOrWhiteSpace(tooltipSuffix)
            ? "502Clip"
            : $"502Clip · {tooltipSuffix!.Trim()}";
        if (tip.Length > 63)
            tip = tip.Substring(0, 62) + "…";
        _notifyIcon.Text = tip;

        previous?.Dispose();
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            var resourceInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Resources/502Clip.ico"));
            if (resourceInfo?.Stream is not null)
            {
                using var stream = resourceInfo.Stream;
                return new Icon(stream, new System.Drawing.Size(32, 32));
            }
        }
        catch { }

        try
        {
            var exe = Net48Compat.CurrentProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted is not null)
                    return extracted;
            }
        }
        catch { }

        return (Icon)SystemIcons.Application.Clone();
    }

    public void Dispose()
    {
        if (_activeContextMenu is { IsOpen: true } openMenu)
            openMenu.IsOpen = false;
        _activeContextMenu = null;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _customTrayIcon?.Dispose();
        _defaultTrayIcon.Dispose();
    }
}
