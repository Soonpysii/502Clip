using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Storage;
using Xunit;

namespace AgyClip.Tests;

public sealed class AirDropEngineTests : IDisposable
{
    private readonly string _tempDir;

    public AirDropEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "502Clip_airdrop_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task Protocol_FramingAndXxHash64_RoundTrip()
    {
        var data = Encoding.UTF8.GetBytes("502Clip LAN AirDrop payload check");
        ulong h1 = XxHash64.Compute(data);
        ulong h2 = XxHash64.Compute(data, 0, data.Length);
        Assert.Equal(h1, h2);
        Assert.NotEqual(0UL, h1);

        var state = new XxHash64State();
        state.Update(data, 0, 10);
        state.Update(data, 10, data.Length - 10);
        Assert.Equal(h1, state.FinalizeHash());

        using var ms = new MemoryStream();
        var offer = new AirDropOffer
        {
            SessionId = "s1",
            SenderName = "PC-A",
            SenderPetId = "shiba",
            SenderPetHash = "deadbeef",
            FileCount = 1,
            TotalBytes = 123
        };
        await AirDropFraming.WriteJsonFrameAsync(ms, AirDropCommand.Offer, offer, CancellationToken.None);
        ms.Position = 0;

        var header = new byte[AirDropConstants.HeaderSize];
        Assert.True(await AirDropFraming.ReadFrameHeaderAsync(ms, header, CancellationToken.None));
        Assert.Equal(AirDropCommand.Offer, AirDropFraming.GetCommand(header));
        var parsed = await AirDropFraming.ReadJsonPayloadAsync<AirDropOffer>(ms, AirDropFraming.GetPayloadLength(header), CancellationToken.None);
        Assert.NotNull(parsed);
        Assert.Equal("PC-A", parsed!.SenderName);
        Assert.Equal("shiba", parsed.SenderPetId);
        Assert.Equal("deadbeef", parsed.SenderPetHash);
    }

