using System.Text.Json.Serialization;

namespace AgyClip.Models;

public enum AirDropCommand : byte
{
    Offer = 0x01,
    Accept = 0x02,
    Reject = 0x03,
    StripeOpen = 0x04,
    StripeChunk = 0x05,
    SmallStreamOpen = 0x06,
    SmallFileFrame = 0x07,
    FileVerify = 0x08,
    Done = 0x09,
    Cancel = 0x0A,
    PingProbe = 0x0B,
    PongProbe = 0x0C,
    AvatarRequest = 0x0D,
    AvatarResponse = 0x0E,
    RemoteControlRequest = 0x20,
    RemoteControlAccept = 0x21,
    RemoteControlReject = 0x22,
    RemoteMediaOpen = 0x23,
    RemoteEncryptedFrame = 0x24,
    KvmConnectRequest = 0x28,
    KvmConnectAccept = 0x29,
    KvmConnectReject = 0x2A
}

public enum AirDropTransferState
{
    Preparing = 0,
    WaitingForAccept = 1,
    Transferring = 2,
    Completed = 3,
    Failed = 4,
    Canceled = 5,
    Rejected = 6
}

public sealed class AirDropEndpointInfo
{
    public string Ip { get; set; } = string.Empty;
    public string Mask { get; set; } = string.Empty;
    public int SpeedMbps { get; set; }
    public bool IsWifi { get; set; }

    [JsonIgnore]
    public int InterfaceIndex { get; set; }
}

public sealed class AirDropBeacon
{
    public string InstanceId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string PetId { get; set; } = "pixel-cat";
    public int PetLevel { get; set; }
    public string PetHash { get; set; } = string.Empty;
    public string OsLabel { get; set; } = "Windows";
    public int TcpPort { get; set; }
    public bool IsLeave { get; set; }
    public List<AirDropEndpointInfo> Endpoints { get; set; } = new();
}

public sealed class AirDropOfferFileEntry
{
    public int FileId { get; set; }
    public string RelativePath { get; set; } = string.Empty;
    public long Size { get; set; }
    public long LastWriteUtcTicks { get; set; }

    [JsonIgnore]
    public string? SourcePath { get; set; }
}

public sealed class AirDropClipboardFormatPayload
{
    public uint FormatId { get; set; }
    public string FormatName { get; set; } = string.Empty;
    public bool IsCustom { get; set; }
    public byte[] RawData { get; set; } = Array.Empty<byte>();
}

