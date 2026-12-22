using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using AgyClip.Models;

namespace AgyClip.Services;

public sealed class AirDropDiscoveryService : IDisposable
{
    private sealed class PeerRecord
    {
        public AirDropPeerNode Node = new();
        public AirDropBeacon Beacon = new();
    }

    private readonly ConcurrentDictionary<string, PeerRecord> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _instanceId;
    private readonly string _deviceId;
    private readonly int _tcpPort;
    private readonly int _discoveryPort;
    private readonly object _endpointCacheLock = new();

    private string _deviceName;
    private string _petId = "pixel-cat";
    private int _petLevel;
    private string _petHash = string.Empty;
    private List<AirDropEndpointInfo>? _cachedEndpoints;
    private DateTime _cachedEndpointsUtc;
    private Socket? _udpSocket;
    private CancellationTokenSource? _cts;
    private Thread? _receiveThread;
    private bool _disposed;

    public event Action? PeersChanged;

    public string InstanceId => _instanceId;
    public string DeviceId => _deviceId;
    public string DeviceName => _deviceName;
    public int TcpPort => _tcpPort;

    public AirDropDiscoveryService(
        string instanceId,
        string deviceName,
        int tcpPort,
        int discoveryPort = AirDropConstants.DiscoveryPort,
        string? deviceId = null,
        string? petId = null,
        int petLevel = 0,
        string? petHash = null)
    {
        _instanceId = instanceId;
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? instanceId : deviceId!.Trim();
        _deviceName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim();
        _tcpPort = tcpPort;
        _discoveryPort = discoveryPort;
        _petId = string.IsNullOrWhiteSpace(petId) ? "pixel-cat" : petId!.Trim();
        _petLevel = Math.Max(0, petLevel);
        _petHash = petHash?.Trim() ?? string.Empty;
    }

    public void UpdateLocalIdentity(string? deviceName, string? petId, int petLevel, string? petHash)
    {
        bool changed = false;
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            string trimmed = deviceName!.Trim();
            if (!string.Equals(_deviceName, trimmed, StringComparison.Ordinal))
            {
                _deviceName = trimmed;
                changed = true;
            }
        }

        string nextPetId = string.IsNullOrWhiteSpace(petId) ? "pixel-cat" : petId!.Trim();
        int nextLevel = Math.Max(0, petLevel);
        string nextHash = petHash?.Trim() ?? string.Empty;

        if (!string.Equals(_petId, nextPetId, StringComparison.OrdinalIgnoreCase) ||
            _petLevel != nextLevel ||
            !string.Equals(_petHash, nextHash, StringComparison.Ordinal))
        {
            _petId = nextPetId;
            _petLevel = nextLevel;
            _petHash = nextHash;
            changed = true;
        }