    [Fact]
    public void SafePathSanitizer_BlocksTraversalReservedNamesAndDeduplicates()
    {
        string root = Path.Combine(_tempDir, "recv_safe");
        Directory.CreateDirectory(root);

        string p1 = SafePathSanitizer.ResolveSafePath(root, @"..\..\Windows\System32\evil.exe");
        Assert.StartsWith(Path.GetFullPath(root), p1, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("..", p1, StringComparison.Ordinal);

        string p2 = SafePathSanitizer.ResolveSafePath(root, "CON.txt");
        Assert.Equal("_CON.txt", Path.GetFileName(p2));

        string existing = Path.Combine(root, "doc.txt");
        File.WriteAllText(existing, "hi");
        string unique = SafePathSanitizer.EnsureUniquePath(existing);
        Assert.Equal("doc (1).txt", Path.GetFileName(unique));
    }

    [Fact]
    public void Discovery_PetMetadataBeacon_EndpointSelection_And_Leave()
    {
        using var disc = new AirDropDiscoveryService(
            instanceId: "self01",
            deviceName: "Self",
            tcpPort: 46889,
            discoveryPort: 0,
            deviceId: "dev-self",
            petId: "pixel-cat",
            petLevel: 5,
            petHash: "abcd1234");

        var selfBeacon = disc.BuildBeacon();
        Assert.Equal("pixel-cat", selfBeacon.PetId);
        Assert.Equal(5, selfBeacon.PetLevel);
        Assert.Equal("abcd1234", selfBeacon.PetHash);

        var peerBeacon = new AirDropBeacon
        {
            InstanceId = "peer01",
            DeviceId = "dev-peer",
            DeviceName = "FriendPC",
            PetId = "cyber-dragon",
            PetLevel = 8,
            PetHash = "11223344",
            TcpPort = 46890,
            Endpoints = new List<AirDropEndpointInfo>
            {
                new() { Ip = "127.0.0.1", Mask = "255.0.0.0", SpeedMbps = 1000, IsWifi = false }
            }
        };

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(peerBeacon, AirDropConstants.JsonOptions);
        byte[] dgram = new byte[4 + json.Length];
        Buffer.BlockCopy(AirDropConstants.DiscoveryMagic, 0, dgram, 0, 4);
        Buffer.BlockCopy(json, 0, dgram, 4, json.Length);

        disc.ProcessDatagram(dgram, dgram.Length);
        var peers = disc.GetPeers();
        Assert.Single(peers);
        Assert.Equal("FriendPC", peers[0].DeviceName);
        Assert.Equal("cyber-dragon", peers[0].PetId);
        Assert.Equal(8, peers[0].PetLevel);
        Assert.Equal("11223344", peers[0].PetHash);
        Assert.True(peers[0].IsLoopbackSameMachine);

        // Leave beacon removes peer immediately
        peerBeacon.IsLeave = true;
        json = JsonSerializer.SerializeToUtf8Bytes(peerBeacon, AirDropConstants.JsonOptions);
        dgram = new byte[4 + json.Length];
        Buffer.BlockCopy(AirDropConstants.DiscoveryMagic, 0, dgram, 0, 4);
        Buffer.BlockCopy(json, 0, dgram, 4, json.Length);
        disc.ProcessDatagram(dgram, dgram.Length);
        Assert.Empty(disc.GetPeers());

        // Endpoint scoring prefers same-subnet wired over Wi-Fi
        var locals = new List<AirDropEndpointInfo> { new() { Ip = "192.168.10.5", Mask = "255.255.255.0", SpeedMbps = 1000 } };
        var multi = new AirDropBeacon
        {
            TcpPort = 46891,
            Endpoints = new List<AirDropEndpointInfo>
            {
                new() { Ip = "192.168.10.8", Mask = "255.255.255.0", SpeedMbps = 866, IsWifi = true },
                new() { Ip = "192.168.10.9", Mask = "255.255.255.0", SpeedMbps = 1000, IsWifi = false }
            }
        };
        var best = AirDropDiscoveryService.SelectBestEndpoint(multi, locals, 46889, out bool loopback, out int speed);
        Assert.NotNull(best);
        Assert.False(loopback);
        Assert.Equal("192.168.10.9", best!.Ip);
        Assert.Equal(1000, speed);
    }

    [Fact]
    public async Task Transfer_LoopbackEndToEnd_SmallFiles_Folder_LargeStriped_Clipboard_And_Avatar()
    {
        string sendDir = Path.Combine(_tempDir, "send");
        string recvDir = Path.Combine(_tempDir, "recv");
        string subDir = Path.Combine(sendDir, "nested", "inner");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(recvDir);

        string smallFile = Path.Combine(sendDir, "hello.txt");
        string emptyFile = Path.Combine(sendDir, "empty.bin");
        string nestedFile = Path.Combine(subDir, "note.txt");
        string largeFile = Path.Combine(sendDir, "big.bin");

        File.WriteAllText(smallFile, "Hello 502Clip AirDrop!");
        File.WriteAllBytes(emptyFile, Array.Empty<byte>());
        File.WriteAllText(nestedFile, "Nested folder payload");

        var largeBytes = new byte[5 * 1024 * 1024 + 123];
        new Random(42).NextBytes(largeBytes);
        File.WriteAllBytes(largeFile, largeBytes);

        byte[] fakeAvatarPng = new byte[128];
        new Random(7).NextBytes(fakeAvatarPng);

        using var server = new AirDropTransferServer("srv01", "ServerPC")
        {
            AvatarProvider = hash => hash == "pet99999" ? fakeAvatarPng : null
        };
        server.OfferReceived += args => args.Complete(AirDropOfferDecision.Accept(recvDir));
        int port = server.Start();

        var client = new AirDropTransferClient("cli01", "ClientPC", "dev-cli");
        client.UpdateLocalIdentity("ClientPC", "shiba", "pet11111");
        var peer = new AirDropPeerNode
        {
            InstanceId = "srv01",
            DeviceId = "dev-srv",
            DeviceName = "ServerPC",
            BestIp = "127.0.0.1",
            TcpPort = port
        };

        // 1. Custom pet avatar fetch
        var avatar = await client.FetchPeerAvatarAsync(peer, "pet99999", CancellationToken.None);
        Assert.Equal(fakeAvatarPng, avatar);
        Assert.Null(await client.FetchPeerAvatarAsync(peer, "missing", CancellationToken.None));

        // 2. Small + empty + nested folder + 5MB striped file
        var fileRes = await client.SendPathsAsync(
            peer,
            new[] { smallFile, emptyFile, largeFile, Path.Combine(sendDir, "nested") },
            maxStreams: 2,
            onProgress: null,
            ct: CancellationToken.None);
        Assert.True(fileRes.Success, fileRes.Error);
        Assert.Equal(4, fileRes.FileCount);
        Assert.Equal("Hello 502Clip AirDrop!", File.ReadAllText(Path.Combine(recvDir, "hello.txt")));
        Assert.Empty(File.ReadAllBytes(Path.Combine(recvDir, "empty.bin")));
        Assert.Equal("Nested folder payload", File.ReadAllText(Path.Combine(recvDir, "nested", "inner", "note.txt")));
        Assert.Equal(largeBytes, File.ReadAllBytes(Path.Combine(recvDir, "big.bin")));
        Assert.Empty(Directory.GetFiles(recvDir, "*" + AirDropConstants.PartFileExtension, SearchOption.AllDirectories));

        // 3. Clipboard text transfer
        string? receivedClip = null;
        server.SessionCompleted += r => { if (r.IsClipboard) receivedClip = r.ClipboardText; };
        var clipRes = await client.SendClipboardTextAsync(peer, "Quick clip text!", null, CancellationToken.None);
        Assert.True(clipRes.Success, clipRes.Error);
        Assert.Equal("Quick clip text!", receivedClip);
    }

    [Fact]
    public async Task Transfer_RejectCleansUpAndReportsRejected()
    {
        string sendDir = Path.Combine(_tempDir, "send_rej");
        string recvDir = Path.Combine(_tempDir, "recv_rej");
        Directory.CreateDirectory(sendDir);
        Directory.CreateDirectory(recvDir);
        string f = Path.Combine(sendDir, "secret.txt");
        File.WriteAllText(f, "secret");

        using var server = new AirDropTransferServer("srv02", "ServerPC");
        server.OfferReceived += args => args.Complete(AirDropOfferDecision.Reject("Busy"));
        int port = server.Start();

        var client = new AirDropTransferClient("cli02", "ClientPC");
        var peer = new AirDropPeerNode { InstanceId = "srv02", DeviceName = "ServerPC", BestIp = "127.0.0.1", TcpPort = port };
        var res = await client.SendPathsAsync(peer, new[] { f }, 1, null, CancellationToken.None);

        Assert.False(res.Success);
        Assert.True(res.Rejected);
        Assert.Equal("Busy", res.Reason);
        Assert.Empty(Directory.GetFiles(recvDir));
    }

    [Fact]
    public void WifiDirect_SsidFormat_NetshParsing_And_XmlEscaping()
    {
        string ssid = AirDropWifiDirectService.GenerateSsid("My-Cool&PC_12345");
        Assert.StartsWith("DIRECT-50-502Clip-", ssid, StringComparison.Ordinal);
        Assert.InRange(ssid.Length, 18, 32);

        string nativeSsid = AirDropWifiDirectService.GenerateNativeHotspotSsid("My-Cool&PC_12345");
        Assert.StartsWith("502Clip-", nativeSsid, StringComparison.Ordinal);
        Assert.InRange(nativeSsid.Length, 12, 32);

        const string sample = """
            SSID 1 : Office-WiFi
            SSID 2 : DIRECT-50-502Clip-Lab-AB12
            SSID 3 : 502Clip-Studio-1122
            SSID 4 : CafeGuest
            """;
        var parsed = AirDropWifiDirectService.ParseNetshNetworksOutput(sample);
        Assert.Equal(4, parsed.Count);
        Assert.True(parsed[0].Is502Clip);
        Assert.True(parsed[1].Is502Clip);
        Assert.False(parsed[2].Is502Clip);
        Assert.Equal("502Clip-Studio-1122", parsed[0].Ssid);
        Assert.Equal("DIRECT-50-502Clip-Lab-AB12", parsed[1].Ssid);

        Assert.True(AirDropWifiDirectService.IsPhysicalHostProfile("chinaunicom", 71, 3));
        Assert.True(AirDropWifiDirectService.IsPhysicalHostProfile("Ethernet", 6, 3));
        Assert.False(AirDropWifiDirectService.IsPhysicalHostProfile("chinaunicom", 71, 0));
        Assert.False(AirDropWifiDirectService.IsPhysicalHostProfile("Meta", 53, 3));
        Assert.False(AirDropWifiDirectService.IsPhysicalHostProfile("Clash TUN", 131, 3));
        Assert.False(AirDropWifiDirectService.IsPhysicalHostProfile("Loopback", 24, 3));
        Assert.False(AirDropWifiDirectService.IsPhysicalHostProfile("VMware Network Adapter VMnet8", 6, 1));
        Assert.False(AirDropWifiDirectService.IsPhysicalHostProfile("Wintun", 6, 3));

        const string ifaceEn = """
            Name                   : WLAN
            State                  : connected
            SSID                   : chinaunicom
            BSSID                  : aa:bb:cc:dd:ee:ff
            """;
        Assert.Equal("chinaunicom", AirDropWifiDirectService.ParseCurrentConnectedSsid(ifaceEn));

        const string ifaceZh = """
            名称                   : WLAN
            状态                   : 已连接
            SSID                   : MyHome_5G
            BSSID                  : 11:22:33:44:55:66
            """;
        Assert.Equal("MyHome_5G", AirDropWifiDirectService.ParseCurrentConnectedSsid(ifaceZh));

        string xml = AirDropWifiDirectService.BuildWlanProfileXml("A&B<C>", "pass\"123");
        Assert.Contains("A&amp;B&lt;C&gt;", xml, StringComparison.Ordinal);
        Assert.Contains("pass&quot;123", xml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AirDropService_DefaultInactive_ActivatesOnUiOpen_AndIdleDeactivates()
    {
        using var repo = new SqliteClipRepository(Path.Combine(_tempDir, "svc.db"));
        repo.Initialize();
        var store = new AppSettingsStore(repo);
        using var service = new AirDropService(store)
        {
            IdleDeactivateTimeout = TimeSpan.FromMilliseconds(200)
        };

        // Default: enabled in preferences, yet INACTIVE until user opens AirDrop UI
        Assert.True(service.IsEnabled);
        Assert.False(service.IsActive);
        Assert.Equal(0, service.ListeningPort);

        service.StartIfEnabled();
        Assert.False(service.IsActive);

        // Opening AirDrop UI activates immediately
        service.SetUiOpen(true);
        Assert.True(service.IsActive);
        Assert.InRange(service.ListeningPort, AirDropConstants.DefaultTransferPort, AirDropConstants.MaxTransferPort);

        // Closing AirDrop UI with no active transfer schedules idle deactivation
        service.SetUiOpen(false);
        Assert.True(service.IsActive); // still alive immediately after hiding
        await Task.Delay(450);
        Assert.False(service.IsActive);
        Assert.Equal(0, service.ListeningPort);

        // Re-opening UI reactivates, disabling turns off immediately
        service.SetUiOpen(true);
        Assert.True(service.IsActive);
        service.SetEnabled(false);
        Assert.False(service.IsEnabled);
        Assert.False(service.IsActive);
    }

    [Fact]
    public async Task AirDropService_TransferActivityFiresAndBlocksIdleDeactivation()
    {
        using var repo = new SqliteClipRepository(Path.Combine(_tempDir, "svc_tx.db"));
        repo.Initialize();
        var store = new AppSettingsStore(repo);
        using var service = new AirDropService(store)
        {
            IdleDeactivateTimeout = TimeSpan.FromMilliseconds(150)
        };

        var glowEvents = new List<bool>();
        service.TransferActivityChanged += (_, active) => { lock (glowEvents) glowEvents.Add(active); };
        service.SetUiOpen(true);

        // Remote receiver holds the offer open briefly so we can hide UI mid-transfer
        string recvDir = Path.Combine(_tempDir, "svc_tx_recv");
        Directory.CreateDirectory(recvDir);
        using var remote = new AirDropTransferServer("remote_tx", "RemotePC");
        var offerReady = new TaskCompletionSource<AirDropIncomingOfferEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        remote.OfferReceived += args => offerReady.TrySetResult(args);
        int remotePort = remote.Start();

        var peer = new AirDropPeerNode { InstanceId = "remote_tx", DeviceName = "RemotePC", BestIp = "127.0.0.1", TcpPort = remotePort };
        string srcFile = Path.Combine(_tempDir, "tx.txt");
        File.WriteAllText(srcFile, "hello transfer hold");

        var sendTask = service.SendPathsAsync(peer, new[] { srcFile }, null, CancellationToken.None);
        var offerArgs = await offerReady.Task;
        Assert.True(service.HasActiveTransfer);

        // Simulate hiding to tray mid-transfer: must NOT deactivate!
        service.SetUiOpen(false);
        await Task.Delay(350);
        Assert.True(service.IsActive);
        Assert.True(service.HasActiveTransfer);

        offerArgs.Complete(AirDropOfferDecision.Accept(recvDir));
        var res = await sendTask;
        Assert.True(res.Success, res.Error);
        Assert.False(service.HasActiveTransfer);

        lock (glowEvents)
        {
            Assert.Contains(true, glowEvents);
            Assert.False(glowEvents[glowEvents.Count - 1]);
        }

        // Now idle with UI closed -> auto-deactivates cleanly
        await Task.Delay(350);
        Assert.False(service.IsActive);
    }

    [Fact]
    public void EndpointFiltering_ExcludesVirtualTunAnd19818_AllowsWifiDirectAndRanksLan()
    {
        Assert.True(AirDropDiscoveryService.IsVirtualOrNonLanInterface("Mihomo", "Wintun Userspace Tunnel", NetworkInterfaceType.Ethernet));
        Assert.True(AirDropDiscoveryService.IsVirtualOrNonLanInterface("Clash", "Meta Tunnel", NetworkInterfaceType.Unknown));
        Assert.True(AirDropDiscoveryService.IsVirtualOrNonLanInterface("Meta", "Virtual Adapter", NetworkInterfaceType.Ethernet));
        Assert.True(AirDropDiscoveryService.IsVirtualOrNonLanInterface("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet));
        Assert.True(AirDropDiscoveryService.IsVirtualOrNonLanInterface("CorpVPN", "Secure Tunnel", NetworkInterfaceType.Tunnel));

        Assert.False(AirDropDiscoveryService.IsVirtualOrNonLanInterface("Local Area Connection* 10", "Microsoft Wi-Fi Direct Virtual Adapter", NetworkInterfaceType.Wireless80211));
        Assert.False(AirDropDiscoveryService.IsVirtualOrNonLanInterface("Ethernet", "Realtek PCIe GbE Family Controller", NetworkInterfaceType.Ethernet));
        Assert.False(AirDropDiscoveryService.IsVirtualOrNonLanInterface("WLAN", "Intel(R) Wi-Fi 6 AX201 160MHz", NetworkInterfaceType.Wireless80211));
        Assert.False(AirDropDiscoveryService.IsVirtualOrNonLanInterface("MetalLAN", "Custom Physical NIC", NetworkInterfaceType.Ethernet));

        Assert.True(AirDropDiscoveryService.IsNonLanIpv4(IPAddress.Parse("198.18.0.1")));
        Assert.True(AirDropDiscoveryService.IsNonLanIpv4(IPAddress.Parse("198.19.255.1")));
        Assert.True(AirDropDiscoveryService.IsNonLanIpv4(IPAddress.Parse("169.254.1.2")));
        Assert.True(AirDropDiscoveryService.IsNonLanIpv4(IPAddress.Parse("127.0.0.1")));
        Assert.False(AirDropDiscoveryService.IsNonLanIpv4(IPAddress.Parse("192.168.1.10")));
        Assert.False(AirDropDiscoveryService.IsNonLanIpv4(IPAddress.Parse("192.168.137.1")));
        Assert.False(AirDropDiscoveryService.IsNonLanIpv4(IPAddress.Parse("10.0.0.5")));

        int lanWithGateway = AirDropDiscoveryService.ScoreLocalEndpoint(IPAddress.Parse("192.168.1.10"), isWifi: true, isWifiDirect: false, hasGateway: true, speedMbps: 866);
        int wifiDirectNoGw = AirDropDiscoveryService.ScoreLocalEndpoint(IPAddress.Parse("192.168.137.1"), isWifi: true, isWifiDirect: true, hasGateway: false, speedMbps: 100);
        int secondaryNoGw = AirDropDiscoveryService.ScoreLocalEndpoint(IPAddress.Parse("172.20.0.5"), isWifi: false, isWifiDirect: false, hasGateway: false, speedMbps: 1000);
        Assert.True(lanWithGateway > wifiDirectNoGw);
        Assert.True(wifiDirectNoGw > secondaryNoGw);
    }

    [Fact]
    public void DeviceNameUpdate_UpdatesDiscoveryBeaconAndServerFallback()
    {
        using var repo = new SqliteClipRepository(Path.Combine(_tempDir, "svc_name.db"));
        repo.Initialize();
        var store = new AppSettingsStore(repo);
        using var service = new AirDropService(store);
        service.SetUiOpen(true);

        store.Update(s => s.AirDropDeviceName = "Studio-PC");
        Assert.Equal("Studio-PC", service.GetEffectiveDeviceName());

        using var disc = new AirDropDiscoveryService("inst1", "OldName", 46889, 0);
        disc.UpdateLocalIdentity("Studio-PC", "pixel-cat", 2, "");
        Assert.Equal("Studio-PC", disc.BuildBeacon().DeviceName);

        using var srv = new AirDropTransferServer("inst1", "OldName");
        srv.UpdateDeviceName("Studio-PC");
        srv.UpdateDeviceName("   ");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
