namespace AgyClip.Models;

public enum RemoteAccessPermission
{
    None = 0,
    ViewOnly = 1,
    Control = 2
}

public enum RemoteQualityPreset
{
    SmartHybrid = 0,
    Performance = 1,
    CrispRgb = 2
}

public enum RemoteVideoCodecKind : byte
{
    DirtyTilesRgb = 0,
    H264Software = 1,
    H264Hardware = 2
}

public enum RemoteTileEncoding : byte
{
    DeflateBgr24 = 0,
    Jpeg = 1
}

public enum RemoteSpecialShortcut : byte
{
    CtrlShiftEsc = 1,
    WinD = 2,
    WinL = 3,
    AltTab = 4
}

public enum RemoteMouseButtonKind : byte
{
    Left = 1,
    Right = 2,
    Middle = 3,
    XButton1 = 4,
    XButton2 = 5
}

public enum RemoteCursorPixelFormat : byte
{
    Bgra32 = 0,
    Monochrome = 1
}

public enum RemoteSubtitleSpeakerRole : byte
{
    Viewer = 0,
    Host = 1
}

public sealed class RemoteLiveSubtitlePayload
{
    public RemoteSubtitleSpeakerRole SpeakerRole { get; set; }
    public string SpeakerName { get; set; } = string.Empty;
    public long UtteranceId { get; set; }
    public string Text { get; set; } = string.Empty;
    public bool IsFinal { get; set; }
    public bool IsTyped { get; set; }
    public long Sequence { get; set; }
}

public enum RemoteFrameType : byte
{
    // Control & Input Channel (TCP #1)
    MouseMove = 0x01,
    MouseButton = 0x02,
    MouseWheel = 0x03,
    KeyEvent = 0x04,
    ReleaseAllInputs = 0x05,
    SpecialShortcut = 0x06,
    SwitchDisplay = 0x07,
    QualityConfig = 0x08,
    RequestKeyFrame = 0x09,
    DisplayTopology = 0x0A,
    CursorShape = 0x0B,
    CursorMove = 0x0C,
    ClipboardSync = 0x0D,
    Ping = 0x0E,
    Pong = 0x0F,
    PermissionChanged = 0x10,
    Disconnect = 0x11,
    VideoAck = 0x12,
    ClipboardFileStart = 0x13,
    ClipboardFileChunk = 0x14,
    ClipboardFileComplete = 0x15,
    PrivacyScreenControl = 0x16,
    PrivacyScreenState = 0x17,
    LiveSubtitleUpdate = 0x18,

    // Media Channel (TCP #2)
    VideoH264Frame = 0x20,
    SharpSettlePatch = 0x21,
    DirtyTilesFrame = 0x22,

    // Software KVM Channel
    KvmEnter = 0x30,
    KvmLeave = 0x31,
    KvmMouseDelta = 0x32,
    KvmMouseButton = 0x33,
    KvmMouseWheel = 0x34,
    KvmEdgeConfig = 0x35
}

[Flags]
public enum RemoteKeyFlags : byte
{
    None = 0,
    KeyUp = 1 << 0,
    Extended = 1 << 1,
    Unicode = 1 << 2
}

[Flags]
public enum RemoteVideoFrameFlags : byte
{
    None = 0,
    KeyFrame = 1 << 0,
    HardwareEncoded = 1 << 1
}

public sealed class RemoteAuthorizedDevice
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public RemoteAccessPermission Permission { get; set; } = RemoteAccessPermission.Control;
    public long AuthorizedAtUtcTicks { get; set; }
}

public sealed class RemoteDisplayInfo
{
    public int Index { get; set; }
    public string DeviceName { get; set; } = string.Empty;
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool IsPrimary { get; set; }
    public double DpiScale { get; set; } = 1.0;
}

public enum RemoteShareScopeMode
{
    FullScreen = 0,
    FixedRegion = 1,
    LockedWindow = 2
}

public sealed class RemoteShareScope
{
    public static RemoteShareScope FullScreen { get; } = new() { Mode = RemoteShareScopeMode.FullScreen };

    public RemoteShareScopeMode Mode { get; set; } = RemoteShareScopeMode.FullScreen;
    public int RegionLeft { get; set; }
    public int RegionTop { get; set; }
    public int RegionWidth { get; set; }
    public int RegionHeight { get; set; }
    public long WindowHwnd { get; set; }
    public uint WindowProcessId { get; set; }
    public string WindowProcessName { get; set; } = string.Empty;
    public string WindowTitle { get; set; } = string.Empty;
    public List<long> ExcludedSiblingHwnds { get; set; } = new();

    public bool IsLocked => Mode != RemoteShareScopeMode.FullScreen;

    public string DisplayLabel => Mode switch
    {
        RemoteShareScopeMode.LockedWindow => !string.IsNullOrWhiteSpace(WindowProcessName)
            ? WindowProcessName
            : (!string.IsNullOrWhiteSpace(WindowTitle) ? WindowTitle : "Window"),
        RemoteShareScopeMode.FixedRegion => $"{Math.Max(0, RegionWidth)}×{Math.Max(0, RegionHeight)}",
        _ => string.Empty
    };