        if (changed && _udpSocket is not null)
        {
            try { SendBeacon(false); } catch { }
        }
    }

    public void Start()
    {
        if (_cts is not null) return;
        _disposed = false;
        _cts = new CancellationTokenSource();
        BindSocket();
        _receiveThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "502ClipAirDropRx" };
        _receiveThread.Start();
        SendBeacon(false);
        var token = _cts.Token;
        _ = Task.Run(() => BeaconLoopAsync(token));
    }

    public void Stop()
    {
        if (_cts is null && _udpSocket is null) return;
        try { SendBeacon(true); } catch { }
        var cts = _cts;
        _cts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }
        CloseSocket();
        try { _receiveThread?.Join(300); } catch { }
        cts?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private void CloseSocket()
    {
        var sock = _udpSocket;
        _udpSocket = null;
        if (sock is not null)
        {
            try { sock.Close(); } catch { }
            try { sock.Dispose(); } catch { }
        }
    }

    private void BindSocket()
    {
        var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        sock.ExclusiveAddressUse = false;
        sock.EnableBroadcast = true;
        sock.MulticastLoopback = true;
        try { sock.IOControl(-1744830452, new byte[] { 0 }, null); } catch { }
        sock.Bind(new IPEndPoint(IPAddress.Any, _discoveryPort));
        JoinMulticastGroups(sock);
        _udpSocket = sock;
    }

    private void JoinMulticastGroups(Socket sock)
    {
        try
        {
            var group = IPAddress.Parse(AirDropConstants.MulticastGroup);
            var endpoints = GetLocalEndpoints();
            foreach (var ep in endpoints)
            {
                try
                {
                    sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                        new MulticastOption(group, IPAddress.Parse(ep.Ip)));
                }
                catch { }
            }
        }
        catch { }
    }

    public void RefreshLocalEndpoints()
    {
        lock (_endpointCacheLock)
        {
            _cachedEndpoints = null;
            _cachedEndpointsUtc = DateTime.MinValue;
        }
    }

    public void RejoinAndAnnounce()
    {
        RefreshLocalEndpoints();
        var sock = _udpSocket;
        if (sock is not null)
        {
            JoinMulticastGroups(sock);
            ReevaluatePeersForLocalEndpoints();
            try { SendBeacon(false); } catch { }
        }
    }

    private void ReevaluatePeersForLocalEndpoints()
    {
        var localEndpoints = GetLocalEndpoints();
        bool changed = false;
        foreach (var kv in _peers.ToArray())
        {
            var rec = kv.Value;
            if (rec.Node.IsManual) continue;
            var endpoint = SelectBestEndpoint(rec.Beacon, localEndpoints, _tcpPort, out bool loopback, out int speed);
            if (endpoint is null)
            {
                if (_peers.TryRemove(kv.Key, out _)) changed = true;
                continue;
            }
            if (!string.Equals(rec.Node.BestIp, endpoint.Ip, StringComparison.OrdinalIgnoreCase) ||
                rec.Node.LinkSpeedMbps != speed ||
                rec.Node.IsLoopbackSameMachine != loopback ||
                rec.Node.IsWifi != (endpoint.IsWifi && !loopback))
            {
                rec.Node.BestIp = endpoint.Ip;
                rec.Node.LinkSpeedMbps = speed;
                rec.Node.IsLoopbackSameMachine = loopback;
                rec.Node.IsWifi = endpoint.IsWifi && !loopback;
                changed = true;
            }
        }
        if (changed) RaisePeersChanged();
    }

    private void ReceiveLoop()
    {
        var buffer = new byte[4096];
        var sock = _udpSocket;
        if (sock is null) return;
        while (_cts is not null && !_cts.IsCancellationRequested)
        {
            try
            {
                sock.ReceiveTimeout = 500;
                EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                int count = sock.ReceiveFrom(buffer, ref remote);
                if (count > 0)
                    ProcessDatagram(buffer, count);
            }
            catch (SocketException sex)
            {
                if (sex.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionReset or SocketError.Interrupted)
                    continue;
                if (_cts is null || _cts.IsCancellationRequested || _udpSocket is null) break;
                Thread.Sleep(50);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (_cts is null || _cts.IsCancellationRequested) break;
            }
        }
    }

    private async Task BeaconLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
                try { SendBeacon(false); } catch { }
                PruneStalePeers();
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    public List<AirDropPeerNode> GetPeers() =>
        _peers.Values.Select(r => r.Node).OrderBy(n => n.DeviceName, StringComparer.OrdinalIgnoreCase).ToList();

    public AirDropBeacon BuildBeacon()
    {
        var endpoints = GetLocalEndpoints();
        if (endpoints.Count > 8)
            endpoints = endpoints.Take(8).ToList();

        return new AirDropBeacon
        {
            InstanceId = _instanceId,
            DeviceId = _deviceId,
            DeviceName = _deviceName,
            PetId = _petId,
            PetLevel = _petLevel,
            PetHash = _petHash,
            OsLabel = "Windows",
            TcpPort = _tcpPort,
            IsLeave = false,
            Endpoints = endpoints
        };
    }

    public List<AirDropEndpointInfo> GetLocalEndpoints()
    {
        lock (_endpointCacheLock)
        {
            if (_cachedEndpoints is not null && (DateTime.UtcNow - _cachedEndpointsUtc).TotalSeconds < 5.0)
                return new List<AirDropEndpointInfo>(_cachedEndpoints);
        }

        var result = QueryLocalEndpoints();
        lock (_endpointCacheLock)
        {
            _cachedEndpoints = result;
            _cachedEndpointsUtc = DateTime.UtcNow;
        }
        return new List<AirDropEndpointInfo>(result);
    }

    public static List<AirDropEndpointInfo> QueryLocalEndpointsSnapshot() => QueryLocalEndpoints();

    public static AirDropEndpointInfo? ResolvePhysicalOutboundEndpoint(
        IPAddress targetAddr,
        IReadOnlyList<AirDropEndpointInfo>? localEndpoints)
    {
        if (targetAddr.AddressFamily != AddressFamily.InterNetwork ||
            IPAddress.IsLoopback(targetAddr) ||
            IsNonLanIpv4(targetAddr))
        {
            return null;
        }

        IReadOnlyList<AirDropEndpointInfo> locals = localEndpoints is { Count: > 0 }
            ? localEndpoints
            : QueryLocalEndpoints();
        if (locals.Count == 0) return null;

        uint target = ToUInt32(targetAddr);
        foreach (var ep in locals)
        {
            if (ep is null || string.IsNullOrWhiteSpace(ep.Ip) || string.IsNullOrWhiteSpace(ep.Mask)) continue;
            if (!IPAddress.TryParse(ep.Ip, out var epIp) || !IPAddress.TryParse(ep.Mask, out var epMask)) continue;
            if (IsNonLanIpv4(epIp)) continue;
            uint m = ToUInt32(epMask);
            if ((target & m) == (ToUInt32(epIp) & m))
                return ep;
        }

        if (IsPrivateRfc1918(targetAddr))
        {
            foreach (var ep in locals)
            {
                if (ep is not null && IPAddress.TryParse(ep.Ip, out var epIp) && !IsNonLanIpv4(epIp))
                    return ep;
            }
        }

        return null;
    }

    public static int ResolveInterfaceIndexForLocalIp(
        IPAddress? localAddr,
        IReadOnlyList<AirDropEndpointInfo>? localEndpoints)
    {
        if (localAddr is null || localAddr.AddressFamily != AddressFamily.InterNetwork)
            return 0;

        string targetIp = localAddr.ToString();
        IReadOnlyList<AirDropEndpointInfo> locals = localEndpoints is { Count: > 0 }
            ? localEndpoints
            : QueryLocalEndpoints();
        foreach (var ep in locals)
        {
            if (ep is not null && string.Equals(ep.Ip, targetIp, StringComparison.OrdinalIgnoreCase))
                return ep.InterfaceIndex;
        }
        return 0;
    }

    private static bool IsPrivateRfc1918(IPAddress addr)
    {
        byte[] b = addr.GetAddressBytes();
        return b.Length == 4 &&
               ((b[0] == 192 && b[1] == 168) ||
                b[0] == 10 ||
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31));
    }

    private static List<AirDropEndpointInfo> QueryLocalEndpoints()
    {
        var scored = new List<(AirDropEndpointInfo Info, int Score)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (IsVirtualOrNonLanInterface(nic.Name, nic.Description, nic.NetworkInterfaceType)) continue;
                var props = nic.GetIPProperties();
                int ifIndex = 0;
                try { ifIndex = props.GetIPv4Properties()?.Index ?? 0; } catch { }
                bool isWifiDirect = ContainsAny(nic.Name, "wi-fi direct", "wifi direct") ||
                                    ContainsAny(nic.Description, "wi-fi direct", "wifi direct");
                bool isWifi = isWifiDirect ||
                              nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                              ContainsAny(nic.Name, "wi-fi", "wifi", "wlan", "wireless", "802.11") ||
                              ContainsAny(nic.Description, "wi-fi", "wifi", "wlan", "wireless", "802.11");
                bool hasGateway = props.GatewayAddresses.Any(g =>
                    g?.Address is { AddressFamily: AddressFamily.InterNetwork } gw &&
                    !IPAddress.Any.Equals(gw) &&
                    !IsNonLanIpv4(gw));
                int speedMbps = 0;
                try
                {
                    long bps = nic.Speed;
                    if (bps > 0 && bps < long.MaxValue / 2)
                        speedMbps = (int)Math.Max(1, bps / 1_000_000);
                }
                catch { }

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null) continue;
                    if (IsNonLanIpv4(ua.Address)) continue;
                    scored.Add((
                        new AirDropEndpointInfo
                        {
                            Ip = ua.Address.ToString(),
                            Mask = ua.IPv4Mask.ToString(),
                            SpeedMbps = speedMbps,
                            IsWifi = isWifi,
                            InterfaceIndex = ifIndex
                        },
                        ScoreLocalEndpoint(ua.Address, isWifi, isWifiDirect, hasGateway, speedMbps)));
                }
            }
        }
        catch { }
        return scored.OrderByDescending(x => x.Score).Select(x => x.Info).ToList();
    }

    public static bool IsVirtualOrNonLanInterface(string? name, string? description, NetworkInterfaceType type)
    {
        if (type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            return true;
        if (ContainsAny(name, "wi-fi direct", "wifi direct") ||
            ContainsAny(description, "wi-fi direct", "wifi direct"))
            return false;

        string combined = $"{name} {description}";
        if (ContainsAny(combined,
                "wintun", "clash", "mihomo", "sing-box", "shadowsocks", "v2ray",
                "wireguard", "tailscale", "zerotier", "tap-windows", "openvpn",
                "sangfor", "easyconnect", "vethernet", "hyper-v", "wsl",
                "vmware", "virtualbox", "vbox", "docker", "bluetooth", "npcap",
                "utun", "tun0", "tun ", " tun"))
            return true;

        return ContainsWord(combined, "meta");
    }

    public static bool IsNonLanIpv4(IPAddress addr)
    {
        if (addr.AddressFamily != AddressFamily.InterNetwork) return true;
        byte[] b = addr.GetAddressBytes();
        if (b.Length != 4) return true;
        return b[0] == 127 ||
               b[0] == 0 ||
               (b[0] == 169 && b[1] == 254) ||
               (b[0] == 198 && (b[1] == 18 || b[1] == 19)) ||
               b[0] >= 224;
    }

    public static int ScoreLocalEndpoint(IPAddress addr, bool isWifi, bool isWifiDirect, bool hasGateway, int speedMbps)
    {
        byte[] b = addr.GetAddressBytes();
        bool isPrivateLan = b.Length == 4 &&
                            ((b[0] == 192 && b[1] == 168) ||
                             b[0] == 10 ||
                             (b[0] == 172 && b[1] >= 16 && b[1] <= 31));
        bool isWifiDirectSubnet = isWifiDirect || (b.Length == 4 && b[0] == 192 && b[1] == 168 && b[2] == 137);
        int score = 0;
        if (isPrivateLan) score += 100_000_000;
        if (hasGateway) score += 50_000_000;
        if (isWifiDirectSubnet) score += 30_000_000;
        if (!isWifi) score += 10_000_000;
        score += Math.Min(Math.Max(0, speedMbps), 9_999_999);
        return score;
    }

    private static bool ContainsWord(string text, string word)
    {
        int idx = 0;
        while ((idx = text.IndexOf(word, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            int end = idx + word.Length;
            bool rightOk = end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (leftOk && rightOk) return true;
            idx = end;
        }
        return false;
    }

    private static bool ContainsAny(string? text, params string[] keywords)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var kw in keywords)
        {
            if (text!.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        return false;
    }

    private void SendBeacon(bool leave)
    {
        var sock = _udpSocket;
        if (sock is null) return;
        var beacon = BuildBeacon();
        beacon.IsLeave = leave;
        var endpoints = beacon.Endpoints;

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(beacon, AirDropConstants.JsonOptions);
        if (jsonBytes.Length + 4 > AirDropConstants.MaxDatagramSize)
        {
            beacon.Endpoints = endpoints.Take(4).ToList();
            jsonBytes = JsonSerializer.SerializeToUtf8Bytes(beacon, AirDropConstants.JsonOptions);
        }

        var datagram = new byte[4 + jsonBytes.Length];
        Buffer.BlockCopy(AirDropConstants.DiscoveryMagic, 0, datagram, 0, 4);
        Buffer.BlockCopy(jsonBytes, 0, datagram, 4, jsonBytes.Length);

        // Same-machine loopback only — NEVER send to 255.255.255.255 (which leaks into VPN/TUN adapters).
        try
        {
            sock.SendTo(datagram, new IPEndPoint(IPAddress.Loopback, _discoveryPort));
        }
        catch { }

        var mcastEp = new IPEndPoint(IPAddress.Parse(AirDropConstants.MulticastGroup), _discoveryPort);
        foreach (var ep in endpoints)
        {
            if (!IPAddress.TryParse(ep.Ip, out var ifAddr) || !IPAddress.TryParse(ep.Mask, out var mask))
                continue;

            try
            {
                if (ep.InterfaceIndex > 0)
                    AirDropFraming.TryPinSocketToInterface(sock, ep.InterfaceIndex);

                uint bcast = (ToUInt32(ifAddr) & ToUInt32(mask)) | ~ToUInt32(mask);
                sock.SendTo(datagram, new IPEndPoint(FromUInt32(bcast), _discoveryPort));
            }
            catch { }

            try
            {
                sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, ifAddr.GetAddressBytes());
                sock.SendTo(datagram, mcastEp);
            }
            catch { }
        }

        try { sock.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, new byte[4]); } catch { }
    }

    public void ProcessDatagram(byte[]? buffer, int count)
    {
        if (buffer is null || count <= 4) return;
        if (buffer[0] != AirDropConstants.DiscoveryMagic[0] ||
            buffer[1] != AirDropConstants.DiscoveryMagic[1] ||
            buffer[2] != AirDropConstants.DiscoveryMagic[2] ||
            buffer[3] != AirDropConstants.DiscoveryMagic[3])
            return;

        AirDropBeacon? beacon;
        try
        {
            var span = new ReadOnlySpan<byte>(buffer, 4, count - 4);
            beacon = JsonSerializer.Deserialize<AirDropBeacon>(span, AirDropConstants.JsonOptions);
        }
        catch { return; }

        if (beacon is null || string.IsNullOrWhiteSpace(beacon.InstanceId)) return;
        if (IsSameDeviceBeacon(beacon))
        {
            if (_peers.TryRemove(beacon.InstanceId, out _)) RaisePeersChanged();
            return;
        }
        IngestBeacon(beacon, manual: false, manualIp: null, manualPort: 0);
    }

    private bool IsSameDeviceBeacon(AirDropBeacon? beacon)
    {
        if (beacon is null) return true;
        if (string.Equals(beacon.InstanceId, _instanceId, StringComparison.OrdinalIgnoreCase)) return true;
        return !string.IsNullOrWhiteSpace(beacon.DeviceId) &&
               !string.IsNullOrWhiteSpace(_deviceId) &&
               string.Equals(beacon.DeviceId, _deviceId, StringComparison.OrdinalIgnoreCase);
    }

    private void IngestBeacon(AirDropBeacon beacon, bool manual, string? manualIp, int manualPort)
    {
        if (IsSameDeviceBeacon(beacon))
        {
            if (_peers.TryRemove(beacon.InstanceId, out _)) RaisePeersChanged();
            return;
        }

        if (beacon.IsLeave)
        {
            if (_peers.TryRemove(beacon.InstanceId, out _)) RaisePeersChanged();
            return;
        }

        var localEndpoints = GetLocalEndpoints();
        var endpoint = SelectBestEndpoint(beacon, localEndpoints, _tcpPort, out bool loopback, out int speed);
        if (endpoint is null && !manual) return;

        var node = new AirDropPeerNode
        {
            InstanceId = beacon.InstanceId,
            DeviceId = string.IsNullOrWhiteSpace(beacon.DeviceId) ? beacon.InstanceId : beacon.DeviceId,
            DeviceName = string.IsNullOrWhiteSpace(beacon.DeviceName) ? beacon.InstanceId : beacon.DeviceName,
            PetId = string.IsNullOrWhiteSpace(beacon.PetId) ? "pixel-cat" : beacon.PetId,
            PetLevel = Math.Max(0, beacon.PetLevel),
            PetHash = beacon.PetHash ?? string.Empty,
            TcpPort = beacon.TcpPort > 0 ? beacon.TcpPort : AirDropConstants.DefaultTransferPort,
            BestIp = manual ? (manualIp ?? string.Empty) : endpoint!.Ip,
            LinkSpeedMbps = manual ? (endpoint?.SpeedMbps ?? 0) : speed,
            IsWifi = manual ? (endpoint?.IsWifi ?? false) : (endpoint!.IsWifi && !loopback),
            IsManual = manual,
            IsLoopbackSameMachine = loopback && !manual,
            LastSeenUtc = DateTime.UtcNow,
            OsLabel = string.IsNullOrWhiteSpace(beacon.OsLabel) ? "Windows" : beacon.OsLabel
        };

        if (manual && manualPort > 0)
            node.TcpPort = manualPort;

        bool changed;
        if (_peers.TryGetValue(beacon.InstanceId, out var existing))
        {
            if (existing.Node.IsManual && !manual)
            {
                node.IsManual = true;
                node.BestIp = existing.Node.BestIp;
                node.TcpPort = existing.Node.TcpPort;
                node.LinkSpeedMbps = existing.Node.LinkSpeedMbps;
                node.IsLoopbackSameMachine = existing.Node.IsLoopbackSameMachine;
            }
            changed = existing.Node.DeviceName != node.DeviceName ||
                      existing.Node.PetId != node.PetId ||
                      existing.Node.PetLevel != node.PetLevel ||
                      existing.Node.PetHash != node.PetHash ||
                      existing.Node.BestIp != node.BestIp ||
                      existing.Node.TcpPort != node.TcpPort ||
                      existing.Node.LinkSpeedMbps != node.LinkSpeedMbps ||
                      existing.Node.IsWifi != node.IsWifi ||
                      existing.Node.IsManual != node.IsManual;
        }
        else
        {
            changed = true;
        }

        _peers[beacon.InstanceId] = new PeerRecord { Node = node, Beacon = beacon };
        if (changed) RaisePeersChanged();
    }

    private void PruneStalePeers()
    {
        var now = DateTime.UtcNow;
        bool removed = false;
        foreach (var kv in _peers)
        {
            double ageSec = (now - kv.Value.Node.LastSeenUtc).TotalSeconds;
            double limit = kv.Value.Node.IsManual ? 300 : 8;
            if (ageSec > limit && _peers.TryRemove(kv.Key, out _))
                removed = true;
        }
        if (removed) RaisePeersChanged();
    }

    private void RaisePeersChanged()
    {
        try { PeersChanged?.Invoke(); } catch { }
    }

    public static AirDropEndpointInfo? SelectBestEndpoint(
        AirDropBeacon? beacon,
        IList<AirDropEndpointInfo>? localEndpoints,
        int selfTcpPort,
        out bool isLoopbackSameMachine,
        out int linkSpeedMbps)
    {
        isLoopbackSameMachine = false;
        linkSpeedMbps = 0;
        if (beacon?.Endpoints is null || beacon.Endpoints.Count == 0) return null;

        var locals = localEndpoints ?? Array.Empty<AirDropEndpointInfo>();
        bool sameMachine = false;
        foreach (var ep in beacon.Endpoints)
        {
            if (ep is null || string.IsNullOrEmpty(ep.Ip)) continue;
            if (ep.Ip.StartsWith("127.", StringComparison.Ordinal)) { sameMachine = true; break; }
            if (IPAddress.TryParse(ep.Ip, out var epAddr) && IsNonLanIpv4(epAddr)) continue;
            for (int i = 0; i < locals.Count; i++)
            {
                if (string.Equals(locals[i].Ip, ep.Ip, StringComparison.OrdinalIgnoreCase))
                {
                    sameMachine = true;
                    break;
                }
            }
            if (sameMachine) break;
        }

        if (sameMachine && beacon.TcpPort != selfTcpPort)
        {
            isLoopbackSameMachine = true;
            linkSpeedMbps = 10000;
            return new AirDropEndpointInfo { Ip = "127.0.0.1", Mask = "255.0.0.0", SpeedMbps = 10000, IsWifi = false };
        }

        AirDropEndpointInfo? best = null;
        int bestScore = int.MinValue;
        foreach (var ep in beacon.Endpoints)
        {
            if (ep is null || string.IsNullOrEmpty(ep.Ip)) continue;
            if (!IPAddress.TryParse(ep.Ip, out var addr) || IsNonLanIpv4(addr)) continue;

            bool sameSubnet = false;
            if (IPAddress.TryParse(ep.Mask, out var mask))
            {
                uint epNet = ToUInt32(addr) & ToUInt32(mask);
                for (int i = 0; i < locals.Count; i++)
                {
                    if (string.Equals(locals[i].Ip, ep.Ip, StringComparison.OrdinalIgnoreCase)) { sameSubnet = true; break; }
                    if (!IPAddress.TryParse(locals[i].Ip, out var lip)) continue;
                    if (!IPAddress.TryParse(locals[i].Mask, out var lmask)) continue;
                    if ((ToUInt32(lip) & ToUInt32(lmask)) == epNet) { sameSubnet = true; break; }
                }
            }

            int speed = ep.SpeedMbps;
            int score = (sameSubnet ? 100_000_000 : 0) + (ep.IsWifi ? 0 : 10_000_000) + Math.Min(speed, 10_000_000);
            if (speed <= 0) score += 1;
            if (best is null || score > bestScore)
            {
                best = ep;
                bestScore = score;
            }
        }

        if (best is null)
        {
            foreach (var ep in beacon.Endpoints)
            {
                if (ep is not null && !string.IsNullOrEmpty(ep.Ip) &&
                    IPAddress.TryParse(ep.Ip, out var fb) && !IsNonLanIpv4(fb))
                {
                    best = ep;
                    break;
                }
            }
        }

        if (best is not null) linkSpeedMbps = best.SpeedMbps;
        return best;
    }

    public async Task<AirDropPeerNode> ProbePeerAsync(string host, int port, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("Host is empty.");
        if (port <= 0 || port > 65535) port = AirDropConstants.DefaultTransferPort;

        if (!IPAddress.TryParse(host.Trim(), out var addr))
        {
            var resolved = await Dns.GetHostAddressesAsync(host.Trim()).ConfigureAwait(false);
            addr = resolved.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (addr is null) throw new InvalidOperationException("Cannot resolve host address.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(3500);
        var token = linked.Token;
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        AirDropFraming.ConfigureHighThroughputSocket(socket);
        AirDropFraming.TryBindPhysicalLanInterface(socket, addr, GetLocalEndpoints(), bindLocalEndpoint: true);
        try
        {
            using (AirDropFraming.BindSocketCancellation(socket, token))
            {
                var connectTask = Task.Run(() => socket.Connect(new IPEndPoint(addr, port)), token);
                var winner = await Task.WhenAny(connectTask, Task.Delay(2500, token)).ConfigureAwait(false);
                if (winner != connectTask)
                {
                    _ = connectTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    try { socket.Close(); } catch { }
                    ct.ThrowIfCancellationRequested();
                    throw new TimeoutException("Connection timed out.");
                }
                await connectTask.ConfigureAwait(false);

                using var stream = new NetworkStream(socket, ownsSocket: true);
                await AirDropFraming.WriteJsonFrameAsync(stream, AirDropCommand.PingProbe,
                    new AirDropPingPayload { InstanceId = _instanceId }, token).ConfigureAwait(false);

                var header = new byte[AirDropConstants.HeaderSize];
                if (!await AirDropFraming.ReadFrameHeaderAsync(stream, header, token).ConfigureAwait(false))
                    throw new InvalidOperationException("No probe response.");
                if (AirDropFraming.GetCommand(header) != AirDropCommand.PongProbe)
                    throw new InvalidOperationException("Target is not a 502Clip AirDrop service.");

                var beacon = await AirDropFraming.ReadJsonPayloadAsync<AirDropBeacon>(
                    stream, AirDropFraming.GetPayloadLength(header), token).ConfigureAwait(false);
                if (beacon is null || string.IsNullOrWhiteSpace(beacon.InstanceId))
                    throw new InvalidOperationException("Invalid probe response.");
                if (IsSameDeviceBeacon(beacon))
                    throw new InvalidOperationException("Cannot add this device.");

                IngestBeacon(beacon, manual: true, manualIp: addr.ToString(), manualPort: beacon.TcpPort > 0 ? beacon.TcpPort : port);
                if (_peers.TryGetValue(beacon.InstanceId, out var rec))
                    return rec.Node;

                throw new InvalidOperationException("Failed to register peer.");
            }
        }
        catch (OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("Probe timed out.");
        }
        finally
        {
            try { socket.Dispose(); } catch { }
        }
    }

    public bool RemovePeer(string? instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return false;
        bool removed = _peers.TryRemove(instanceId!, out _);
        if (removed) RaisePeersChanged();
        return removed;
    }

    private static uint ToUInt32(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static IPAddress FromUInt32(uint value) =>
        new(new[]
        {
            (byte)((value >> 24) & 0xFF),
            (byte)((value >> 16) & 0xFF),
            (byte)((value >> 8) & 0xFF),
            (byte)(value & 0xFF)
        });
}
