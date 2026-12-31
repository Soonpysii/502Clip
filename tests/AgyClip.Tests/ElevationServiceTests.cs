using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services.RemoteDesktop;
using Xunit;

namespace AgyClip.Tests;

public sealed class ElevationServiceTests
{
    [Fact]
    public void Win32DesktopElevation_ClassifyTokenProbeResult_TreatsAccessDeniedAsElevated()
    {
        Assert.True(Win32DesktopElevation.ClassifyTokenProbeResult(false, Win32DesktopElevation.ErrorAccessDenied, false, 0, 0));
        Assert.True(Win32DesktopElevation.ClassifyTokenProbeResult(true, 0, false, Win32DesktopElevation.ErrorAccessDenied, 0));
        Assert.True(Win32DesktopElevation.ClassifyTokenProbeResult(true, 0, true, 0, 1));
        Assert.False(Win32DesktopElevation.ClassifyTokenProbeResult(true, 0, true, 0, 0));
        Assert.False(Win32DesktopElevation.ClassifyTokenProbeResult(false, 87, false, 0, 0));
        Assert.False(Win32DesktopElevation.ClassifyTokenProbeResult(true, 0, false, 87, 0));
    }

    [Fact]
    public void ElevationHelperHost_IsAllowedClientPath_EnforcesExactCanonicalMatch()
    {
        Assert.True(ElevationHelperHost.IsAllowedClientPath(
            @"C:\Program Files\502Clip\502Clip.exe",
            @"c:\program files\502clip\sub\..\502Clip.exe"));
        Assert.False(ElevationHelperHost.IsAllowedClientPath(
            @"C:\Program Files\502Clip\502Clip.exe",
            @"C:\Temp\Evil\502Clip.exe"));
        Assert.False(ElevationHelperHost.IsAllowedClientPath(
            @"C:\Program Files\502Clip\502Clip.exe",
            string.Empty));
    }

