namespace AgyClip.Models;

public enum KvmScreenEdge : byte
{
    Left = 0,
    Right = 1,
    Top = 2,
    Bottom = 3
}

public static class KvmEdgeHelper
{
    public static KvmScreenEdge Opposite(KvmScreenEdge edge) => edge switch
    {
        KvmScreenEdge.Left => KvmScreenEdge.Right,
        KvmScreenEdge.Right => KvmScreenEdge.Left,
        KvmScreenEdge.Top => KvmScreenEdge.Bottom,
        KvmScreenEdge.Bottom => KvmScreenEdge.Top,
        _ => KvmScreenEdge.Left
    };
}

public enum KvmRole : byte
{
    None = 0,
    Master = 1,
    Secondary = 2
}

public enum KvmConnectionState : byte
{
    Disconnected = 0,
    Connecting = 1,
    ConnectedIdle = 2,
    ControllingPeer = 3,
    ControlledByPeer = 4
}

public sealed class KvmConnectRequestPayload
{
    public int ProtocolVersion { get; set; } = 1;
    public string SessionId { get; set; } = string.Empty;
    public string RequesterDeviceId { get; set; } = string.Empty;
    public string RequesterName { get; set; } = string.Empty;
    public string RequesterPetId { get; set; } = "pixel-cat";
    public string RequesterPetHash { get; set; } = string.Empty;
    public KvmScreenEdge RequesterEdgeOfPeer { get; set; } = KvmScreenEdge.Right;
    public string PublicKeyBase64 { get; set; } = string.Empty;
    public string ClientNonceBase64 { get; set; } = string.Empty;
    public int UdpMousePort { get; set; }
}

public sealed class KvmConnectAcceptPayload
{
    public int ProtocolVersion { get; set; } = 1;
    public string SessionId { get; set; } = string.Empty;
    public string AccepterDeviceId { get; set; } = string.Empty;
    public string AccepterName { get; set; } = string.Empty;
    public string PublicKeyBase64 { get; set; } = string.Empty;
    public string ServerNonceBase64 { get; set; } = string.Empty;
    public int UdpMousePort { get; set; }
}

public sealed class KvmConnectRejectPayload
{
    public string SessionId { get; set; } = string.Empty;
    public string ReasonCode { get; set; } = "Rejected";
    public string Message { get; set; } = string.Empty;
}

public sealed class KvmStatusSnapshot
{
    public KvmRole Role { get; set; }
    public KvmConnectionState State { get; set; }
    public bool IsEnabled { get; set; }
    public bool IsPaused { get; set; }
    public bool IsSuspendedByRemoteDesktop { get; set; }
    public string? PeerDeviceId { get; set; }
    public string? PeerName { get; set; }
    public KvmScreenEdge PeerEdge { get; set; } = KvmScreenEdge.Right;
    public int RttMs { get; set; }
}

public sealed class KvmIncomingAuthEventArgs
{
    private readonly TaskCompletionSource<RemoteAuthDecision> _tcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public KvmIncomingAuthEventArgs(KvmConnectRequestPayload request, string remoteIp)
    {
        Request = request;
        RemoteIp = remoteIp;
    }

    public KvmConnectRequestPayload Request { get; }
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