public sealed class AirDropOffer
{
    public string SessionId { get; set; } = string.Empty;
    public string SenderInstanceId { get; set; } = string.Empty;
    public string SenderDeviceId { get; set; } = string.Empty;
    public string SenderName { get; set; } = string.Empty;
    public string SenderPetId { get; set; } = "pixel-cat";
    public string SenderPetHash { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public int FileCount { get; set; }
    public int RecommendedStreams { get; set; }
    public bool IsClipboard { get; set; }
    public string? ClipboardTitle { get; set; }
    public string? ClipboardText { get; set; }
    public List<AirDropClipboardFormatPayload>? ClipboardFormats { get; set; }
    public List<AirDropOfferFileEntry> Files { get; set; } = new();
}

public sealed class AirDropAccept
{
    public string SessionId { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public int AgreedStreams { get; set; }
    public int ChunkSize { get; set; } = 4 * 1024 * 1024;
}

public sealed class AirDropReject
{
    public string SessionId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public sealed class AirDropStripeOpenAuth
{
    public string SessionId { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public int WorkerIndex { get; set; }
}

public sealed class AirDropSmallStreamOpenAuth
{
    public string SessionId { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
}

public sealed class AirDropDone
{
    public string SessionId { get; set; } = string.Empty;
    public bool Success { get; set; }
    public int VerifiedFiles { get; set; }
    public long ElapsedMs { get; set; }
    public string? Error { get; set; }
}

public sealed class AirDropCancelPayload
{
    public string SessionId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public sealed class AirDropAvatarRequest
{
    public string PetHash { get; set; } = string.Empty;
}

public sealed class AirDropPingPayload
{
    public string InstanceId { get; set; } = string.Empty;
}

public sealed class AirDropLocalIdentity
{
    public string PetId { get; set; } = "pixel-cat";
    public int PetLevel { get; set; }
    public string PetHash { get; set; } = string.Empty;
    public byte[]? AvatarPng { get; set; }
}

public sealed class AirDropPeerNode
{
    public string InstanceId { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string PetId { get; set; } = "pixel-cat";
    public int PetLevel { get; set; }
    public string PetHash { get; set; } = string.Empty;
    public string BestIp { get; set; } = string.Empty;
    public int TcpPort { get; set; }
    public int LinkSpeedMbps { get; set; }
    public bool IsWifi { get; set; }
    public bool IsManual { get; set; }
    public bool IsLoopbackSameMachine { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public string OsLabel { get; set; } = "Windows";

    public string IpLabel
    {
        get
        {
            if (string.IsNullOrEmpty(BestIp)) return string.Empty;
            if (BestIp.StartsWith("127.", StringComparison.Ordinal)) return ":" + TcpPort;
            int idx = BestIp.LastIndexOf('.');
            return idx >= 0 ? "." + BestIp.Substring(idx + 1) : BestIp;
        }
    }

    public static string FormatSpeed(int mbps)
    {
        if (mbps <= 0) return string.Empty;
        if (mbps >= 1000)
        {
            double g = mbps / 1000.0;
            if (Math.Abs(g - Math.Round(g)) < 0.05) return Math.Round(g).ToString("0") + "G";
            return g.ToString("0.0") + "G";
        }
        return mbps + "M";
    }
}

public sealed class AirDropTransferProgress
{
    public string SessionId { get; set; } = string.Empty;
    public string PeerInstanceId { get; set; } = string.Empty;
    public string PeerName { get; set; } = string.Empty;
    public bool IsSending { get; set; }
    public long BytesTransferred { get; set; }
    public long TotalBytes { get; set; }
    public double SpeedBytesPerSec { get; set; }
    public double PeakBytesPerSec { get; set; }
    public long ElapsedMs { get; set; }
    public double EtaSeconds { get; set; }
    public int FilesTotal { get; set; }
    public AirDropTransferState State { get; set; }
    public string? Message { get; set; }

    public double Progress => TotalBytes <= 0
        ? (State == AirDropTransferState.Completed ? 1.0 : 0.0)
        : Math.Min(1.0, (double)BytesTransferred / TotalBytes);
}

public sealed class AirDropOfferDecision
{
    public bool Allow { get; set; }
    public string? SaveDirectory { get; set; }
    public string? Reason { get; set; }

    public static AirDropOfferDecision Accept(string saveDirectory) =>
        new() { Allow = true, SaveDirectory = saveDirectory };

    public static AirDropOfferDecision Reject(string? reason = null) =>
        new() { Allow = false, Reason = string.IsNullOrWhiteSpace(reason) ? "Rejected" : reason };
}

public sealed class AirDropIncomingOfferEventArgs
{
    private readonly TaskCompletionSource<AirDropOfferDecision> _tcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public AirDropIncomingOfferEventArgs(AirDropOffer offer, string remoteIp)
    {
        Offer = offer;
        RemoteIp = remoteIp;
    }

    public AirDropOffer Offer { get; }
    public string RemoteIp { get; }
    public Task<AirDropOfferDecision> Decision => _tcs.Task;
    public bool IsCompleted => _tcs.Task.IsCompleted;
    public event Action<string>? Expired;

    public void Complete(AirDropOfferDecision? decision) =>
        _tcs.TrySetResult(decision ?? AirDropOfferDecision.Reject("Rejected"));

    public void MarkExpired(string? reason = null)
    {
        string msg = string.IsNullOrWhiteSpace(reason) ? "Timeout" : reason!;
        if (_tcs.TrySetResult(AirDropOfferDecision.Reject(msg)))
        {
            try { Expired?.Invoke(msg); } catch { }
        }
    }
}

public sealed class AirDropTransferResult
{
    public string? SessionId { get; set; }
    public string? PeerInstanceId { get; set; }
    public string? PeerName { get; set; }
    public bool IsSending { get; set; }
    public bool Success { get; set; }
    public bool Canceled { get; set; }
    public bool Rejected { get; set; }
    public string? Error { get; set; }
    public string? Reason { get; set; }
    public string? SaveDirectory { get; set; }
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
    public long ElapsedMs { get; set; }
    public double AverageSpeed { get; set; }
    public double PeakSpeed { get; set; }
    public bool IsClipboard { get; set; }
    public string? ClipboardTitle { get; set; }
    public string? ClipboardText { get; set; }
    public List<AirDropClipboardFormatPayload>? ClipboardFormats { get; set; }
    public List<string> FilePaths { get; set; } = new();
}

public sealed class AirDropHistoryEntry
{
    public bool IsSending { get; set; }
    public string PeerName { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string StatusText { get; set; } = string.Empty;
    public string SpeedText { get; set; } = string.Empty;
    public string TimeText { get; set; } = string.Empty;
    public string? LocalPath { get; set; }
    public string? ClipboardText { get; set; }
    public bool Success { get; set; }
    public bool IsClipboard { get; set; }
}

public sealed class AirDropWifiHotspotStartResult
{
    public bool Success { get; set; }
    public string? Ssid { get; set; }
    public string? Password { get; set; }
    public string? LocalIp { get; set; }
    public string? Error { get; set; }
}

public sealed class AirDropWifiNetworkEntry
{
    public string Ssid { get; set; } = string.Empty;
    public bool Is502Clip { get; set; }
    public string DisplayText => Is502Clip ? Ssid + " (502Clip)" : Ssid;
    public override string ToString() => DisplayText;
}
