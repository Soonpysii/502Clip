using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Storage;
using Xunit;

namespace AgyClip.Tests;

[Collection("LanLoopback")]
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

    [Fact]
    public void SpeedEstimator_ConstantThroughput_StaysSmoothWithoutWildOscillation()
    {
        var est = new AirDropSpeedEstimator();
        const double bytesPerSec = 20.0 * 1024 * 1024;
        var samples = new List<double>();
        for (int i = 1; i <= 16; i++)
        {
            double t = i * 0.25;
            long total = (long)(t * bytesPerSec);
            double s = est.Update(t, total);
            if (t >= 1.0) samples.Add(s);
        }

        Assert.NotEmpty(samples);
        foreach (var s in samples)
        {
            Assert.InRange(s, bytesPerSec * 0.90, bytesPerSec * 1.10);
        }
        Assert.InRange(est.PeakBytesPerSec, bytesPerSec * 0.95, bytesPerSec * 1.10);
    }

    [Fact]
    public void ComputeAutoStreams_CapsWifiAndScalesWired()
    {
        var small = new[] { new AirDropOfferFileEntry { Size = 1024 * 1024 } };
        var med = new[] { new AirDropOfferFileEntry { Size = 16L * 1024 * 1024 } };
        var large = new[] { new AirDropOfferFileEntry { Size = 128L * 1024 * 1024 } };
        var huge = new[] { new AirDropOfferFileEntry { Size = 600L * 1024 * 1024 } };

        Assert.Equal(1, AirDropTransferClient.ComputeAutoStreams(small, isWifi: false));
        Assert.Equal(1, AirDropTransferClient.ComputeAutoStreams(small, isWifi: true));
        Assert.Equal(2, AirDropTransferClient.ComputeAutoStreams(med, isWifi: false));
        Assert.Equal(4, AirDropTransferClient.ComputeAutoStreams(large, isWifi: false));
        Assert.Equal(6, AirDropTransferClient.ComputeAutoStreams(huge, isWifi: false));
        Assert.Equal(2, AirDropTransferClient.ComputeAutoStreams(large, isWifi: true));
        Assert.Equal(2, AirDropTransferClient.ComputeAutoStreams(huge, isWifi: true));
    }

    [Fact]
    public void QrCodeEncoder_GeneratesValidMatrixAcrossVersions()
    {
        // Version 1 (<=14 bytes -> 21x21)
        var v1 = QrCodeEncoder.Encode("hello");
        Assert.Equal(21, v1.GetLength(0));
        Assert.Equal(21, v1.GetLength(1));
        AssertFinderPatterns(v1);

        // Version 3-4 URL (~52 bytes -> 33x33)
        var v4 = QrCodeEncoder.Encode("http://192.168.3.23:46921/?t=0123456789abcdef123456");
        Assert.Equal(33, v4.GetLength(0));
        AssertFinderPatterns(v4);

        // Version 7 (120 bytes -> 45x45, includes version info blocks)
        var v7 = QrCodeEncoder.Encode(new string('A', 120));
        Assert.Equal(45, v7.GetLength(0));
        AssertFinderPatterns(v7);

        // Version 10 (213 bytes -> 57x57, 16-bit byte count indicator)
        var v10 = QrCodeEncoder.Encode(new string('Z', 213));
        Assert.Equal(57, v10.GetLength(0));
        AssertFinderPatterns(v10);

        Assert.Throws<ArgumentException>(() => QrCodeEncoder.Encode(new string('X', 214)));
    }

    private static void AssertFinderPatterns(bool[,] m)
    {
        int size = m.GetLength(0);
        // Dark module at (size - 8, 8)
        Assert.True(m[size - 8, 8]);
        // Center 3x3 of all three finder patterns must be dark
        foreach (var (r0, c0) in new[] { (0, 0), (0, size - 7), (size - 7, 0) })
        {
            Assert.True(m[r0, c0]);
            Assert.True(m[r0, c0 + 6]);
            Assert.True(m[r0 + 6, c0]);
            Assert.False(m[r0 + 1, c0 + 1]);
            Assert.True(m[r0 + 3, c0 + 3]);
        }
    }

    [Fact]
    public async Task WebDropService_HttpLoopback_Auth_Upload_Text_And_RangeDownload()
    {
        string saveDir = Path.Combine(_tempDir, "webdrop_recv");
        string shareDir = Path.Combine(_tempDir, "webdrop_share");
        Directory.CreateDirectory(saveDir);
        Directory.CreateDirectory(shareDir);

        string sharedFile = Path.Combine(shareDir, "样本文件.bin");
        byte[] sharedBytes = new byte[4096];
        new Random(123).NextBytes(sharedBytes);
        File.WriteAllBytes(sharedFile, sharedBytes);

        using var webDrop = new AirDropWebDropService();
        webDrop.UpdateConfig("TestPC", saveDir);
        int port = webDrop.Start();
        Assert.InRange(port, AirDropConstants.WebDropDefaultPort, AirDropConstants.WebDropMaxPort);
        string token = webDrop.Token;
        Assert.Equal(12, token.Length);

        string baseUrl = $"http://127.0.0.1:{port}";
        string? receivedFile = null;
        string? receivedText = null;
        var fileDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var textDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadProgress = new List<WebDropTransferProgress>();
        webDrop.TransferProgressChanged += p => { if (p.IsUploadFromPhone) lock (uploadProgress) uploadProgress.Add(p); };
        webDrop.FileReceived += (p, _) => { receivedFile = p; fileDone.TrySetResult(true); };
        webDrop.ClipboardTextReceived += t => { receivedText = t; textDone.TrySetResult(true); };

        webDrop.AddSharedFiles(new[] { sharedFile });
        webDrop.SetSharedClipboardText("共享剪贴板内容");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        // 1. Bad token -> 403 Forbidden
        var forbidden = await http.GetAsync($"{baseUrl}/?t=wrongtoken");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        // 2. GET / with valid token -> HTML page
        var pageResp = await http.GetAsync($"{baseUrl}/?t={token}");
        Assert.Equal(HttpStatusCode.OK, pageResp.StatusCode);
        string html = await pageResp.Content.ReadAsStringAsync();
        Assert.Contains("TestPC", html, StringComparison.Ordinal);
        Assert.Contains("id=\"banner\"", html, StringComparison.Ordinal);
        Assert.Contains("recvCard", html, StringComparison.Ordinal);

        // 3. POST /api/upload with Expect: 100-continue and 300 KB payload
        byte[] uploadPayload = new byte[300 * 1024];
        new Random(99).NextBytes(uploadPayload);
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/upload?t={token}&name=" + Uri.EscapeDataString("照片.bin")))
        {
            req.Headers.Add("X-502Clip-Token", token);
            req.Headers.ExpectContinue = true;
            req.Content = new ByteArrayContent(uploadPayload);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var upResp = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, upResp.StatusCode);
        }
        Assert.True(await fileDone.Task);
        Assert.NotNull(receivedFile);
        Assert.Equal(uploadPayload, File.ReadAllBytes(receivedFile!));

        // 4. POST /api/text UTF-8
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/text?t={token}"))
        {
            req.Headers.Add("X-502Clip-Token", token);
            req.Content = new StringContent("你好 502Clip 手机互传!", Encoding.UTF8, "text/plain");
            var txtResp = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, txtResp.StatusCode);
        }
        Assert.True(await textDone.Task);
        Assert.Equal("你好 502Clip 手机互传!", receivedText);

        // 5. GET /api/state
        string stateJson = await http.GetStringAsync($"{baseUrl}/api/state?t={token}");
        using var doc = JsonDocument.Parse(stateJson);
        Assert.Equal("共享剪贴板内容", doc.RootElement.GetProperty("clipboardText").GetString());
        var filesArr = doc.RootElement.GetProperty("files");
        Assert.Equal(1, filesArr.GetArrayLength());
        var fileEntry = filesArr[0];
        string fileId = fileEntry.GetProperty("id").GetString()!;
        Assert.True(fileEntry.GetProperty("addedAt").GetInt64() > 0);
        Assert.Equal(0, fileEntry.GetProperty("downloadedCount").GetInt32());
        Assert.Equal(0, fileEntry.GetProperty("lastDownloadedAt").GetInt64());

        var dlDone = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        webDrop.FileDownloaded += (_, sz) => dlDone.TrySetResult(sz);

        // 6. GET /api/download/{id} with Range: bytes=0-1023 -> 206 Partial Content (must NOT mark complete)
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/download/{fileId}?t={token}"))
        {
            req.Headers.Range = new RangeHeaderValue(0, 1023);
            var dlResp = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, dlResp.StatusCode);
            byte[] slice = await dlResp.Content.ReadAsByteArrayAsync();
            Assert.Equal(1024, slice.Length);
            Assert.Equal(sharedBytes.Take(1024).ToArray(), slice);
        }
        using (var midDoc = JsonDocument.Parse(await http.GetStringAsync($"{baseUrl}/api/state?t={token}")))
        {
            Assert.Equal(0, midDoc.RootElement.GetProperty("files")[0].GetProperty("downloadedCount").GetInt32());
        }

        // 7. Full GET /api/download/{id} -> 200 OK, fires FileDownloaded, updates downloadedCount & lastDownloadedAt
        using (var fullResp = await http.GetAsync($"{baseUrl}/api/download/{fileId}?t={token}"))
        {
            Assert.Equal(HttpStatusCode.OK, fullResp.StatusCode);
            byte[] fullBytes = await fullResp.Content.ReadAsByteArrayAsync();
            Assert.Equal(sharedBytes, fullBytes);
        }
        Assert.Equal(sharedBytes.Length, await dlDone.Task);
        using (var afterDoc = JsonDocument.Parse(await http.GetStringAsync($"{baseUrl}/api/state?t={token}")))
        {
            var afterFile = afterDoc.RootElement.GetProperty("files")[0];
            Assert.Equal(1, afterFile.GetProperty("downloadedCount").GetInt32());
            Assert.True(afterFile.GetProperty("lastDownloadedAt").GetInt64() > 0);
        }

        // 8. Progress events & received items list for PC PhoneQrCard
        lock (uploadProgress)
        {
            Assert.Contains(uploadProgress, p => p.IsCompleted && p.BytesTransferred == uploadPayload.Length);
        }
        var recvItems = webDrop.GetReceivedItems();
        Assert.Equal(2, recvItems.Count);
        Assert.Contains(recvItems, i => !i.IsText && i.FilePath == receivedFile && i.Size == uploadPayload.Length);
        Assert.Contains(recvItems, i => i.IsText && i.TextContent == "你好 502Clip 手机互传!");
    }

    [Fact]
    public void PhysicalLanRouting_ResolvesSameSubnetAndIgnoresTunAndPublicIps()
    {
        var locals = new List<AirDropEndpointInfo>
        {
            new() { Ip = "192.168.3.23", Mask = "255.255.255.0", SpeedMbps = 866, IsWifi = true, InterfaceIndex = 14 },
            new() { Ip = "10.20.0.5", Mask = "255.255.0.0", SpeedMbps = 1000, IsWifi = false, InterfaceIndex = 9 }
        };

        var sameSub = AirDropDiscoveryService.ResolvePhysicalOutboundEndpoint(IPAddress.Parse("192.168.3.88"), locals);
        Assert.NotNull(sameSub);
        Assert.Equal("192.168.3.23", sameSub!.Ip);
        Assert.Equal(14, sameSub.InterfaceIndex);

        var otherSub = AirDropDiscoveryService.ResolvePhysicalOutboundEndpoint(IPAddress.Parse("10.20.1.9"), locals);
        Assert.NotNull(otherSub);
        Assert.Equal("10.20.0.5", otherSub!.Ip);
        Assert.Equal(9, otherSub.InterfaceIndex);

        var crossRfc1918 = AirDropDiscoveryService.ResolvePhysicalOutboundEndpoint(IPAddress.Parse("192.168.137.1"), locals);
        Assert.NotNull(crossRfc1918);
        Assert.Equal("192.168.3.23", crossRfc1918!.Ip);

        Assert.Null(AirDropDiscoveryService.ResolvePhysicalOutboundEndpoint(IPAddress.Loopback, locals));
        Assert.Null(AirDropDiscoveryService.ResolvePhysicalOutboundEndpoint(IPAddress.Parse("198.18.0.1"), locals));
        Assert.Null(AirDropDiscoveryService.ResolvePhysicalOutboundEndpoint(IPAddress.Parse("8.8.8.8"), locals));

        Assert.Equal(14, AirDropDiscoveryService.ResolveInterfaceIndexForLocalIp(IPAddress.Parse("192.168.3.23"), locals));
        Assert.Equal(0, AirDropDiscoveryService.ResolveInterfaceIndexForLocalIp(IPAddress.Parse("198.18.0.1"), locals));
    }

    [Fact]
    public async Task Transfer_LoopbackClipboardItem_PreservesTitleTextAndCustomFormats()
    {
        using var server = new AirDropTransferServer("srv_clip", "ServerPC");
        AirDropTransferResult? received = null;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OfferReceived += args => args.Complete(AirDropOfferDecision.Accept(_tempDir));
        server.SessionCompleted += r =>
        {
            if (r.IsClipboard)
            {
                received = r;
                done.TrySetResult(true);
            }
        };
        int port = server.Start();

        var client = new AirDropTransferClient("cli_clip", "ClientPC");
        var peer = new AirDropPeerNode
        {
            InstanceId = "srv_clip",
            DeviceName = "ServerPC",
            BestIp = "127.0.0.1",
            TcpPort = port
        };

        byte[] fakePng = { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3, 4 };
        var payloads = new List<AirDropClipboardFormatPayload>
        {
            new()
            {
                FormatId = ClipboardFormatIds.UnicodeText,
                FormatName = ClipboardFormatIds.ResolveStandardName(ClipboardFormatIds.UnicodeText),
                IsCustom = false,
                RawData = ClipContentHelper.EncodeUnicodeClipboardBytes("Hello rich clip")
            },
            new()
            {
                FormatId = 49152,
                FormatName = "PNG",
                IsCustom = true,
                RawData = fakePng
            }
        };

        var sendRes = await client.SendClipboardItemAsync(peer, "MySnippet", "Hello rich clip", payloads, null, CancellationToken.None);
        Assert.True(sendRes.Success, sendRes.Error);
        Assert.True(await done.Task);
        Assert.NotNull(received);
        Assert.True(received!.IsClipboard);
        Assert.Equal("MySnippet", received.ClipboardTitle);
        Assert.Equal("Hello rich clip", received.ClipboardText);
        Assert.NotNull(received.ClipboardFormats);
        Assert.Equal(2, received.ClipboardFormats!.Count);
        var pngFmt = received.ClipboardFormats.Single(f => f.FormatName == "PNG");
        Assert.True(pngFmt.IsCustom);
        Assert.Equal(fakePng, pngFmt.RawData);
    }

    [Fact]
    public void ClipboardCoordinator_SaveReceivedClipboardFormats_PersistsEvenWhenAutoCaptureDisabled()
    {
        using var repo = new SqliteClipRepository(Path.Combine(_tempDir, "clip_save.db"));
        repo.Initialize();
        var store = new AppSettingsStore(repo);
        store.Update(s => s.AutoCaptureClipboard = false);
        var library = new ClipLibraryService(repo, store);
        using var tracker = new ForegroundTrackerService(library, store);
        var coordinator = new ClipboardCoordinatorService(library, tracker, store);

        ClipItem? capturedEventItem = null;
        coordinator.ItemCaptured += (_, item) => capturedEventItem = item;

        var payloads = new List<AirDropClipboardFormatPayload>
        {
            new()
            {
                FormatId = ClipboardFormatIds.UnicodeText,
                FormatName = ClipboardFormatIds.ResolveStandardName(ClipboardFormatIds.UnicodeText),
                IsCustom = false,
                RawData = ClipContentHelper.EncodeUnicodeClipboardBytes("Received from peer")
            },
            new()
            {
                FormatId = 49200,
                FormatName = "HTML Format",
                IsCustom = true,
                RawData = Encoding.UTF8.GetBytes("<b>Received from peer</b>")
            }
        };

        var saved = coordinator.SaveReceivedClipboardFormats(
            payloads,
            fallbackText: "Received from peer",
            title: "AirDrop Snippet",
            note: "AirDrop · From PeerPC",
            targetAppKey: AppProfile.GlobalKey,
            targetProfileKey: AppProfile.GlobalKey);

        Assert.NotNull(saved);
        Assert.NotNull(capturedEventItem);
        var items = library.QueryItems(ViewScopeMode.AllHistory, null);
        Assert.Single(items);
        Assert.Equal("AirDrop Snippet", items[0].Title);
        Assert.Equal("AirDrop · From PeerPC", items[0].Note);
        Assert.Equal("Received from peer", items[0].PlainText);
    }

    [Fact]
    public void PrepareClipboardFormatsForTransfer_DropsHDropAndRespectsSizeBudget()
    {
        var formats = new List<ClipFormatData>
        {
            new() { FormatId = ClipboardFormatIds.HDrop, FormatName = "CF_HDROP", IsCustom = false, RawData = new byte[64] },
            new() { FormatId = ClipboardFormatIds.Dib, FormatName = "CF_DIB", IsCustom = false, RawData = new byte[2048] },
            new() { FormatId = 49152, FormatName = "PNG", IsCustom = true, RawData = new byte[512] },
            new() { FormatId = ClipboardFormatIds.UnicodeText, FormatName = "CF_UNICODETEXT", IsCustom = false, RawData = new byte[32] }
        };

        var prepared = AirDropTransferClient.PrepareClipboardFormatsForTransfer(formats, maxTotalBytes: 1024);
        Assert.DoesNotContain(prepared, f => !f.IsCustom && f.FormatId == ClipboardFormatIds.HDrop);
        Assert.DoesNotContain(prepared, f => !f.IsCustom && f.FormatId == ClipboardFormatIds.Dib);
        Assert.Contains(prepared, f => !f.IsCustom && f.FormatId == ClipboardFormatIds.UnicodeText);
        Assert.Contains(prepared, f => f.IsCustom && f.FormatName == "PNG");
        Assert.Equal(2, prepared.Count);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