    public static RemoteShareScope ForFixedRegion(int left, int top, int width, int height) => new()
    {
        Mode = RemoteShareScopeMode.FixedRegion,
        RegionLeft = left,
        RegionTop = top,
        RegionWidth = Math.Max(64, width & ~1),
        RegionHeight = Math.Max(64, height & ~1)
    };

    public static RemoteShareScope ForLockedWindow(
        long hwnd,
        uint processId,
        string processName,
        string title,
        int fallbackLeft,
        int fallbackTop,
        int fallbackWidth,
        int fallbackHeight,
        IEnumerable<long>? excludedSiblingHwnds = null) => new()
    {
        Mode = RemoteShareScopeMode.LockedWindow,
        WindowHwnd = hwnd,
        WindowProcessId = processId,
        WindowProcessName = (processName ?? string.Empty).Trim(),
        WindowTitle = (title ?? string.Empty).Trim(),
        RegionLeft = fallbackLeft,
        RegionTop = fallbackTop,
        RegionWidth = Math.Max(64, fallbackWidth & ~1),
        RegionHeight = Math.Max(64, fallbackHeight & ~1),
        ExcludedSiblingHwnds = excludedSiblingHwnds is not null
            ? excludedSiblingHwnds.Where(h => h != 0 && h != hwnd).Distinct().ToList()
            : new List<long>()
    };
}

public sealed class RemoteDisplayTopologyPayload
{
    public int SelectedIndex { get; set; }
    public bool IsForegroundElevated { get; set; }
    public bool IsHostProcessElevated { get; set; }
    public bool IsSecureDesktop { get; set; }
    public bool IsSystemServiceActive { get; set; }
    public bool IsShareScopeLocked { get; set; }
    public RemoteShareScopeMode ShareScopeMode { get; set; } = RemoteShareScopeMode.FullScreen;
    public string ShareScopeLabel { get; set; } = string.Empty;
    public List<RemoteDisplayInfo> Displays { get; set; } = new();
}

public sealed class RemoteControlRequestPayload
{
    public int ProtocolVersion { get; set; } = 1;
    public string SessionId { get; set; } = string.Empty;
    public string ViewerInstanceId { get; set; } = string.Empty;
    public string ViewerDeviceId { get; set; } = string.Empty;
    public string ViewerName { get; set; } = string.Empty;
    public string ViewerPetId { get; set; } = "pixel-cat";
    public string ViewerPetHash { get; set; } = string.Empty;
    public RemoteAccessPermission RequestedPermission { get; set; } = RemoteAccessPermission.Control;
    public RemoteQualityPreset PreferredQuality { get; set; } = RemoteQualityPreset.SmartHybrid;
    public int PreferredBitrateMbps { get; set; }
    public string PublicKeyBase64 { get; set; } = string.Empty;
    public string ClientNonceBase64 { get; set; } = string.Empty;
}

public sealed class RemoteControlAcceptPayload
{
    public int ProtocolVersion { get; set; } = 1;
    public string SessionId { get; set; } = string.Empty;
    public string MediaToken { get; set; } = string.Empty;
    public string HostDeviceId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public RemoteAccessPermission GrantedPermission { get; set; }
    public RemoteVideoCodecKind InitialCodec { get; set; }
    public string PublicKeyBase64 { get; set; } = string.Empty;
    public string ServerNonceBase64 { get; set; } = string.Empty;
    public RemoteDisplayTopologyPayload Topology { get; set; } = new();
}

public sealed class RemoteControlRejectPayload
{
    public string SessionId { get; set; } = string.Empty;
    public string ReasonCode { get; set; } = "Rejected";
    public string Message { get; set; } = string.Empty;
}

public sealed class RemoteMediaOpenPayload
{
    public string SessionId { get; set; } = string.Empty;
    public string MediaToken { get; set; } = string.Empty;
}

public sealed class RemoteDisconnectPayload
{
    public string ReasonCode { get; set; } = "Ended";
    public string Message { get; set; } = string.Empty;
}

public sealed class RemoteClipboardPayload
{
    public string OriginNonce { get; set; } = string.Empty;
    public string? PlainText { get; set; }
    public string? ImagePngBase64 { get; set; }
}

public sealed class RemoteClipboardFileEntry
{
    public int Index { get; set; }
    public string RelativePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
}

public sealed class RemoteClipboardFileBatchStartPayload
{
    public string BatchId { get; set; } = string.Empty;
    public string OriginNonce { get; set; } = string.Empty;
    public List<string> RootEntryNames { get; set; } = new();
    public List<string> Directories { get; set; } = new();
    public List<RemoteClipboardFileEntry> Files { get; set; } = new();
}

public sealed class RemoteClipboardFileBatchCompletePayload
{
    public string BatchId { get; set; } = string.Empty;
    public bool Success { get; set; }
    public string? Error { get; set; }
}

public sealed class RemoteClipboardFilesReadyEventArgs : EventArgs
{
    public IReadOnlyList<string> LocalPaths { get; }
    public string OriginNonce { get; }
    public string StagingDirectory { get; }