    [Fact]
    public async Task ElevationHelperProtocol_AllCommands_RoundTripOverLoopbackPipe()
    {
        string pipeName = "502Clip_TestElev_" + Guid.NewGuid().ToString("N");
        using var cts = new CancellationTokenSource(5000);
        int injectMouseCalls = 0;
        int injectRelCalls = 0;
        int injectKeyCalls = 0;
        int injectBatchCalls = 0;
        var expectedFrame = Enumerable.Range(0, 16 * 4 * 8).Select(i => (byte)(i & 0xFF)).ToArray();

        using var serverReady = new ManualResetEventSlim(false);
        var serverTask = Task.Run(async () =>
        {
            using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            serverReady.Set();
            await server.WaitForConnectionAsync(cts.Token);

            ElevationHelperHost.ServeStream(server, (op, r, w) =>
            {
                switch (op)
                {
                    case ElevationOpCode.Ping:
                        w.Write(true); w.Write(false); w.Write(true);
                        return true;
                    case ElevationOpCode.InjectMouse:
                        _ = r.ReadInt32(); _ = r.ReadInt32(); _ = r.ReadUInt32(); _ = r.ReadUInt32();
                        Interlocked.Increment(ref injectMouseCalls);
                        w.Write(true);
                        return true;
                    case ElevationOpCode.InjectMouseRelative:
                        _ = r.ReadInt32(); _ = r.ReadInt32();
                        Interlocked.Increment(ref injectRelCalls);
                        w.Write(true); w.Write(true); w.Write(321); w.Write(654); w.Write(true);
                        return true;
                    case ElevationOpCode.InjectKey:
                        _ = r.ReadUInt16(); _ = r.ReadUInt16(); _ = r.ReadUInt32();
                        Interlocked.Increment(ref injectKeyCalls);
                        w.Write(true);
                        return true;
                    case ElevationOpCode.InjectInputBatch:
                        int n = r.ReadInt32();
                        for (int i = 0; i < n; i++) _ = ElevationHelperProtocol.ReadInputEntry(r);
                        Interlocked.Increment(ref injectBatchCalls);
                        w.Write(n == 2);
                        return true;
                    case ElevationOpCode.QueryCursorAndDesktop:
                        w.Write(true); w.Write(true); w.Write(100); w.Write(200); w.Write(true); w.Write(true);
                        return true;
                    case ElevationOpCode.CaptureDesktopFrame:
                        _ = r.ReadInt32(); _ = r.ReadInt32(); _ = r.ReadInt32(); _ = r.ReadInt32(); _ = r.ReadBoolean();
                        w.Write(true); w.Write(expectedFrame.Length); w.Write(expectedFrame);
                        return true;
                    case ElevationOpCode.Shutdown:
                        w.Write(true);
                        return false;
                    default:
                        w.Write(false);
                        return true;
                }
            }, cts.Token);
        }, cts.Token);

        Assert.True(serverReady.Wait(3000));
        using var client = new ElevationHelperClient(pipeName);
        Assert.True(client.IsAvailable);
        Assert.True(client.TryInjectMouse(1000, 2000, 0, 0x8001));
        Assert.True(client.TryInjectMouseRelative(-5, 12, out bool curOk, out int rx, out int ry, out bool isSec));
        Assert.True(curOk);
        Assert.Equal((321, 654), (rx, ry));
        Assert.True(isSec);
        Assert.True(client.TryInjectKey(0x41, 0x1E, 0));
        Assert.True(client.TryInjectInputBatch(new[]
        {
            new ElevationInputEntry(0, 0, 0, 0, 0, 0, 0x0004),
            new ElevationInputEntry(1, 0, 0, 0, 0x41, 0x1E, 0x0002)
        }));
        Assert.True(client.TryQueryCursorAndDesktop(out var state));
        Assert.Equal(new ElevationCursorState(true, 100, 200, true, true), state);

        var actualFrame = new byte[expectedFrame.Length];
        Assert.True(client.TryCaptureDesktopFrame(new RemoteDisplayInfo { Width = 16, Height = 8 }, actualFrame));
        Assert.Equal(expectedFrame, actualFrame);

        Assert.Equal(1, injectMouseCalls);
        Assert.Equal(1, injectRelCalls);
        Assert.Equal(1, injectKeyCalls);
        Assert.Equal(1, injectBatchCalls);

        client.Dispose();
        await serverTask;
    }

    [Fact]
    public async Task RemoteDesktopHostSession_SecureDesktop_HoldsLastFrameWithoutGdiFallback_AndRecoversGpu()
    {
        var (hostSession, clientSession, cleanup, injector, capturerStats) = CreateLoopbackSession(
            helperFrameCapturer: (_, _) => false);
        using var _ = cleanup;

        try
        {
            int frameCount = 0;
            bool sawSecureTopo = false;
            bool sawRecoveredTopo = false;
            clientSession.FrameUpdated += (_, _) => Interlocked.Increment(ref frameCount);
            clientSession.TopologyChanged += (_, t) =>
            {
                if (t.IsSecureDesktop) sawSecureTopo = true;
                else if (sawSecureTopo && !t.IsSecureDesktop) sawRecoveredTopo = true;
            };

            clientSession.Start();
            await WaitUntilAsync(() => Volatile.Read(ref frameCount) >= 1, 4000);
            int framesBeforeUac = Volatile.Read(ref frameCount);
            Assert.Equal(1, capturerStats.CreateCount);

            // Enter UAC Secure Desktop WITHOUT system service helper -> MUST NOT fall back to GDI black frames!
            injector.SecureDesktop = true;
            capturerStats.TriggerAccessLostOnce();
            await WaitUntilAsync(() => sawSecureTopo, 3000);
            await Task.Delay(350);

            int framesDuringUac = Volatile.Read(ref frameCount);
            Assert.Equal(framesBeforeUac, framesDuringUac);

            // Exit UAC -> MUST recreate hardware capturer cleanly (NOT trapped on GDI)!
            injector.SecureDesktop = false;
            await WaitUntilAsync(() => sawRecoveredTopo && capturerStats.CreateCount >= 2, 4000);
            Assert.False(hostSession.BuildInfo().IsSecureDesktop);
        }
        finally
        {
            hostSession.Dispose();
            clientSession.Dispose();
        }
    }

