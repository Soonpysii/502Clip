using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Native.RemoteDesktop;

namespace AgyClip.Services.RemoteDesktop;

/// <summary>
/// Headless, clipboard-isolated Remote Desktop controller exposed to the local `502clip-cli` Named Pipe server.
/// Never opens GUI windows unless `--watch` is requested, and never reads or writes the local Windows clipboard.
/// </summary>
public sealed class AgentRemoteController : IDisposable
{
    private const int DefaultConnectTimeoutMs = 48_000;
    private const int TempShotRetentionMinutes = 30;
    private const ushort VkReturn = 0x0D;
    private const ushort VkTab = 0x09;

    private readonly IAppSettingsStore _settingsStore;
    private readonly AirDropService _airDropService;
    private readonly RemoteDesktopService _remoteService;
    private readonly Func<byte[], int, int, int, double, double, Task<OcrRecognitionResult>> _ocrRecognizer;

    private readonly object _lock = new();
    private readonly Dictionary<string, AgentManagedSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private string? _defaultDeviceId;
    private bool _disposed;

    private sealed class AgentManagedSession
    {
        public RemoteDesktopClientSession Session { get; }
        public bool OwnedByAgent;
        public readonly object Sync = new();
        public string LatestRemoteClipboardText = string.Empty;
        public long ClipboardSeq;
        public long FrameSeq;
        public bool PrivacyAckReceived;
        public bool PrivacyActive;
        public string PrivacyReason = string.Empty;
        public bool HasTopologyUpdate;
        public TaskCompletionSource<bool>? PendingFrameTcs;
        public TaskCompletionSource<bool>? PendingClipTcs;
        public TaskCompletionSource<bool>? PendingPrivacyTcs;
        public TaskCompletionSource<bool>? PendingTopoTcs;

        public EventHandler<RemoteDecodedFrameEventArgs>? FrameHandler;
        public EventHandler<RemoteClipboardPayload>? ClipHandler;
        public EventHandler<RemotePrivacyScreenStatePayload>? PrivacyHandler;
        public EventHandler<RemoteDisplayTopologyPayload>? TopoHandler;
        public EventHandler<string>? DiscHandler;

        public AgentManagedSession(RemoteDesktopClientSession session)
        {
            Session = session;
            PrivacyActive = session.IsPrivacyScreenActive;
        }
    }

    public AgentRemoteController(
        IAppSettingsStore settingsStore,
        AirDropService airDropService,
        RemoteDesktopService remoteService,
        Func<byte[], int, int, int, double, double, Task<OcrRecognitionResult>>? ocrRecognizer = null)
    {
        _settingsStore = settingsStore;
        _airDropService = airDropService;
        _remoteService = remoteService;
        _ocrRecognizer = ocrRecognizer ?? WindowsOcrService.RecognizeBgraAsync;
    }

    public static string BuildAgentOnboardingPrompt(string baseDir, bool isEnglish)
    {
        string cleanBase = string.IsNullOrWhiteSpace(baseDir)
            ? AppContext.BaseDirectory
            : baseDir.Trim();
        string cliPath = Path.Combine(cleanBase, "502clip-cli.exe");
        string skillPath = Path.Combine(cleanBase, "skills", "502clip-remote", "SKILL.md");

        if (isEnglish)
        {
            return
                $"You can control another LAN Windows PC headlessly via 502Clip CLI without disturbing my local mouse, keyboard, focus, or clipboard.\n" +
                $"- CLI executable: \"{cliPath}\" (or `502clip-cli` directly in a new terminal)\n" +
                $"- Full Skill guide: \"{skillPath}\" (please read this file first for full commands & safety rules)\n" +
                $"Quick commands:\n" +
                $"  \"{cliPath}\" ping\n" +
                $"  \"{cliPath}\" peers --refresh\n" +
                $"  \"{cliPath}\" remote connect \"<name-or-ip>\"\n" +
                $"  \"{cliPath}\" remote ocr --find \"<text>\"\n" +
                $"  \"{cliPath}\" remote screenshot --grid --max-width 1280\n" +
                $"  \"{cliPath}\" remote click <x> <y> / type \"<text>\" --enter / key \"Ctrl+S\"\n" +
                $"  \"{cliPath}\" remote disconnect";
        }

        return
            $"你可以通过本机的 502Clip CLI 在后台隐式远程操控局域网内的另一台 Windows 电脑（完全不干扰我本机的键鼠、焦点与剪贴板）：\n" +
            $"- CLI 路径：\"{cliPath}\"（新开终端也可直接运行 `502clip-cli`）\n" +
            $"- 完整 Skill 说明：\"{skillPath}\"（建议先读取此文件了解完整命令与规范，也可直接安装为 Skill）\n" +
            $"常用命令速查：\n" +
            $"  \"{cliPath}\" ping\n" +
            $"  \"{cliPath}\" peers --refresh\n" +
            $"  \"{cliPath}\" remote connect \"<设备名或IP>\"\n" +
            $"  \"{cliPath}\" remote ocr --find \"<目标文字>\"\n" +
            $"  \"{cliPath}\" remote screenshot --grid --max-width 1280\n" +
            $"  \"{cliPath}\" remote click <x> <y> / type \"<文本>\" --enter / key \"Ctrl+S\"\n" +
            $"  \"{cliPath}\" remote disconnect";
    }