    public RemoteClipboardFilesReadyEventArgs(IReadOnlyList<string> localPaths, string originNonce, string stagingDirectory)
    {
        LocalPaths = localPaths;
        OriginNonce = originNonce;
        StagingDirectory = stagingDirectory;
    }
}

public sealed class RemoteAuthDecision
{
    public bool Allow { get; set; }
    public RemoteAccessPermission Permission { get; set; } = RemoteAccessPermission.None;
    public string? ReasonCode { get; set; }

    public static RemoteAuthDecision Grant(RemoteAccessPermission permission) =>
        new() { Allow = true, Permission = permission };

    public static RemoteAuthDecision Deny(string reasonCode = "Rejected") =>
        new() { Allow = false, Permission = RemoteAccessPermission.None, ReasonCode = reasonCode };
}

public sealed class RemoteIncomingAuthEventArgs
{
    private readonly TaskCompletionSource<RemoteAuthDecision> _tcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RemoteIncomingAuthEventArgs(RemoteControlRequestPayload request, string remoteIp)
    {
        Request = request;
        RemoteIp = remoteIp;
    }

    public RemoteControlRequestPayload Request { get; }
    public string RemoteIp { get; }
    public Task<RemoteAuthDecision> Decision => _tcs.Task;
    public bool IsCompleted => _tcs.Task.IsCompleted;
    public event Action<string>? Expired;

    public void Complete(RemoteAuthDecision? decision) =>
        _tcs.TrySetResult(decision ?? RemoteAuthDecision.Deny());

    public void MarkExpired(string reasonCode = "Timeout")
    {
        if (_tcs.TrySetResult(RemoteAuthDecision.Deny(reasonCode)))
        {
            try { Expired?.Invoke(reasonCode); } catch { }
        }
    }
}

public sealed class RemoteSessionTelemetry
{
    public double Fps { get; set; }
    public bool IsIdle { get; set; }
    public int RttMs { get; set; }
    public double BitrateMbps { get; set; }
    public RemoteVideoCodecKind ActiveCodec { get; set; }
    public bool IsSharpSettled { get; set; }
    public bool IsForegroundElevated { get; set; }
    public bool IsSecureDesktop { get; set; }
    public bool IsSystemServiceActive { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
}

public sealed class RemoteHostSessionInfo
{
    public string SessionId { get; set; } = string.Empty;
    public string ViewerDeviceId { get; set; } = string.Empty;
    public string ViewerName { get; set; } = string.Empty;
    public string ViewerIp { get; set; } = string.Empty;
    public RemoteAccessPermission Permission { get; set; }
    public bool IsForegroundElevated { get; set; }
    public bool IsHostProcessElevated { get; set; }
    public bool IsSecureDesktop { get; set; }
    public bool IsSystemServiceActive { get; set; }
    public bool IsShareScopeLocked { get; set; }
    public RemoteShareScopeMode ShareScopeMode { get; set; } = RemoteShareScopeMode.FullScreen;
    public string ShareScopeLabel { get; set; } = string.Empty;
}

public sealed class RemoteViewerSessionInfo
{
    public string SessionId { get; set; } = string.Empty;
    public string HostDeviceId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string HostIp { get; set; } = string.Empty;
    public RemoteAccessPermission Permission { get; set; }
}

public sealed class RemoteClipboardCommitToken
{
    private readonly Action _onComplete;
    private int _completed;

    public RemoteClipboardCommitToken(Action onComplete)
    {
        _onComplete = onComplete;
    }

    public void Complete()
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
            _onComplete();
    }
}

public sealed class RemoteClipboardReceivedEventArgs : EventArgs
{
    public RemoteClipboardPayload Payload { get; }
    public RemoteClipboardCommitToken CommitToken { get; }

    public RemoteClipboardReceivedEventArgs(RemoteClipboardPayload payload, RemoteClipboardCommitToken commitToken)
    {
        Payload = payload;
        CommitToken = commitToken;
    }
}

public sealed class RemoteClipboardFilesCommitEventArgs : EventArgs
{
    public RemoteClipboardFilesReadyEventArgs Files { get; }
    public RemoteClipboardCommitToken CommitToken { get; }

    public RemoteClipboardFilesCommitEventArgs(RemoteClipboardFilesReadyEventArgs files, RemoteClipboardCommitToken commitToken)
    {
        Files = files;
        CommitToken = commitToken;
    }
}

public sealed class RemotePrivacyScreenStatePayload
{
    public bool IsActive { get; set; }
    public string ReasonCode { get; set; } = string.Empty;
    public int HostOsBuild { get; set; }
}

public sealed class RemotePrivacyScreenRequestEventArgs : EventArgs
{
    private readonly Action<bool, string> _onComplete;
    private int _completed;

    public string SessionId { get; }
    public bool Enable { get; }

    public RemotePrivacyScreenRequestEventArgs(string sessionId, bool enable, Action<bool, string> onComplete)
    {
        SessionId = sessionId;
        Enable = enable;
        _onComplete = onComplete;
    }

    public void Complete(bool isActive, string reasonCode)
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
            _onComplete(isActive, reasonCode);
    }
}