    [Fact]
    public async Task RemoteDesktopHostSession_SecureDesktop_WithHelper_StreamsUacFrames_AndRecoversGpu()
    {
        int helperFrames = 0;
        var (hostSession, clientSession, cleanup, injector, capturerStats) = CreateLoopbackSession(
            helperFrameCapturer: (d, buf) =>
            {
                Interlocked.Increment(ref helperFrames);
                for (int i = 0; i < d.Width * 4 * d.Height; i += 4)
                {
                    buf[i] = 30; buf[i + 1] = 160; buf[i + 2] = 240; buf[i + 3] = 255;
                }
                return true;
            });
        using var _ = cleanup;

        try
        {
            int frameCount = 0;
            bool sawSecureWithService = false;
            bool sawRecovered = false;
            clientSession.FrameUpdated += (_, _) => Interlocked.Increment(ref frameCount);
            clientSession.TopologyChanged += (_, t) =>
            {
                if (t.IsSecureDesktop && t.IsSystemServiceActive) sawSecureWithService = true;
                else if (sawSecureWithService && !t.IsSecureDesktop) sawRecovered = true;
            };

            injector.SystemElevationActive = true;
            clientSession.Start();
            await WaitUntilAsync(() => Volatile.Read(ref frameCount) >= 1, 4000);
            int beforeUac = Volatile.Read(ref frameCount);

            // Enter UAC with helper active -> streams live UAC frames from helper!
            injector.SecureDesktop = true;
            await WaitUntilAsync(() => sawSecureWithService && Volatile.Read(ref helperFrames) >= 2 && Volatile.Read(ref frameCount) > beforeUac, 4000);

            // Exit UAC -> switches right back to primary capturer factory!
            injector.SecureDesktop = false;
            await WaitUntilAsync(() => sawRecovered && capturerStats.CreateCount >= 2, 4000);
        }
        finally
        {
            hostSession.Dispose();
            clientSession.Dispose();
        }
    }

    [Fact]
    public void ElevationServiceInstaller_ParseExecutablePathFromImagePath_HandlesQuotedAndUnquoted()
    {
        Assert.Equal(
            @"C:\Program Files\502Clip\502Clip.exe",
            ElevationServiceInstaller.ParseExecutablePathFromImagePath("\"C:\\Program Files\\502Clip\\502Clip.exe\" --service"));
        Assert.Equal(
            @"C:\Program Files\502Clip\502Clip.exe",
            ElevationServiceInstaller.ParseExecutablePathFromImagePath("C:\\Program Files\\502Clip\\502Clip.exe --service"));
        Assert.Equal(
            @"D:\Tools\502Clip.exe",
            ElevationServiceInstaller.ParseExecutablePathFromImagePath(@"D:\Tools\502Clip.exe"));
        Assert.Null(ElevationServiceInstaller.ParseExecutablePathFromImagePath(null));
        Assert.Null(ElevationServiceInstaller.ParseExecutablePathFromImagePath("   "));
        Assert.Null(ElevationServiceInstaller.ParseExecutablePathFromImagePath("\"unterminated"));
    }