    public async Task<string> ExecuteJsonAsync(string requestJson, CancellationToken ct)
    {
        if (_disposed)
            return ErrorJson("Disposed", "502Clip is shutting down.");

        AgentCliRequest? req;
        try
        {
            req = JsonSerializer.Deserialize<AgentCliRequest>(requestJson, AgentCliProtocol.JsonOptions);
        }
        catch (Exception ex)
        {
            return ErrorJson("BadRequest", $"Invalid JSON request: {ex.Message}");
        }

        if (req is null || string.IsNullOrWhiteSpace(req.Command))
            return ErrorJson("BadRequest", "Missing command.");

        string cmd = req.Command.Trim().ToLowerInvariant();
        var args = req.Args ?? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (cmd == "ping")
                return HandlePing();

            if (!_settingsStore.Current.AgentCliEnabled)
                return ErrorJson("CliDisabled", "Local CLI / Agent remote control is disabled in 502Clip Settings.");

            return cmd switch
            {
                "peers" => await HandlePeersAsync(args, ct).ConfigureAwait(false),
                "remote.connect" => await HandleConnectAsync(args, ct).ConfigureAwait(false),
                "remote.sessions" => HandleSessions(),
                "remote.status" => HandleStatus(args),
                "remote.watch" => HandleWatch(args),
                "remote.display" => await HandleDisplayAsync(args, ct).ConfigureAwait(false),
                "remote.privacy" => await HandlePrivacyAsync(args, ct).ConfigureAwait(false),
                "remote.disconnect" => HandleDisconnect(args),
                "remote.screenshot" => await HandleScreenshotAsync(args, ct).ConfigureAwait(false),
                "remote.ocr" => await HandleOcrAsync(args, ct).ConfigureAwait(false),
                "remote.move" => HandleMouseMove(args),
                "remote.click" => await HandleMouseClickAsync(args, ct).ConfigureAwait(false),
                "remote.mouse_down" => HandleMouseButton(args, isDown: true),
                "remote.mouse_up" => HandleMouseButton(args, isDown: false),
                "remote.drag" => await HandleDragAsync(args, ct).ConfigureAwait(false),
                "remote.scroll" => HandleScroll(args),
                "remote.key" => await HandleKeyAsync(args, ct).ConfigureAwait(false),
                "remote.key_down" => HandleSingleKeyEdge(args, isDown: true),
                "remote.key_up" => HandleSingleKeyEdge(args, isDown: false),
                "remote.type" => await HandleTypeAsync(args, ct).ConfigureAwait(false),
                "remote.release_all" => HandleReleaseAll(args),
                "remote.clip_get" => await HandleClipGetAsync(args, ct).ConfigureAwait(false),
                "remote.clip_set" => HandleClipSet(args),
                "remote.send_file" => await HandleSendFileAsync(args, ct).ConfigureAwait(false),
                _ => ErrorJson("UnknownCommand", $"Unknown command: {req.Command}")
            };
        }
        catch (OperationCanceledException)
        {
            return ErrorJson("Timeout", "Command canceled or timed out.");
        }
        catch (Exception ex)
        {
            return ErrorJson("InternalError", ex.Message);
        }
    }

    private string HandlePing()
    {
        SyncExternalSessions();
        int count;
        lock (_lock) count = _sessions.Count;

        string baseDir = AppContext.BaseDirectory;
        string skillPath = Path.Combine(baseDir, "skills", "502clip-remote", "SKILL.md");

        return OkJson(new
        {
            running = true,
            version = AppUpdateService.GetCurrentVersionString(),
            agentCliEnabled = _settingsStore.Current.AgentCliEnabled,
            deviceName = _airDropService.GetEffectiveDeviceName(),
            deviceId = _airDropService.DeviceId,
            airDropActive = _airDropService.IsActive,
            activeSessionCount = count,
            elevationServiceRunning = ElevationServiceInstaller.IsRunningForExecutable(Net48Compat.CurrentProcessPath),
            skillPath = File.Exists(skillPath) ? skillPath : null
        });
    }

    private async Task<string> HandlePeersAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        bool refresh = GetBool(args, "refresh", defaultValue: false);
        bool freshlyActivated = EnsureAirDropActive();

        int defaultWait = freshlyActivated ? 800 : (refresh ? 250 : 0);
        int waitMs = Math.Max(0, Math.Min(10_000, GetInt(args, "waitMs", defaultWait)));

        if (refresh && _airDropService.IsActive)
            _airDropService.RefreshNetworkAndAnnounce();
        if (waitMs > 0)
            await Task.Delay(waitMs, ct).ConfigureAwait(false);

        SyncExternalSessions();
        var peers = _airDropService.GetPeers();
        string? defaultId;
        HashSet<string> connectedIds;
        lock (_lock)
        {
            defaultId = _defaultDeviceId;
            connectedIds = new HashSet<string>(_sessions.Keys, StringComparer.OrdinalIgnoreCase);
        }

        var items = peers.Select(p => new
        {
            deviceId = p.DeviceId,
            name = p.DeviceName,
            ip = p.BestIp,
            port = p.TcpPort,
            authorizedPermission = _remoteService.GetAuthorizedPermission(p.DeviceId).ToString(),
            connected = connectedIds.Contains(p.DeviceId),
            isDefault = string.Equals(defaultId, p.DeviceId, StringComparison.OrdinalIgnoreCase)
        }).ToList();

        return OkJson(new { peers = items, count = items.Count });
    }

    private async Task<string> HandleConnectAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        string target = GetString(args, "target") ?? GetString(args, "peer") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(target))
            return ErrorJson("BadRequest", "Missing target peer (name, deviceId, or IP[:port]).");

        bool viewOnly = GetBool(args, "viewOnly", defaultValue: false);
        bool watch = GetBool(args, "watch", defaultValue: false);
        bool privacy = GetBool(args, "privacy", defaultValue: false);
        int timeoutMs = Math.Max(3000, Math.Min(120_000, GetInt(args, "timeoutMs", DefaultConnectTimeoutMs)));

        bool freshlyActivated = EnsureAirDropActive();
        if (freshlyActivated && !TryParseIpAndPort(target.Trim(), out _, out _))
            await Task.Delay(450, ct).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        var (peer, resolveErr) = await ResolvePeerAsync(target, timeoutCts.Token).ConfigureAwait(false);
        if (peer is null)
            return ErrorJson("PeerNotFound", resolveErr ?? $"Could not find LAN peer '{target}'.");

        SyncExternalSessions();
        AgentManagedSession? managed;
        lock (_lock) _sessions.TryGetValue(peer.DeviceId, out managed);

        bool reused = false;
        if (managed is not null && !managed.Session.IsDisposedOrEnded)
        {
            reused = true;
            lock (_lock) _defaultDeviceId = peer.DeviceId;
        }
        else
        {
            var perm = viewOnly ? RemoteAccessPermission.ViewOnly : RemoteAccessPermission.Control;
            var res = await _remoteService.ConnectToPeerAsync(peer, perm, timeoutCts.Token, autoStart: true).ConfigureAwait(false);
            if (!res.Success || res.Session is null)
                return ErrorJson(res.ErrorCode ?? "ConnectFailed", res.ErrorMessage ?? $"Failed to connect ({res.ErrorCode}).");

            managed = AttachSession(res.Session, setAsDefault: true, ownedByAgent: true);
            res.Session.RequestKeyFrame();
            await WaitForFirstFrameAsync(managed, 5000, timeoutCts.Token).ConfigureAwait(false);
        }

        if (watch)
            _remoteService.RequestWatchWindow(managed.Session);

        bool? privacyAck = null;
        if (privacy && managed.Session.GrantedPermission == RemoteAccessPermission.Control)
        {
            privacyAck = await SetPrivacyAndAwaitAsync(managed, enable: true, 1500, timeoutCts.Token).ConfigureAwait(false);
        }

        var topo = managed.Session.Topology;
        var tel = managed.Session.GetCurrentTelemetrySnapshot();
        return OkJson(new
        {
            reused,
            sessionId = managed.Session.SessionId,
            hostDeviceId = managed.Session.HostDeviceId,
            hostName = managed.Session.HostName,
            ip = managed.Session.Peer.BestIp,
            permission = managed.Session.GrantedPermission.ToString(),
            supportsUnicode = managed.Session.SupportsUnicodeKeyInput,
            width = tel.Width,
            height = tel.Height,
            displayIndex = topo.SelectedIndex,
            displays = topo.Displays,
            isForegroundElevated = tel.IsForegroundElevated,
            isSecureDesktop = tel.IsSecureDesktop,
            isSystemServiceActive = tel.IsSystemServiceActive,
            isPrivacyScreen = privacyAck ?? managed.Session.IsPrivacyScreenActive,
            isShareScopeLocked = topo.IsShareScopeLocked,
            shareScopeMode = topo.ShareScopeMode.ToString(),
            shareScopeLabel = topo.ShareScopeLabel
        });
    }

    private string HandleSessions()
    {
        SyncExternalSessions();
        List<object> list;
        lock (_lock)
        {
            list = _sessions.Values.Select(m =>
            {
                var tel = m.Session.GetCurrentTelemetrySnapshot();
                var topo = m.Session.Topology;
                return (object)new
                {
                    isDefault = string.Equals(_defaultDeviceId, m.Session.HostDeviceId, StringComparison.OrdinalIgnoreCase),
                    sessionId = m.Session.SessionId,
                    hostDeviceId = m.Session.HostDeviceId,
                    hostName = m.Session.HostName,
                    ip = m.Session.Peer.BestIp,
                    permission = m.Session.GrantedPermission.ToString(),
                    width = tel.Width,
                    height = tel.Height,
                    displayIndex = topo.SelectedIndex,
                    isPrivacyScreen = m.Session.IsPrivacyScreenActive,
                    isSecureDesktop = tel.IsSecureDesktop,
                    isForegroundElevated = tel.IsForegroundElevated,
                    isSystemServiceActive = tel.IsSystemServiceActive,
                    isShareScopeLocked = topo.IsShareScopeLocked,
                    shareScopeMode = topo.ShareScopeMode.ToString(),
                    shareScopeLabel = topo.ShareScopeLabel
                };
            }).ToList();
        }
        return OkJson(new { sessions = list, count = list.Count });
    }

    private string HandleStatus(Dictionary<string, JsonElement> args)
    {
        if (!TryResolveSession(args, out var m, out var err))
            return err!;

        var s = m!.Session;
        var tel = s.GetCurrentTelemetrySnapshot();
        var topo = s.Topology;
        object? cursor = s.TryGetLatestCursorSnapshot(out var cur)
            ? new { x = cur.X, y = cur.Y, visible = cur.Visible }
            : null;

        return OkJson(new
        {
            sessionId = s.SessionId,
            hostDeviceId = s.HostDeviceId,
            hostName = s.HostName,
            ip = s.Peer.BestIp,
            permission = s.GrantedPermission.ToString(),
            supportsUnicode = s.SupportsUnicodeKeyInput,
            width = tel.Width,
            height = tel.Height,
            fps = Math.Round(tel.Fps, 1),
            rttMs = tel.RttMs,
            codec = tel.ActiveCodec.ToString(),
            isIdle = tel.IsIdle,
            isSharpSettled = tel.IsSharpSettled,
            isPrivacyScreen = s.IsPrivacyScreenActive,
            isForegroundElevated = tel.IsForegroundElevated,
            isSecureDesktop = tel.IsSecureDesktop,
            isSystemServiceActive = tel.IsSystemServiceActive,
            displayIndex = topo.SelectedIndex,
            displays = topo.Displays,
            isShareScopeLocked = topo.IsShareScopeLocked,
            shareScopeMode = topo.ShareScopeMode.ToString(),
            shareScopeLabel = topo.ShareScopeLabel,
            cursor
        });
    }

    private string HandleWatch(Dictionary<string, JsonElement> args)
    {
        if (!TryResolveSession(args, out var m, out var err))
            return err!;

        _remoteService.RequestWatchWindow(m!.Session);
        return OkJson(new { hostDeviceId = m.Session.HostDeviceId, hostName = m.Session.HostName, watching = true });
    }

    private async Task<string> HandleDisplayAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        if (!TryResolveSession(args, out var m, out var err))
            return err!;

        if (!TryGetInt(args, "index", out int index) || index < 0)
            return ErrorJson("BadRequest", "Missing or invalid display index.");

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (m!.Sync) m.PendingTopoTcs = tcs;

        m.Session.SwitchDisplay(index);
        m.Session.RequestKeyFrame();
        using (var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            delayCts.CancelAfter(1500);
            try
            {
                await Task.WhenAny(tcs.Task, Task.Delay(1500, delayCts.Token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }

        var topo = m.Session.Topology;
        return OkJson(new
        {
            displayIndex = topo.SelectedIndex,
            displays = topo.Displays,
            isShareScopeLocked = topo.IsShareScopeLocked,
            shareScopeMode = topo.ShareScopeMode.ToString(),
            shareScopeLabel = topo.ShareScopeLabel
        });
    }

    private async Task<string> HandlePrivacyAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        if (!TryResolveSession(args, out var m, out var err))
            return err!;
        if (!EnsureControl(m!.Session, out var permErr))
            return permErr!;

        if (!TryGetBool(args, "enable", out bool enable))
            return ErrorJson("BadRequest", "Missing privacy enable flag (on/off).");

        bool active = await SetPrivacyAndAwaitAsync(m, enable, 1500, ct).ConfigureAwait(false);
        string reason;
        lock (m.Sync) reason = m.PrivacyReason;

        return OkJson(new { isPrivacyScreen = active, requested = enable, reason });
    }

    private string HandleDisconnect(Dictionary<string, JsonElement> args)
    {
        SyncExternalSessions();
        bool all = GetBool(args, "all", defaultValue: false);
        if (all)
        {
            List<AgentManagedSession> toClose;
            lock (_lock)
            {
                toClose = _sessions.Values.ToList();
                _sessions.Clear();
                _defaultDeviceId = null;
            }
            foreach (var m in toClose)
            {
                DetachHandlers(m);
                m.Session.Disconnect("AgentCliDisconnect");
                ScheduleDisposeIfOwned(m);
            }
            return OkJson(new { disconnectedCount = toClose.Count });
        }

        if (!TryResolveSession(args, out var target, out var err))
            return err!;

        string id = target!.Session.HostDeviceId;
        lock (_lock)
        {
            _sessions.Remove(id);
            if (string.Equals(_defaultDeviceId, id, StringComparison.OrdinalIgnoreCase))
                _defaultDeviceId = _sessions.Keys.FirstOrDefault();
        }
        DetachHandlers(target);
        target.Session.Disconnect("AgentCliDisconnect");
        ScheduleDisposeIfOwned(target);
        return OkJson(new { disconnected = true, hostDeviceId = id, hostName = target.Session.HostName });
    }

    private async Task<string> HandleScreenshotAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        if (!TryResolveSession(args, out var m, out var err))
            return err!;

        int waitFreshMs = Math.Max(0, Math.Min(10_000, GetInt(args, "waitFreshMs", 0)));
        if (!m!.Session.TryGetLatestFrameSize(out _, out _))
        {
            m.Session.RequestKeyFrame();
            await WaitForFirstFrameAsync(m, Math.Max(2500, waitFreshMs), ct).ConfigureAwait(false);
        }
        else if (waitFreshMs > 0)
        {
            long baseSeq;
            lock (m.Sync) baseSeq = m.FrameSeq;
            await WaitForFrameAfterAsync(m, baseSeq, waitFreshMs, ct).ConfigureAwait(false);
        }

        if (!m.Session.TryCopyLatestFrameTopDownBgra(out byte[] bgra, out int screenW, out int screenH))
            return ErrorJson("NoFrame", "No decoded frame is currently available from the remote host.");

        int rx = 0, ry = 0, rw = screenW, rh = screenH;
        string? regionStr = GetString(args, "region");
        if (!string.IsNullOrWhiteSpace(regionStr))
        {
            if (!TryParseRegion(regionStr!, screenW, screenH, out rx, out ry, out rw, out rh))
                return ErrorJson("BadRequest", $"Invalid region '{regionStr}'. Expected x,y,w,h.");
        }

        double scale = GetDouble(args, "scale", 1.0);
        int maxWidth = GetInt(args, "maxWidth", 0);
        if (scale <= 0 || scale > 4.0) scale = 1.0;
        if (maxWidth > 0 && rw * scale > maxWidth)
            scale = maxWidth / (double)rw;

        int outW = Math.Max(1, (int)Math.Round(rw * scale));
        int outH = Math.Max(1, (int)Math.Round(rh * scale));
        bool grid = GetBool(args, "grid", defaultValue: false);
        int gridStep = Math.Max(25, Math.Min(2000, GetInt(args, "gridStep", 200)));
        string format = (GetString(args, "format") ?? string.Empty).Trim().ToLowerInvariant();
        string? outputPath = GetString(args, "output");
        if (string.IsNullOrWhiteSpace(format))
        {
            format = (!string.IsNullOrWhiteSpace(outputPath) &&
                      (outputPath!.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                       outputPath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)))
                ? "jpeg"
                : "png";
        }
        else if (format == "jpg")
        {
            format = "jpeg";
        }
        else if (format is not ("png" or "jpeg"))
        {
            return ErrorJson("BadRequest", $"Unsupported screenshot format '{format}'. Use png, jpg, or jpeg.");
        }
        int quality = Math.Max(10, Math.Min(100, GetInt(args, "quality", 85)));

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "502Clip_AgentShots");
            Directory.CreateDirectory(tempDir);
            PruneOldTempScreenshots(tempDir);
            string ext = format == "jpeg" ? "jpg" : "png";
            outputPath = Path.Combine(tempDir, $"shot_{DateTime.Now:yyyyMMdd_HHmmss_fff}.{ext}");
        }
        else
        {
            outputPath = Path.GetFullPath(outputPath!);
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir!);
        }

        using (var srcBmp = CreateBitmapFromTopDownBgra(bgra, screenW, screenH, rx, ry, rw, rh))
        using (var outBmp = new Bitmap(outW, outH, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(outBmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(srcBmp, new Rectangle(0, 0, outW, outH), new Rectangle(0, 0, rw, rh), GraphicsUnit.Pixel);

            if (grid)
                DrawCoordinateGrid(g, rx, ry, rw, rh, outW, outH, gridStep);

            if (format == "jpeg")
                SaveJpeg(outBmp, outputPath, quality);
            else
                outBmp.Save(outputPath, ImageFormat.Png);
        }

        var tel = m.Session.GetCurrentTelemetrySnapshot();
        object? cursor = m.Session.TryGetLatestCursorSnapshot(out var cur)
            ? new { x = cur.X, y = cur.Y, visible = cur.Visible }
            : null;

        return OkJson(new
        {
            path = outputPath,
            format,
            screenWidth = screenW,
            screenHeight = screenH,
            imageWidth = outW,
            imageHeight = outH,
            scaleX = Math.Round(outW / (double)rw, 4),
            scaleY = Math.Round(outH / (double)rh, 4),
            region = new { x = rx, y = ry, width = rw, height = rh },
            displayIndex = m.Session.Topology.SelectedIndex,
            cursor,
            isSecureDesktop = tel.IsSecureDesktop,
            isForegroundElevated = tel.IsForegroundElevated,
            isSystemServiceActive = tel.IsSystemServiceActive
        });
    }

    private async Task<string> HandleOcrAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        if (!TryResolveSession(args, out var m, out var err))
            return err!;

        if (!m!.Session.TryGetLatestFrameSize(out _, out _))
        {
            m.Session.RequestKeyFrame();
            await WaitForFirstFrameAsync(m, 2500, ct).ConfigureAwait(false);
        }

        if (!m.Session.TryCopyLatestFrameTopDownBgra(out byte[] bgra, out int screenW, out int screenH))
            return ErrorJson("NoFrame", "No decoded frame is currently available from the remote host.");

        int rx = 0, ry = 0, rw = screenW, rh = screenH;
        string? regionStr = GetString(args, "region");
        if (!string.IsNullOrWhiteSpace(regionStr))
        {
            if (!TryParseRegion(regionStr!, screenW, screenH, out rx, out ry, out rw, out rh))
                return ErrorJson("BadRequest", $"Invalid region '{regionStr}'. Expected x,y,w,h.");
        }

        byte[] ocrBuf;
        if (rx == 0 && ry == 0 && rw == screenW && rh == screenH)
        {
            ocrBuf = bgra;
        }
        else
        {
            ocrBuf = CropTopDownBgra(bgra, screenW, rx, ry, rw, rh);
        }

        var result = await _ocrRecognizer(ocrBuf, rw, rh, rw * 4, 1.0, 1.0).ConfigureAwait(false);
        bool rapidInstalled = false;
        try { rapidInstalled = OcrEngineManager.InspectInstallation().IsInstalled; } catch { }

        string? findQuery = GetString(args, "find");
        var lines = result.Lines.Select(line =>
        {
            double bx = Math.Round(line.Bounds.X + rx, 1);
            double by = Math.Round(line.Bounds.Y + ry, 1);
            double bw = Math.Round(line.Bounds.Width, 1);
            double bh = Math.Round(line.Bounds.Height, 1);
            return new
            {
                text = line.Text,
                bounds = new { x = bx, y = by, width = bw, height = bh },
                center = new { x = (int)Math.Round(bx + bw / 2.0), y = (int)Math.Round(by + bh / 2.0) }
            };
        }).ToList();

        var matches = string.IsNullOrWhiteSpace(findQuery)
            ? null
            : lines.Where(l => l.text.IndexOf(findQuery!, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

        return OkJson(new
        {
            isAvailable = result.IsAvailable,
            engine = rapidInstalled ? "RapidOCR" : "WindowsOCR",
            screenWidth = screenW,
            screenHeight = screenH,
            region = new { x = rx, y = ry, width = rw, height = rh },
            fullText = string.Join("\n", result.Lines.Select(l => l.Text)),
            lines,
            matches
        });
    }

    private string HandleMouseMove(Dictionary<string, JsonElement> args)
    {
        if (!TryResolveControlSession(args, out var m, out var err))
            return err!;
        if (!TryResolveCoordinates(m!.Session, args, "x", "y", out ushort nx, out ushort ny, out byte monIdx, out int px, out int py, out err))
            return err!;

        m.Session.EnqueueMouseMove(nx, ny, monIdx);
        return OkJson(new { x = px, y = py, normX = nx, normY = ny, displayIndex = monIdx });
    }

    private async Task<string> HandleMouseClickAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        if (!TryResolveControlSession(args, out var m, out var err))
            return err!;
        if (!TryResolveCoordinates(m!.Session, args, "x", "y", out ushort nx, out ushort ny, out byte monIdx, out int px, out int py, out err))
            return err!;
        if (!TryParseButton(GetString(args, "button"), out var button))
            return ErrorJson("BadRequest", "Invalid button. Use left, right, middle, x1, or x2.");

        int count = Math.Max(1, Math.Min(5, GetInt(args, "count", GetBool(args, "double", false) ? 2 : 1)));
        m.Session.EnqueueMouseMove(nx, ny, monIdx);
        for (int i = 0; i < count; i++)
        {
            m.Session.SendMouseButton(nx, ny, button, isDown: true, monIdx);
            await Task.Delay(20, ct).ConfigureAwait(false);
            m.Session.SendMouseButton(nx, ny, button, isDown: false, monIdx);
            if (i + 1 < count)
                await Task.Delay(35, ct).ConfigureAwait(false);
        }

        return OkJson(new { x = px, y = py, button = button.ToString().ToLowerInvariant(), count, displayIndex = monIdx });
    }

    private string HandleMouseButton(Dictionary<string, JsonElement> args, bool isDown)
    {
        if (!TryResolveControlSession(args, out var m, out var err))
            return err!;
        if (!TryResolveCoordinates(m!.Session, args, "x", "y", out ushort nx, out ushort ny, out byte monIdx, out int px, out int py, out err))
            return err!;
        if (!TryParseButton(GetString(args, "button"), out var button))
            return ErrorJson("BadRequest", "Invalid button. Use left, right, middle, x1, or x2.");

        m.Session.SendMouseButton(nx, ny, button, isDown, monIdx);
        return OkJson(new { x = px, y = py, button = button.ToString().ToLowerInvariant(), isDown, displayIndex = monIdx });
    }

    private async Task<string> HandleDragAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        if (!TryResolveControlSession(args, out var m, out var err))
            return err!;
        if (!TryResolveCoordinates(m!.Session, args, "x1", "y1", out ushort nx1, out ushort ny1, out byte monIdx, out int px1, out int py1, out err))
            return err!;
        if (!TryResolveCoordinates(m.Session, args, "x2", "y2", out ushort nx2, out ushort ny2, out _, out int px2, out int py2, out err))
            return err!;
        if (!TryParseButton(GetString(args, "button"), out var button))
            return ErrorJson("BadRequest", "Invalid button. Use left, right, middle, x1, or x2.");

        int steps = Math.Max(2, Math.Min(60, GetInt(args, "steps", 12)));
        int durationMs = Math.Max(20, Math.Min(5000, GetInt(args, "durationMs", 180)));
        int stepDelay = Math.Max(1, durationMs / steps);

        m.Session.EnqueueMouseMove(nx1, ny1, monIdx);
        await Task.Delay(15, ct).ConfigureAwait(false);
        m.Session.SendMouseButton(nx1, ny1, button, isDown: true, monIdx);
        for (int i = 1; i <= steps; i++)
        {
            double t = i / (double)steps;
            ushort ix = (ushort)Net48Compat.Clamp((int)Math.Round(nx1 + (nx2 - nx1) * t), 0, 65535);
            ushort iy = (ushort)Net48Compat.Clamp((int)Math.Round(ny1 + (ny2 - ny1) * t), 0, 65535);
            await Task.Delay(stepDelay, ct).ConfigureAwait(false);
            m.Session.EnqueueMouseMove(ix, iy, monIdx);
        }
        m.Session.SendMouseButton(nx2, ny2, button, isDown: false, monIdx);

        return OkJson(new { from = new { x = px1, y = py1 }, to = new { x = px2, y = py2 }, steps, button = button.ToString().ToLowerInvariant() });
    }

    private string HandleScroll(Dictionary<string, JsonElement> args)
    {
        if (!TryResolveControlSession(args, out var m, out var err))
            return err!;
        if (!TryResolveCoordinates(m!.Session, args, "x", "y", out ushort nx, out ushort ny, out byte monIdx, out int px, out int py, out err))
            return err!;

        short deltaY = (short)Net48Compat.Clamp(GetInt(args, "deltaY", -120), short.MinValue, short.MaxValue);
        short deltaX = (short)Net48Compat.Clamp(GetInt(args, "deltaX", 0), short.MinValue, short.MaxValue);
        m.Session.SendMouseWheel(nx, ny, deltaY, deltaX, monIdx);
        return OkJson(new { x = px, y = py, deltaY, deltaX, displayIndex = monIdx });
    }

    private async Task<string> HandleKeyAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        if (!TryResolveControlSession(args, out var m, out var err))
            return err!;

        string? chord = GetString(args, "keys") ?? GetString(args, "key");
        if (!RemoteKeyChordParser.TryParseChord(chord, out var keys, out var special, out var parseErr))
            return ErrorJson("BadRequest", parseErr ?? "Invalid key chord.");

        if (special.HasValue)
        {
            m!.Session.SendSpecialShortcut(special.Value);
            return OkJson(new { keys = chord, specialShortcut = special.Value.ToString() });
        }

        for (int i = 0; i < keys.Count; i++)
            m!.Session.SendKeyEvent(keys[i].Vk, 0, keys[i].Extended ? RemoteKeyFlags.Extended : RemoteKeyFlags.None);

        await Task.Delay(20, ct).ConfigureAwait(false);

        for (int i = keys.Count - 1; i >= 0; i--)
        {
            var flags = RemoteKeyFlags.KeyUp | (keys[i].Extended ? RemoteKeyFlags.Extended : RemoteKeyFlags.None);
            m!.Session.SendKeyEvent(keys[i].Vk, 0, flags);
        }

        return OkJson(new { keys = chord, count = keys.Count });
    }

    private string HandleSingleKeyEdge(Dictionary<string, JsonElement> args, bool isDown)
    {
        if (!TryResolveControlSession(args, out var m, out var err))
            return err!;

        string? token = GetString(args, "key") ?? GetString(args, "keys");
        if (!RemoteKeyChordParser.TryParseSingleKey(token, out ushort vk, out bool extended))
            return ErrorJson("BadRequest", $"Unknown key token: '{token}'.");

        var flags = (isDown ? RemoteKeyFlags.None : RemoteKeyFlags.KeyUp) | (extended ? RemoteKeyFlags.Extended : RemoteKeyFlags.None);
        m!.Session.SendKeyEvent(vk, 0, flags);
        return OkJson(new { key = token, vk, extended, isDown });
    }

    private async Task<string> HandleTypeAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        if (!TryResolveControlSession(args, out var m, out var err))
            return err!;

        string text = GetString(args, "text") ?? string.Empty;
        bool paste = GetBool(args, "paste", defaultValue: false);
        bool enter = GetBool(args, "enter", defaultValue: false);
        int delayMs = Math.Max(0, Math.Min(100, GetInt(args, "delayMs", 6)));

        string method;
        if (paste || !m!.Session.SupportsUnicodeKeyInput)
        {
            method = "paste";
            m!.Session.SendClipboard(new RemoteClipboardPayload
            {
                OriginNonce = Guid.NewGuid().ToString("N"),
                PlainText = text
            });
            await Task.Delay(40, ct).ConfigureAwait(false);
            await SendCtrlChordAsync(m.Session, 0x56, ct).ConfigureAwait(false); // Ctrl+V
        }
        else
        {
            method = "unicode";
            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            for (int i = 0; i < normalized.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                char ch = normalized[i];
                if (ch == '\n')
                {
                    m.Session.SendKeyEvent(VkReturn, 0, RemoteKeyFlags.None);
                    m.Session.SendKeyEvent(VkReturn, 0, RemoteKeyFlags.KeyUp);
                }
                else if (ch == '\t')
                {
                    m.Session.SendKeyEvent(VkTab, 0, RemoteKeyFlags.None);
                    m.Session.SendKeyEvent(VkTab, 0, RemoteKeyFlags.KeyUp);
                }
                else
                {
                    m.Session.SendUnicodeChar(ch);
                }
                if (delayMs > 0)
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }

        if (enter)
        {
            await Task.Delay(15, ct).ConfigureAwait(false);
            m!.Session.SendKeyEvent(VkReturn, 0, RemoteKeyFlags.None);
            m.Session.SendKeyEvent(VkReturn, 0, RemoteKeyFlags.KeyUp);
        }

        return OkJson(new { length = text.Length, method, enter });
    }

    private string HandleReleaseAll(Dictionary<string, JsonElement> args)
    {
        if (!TryResolveSession(args, out var m, out var err))
            return err!;
        m!.Session.SendReleaseAllInputs();
        return OkJson(new { released = true });
    }

    private async Task<string> HandleClipGetAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        if (!TryResolveSession(args, out var m, out var err))
            return err!;

        bool copy = GetBool(args, "copy", defaultValue: false);
        int waitMs = Math.Max(0, Math.Min(10_000, GetInt(args, "waitMs", 800)));
        bool updated = false;

        if (copy)
        {
            if (!EnsureControl(m!.Session, out var permErr))
                return permErr!;

            long baseSeq;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (m.Sync)
            {
                baseSeq = m.ClipboardSeq;
                m.PendingClipTcs = tcs;
            }

            await SendCtrlChordAsync(m.Session, 0x43, ct).ConfigureAwait(false); // Ctrl+C

            if (waitMs > 0)
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                delayCts.CancelAfter(waitMs);
                try
                {
                    await Task.WhenAny(tcs.Task, Task.Delay(waitMs, delayCts.Token)).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }

            lock (m.Sync)
            {
                updated = m.ClipboardSeq > baseSeq;
                m.PendingClipTcs = null;
            }
        }

        string text;
        long seq;
        lock (m!.Sync)
        {
            text = m.LatestRemoteClipboardText;
            seq = m.ClipboardSeq;
        }
        return OkJson(new { text, updated, seq, isolated = true });
    }

    private string HandleClipSet(Dictionary<string, JsonElement> args)
    {
        if (!TryResolveControlSession(args, out var m, out var err))
            return err!;

        string text = GetString(args, "text") ?? string.Empty;
        m!.Session.SendClipboard(new RemoteClipboardPayload
        {
            OriginNonce = Guid.NewGuid().ToString("N"),
            PlainText = text
        });
        lock (m.Sync)
        {
            m.LatestRemoteClipboardText = text;
            m.ClipboardSeq++;
        }
        return OkJson(new { length = text.Length, isolated = true });
    }

    private async Task<string> HandleSendFileAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        var paths = GetStringList(args, "paths");
        if (paths.Count == 0)
        {
            string? single = GetString(args, "path");
            if (!string.IsNullOrWhiteSpace(single))
                paths.Add(single!);
        }
        if (paths.Count == 0)
            return ErrorJson("BadRequest", "Missing local file or directory path.");

        var resolvedPaths = new List<string>(paths.Count);
        foreach (string p in paths)
        {
            string full = Path.GetFullPath(p);
            if (!File.Exists(full) && !Directory.Exists(full))
                return ErrorJson("FileNotFound", $"Local path does not exist: {full}");
            resolvedPaths.Add(full);
        }

        AirDropPeerNode? targetPeer = null;
        string? explicitPeer = GetString(args, "peer");
        bool freshlyActivated = EnsureAirDropActive();
        if (freshlyActivated && !string.IsNullOrWhiteSpace(explicitPeer) && !TryParseIpAndPort(explicitPeer!.Trim(), out _, out _))
            await Task.Delay(450, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(explicitPeer))
        {
            var (resolved, rErr) = await ResolvePeerAsync(explicitPeer!, ct).ConfigureAwait(false);
            if (resolved is null)
                return ErrorJson("PeerNotFound", rErr ?? $"Could not find LAN peer '{explicitPeer}'.");
            targetPeer = resolved;
        }
        else if (TryResolveSession(args, out var m, out _))
        {
            targetPeer = m!.Session.Peer;
        }
        else
        {
            return ErrorJson("NoSession", "No active remote session and no --peer target specified.");
        }

        var result = await _airDropService.SendPathsAsync(targetPeer, resolvedPaths, onProgress: null, ct).ConfigureAwait(false);
        return OkJson(new
        {
            accepted = result.Success && !result.Rejected,
            rejected = result.Rejected,
            canceled = result.Canceled,
            fileCount = result.FileCount,
            totalBytes = result.TotalBytes,
            error = result.Error,
            peer = targetPeer.DeviceName
        });
    }

    private AgentManagedSession AttachSession(RemoteDesktopClientSession session, bool setAsDefault, bool ownedByAgent = false)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(session.HostDeviceId, out var existing))
            {
                if (ReferenceEquals(existing.Session, session))
                {
                    if (ownedByAgent) existing.OwnedByAgent = true;
                    if (setAsDefault) _defaultDeviceId = session.HostDeviceId;
                    return existing;
                }
                DetachHandlers(existing);
            }

            var managed = new AgentManagedSession(session) { OwnedByAgent = ownedByAgent };
            managed.FrameHandler = (_, _) =>
            {
                TaskCompletionSource<bool>? tcs;
                lock (managed.Sync)
                {
                    managed.FrameSeq++;
                    tcs = managed.PendingFrameTcs;
                    managed.PendingFrameTcs = null;
                }
                tcs?.TrySetResult(true);
            };
            managed.ClipHandler = (_, payload) =>
            {
                if (payload.PlainText is null) return;
                TaskCompletionSource<bool>? tcs;
                lock (managed.Sync)
                {
                    managed.LatestRemoteClipboardText = payload.PlainText;
                    managed.ClipboardSeq++;
                    tcs = managed.PendingClipTcs;
                    managed.PendingClipTcs = null;
                }
                tcs?.TrySetResult(true);
            };
            managed.PrivacyHandler = (_, state) =>
            {
                TaskCompletionSource<bool>? tcs;
                lock (managed.Sync)
                {
                    managed.PrivacyAckReceived = true;
                    managed.PrivacyActive = state.IsActive;
                    managed.PrivacyReason = state.ReasonCode;
                    tcs = managed.PendingPrivacyTcs;
                    managed.PendingPrivacyTcs = null;
                }
                tcs?.TrySetResult(state.IsActive);
            };
            managed.TopoHandler = (_, _) =>
            {
                TaskCompletionSource<bool>? tcs;
                lock (managed.Sync)
                {
                    managed.HasTopologyUpdate = true;
                    tcs = managed.PendingTopoTcs;
                    managed.PendingTopoTcs = null;
                }
                tcs?.TrySetResult(true);
            };
            managed.DiscHandler = (_, _) =>
            {
                lock (_lock)
                {
                    if (_sessions.TryGetValue(session.HostDeviceId, out var cur) && ReferenceEquals(cur, managed))
                    {
                        _sessions.Remove(session.HostDeviceId);
                        if (string.Equals(_defaultDeviceId, session.HostDeviceId, StringComparison.OrdinalIgnoreCase))
                            _defaultDeviceId = _sessions.Keys.FirstOrDefault();
                    }
                }
                DetachHandlers(managed);
                ScheduleDisposeIfOwned(managed);
            };

            session.FrameUpdated += managed.FrameHandler;
            session.ClipboardReceived += managed.ClipHandler;
            session.PrivacyScreenStateChanged += managed.PrivacyHandler;
            session.TopologyChanged += managed.TopoHandler;
            session.Disconnected += managed.DiscHandler;

            _sessions[session.HostDeviceId] = managed;
            if (setAsDefault || string.IsNullOrEmpty(_defaultDeviceId))
                _defaultDeviceId = session.HostDeviceId;
            return managed;
        }
    }

    private static void ScheduleDisposeIfOwned(AgentManagedSession m)
    {
        if (!m.OwnedByAgent) return;
        m.OwnedByAgent = false;
        var session = m.Session;
        _ = Task.Run(() =>
        {
            try { session.Dispose(); } catch { }
        });
    }

    private static void DetachHandlers(AgentManagedSession m)
    {
        try
        {
            if (m.FrameHandler is not null) m.Session.FrameUpdated -= m.FrameHandler;
            if (m.ClipHandler is not null) m.Session.ClipboardReceived -= m.ClipHandler;
            if (m.PrivacyHandler is not null) m.Session.PrivacyScreenStateChanged -= m.PrivacyHandler;
            if (m.TopoHandler is not null) m.Session.TopologyChanged -= m.TopoHandler;
            if (m.DiscHandler is not null) m.Session.Disconnected -= m.DiscHandler;
        }
        catch { }
    }

    private void SyncExternalSessions()
    {
        var active = _remoteService.GetActiveViewerSessions();
        lock (_lock)
        {
            foreach (var key in _sessions.Keys.ToList())
            {
                var m = _sessions[key];
                if (m.Session.IsDisposedOrEnded)
                {
                    DetachHandlers(m);
                    _sessions.Remove(key);
                    if (string.Equals(_defaultDeviceId, key, StringComparison.OrdinalIgnoreCase))
                        _defaultDeviceId = _sessions.Keys.FirstOrDefault();
                }
            }
        }

        foreach (var s in active)
        {
            if (!s.IsDisposedOrEnded)
                AttachSession(s, setAsDefault: false);
        }
    }

    private bool TryResolveSession(Dictionary<string, JsonElement> args, out AgentManagedSession? managed, out string? errorJson)
    {
        SyncExternalSessions();
        string? selector = GetString(args, "peer");
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(selector))
            {
                string q = selector!.Trim();
                managed = _sessions.Values.FirstOrDefault(m =>
                    string.Equals(m.Session.HostDeviceId, q, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(m.Session.HostName, q, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(m.Session.Peer.BestIp, q, StringComparison.OrdinalIgnoreCase));
                if (managed is not null)
                {
                    errorJson = null;
                    return true;
                }
                errorJson = ErrorJson("SessionNotFound", $"No active remote session matches '{q}'.");
                return false;
            }

            if (!string.IsNullOrWhiteSpace(_defaultDeviceId) && _sessions.TryGetValue(_defaultDeviceId!, out managed))
            {
                errorJson = null;
                return true;
            }

            managed = _sessions.Values.FirstOrDefault();
            if (managed is not null)
            {
                _defaultDeviceId = managed.Session.HostDeviceId;
                errorJson = null;
                return true;
            }
        }

        managed = null;
        errorJson = ErrorJson("NoSession", "No active remote desktop session. Run `502clip-cli remote connect <target>` first.");
        return false;
    }

    private bool TryResolveControlSession(Dictionary<string, JsonElement> args, out AgentManagedSession? managed, out string? errorJson)
    {
        if (!TryResolveSession(args, out managed, out errorJson))
            return false;
        return EnsureControl(managed!.Session, out errorJson);
    }

    private static bool EnsureControl(RemoteDesktopClientSession session, out string? errorJson)
    {
        if (session.GrantedPermission == RemoteAccessPermission.Control)
        {
            errorJson = null;
            return true;
        }
        errorJson = ErrorJson("ViewOnly", "This remote session is ViewOnly and cannot inject input.");
        return false;
    }

    private async Task<(AirDropPeerNode? Peer, string? Error)> ResolvePeerAsync(string target, CancellationToken ct)
    {
        string q = target.Trim();

        // Direct IP or IP:port probe
        if (TryParseIpAndPort(q, out string hostIp, out int port))
        {
            try
            {
                var probed = await _airDropService.ProbePeerAsync(hostIp, port, ct).ConfigureAwait(false);
                return (probed, null);
            }
            catch (Exception ex)
            {
                return (null, $"Failed to probe {hostIp}:{port}: {ex.Message}");
            }
        }

        var peers = _airDropService.GetPeers();
        var exact = peers.FirstOrDefault(p =>
            string.Equals(p.DeviceId, q, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.DeviceName, q, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.BestIp, q, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return (exact, null);

        var partial = peers.Where(p => p.DeviceName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        if (partial.Count == 1)
            return (partial[0], null);
        if (partial.Count > 1)
            return (null, $"Multiple peers match '{q}': {string.Join(", ", partial.Select(p => p.DeviceName))}.");

        return (null, $"No online LAN peer matches '{q}'. Run `502clip-cli peers` to list discovered devices.");
    }

    private bool EnsureAirDropActive()
    {
        if (!_airDropService.IsEnabled)
            return false;
        if (_airDropService.IsActive)
            return false;
        _airDropService.Activate();
        return true;
    }

    private static async Task<bool> SetPrivacyAndAwaitAsync(AgentManagedSession m, bool enable, int timeoutMs, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (m.Sync)
        {
            m.PrivacyAckReceived = false;
            m.PendingPrivacyTcs = tcs;
        }
        m.Session.SetPrivacyScreen(enable);

        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        delayCts.CancelAfter(timeoutMs);
        try
        {
            await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs, delayCts.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

        lock (m.Sync)
        {
            m.PendingPrivacyTcs = null;
            return m.PrivacyAckReceived ? m.PrivacyActive : m.Session.IsPrivacyScreenActive;
        }
    }

    private static async Task WaitForFirstFrameAsync(AgentManagedSession m, int timeoutMs, CancellationToken ct)
    {
        if (m.Session.TryGetLatestFrameSize(out _, out _))
            return;

        var deadline = Environment.TickCount + timeoutMs;
        while (!ct.IsCancellationRequested && unchecked(deadline - Environment.TickCount) > 0)
        {
            if (m.Session.TryGetLatestFrameSize(out _, out _))
                return;

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (m.Sync) m.PendingFrameTcs = tcs;
            int rem = Math.Max(20, Math.Min(250, unchecked(deadline - Environment.TickCount)));
            await Task.WhenAny(tcs.Task, Task.Delay(rem, ct)).ConfigureAwait(false);
        }
    }

    private static async Task WaitForFrameAfterAsync(AgentManagedSession m, long baseSeq, int timeoutMs, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (m.Sync)
        {
            if (m.FrameSeq > baseSeq) return;
            m.PendingFrameTcs = tcs;
        }
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        delayCts.CancelAfter(timeoutMs);
        try
        {
            await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs, delayCts.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    private static async Task SendCtrlChordAsync(RemoteDesktopClientSession session, ushort vk, CancellationToken ct)
    {
        session.SendKeyEvent(0xA2, 0, RemoteKeyFlags.None);
        session.SendKeyEvent(vk, 0, RemoteKeyFlags.None);
        await Task.Delay(20, ct).ConfigureAwait(false);
        session.SendKeyEvent(vk, 0, RemoteKeyFlags.KeyUp);
        session.SendKeyEvent(0xA2, 0, RemoteKeyFlags.KeyUp);
    }

    private static bool TryResolveCoordinates(
        RemoteDesktopClientSession session,
        Dictionary<string, JsonElement> args,
        string xKey,
        string yKey,
        out ushort normX,
        out ushort normY,
        out byte monitorIndex,
        out int pixelX,
        out int pixelY,
        out string? errorJson)
    {
        normX = 0;
        normY = 0;
        pixelX = 0;
        pixelY = 0;
        var topo = session.Topology;
        monitorIndex = (byte)Math.Max(0, topo.SelectedIndex);
        var activeDisplay = topo.Displays.FirstOrDefault(d => d.Index == topo.SelectedIndex) ?? topo.Displays.FirstOrDefault();

        int displayW = activeDisplay?.Width ?? 0;
        int displayH = activeDisplay?.Height ?? 0;
        if ((displayW <= 0 || displayH <= 0) && session.TryGetLatestFrameSize(out int fw, out int fh))
        {
            displayW = fw;
            displayH = fh;
        }
        if (displayW <= 0) displayW = 1920;
        if (displayH <= 0) displayH = 1080;

        if (!TryGetDouble(args, xKey, out double xVal) || !TryGetDouble(args, yKey, out double yVal))
        {
            errorJson = ErrorJson("BadRequest", $"Missing coordinates '{xKey}' / '{yKey}'.");
            return false;
        }

        bool isNorm = GetBool(args, "norm", defaultValue: false);
        if (isNorm)
        {
            double cx = Net48Compat.Clamp(xVal, 0.0, 1.0);
            double cy = Net48Compat.Clamp(yVal, 0.0, 1.0);
            normX = (ushort)Math.Round(cx * 65535.0);
            normY = (ushort)Math.Round(cy * 65535.0);
            pixelX = (int)Math.Round(cx * Math.Max(0, displayW - 1));
            pixelY = (int)Math.Round(cy * Math.Max(0, displayH - 1));
        }
        else
        {
            pixelX = Net48Compat.Clamp((int)Math.Round(xVal), 0, Math.Max(0, displayW - 1));
            pixelY = Net48Compat.Clamp((int)Math.Round(yVal), 0, Math.Max(0, displayH - 1));
            normX = (ushort)Net48Compat.Clamp((int)Math.Round(pixelX * 65535.0 / Math.Max(1, displayW - 1)), 0, 65535);
            normY = (ushort)Net48Compat.Clamp((int)Math.Round(pixelY * 65535.0 / Math.Max(1, displayH - 1)), 0, 65535);
        }

        errorJson = null;
        return true;
    }

    private static bool TryParseButton(string? raw, out RemoteMouseButtonKind button)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            button = RemoteMouseButtonKind.Left;
            return true;
        }
        switch (raw!.Trim().ToLowerInvariant())
        {
            case "left":
            case "l":
                button = RemoteMouseButtonKind.Left; return true;
            case "right":
            case "r":
                button = RemoteMouseButtonKind.Right; return true;
            case "middle":
            case "m":
                button = RemoteMouseButtonKind.Middle; return true;
            case "x1":
            case "xbutton1":
                button = RemoteMouseButtonKind.XButton1; return true;
            case "x2":
            case "xbutton2":
                button = RemoteMouseButtonKind.XButton2; return true;
            default:
                button = RemoteMouseButtonKind.Left; return false;
        }
    }

    private static bool TryParseIpAndPort(string text, out string ip, out int port)
    {
        ip = string.Empty;
        port = AirDropConstants.DefaultTransferPort;
        int colon = text.LastIndexOf(':');
        if (colon > 0 && int.TryParse(text.Substring(colon + 1), out int parsedPort) && parsedPort > 0 && parsedPort <= 65535)
        {
            string hostPart = text.Substring(0, colon).Trim();
            if (IPAddress.TryParse(hostPart, out var addr))
            {
                ip = addr.ToString();
                port = parsedPort;
                return true;
            }
        }
        if (IPAddress.TryParse(text, out var addrOnly))
        {
            ip = addrOnly.ToString();
            return true;
        }
        return false;
    }

    private static bool TryParseRegion(string raw, int maxW, int maxH, out int x, out int y, out int w, out int h)
    {
        x = y = w = h = 0;
        var parts = raw.Split(',').Select(p => p.Trim()).ToArray();
        if (parts.Length != 4) return false;
        if (!int.TryParse(parts[0], out int px) || !int.TryParse(parts[1], out int py) ||
            !int.TryParse(parts[2], out int pw) || !int.TryParse(parts[3], out int ph))
            return false;
        if (pw <= 0 || ph <= 0) return false;

        x = Net48Compat.Clamp(px, 0, Math.Max(0, maxW - 1));
        y = Net48Compat.Clamp(py, 0, Math.Max(0, maxH - 1));
        w = Math.Min(pw, maxW - x);
        h = Math.Min(ph, maxH - y);
        return w > 0 && h > 0;
    }

    private static byte[] CropTopDownBgra(byte[] fullBgra, int fullWidth, int rx, int ry, int rw, int rh)
    {
        int srcStride = fullWidth * 4;
        int dstStride = rw * 4;
        var dst = new byte[dstStride * rh];
        for (int row = 0; row < rh; row++)
            Buffer.BlockCopy(fullBgra, (ry + row) * srcStride + rx * 4, dst, row * dstStride, dstStride);
        return dst;
    }

    private static Bitmap CreateBitmapFromTopDownBgra(byte[] fullBgra, int fullW, int fullH, int rx, int ry, int rw, int rh)
    {
        var bmp = new Bitmap(rw, rh, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, rw, rh), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int srcStride = fullW * 4;
            int rowBytes = rw * 4;
            for (int y = 0; y < rh; y++)
            {
                IntPtr dstRow = IntPtr.Add(data.Scan0, y * data.Stride);
                Marshal.Copy(fullBgra, (ry + y) * srcStride + rx * 4, dstRow, rowBytes);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    private static void DrawCoordinateGrid(Graphics g, int rx, int ry, int rw, int rh, int outW, int outH, int step)
    {
        double sx = outW / (double)rw;
        double sy = outH / (double)rh;
        using var linePen = new Pen(Color.FromArgb(110, 255, 110, 20), 1f);
        using var labelFont = new Font("Consolas", Math.Max(8f, Math.Min(12f, outW / 120f)), FontStyle.Bold);
        using var bgBrush = new SolidBrush(Color.FromArgb(170, 0, 0, 0));
        using var fgBrush = new SolidBrush(Color.FromArgb(255, 255, 220, 120));

        int startX = ((rx + step - 1) / step) * step;
        for (int gx = startX; gx < rx + rw; gx += step)
        {
            float dx = (float)((gx - rx) * sx);
            g.DrawLine(linePen, dx, 0, dx, outH);
            string lbl = gx.ToString(CultureInfo.InvariantCulture);
            var sz = g.MeasureString(lbl, labelFont);
            g.FillRectangle(bgBrush, dx + 2, 2, sz.Width, sz.Height);
            g.DrawString(lbl, labelFont, fgBrush, dx + 2, 2);
        }

        int startY = ((ry + step - 1) / step) * step;
        for (int gy = startY; gy < ry + rh; gy += step)
        {
            float dy = (float)((gy - ry) * sy);
            g.DrawLine(linePen, 0, dy, outW, dy);
            string lbl = gy.ToString(CultureInfo.InvariantCulture);
            var sz = g.MeasureString(lbl, labelFont);
            g.FillRectangle(bgBrush, 2, dy + 2, sz.Width, sz.Height);
            g.DrawString(lbl, labelFont, fgBrush, 2, dy + 2);
        }
    }

    private static void SaveJpeg(Bitmap bmp, string path, int quality)
    {
        var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
        if (codec is null)
        {
            bmp.Save(path, ImageFormat.Jpeg);
            return;
        }
        using var encParams = new EncoderParameters(1);
        encParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
        bmp.Save(path, codec, encParams);
    }

    private static void PruneOldTempScreenshots(string tempDir)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-TempShotRetentionMinutes);
            foreach (string f in Directory.GetFiles(tempDir, "shot_*.*"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(f) < cutoff)
                        File.Delete(f);
                }
                catch { }
            }
        }
        catch { }
    }

    private static string OkJson(object data)
    {
        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(data, AgentCliProtocol.JsonOptions)) ?? new Dictionary<string, JsonElement>();
        var result = new Dictionary<string, object?> { ["ok"] = true };
        foreach (var kv in dict)
            result[kv.Key] = kv.Value;
        return JsonSerializer.Serialize(result, AgentCliProtocol.JsonOptions);
    }

    private static string ErrorJson(string code, string error) =>
        JsonSerializer.Serialize(new { ok = false, code, error }, AgentCliProtocol.JsonOptions);

    private static string? GetString(Dictionary<string, JsonElement> args, string key) =>
        args.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static List<string> GetStringList(Dictionary<string, JsonElement> args, string key)
    {
        var list = new List<string>();
        if (!args.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    list.Add(s!);
            }
        }
        return list;
    }

    private static bool GetBool(Dictionary<string, JsonElement> args, string key, bool defaultValue) =>
        TryGetBool(args, key, out bool v) ? v : defaultValue;

    private static bool TryGetBool(Dictionary<string, JsonElement> args, string key, out bool value)
    {
        value = false;
        if (!args.TryGetValue(key, out var el)) return false;
        if (el.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (el.ValueKind == JsonValueKind.False) { value = false; return true; }
        if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out bool parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }

    private static int GetInt(Dictionary<string, JsonElement> args, string key, int defaultValue) =>
        TryGetInt(args, key, out int v) ? v : defaultValue;

    private static bool TryGetInt(Dictionary<string, JsonElement> args, string key, out int value)
    {
        value = 0;
        if (!args.TryGetValue(key, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value)) return true;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return true;
        return false;
    }

    private static double GetDouble(Dictionary<string, JsonElement> args, string key, double defaultValue) =>
        TryGetDouble(args, key, out double v) ? v : defaultValue;

    private static bool TryGetDouble(Dictionary<string, JsonElement> args, string key, out double value)
    {
        value = 0;
        if (!args.TryGetValue(key, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value)) return true;
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        List<AgentManagedSession> all;
        lock (_lock)
        {
            all = _sessions.Values.ToList();
            _sessions.Clear();
            _defaultDeviceId = null;
        }
        foreach (var m in all)
        {
            DetachHandlers(m);
            if (m.OwnedByAgent)
            {
                m.OwnedByAgent = false;
                try { m.Session.Dispose(); } catch { }
            }
        }
    }
}