    [Fact]
    public void App_MigrateLegacyPerUserInstallDataIfNeeded_CopiesDbWithoutOverwritingExisting()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "502Clip_MigrateTest_" + Guid.NewGuid().ToString("N"));
        string legacyDir = Path.Combine(tempRoot, "legacy");
        string localDir = Path.Combine(tempRoot, "local");
        try
        {
            Directory.CreateDirectory(Path.Combine(legacyDir, "pets", "custom"));
            Directory.CreateDirectory(Path.Combine(legacyDir, "screenshot_cache"));
            Directory.CreateDirectory(Path.Combine(legacyDir, "ocr-engine"));
            File.WriteAllText(Path.Combine(legacyDir, "502clip.db"), "legacy-db");
            File.WriteAllText(Path.Combine(legacyDir, "502clip.db-wal"), "legacy-wal");
            File.WriteAllText(Path.Combine(legacyDir, "502clip.db-shm"), "legacy-shm");
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "{\"theme\":\"dark\"}");
            File.WriteAllText(Path.Combine(legacyDir, "translation_history.json"), "[\"hi\"]");
            File.WriteAllText(Path.Combine(legacyDir, "pets", "custom", "cat.502pet"), "pet-data");
            File.WriteAllText(Path.Combine(legacyDir, "screenshot_cache", "shot.png"), "shot-data");
            File.WriteAllText(Path.Combine(legacyDir, "ocr-engine", "model.bin"), "ocr-data");

            App.MigrateLegacyPerUserInstallDataIfNeeded(localDir, legacyDir);
            Assert.Equal("legacy-db", File.ReadAllText(Path.Combine(localDir, "502clip.db")));
            Assert.Equal("legacy-wal", File.ReadAllText(Path.Combine(localDir, "502clip.db-wal")));
            Assert.Equal("legacy-shm", File.ReadAllText(Path.Combine(localDir, "502clip.db-shm")));
            Assert.Equal("{\"theme\":\"dark\"}", File.ReadAllText(Path.Combine(localDir, "settings.json")));
            Assert.Equal("[\"hi\"]", File.ReadAllText(Path.Combine(localDir, "translation_history.json")));
            Assert.Equal("pet-data", File.ReadAllText(Path.Combine(localDir, "pets", "custom", "cat.502pet")));
            Assert.Equal("shot-data", File.ReadAllText(Path.Combine(localDir, "screenshot_cache", "shot.png")));
            Assert.Equal("ocr-data", File.ReadAllText(Path.Combine(localDir, "ocr-engine", "model.bin")));
            Assert.True(File.Exists(Path.Combine(legacyDir, "502clip.db")));

            // Existing target DB must never be overwritten (nor sibling files/folders)
            File.WriteAllText(Path.Combine(localDir, "502clip.db"), "new-db");
            File.WriteAllText(Path.Combine(localDir, "settings.json"), "{\"theme\":\"light\"}");
            File.WriteAllText(Path.Combine(legacyDir, "502clip.db"), "other-legacy-db");
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "{\"theme\":\"other\"}");
            File.WriteAllText(Path.Combine(legacyDir, "translation_history.json"), "[\"other\"]");
            File.WriteAllText(Path.Combine(legacyDir, "screenshot_cache", "shot.png"), "other-shot");
            File.WriteAllText(Path.Combine(legacyDir, "ocr-engine", "model.bin"), "other-ocr");
            App.MigrateLegacyPerUserInstallDataIfNeeded(localDir, legacyDir);
            Assert.Equal("new-db", File.ReadAllText(Path.Combine(localDir, "502clip.db")));
            Assert.Equal("{\"theme\":\"light\"}", File.ReadAllText(Path.Combine(localDir, "settings.json")));
            Assert.Equal("[\"hi\"]", File.ReadAllText(Path.Combine(localDir, "translation_history.json")));
            Assert.Equal("shot-data", File.ReadAllText(Path.Combine(localDir, "screenshot_cache", "shot.png")));
            Assert.Equal("ocr-data", File.ReadAllText(Path.Combine(localDir, "ocr-engine", "model.bin")));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ElevationHelperClient_InputAndCaptureChannels_AreDistinctAndCursorCompositeSafe()
    {
        Assert.NotSame(ElevationHelperClient.Shared, ElevationHelperClient.CaptureShared);
        // Bounds-safety guard: tiny or empty buffers must never throw
        Win32DesktopElevation.CompositeCursorOntoBgra(Array.Empty<byte>(), 0, 0, 0, 0);
        Win32DesktopElevation.CompositeCursorOntoBgra(new byte[16], 0, 0, 64, 64);
        var buf = new byte[32 * 4 * 32];
        Win32DesktopElevation.CompositeCursorOntoBgra(buf, 0, 0, 32, 32);
    }

    [Fact]
    public void App_ShouldForceLocalAppDataForBaseDir_ProtectsProgramFilesAndKeepsPortable()
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(pf))
            Assert.True(App.ShouldForceLocalAppDataForBaseDir(Path.Combine(pf, "502Clip")));
        if (!string.IsNullOrWhiteSpace(pf86))
            Assert.True(App.ShouldForceLocalAppDataForBaseDir(Path.Combine(pf86, "502Clip")));
        Assert.False(App.ShouldForceLocalAppDataForBaseDir(@"E:\Portable\502Clip"));
        Assert.False(App.ShouldForceLocalAppDataForBaseDir(@"C:\Users\Test\502Clip"));
        Assert.False(App.ShouldForceLocalAppDataForBaseDir(string.Empty));
    }

    [Fact]
    public void Win32DesktopElevation_TryPeekActiveInputDesktop_SucceedsSafely()
    {
        bool ok = Win32DesktopElevation.TryPeekActiveInputDesktop(out string? deskName, out _);
        if (ok)
            Assert.False(string.IsNullOrWhiteSpace(deskName));
    }

    [Fact]
    public async Task ElevationHelper_MultiInstancePipe_InputNeverBlocksBehindSlowCapture()
    {
        string pipeName = "502Clip_TestMulti_" + Guid.NewGuid().ToString("N");
        using var cts = new CancellationTokenSource(5000);
        using var captureEntered = new ManualResetEventSlim(false);
        using var releaseCapture = new ManualResetEventSlim(false);

        // Two concurrent server instances serving the same pipe name (mirroring ElevationHelperHost)
        Task StartServerInstance() => Task.Run(async () =>
        {
            using var server = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await server.WaitForConnectionAsync(cts.Token);
            ElevationHelperHost.ServeStream(server, (op, r, w) =>
            {
                if (op == ElevationOpCode.CaptureDesktopFrame)
                {
                    _ = r.ReadInt32(); _ = r.ReadInt32(); _ = r.ReadInt32(); _ = r.ReadInt32(); _ = r.ReadBoolean();
                    captureEntered.Set();
                    releaseCapture.Wait(cts.Token);
                    var frame = new byte[4 * 4 * 4];
                    w.Write(true); w.Write(frame.Length); w.Write(frame);
                    return true;
                }
                if (op == ElevationOpCode.InjectKey)
                {
                    _ = r.ReadUInt16(); _ = r.ReadUInt16(); _ = r.ReadUInt32();
                    w.Write(true);
                    return true;
                }
                w.Write(true);
                return true;
            }, cts.Token);
        }, cts.Token);

        var s1 = StartServerInstance();
        var s2 = StartServerInstance();
        await Task.Delay(50);

        using var captureClient = new ElevationHelperClient(pipeName);
        using var inputClient = new ElevationHelperClient(pipeName);
        Assert.True(captureClient.IsAvailable);
        Assert.True(inputClient.IsAvailable);

        var captureTask = Task.Run(() =>
            captureClient.TryCaptureDesktopFrame(new RemoteDisplayInfo { Width = 4, Height = 4 }, new byte[64]));
        Assert.True(captureEntered.Wait(2000));

        // While CaptureDesktopFrame is stalled on pipe #1, InjectKey on pipe #2 MUST complete immediately!
        var inputTask = Task.Run(() => inputClient.TryInjectKey(0x41, 0x1E, 0));
        Assert.Same(inputTask, await Task.WhenAny(inputTask, Task.Delay(1500)));
        Assert.True(await inputTask);

        releaseCapture.Set();
        Assert.True(await captureTask);

        captureClient.Dispose();
        inputClient.Dispose();
        await Task.WhenAll(s1, s2);
    }

    private sealed class CapturerStats
    {
        public int CreateCount;
        private int _triggerAccessLost;
        public void TriggerAccessLostOnce() => Interlocked.Exchange(ref _triggerAccessLost, 1);
        public bool ConsumeAccessLost() => Interlocked.Exchange(ref _triggerAccessLost, 0) == 1;
    }

    private sealed class StubElevationInjector : IRemoteInputInjector
    {
        public volatile bool SecureDesktop;
        public volatile bool SystemElevationActive;

        public void InjectMouseMove(RemoteDisplayInfo display, ushort normX, ushort normY) { }
        public void InjectMouseButton(RemoteDisplayInfo display, ushort normX, ushort normY, RemoteMouseButtonKind button, bool isDown) { }
        public void InjectMouseWheel(RemoteDisplayInfo display, ushort normX, ushort normY, short deltaY, short deltaX) { }
        public void InjectAbsolutePixelMove(int screenX, int screenY) { }
        public void InjectRelativeMouseMove(int dx, int dy) { }
        public bool TryGetCursorPosition(out int screenX, out int screenY) { screenX = 0; screenY = 0; return false; }
        public void InjectCurrentMouseButton(RemoteMouseButtonKind button, bool isDown) { }
        public void InjectCurrentMouseWheel(short deltaY, short deltaX) { }
        public void WakeCursorVisibility() { }
        public void InjectKey(ushort virtualKey, ushort scanCode, RemoteKeyFlags flags) { }
        public void InjectSpecialShortcut(RemoteSpecialShortcut shortcut) { }
        public void ReleaseAllInputs() { }
        public bool IsForegroundWindowElevated() => SecureDesktop;
        public bool IsCurrentProcessElevated() => false;
        public bool IsSecureDesktopActive() => SecureDesktop;
        public bool IsSystemElevationActive() => SystemElevationActive;
    }

    private sealed class StubHwCapturer : IRemoteScreenCapturer
    {
        private readonly CapturerStats _stats;
        private bool _sentFirst;

        public int Width { get; }
        public int Height { get; }
        public int Stride => Width * 4;
        public bool IsHardwareAccelerated => true;
        public bool SupportsSeparateCursor => false;

        public StubHwCapturer(int w, int h, CapturerStats stats)
        {
            Width = w;
            Height = h;
            _stats = stats;
        }

        public CaptureFrameStatus TryCaptureFrame(int timeoutMs, byte[] destinationBgra, List<Rectangle> dirtyRectsOut, out RemoteCapturedCursor? cursorUpdate)
        {
            dirtyRectsOut.Clear();
            cursorUpdate = null;
            if (_stats.ConsumeAccessLost())
                return CaptureFrameStatus.AccessLost;
            if (_sentFirst)
            {
                Thread.Sleep(Math.Max(5, timeoutMs));
                return CaptureFrameStatus.NoChange;
            }
            _sentFirst = true;
            for (int i = 0; i < destinationBgra.Length; i += 4)
            {
                destinationBgra[i] = 200; destinationBgra[i + 1] = 100; destinationBgra[i + 2] = 50; destinationBgra[i + 3] = 255;
            }
            dirtyRectsOut.Add(new Rectangle(0, 0, Width, Height));
            return CaptureFrameStatus.Updated;
        }

        public void Dispose() { }
    }

    private static (RemoteDesktopHostSession Host, RemoteDesktopClientSession Client, IDisposable Cleanup, StubElevationInjector Injector, CapturerStats Stats)
        CreateLoopbackSession(Func<RemoteDisplayInfo, byte[], bool> helperFrameCapturer)
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, Left = 0, Top = 0, Width = 128, Height = 128, IsPrimary = true }
        };

        var ctrlListener = new TcpListener(IPAddress.Loopback, 0);
        var mediaListener = new TcpListener(IPAddress.Loopback, 0);
        ctrlListener.Start();
        mediaListener.Start();
        int ctrlPort = ((IPEndPoint)ctrlListener.LocalEndpoint).Port;
        int mediaPort = ((IPEndPoint)mediaListener.LocalEndpoint).Port;

        var ctrlAccept = ctrlListener.AcceptSocketAsync();
        var mediaAccept = mediaListener.AcceptSocketAsync();

        var cCtrlSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var cMediaSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        cCtrlSock.Connect(IPAddress.Loopback, ctrlPort);
        cMediaSock.Connect(IPAddress.Loopback, mediaPort);

        var sCtrlSock = ctrlAccept.GetAwaiter().GetResult();
        var sMediaSock = mediaAccept.GetAwaiter().GetResult();
        ctrlListener.Stop();
        mediaListener.Stop();

        var secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var cn = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var sn = Enumerable.Range(17, 16).Select(i => (byte)i).ToArray();
        var ctrlKeys = RemoteSessionKeys.Derive(secret, cn, sn, "ctrl");
        var mediaKeys = RemoteSessionKeys.Derive(secret, cn, sn, "media");

        var sCtrlCh = new RemoteCryptoChannel(new NetworkStream(sCtrlSock, ownsSocket: false), ctrlKeys, isHost: true);
        var cCtrlCh = new RemoteCryptoChannel(new NetworkStream(cCtrlSock, ownsSocket: false), ctrlKeys, isHost: false);
        var sMediaCh = new RemoteCryptoChannel(new NetworkStream(sMediaSock, ownsSocket: false), mediaKeys, isHost: true);
        var cMediaCh = new RemoteCryptoChannel(new NetworkStream(cMediaSock, ownsSocket: false), mediaKeys, isHost: false);

        var stats = new CapturerStats();
        var injector = new StubElevationInjector();
        var host = new RemoteDesktopHostSession(
            "elev-test", "tok", "v1", "Viewer", "127.0.0.1",
            RemoteAccessPermission.Control, RemoteQualityPreset.CrispRgb, 0,
            sCtrlSock, sCtrlCh, mediaKeys, injector, displays,
            displayEnumerator: () => displays,
            capturerFactory: d => { Interlocked.Increment(ref stats.CreateCount); return new StubHwCapturer(d.Width, d.Height, stats); },
            helperFrameCapturer: helperFrameCapturer);
        Assert.True(host.AttachMediaChannel(sMediaSock, sMediaCh));
        _ = Task.Run(() => host.RunAsync(CancellationToken.None));

        var acceptPayload = new RemoteControlAcceptPayload
        {
            SessionId = "elev-test",
            HostDeviceId = "h1",
            HostName = "Host",
            GrantedPermission = RemoteAccessPermission.Control,
            InitialCodec = RemoteVideoCodecKind.DirtyTilesRgb,
            Topology = host.BuildTopologyPayload()
        };
        var peer = new AirDropPeerNode { InstanceId = "ih", DeviceId = "h1", DeviceName = "Host", BestIp = "127.0.0.1", TcpPort = ctrlPort };
        var client = new RemoteDesktopClientSession(
            "elev-test", peer, acceptPayload, cCtrlSock, cCtrlCh, cMediaSock, cMediaCh);

        var cleanup = new ActionDisposable(() => { });
        return (host, client, cleanup, injector, stats);
    }

    private sealed class ActionDisposable(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(25);
        }
        Assert.True(predicate(), $"Timed out after {timeoutMs}ms.");
    }
}
