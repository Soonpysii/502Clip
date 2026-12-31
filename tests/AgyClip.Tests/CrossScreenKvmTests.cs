using System.IO;
using System.Runtime.InteropServices;
using AgyClip.Models;
using AgyClip.Native.Kvm;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;
using AgyClip.Services.Kvm;
using AgyClip.Services.RemoteDesktop;
using AgyClip.Storage;
using Xunit;

namespace AgyClip.Tests;

[Collection("LanLoopback")]
public sealed class CrossScreenKvmTests : IDisposable
{
    private readonly string _tempDir;

    public CrossScreenKvmTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "AgyClipKvmTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void KvmInputHook_RawInputStructLayoutAndDeltaParsing_WorksOnX64()
    {
        Assert.Equal(24, Marshal.SizeOf<KvmInputHook.RAWINPUTHEADER>());
        Assert.Equal(24, Marshal.SizeOf<KvmInputHook.RAWMOUSE>());

        bool hasAbs = false;
        int lastX = 0, lastY = 0;

        // Injected mouse (hDevice == 0) must be ignored
        Assert.False(KvmInputHook.TryParseRawMouseDelta(IntPtr.Zero, 0, 12, -5, ref hasAbs, ref lastX, ref lastY, out _, out _));

        // Relative positive and negative hardware deltas
        var realDev = new IntPtr(1234);
        Assert.True(KvmInputHook.TryParseRawMouseDelta(realDev, 0, 15, -8, ref hasAbs, ref lastX, ref lastY, out int dx1, out int dy1));
        Assert.Equal(15, dx1);
        Assert.Equal(-8, dy1);
        Assert.True(KvmInputHook.TryParseRawMouseDelta(realDev, 0, -22, 4, ref hasAbs, ref lastX, ref lastY, out int dx2, out int dy2));
        Assert.Equal(-22, dx2);
        Assert.Equal(4, dy2);

        // Absolute mouse device fallback computes delta from prior sample
        Assert.False(KvmInputHook.TryParseRawMouseDelta(realDev, 1, 1000, 2000, ref hasAbs, ref lastX, ref lastY, out _, out _));
        Assert.True(KvmInputHook.TryParseRawMouseDelta(realDev, 1, 1120, 1950, ref hasAbs, ref lastX, ref lastY, out int adx, out int ady));
        Assert.Equal(120, adx);
        Assert.Equal(-50, ady);
    }

    [Fact]
    public void KvmWireProtocol_AllFrames_RoundTripExactly()
    {
        var enter = new KvmEnterMessage(KvmScreenEdge.Left, 0.375f, 42);
        Assert.Equal(enter, KvmWireProtocol.DecodeEnter(KvmWireProtocol.EncodeEnter(enter), 9));

        var leave = new KvmLeaveMessage(0.8125f, 42);
        Assert.Equal(leave, KvmWireProtocol.DecodeLeave(KvmWireProtocol.EncodeLeave(leave), 8));

        var delta = new KvmMouseDeltaMessage(-125, 340, 7);
        Assert.Equal(delta, KvmWireProtocol.DecodeMouseDelta(KvmWireProtocol.EncodeMouseDelta(delta), 8));

        var btn = new KvmMouseButtonMessage(RemoteMouseButtonKind.Right, true, 9);
        Assert.Equal(btn, KvmWireProtocol.DecodeMouseButton(KvmWireProtocol.EncodeMouseButton(btn), 6));

        var wheel = new KvmMouseWheelMessage(-120, 60, 11);
        Assert.Equal(wheel, KvmWireProtocol.DecodeMouseWheel(KvmWireProtocol.EncodeMouseWheel(wheel), 8));

        var cfg = new KvmEdgeConfigMessage(KvmScreenEdge.Bottom);
        Assert.Equal(cfg, KvmWireProtocol.DecodeEdgeConfig(KvmWireProtocol.EncodeEdgeConfig(cfg), 1));
    }

    [Fact]
    public void KvmEdgeCrossingEngine_RequiresOutwardPhysicalDelta_AndRespectsHysteresisAndCooldown()
    {
        var dual = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, Left = -1536, Top = 0, Width = 1536, Height = 864, IsPrimary = false },
            new() { Index = 1, Left = 0, Top = 0, Width = 1920, Height = 1080, IsPrimary = true }
        };
        var engine = new KvmEdgeCrossingEngine();

        // Motionless cursor sitting at outer left edge (rawDx=0, rawDy=0) MUST NEVER trigger!
        for (int i = 0; i < 20; i++)
            Assert.False(engine.EvaluateLocalEdgePush(-1536, 432, 0, 0, KvmScreenEdge.Left, dual, 100 + i * 40, out _));

        // Moving inward away from bezel MUST NEVER trigger!
        Assert.False(engine.EvaluateLocalEdgePush(-1536, 432, 10, 0, KvmScreenEdge.Left, dual, 1000, out _));

        // Moving along internal border between DISPLAY2 (right=0) and DISPLAY1 (left=0) MUST NOT cross
        for (int i = 0; i < 10; i++)
            Assert.False(engine.EvaluateLocalEdgePush(0, 400, -15, 0, KvmScreenEdge.Left, dual, 1200 + i * 20, out _));

        // Pushing into top corner deadzone MUST NOT cross
        for (int i = 0; i < 10; i++)
            Assert.False(engine.EvaluateLocalEdgePush(-1536, 5, -25, 0, KvmScreenEdge.Left, dual, 1600 + i * 20, out _));

        // Real outward left push (rawDx < 0) at outer left edge triggers crossing cleanly
        Assert.False(engine.EvaluateLocalEdgePush(-1536, 432, -8, 0, KvmScreenEdge.Left, dual, 2000, out _));
        Assert.True(engine.EvaluateLocalEdgePush(-1536, 432, -12, 0, KvmScreenEdge.Left, dual, 2020, out float ratio));
        Assert.InRange(ratio, 0.48f, 0.52f);

        // Landing point on peer's Right edge preserves ratio and nudges 16px inward
        var (lx, ly) = KvmEdgeCrossingEngine.ComputeEntryLandingPoint(dual, KvmScreenEdge.Right, ratio);
        Assert.Equal(1919 - KvmEdgeCrossingEngine.EntryInwardNudgePx, lx);
        Assert.InRange(ly, 535, 545);

        // Dwell push (>= 90ms with >= 2 real outward moves) also triggers
        Assert.False(engine.EvaluateLocalEdgePush(-1536, 432, -3, 0, KvmScreenEdge.Left, dual, 3000, out _));
        Assert.True(engine.EvaluateLocalEdgePush(-1536, 432, -3, 0, KvmScreenEdge.Left, dual, 3100, out _));

        // Return cooldown prevents immediate ping-pong bounce for 250ms
        var (rx, ry) = engine.ComputeReturnLandingPoint(dual, KvmScreenEdge.Left, 0.5f, nowMs: 4000);
        Assert.Equal(-1536 + KvmEdgeCrossingEngine.ReturnInwardNudgePx, rx);
        Assert.InRange(ry, 428, 436);
        Assert.False(engine.EvaluateLocalEdgePush(-1536, 432, -30, 0, KvmScreenEdge.Left, dual, 4100, out _));
        Assert.True(engine.EvaluateLocalEdgePush(-1536, 432, -30, 0, KvmScreenEdge.Left, dual, 4300, out _));
    }

    [Fact]
    public void KvmEdgeCrossingEngine_RemoteMoveClampsAcrossMonitorsAndTriggersReturn()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, Left = 0, Top = 0, Width = 1920, Height = 1080, IsPrimary = true }
        };
        var engine = new KvmEdgeCrossingEngine();
        engine.ResetRemotePush(nowMs: 1000);

        // Inside grace period -> clamps at X=0, does not bounce back
        engine.EvaluateRemoteMoveAndReturn(16, 540, -30, 0, KvmScreenEdge.Left, displays, 1050,
            out double cx1, out double cy1, out bool ret1, out _);
        Assert.Equal(0, cx1);
        Assert.Equal(540, cy1);
        Assert.False(ret1);

        // Zero delta while sitting at X=0 -> MUST NOT trigger return
        engine.EvaluateRemoteMoveAndReturn(0, 540, 0, 0, KvmScreenEdge.Left, displays, 1400,
            out _, out _, out bool retZero, out _);
        Assert.False(retZero);

        // After grace period -> pushing left past edge triggers return with matching ratio
        engine.EvaluateRemoteMoveAndReturn(16, 540, -40, 0, KvmScreenEdge.Left, displays, 1450,
            out _, out _, out bool ret2, out float exitRatio);
        Assert.True(ret2);
        Assert.InRange(exitRatio, 0.48f, 0.52f);
    }

    [Fact]
    public async Task Loopback_CrossScreenKvm_AsymmetricMasterSecondary_WakeCursor_DisconnectSemantics()
    {
        using var repoA = new SqliteClipRepository(Path.Combine(_tempDir, "kvma.db"));
        using var repoB = new SqliteClipRepository(Path.Combine(_tempDir, "kvmb.db"));
        repoA.Initialize();
        repoB.Initialize();

        var setA = new AppSettingsStore(repoA);
        var setB = new AppSettingsStore(repoB);
        setA.Update(s => { s.AirDropDeviceId = "dev-kvm-a"; s.AirDropDeviceName = "PC-A"; });
        setB.Update(s => { s.AirDropDeviceId = "dev-kvm-b"; s.AirDropDeviceName = "PC-B"; });

        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, Left = 0, Top = 0, Width = 1920, Height = 1080, IsPrimary = true }
        };
        var fakeInjA = new FakeKvmInjector();
        var fakeInjB = new FakeKvmInjector();

        using var airA = new AirDropService(setA);
        using var airB = new AirDropService(setB);
        using var remA = new RemoteDesktopService(setA, airA, () => fakeInjA, () => displays);
        using var remB = new RemoteDesktopService(setB, airB, () => fakeInjB, () => displays);
        using var kvmA = new CrossScreenKvmService(setA, airA, remA, () => fakeInjA, () => displays, enableInputHooks: false);
        using var kvmB = new CrossScreenKvmService(setB, airB, remB, () => fakeInjB, () => displays, enableInputHooks: false);

        airA.Activate();
        airB.Activate();

        // First-time auth auto-granted by PC-B
        kvmB.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

        var peerB = new AirDropPeerNode { InstanceId = "ib", DeviceId = "dev-kvm-b", DeviceName = "PC-B", BestIp = "127.0.0.1", TcpPort = airB.ListeningPort };
        var connRes = await kvmA.ConnectToPeerAsync(peerB, KvmScreenEdge.Right, CancellationToken.None);
        Assert.True(connRes.Success, connRes.ErrorCode + " " + connRes.ErrorMessage);

        await WaitUntilAsync(() => kvmA.State == KvmConnectionState.ConnectedIdle && kvmB.State == KvmConnectionState.ConnectedIdle, 3000);

        // Strict asymmetric roles: PC-A is Master (KvmEnabled=true), PC-B is Secondary (KvmEnabled=false!)
        Assert.Equal(KvmRole.Master, kvmA.Role);
        Assert.Equal(KvmRole.Secondary, kvmB.Role);
        Assert.True(setA.Current.KvmEnabled);
        Assert.False(setB.Current.KvmEnabled);
        Assert.Equal(KvmScreenEdge.Left, kvmB.PeerEdge);

        // Secondary CANNOT hijack Master
        Assert.False(kvmB.TryTriggerEdgeCrossingForTest(0.5f));

        // Live edge switch propagates from Master to Secondary
        kvmA.SetPeerEdge(KvmScreenEdge.Bottom);
        await WaitUntilAsync(() => kvmB.PeerEdge == KvmScreenEdge.Top, 2000);
        kvmA.SetPeerEdge(KvmScreenEdge.Right);
        await WaitUntilAsync(() => kvmB.PeerEdge == KvmScreenEdge.Left, 2000);

        // Slide PC-A -> PC-B via physical outward delta simulation
        kvmA.SimulateLocalMouseDeltaForTest(1919, 540, 25, 0);
        await WaitUntilAsync(() => kvmB.State == KvmConnectionState.ControlledByPeer, 2000);
        Assert.Equal(1, fakeInjB.WakeCount);
        Assert.True(fakeInjB.Moves.Count >= 1);
        Assert.Equal(KvmEdgeCrossingEngine.EntryInwardNudgePx, fakeInjB.Moves[0].X);

        // Forward relative delta, click, wheel, key
        kvmA.SendMouseDeltaForTest(40, 20);
        kvmA.SendMouseButtonForTest(RemoteMouseButtonKind.Left, true);
        kvmA.SendMouseButtonForTest(RemoteMouseButtonKind.Left, false);
        kvmA.SendMouseWheelForTest(-120, 0);
        kvmA.SendKeyForTest(0x41, 0x1E, RemoteKeyFlags.None);
        kvmA.SendKeyForTest(0x41, 0x1E, RemoteKeyFlags.KeyUp);
        await WaitUntilAsync(() => fakeInjB.Buttons.Count >= 2 && fakeInjB.Wheels.Count >= 1 && fakeInjB.Keys.Count >= 2, 2000);

        // Clipboard sync PC-A -> PC-B
        RemoteClipboardPayload? recvClip = null;
        kvmB.ClipboardReceived += (_, p) => recvClip = p;
        kvmA.SendClipboard(new RemoteClipboardPayload { OriginNonce = "t1", PlainText = "kvm-hello" });
        await WaitUntilAsync(() => recvClip is not null, 2000);
        Assert.Equal("kvm-hello", recvClip!.PlainText);

        // Emergency escape returns PC-A to ConnectedIdle and releases all inputs on PC-B
        int releasesBefore = fakeInjB.ReleaseCount;
        kvmA.TriggerEmergencyEscapeForTest();
        await WaitUntilAsync(() =>
            kvmA.State == KvmConnectionState.ConnectedIdle &&
            kvmB.State == KvmConnectionState.ConnectedIdle &&
            fakeInjB.ReleaseCount > releasesBefore, 2000);

        // Slide again & test edge return from PC-B back across Left edge
        Assert.True(kvmA.TryTriggerEdgeCrossingForTest(0.5f));
        await WaitUntilAsync(() => kvmB.State == KvmConnectionState.ControlledByPeer, 2000);
        await Task.Delay(320); // past 250ms remote grace period
        kvmA.SendMouseDeltaForTest(-50, 0);
        await WaitUntilAsync(() =>
            kvmA.State == KvmConnectionState.ConnectedIdle &&
            kvmB.State == KvmConnectionState.ConnectedIdle, 2000);

        // Secondary explicitly ending session clears Master's KvmEnabled so it does NOT auto-reconnect
        kvmB.Disconnect(disableAutoReconnect: false);
        await WaitUntilAsync(() => !kvmA.IsConnected && !kvmB.IsConnected, 2000);
        Assert.False(setA.Current.KvmEnabled);
        Assert.False(setB.Current.KvmEnabled);
        Assert.Equal(KvmRole.None, kvmA.Role);
        Assert.Equal(KvmRole.None, kvmB.Role);

        // Rejected connect from Master also clears KvmEnabled back to false
        using var repoC = new SqliteClipRepository(Path.Combine(_tempDir, "kvmc.db"));
        repoC.Initialize();
        var setC = new AppSettingsStore(repoC);
        setC.Update(s => { s.AirDropDeviceId = "dev-kvm-c"; s.AirDropDeviceName = "PC-C"; });
        using var airC = new AirDropService(setC);
        using var remC = new RemoteDesktopService(setC, airC, () => new FakeKvmInjector(), () => displays);
        using var kvmC = new CrossScreenKvmService(setC, airC, remC, () => new FakeKvmInjector(), () => displays, enableInputHooks: false);
        airC.Activate();
        kvmC.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Deny("Rejected"));
        var peerC = new AirDropPeerNode { InstanceId = "ic", DeviceId = "dev-kvm-c", DeviceName = "PC-C", BestIp = "127.0.0.1", TcpPort = airC.ListeningPort };
        var rejRes = await kvmA.ConnectToPeerAsync(peerC, KvmScreenEdge.Right, CancellationToken.None);
        Assert.False(rejRes.Success);
        Assert.False(setA.Current.KvmEnabled);
        Assert.Equal(KvmRole.None, kvmA.Role);
    }

    [Fact]
    public async Task Loopback_CrossScreenKvm_Preemption_MasterCursorRestore_AndDedicatedAuthRevoke()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, Left = 0, Top = 0, Width = 1920, Height = 1080, IsPrimary = true }
        };

        using var repoA = new SqliteClipRepository(Path.Combine(_tempDir, "p_a.db"));
        using var repoB = new SqliteClipRepository(Path.Combine(_tempDir, "p_b.db"));
        using var repoC = new SqliteClipRepository(Path.Combine(_tempDir, "p_c.db"));
        repoA.Initialize();
        repoB.Initialize();
        repoC.Initialize();

        var setA = new AppSettingsStore(repoA);
        var setB = new AppSettingsStore(repoB);
        var setC = new AppSettingsStore(repoC);
        setA.Update(s => { s.AirDropDeviceId = "dev-a"; s.AirDropDeviceName = "PC-A"; });
        setB.Update(s => { s.AirDropDeviceId = "dev-b"; s.AirDropDeviceName = "PC-B"; });
        setC.Update(s => { s.AirDropDeviceId = "dev-c"; s.AirDropDeviceName = "PC-C"; });

        var injA = new FakeKvmInjector();
        var injB = new FakeKvmInjector();
        var injC = new FakeKvmInjector();

        using var airA = new AirDropService(setA);
        using var airB = new AirDropService(setB);
        using var airC = new AirDropService(setC);
        using var remA = new RemoteDesktopService(setA, airA, () => injA, () => displays);
        using var remB = new RemoteDesktopService(setB, airB, () => injB, () => displays);
        using var remC = new RemoteDesktopService(setC, airC, () => injC, () => displays);
        using var kvmA = new CrossScreenKvmService(setA, airA, remA, () => injA, () => displays, enableInputHooks: false);
        using var kvmB = new CrossScreenKvmService(setB, airB, remB, () => injB, () => displays, enableInputHooks: false);
        using var kvmC = new CrossScreenKvmService(setC, airC, remC, () => injC, () => displays, enableInputHooks: false);

        airA.Activate();
        airB.Activate();
        airC.Activate();

        // Issue #3: RemoteDesktop authorization alone MUST NOT bypass KVM first-time authorization!
        remB.AuthorizeDevice("dev-a", "PC-A", RemoteAccessPermission.Control);
        Assert.False(kvmB.IsDeviceAuthorized("dev-a"));

        int authPromptCountB = 0;
        kvmB.IncomingAuthPromptRequired += (_, e) =>
        {
            Interlocked.Increment(ref authPromptCountB);
            e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));
        };
        kvmC.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

        // Issue #1: PC-B is Master controlling PC-C first.
        var peerC = new AirDropPeerNode { InstanceId = "ic", DeviceId = "dev-c", DeviceName = "PC-C", BestIp = "127.0.0.1", TcpPort = airC.ListeningPort };
        Assert.True((await kvmB.ConnectToPeerAsync(peerC, KvmScreenEdge.Right, CancellationToken.None)).Success);
        await WaitUntilAsync(() => kvmB.Role == KvmRole.Master && kvmC.Role == KvmRole.Secondary, 2000);
        Assert.True(setB.Current.KvmEnabled);

        // PC-A connects to PC-B -> PC-B prompts (Issue #3), cancels outgoing PC-B -> PC-C (Issue #1), becomes Secondary to PC-A.
        var peerB = new AirDropPeerNode { InstanceId = "ib", DeviceId = "dev-b", DeviceName = "PC-B", BestIp = "127.0.0.1", TcpPort = airB.ListeningPort };
        Assert.True((await kvmA.ConnectToPeerAsync(peerB, KvmScreenEdge.Right, CancellationToken.None)).Success);
        await WaitUntilAsync(() =>
            kvmA.Role == KvmRole.Master &&
            kvmB.Role == KvmRole.Secondary &&
            !kvmC.IsConnected, 2500);
        Assert.Equal(1, authPromptCountB);
        Assert.True(kvmB.IsDeviceAuthorized("dev-a"));
        Assert.False(setB.Current.KvmEnabled);

        // Issue #2: While PC-A is actively ControllingPeer on PC-B, PC-B clicks disconnect -> PC-A cursor returns to primary center!
        string? discPeerName = null;
        kvmA.PeerDisconnectedWhileControlling += (_, name) => discPeerName = name;
        Assert.True(kvmA.TryTriggerEdgeCrossingForTest(0.5f));
        await WaitUntilAsync(() => kvmA.State == KvmConnectionState.ControllingPeer && kvmB.State == KvmConnectionState.ControlledByPeer, 2000);

        kvmB.Disconnect(disableAutoReconnect: false);
        await WaitUntilAsync(() => !kvmA.IsConnected && !kvmB.IsConnected && discPeerName is not null, 2500);
        Assert.Equal("PC-B", discPeerName);
        Assert.False(setA.Current.KvmEnabled);
        Assert.Equal(KvmRole.None, kvmA.Role);
        Assert.Contains(injA.Moves, m => m.X == 960 && m.Y == 540);
        Assert.True(injA.WakeCount >= 1);

        // Second connection succeeds with 0 new prompts because PC-A is authorized in KvmAuthorizedDevices.
        Assert.True((await kvmA.ConnectToPeerAsync(peerB, KvmScreenEdge.Right, CancellationToken.None)).Success);
        await WaitUntilAsync(() => kvmA.Role == KvmRole.Master && kvmB.Role == KvmRole.Secondary, 2000);
        Assert.Equal(1, authPromptCountB);

        // Revoking authorization immediately disconnects Secondary, clears Master KvmEnabled, and requires prompting next time!
        Assert.True(kvmB.RevokeDevice("dev-a"));
        await WaitUntilAsync(() => !kvmA.IsConnected && !kvmB.IsConnected, 2500);
        Assert.False(kvmB.IsDeviceAuthorized("dev-a"));
        Assert.False(setA.Current.KvmEnabled);

        Assert.True((await kvmA.ConnectToPeerAsync(peerB, KvmScreenEdge.Right, CancellationToken.None)).Success);
        await WaitUntilAsync(() => kvmA.Role == KvmRole.Master && kvmB.Role == KvmRole.Secondary, 2000);
        Assert.Equal(2, authPromptCountB);
    }

    [Fact]
    public void KvmEdgeCrossingEngine_TangentialJitterDoesNotResetPush_AndFastFlickCrossesCleanly()
    {
        var dual = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, Left = -1536, Top = 0, Width = 1536, Height = 864, IsPrimary = false },
            new() { Index = 1, Left = 0, Top = 0, Width = 1920, Height = 1080, IsPrimary = true }
        };
        var engine = new KvmEdgeCrossingEngine();

        // Master push with interleaved vertical jitter (0, ±1) survives and crosses
        Assert.False(engine.EvaluateLocalEdgePush(1919, 540, 8, 0, KvmScreenEdge.Right, dual, 1000, out _));
        Assert.False(engine.EvaluateLocalEdgePush(1919, 541, 0, 1, KvmScreenEdge.Right, dual, 1010, out _));
        Assert.False(engine.EvaluateLocalEdgePush(1919, 540, 0, -1, KvmScreenEdge.Right, dual, 1020, out _));
        Assert.True(engine.EvaluateLocalEdgePush(1919, 540, 12, 0, KvmScreenEdge.Right, dual, 1030, out _));

        // Motionless (0, 0) at edge never crosses even after many frames
        for (int i = 0; i < 15; i++)
            Assert.False(engine.EvaluateLocalEdgePush(1919, 540, 0, 0, KvmScreenEdge.Right, dual, 2000 + i * 20, out _));

        // Inward pull immediately resets accumulated outward push
        Assert.False(engine.EvaluateLocalEdgePush(1919, 540, 10, 0, KvmScreenEdge.Right, dual, 3000, out _));
        Assert.False(engine.EvaluateLocalEdgePush(1919, 540, -1, 0, KvmScreenEdge.Right, dual, 3010, out _));
        Assert.False(engine.EvaluateLocalEdgePush(1919, 540, 10, 0, KvmScreenEdge.Right, dual, 3020, out _));

        // Fast flick from 9px inside outer edge (rawDx = +30 -> effective outward = 21 >= 18) crosses immediately
        Assert.True(engine.EvaluateLocalEdgePush(1910, 540, 30, 0, KvmScreenEdge.Right, dual, 4000, out _));

        // Fast flick from 9px inside an internal monitor seam (DISPLAY1 left=0 adjacent to DISPLAY2 right=0) MUST NOT cross
        Assert.False(engine.EvaluateLocalEdgePush(9, 400, -30, 0, KvmScreenEdge.Left, dual, 4500, out _));

        // Secondary return push with interleaved tangential jitter survives and returns
        var single = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, Left = 0, Top = 0, Width = 1920, Height = 1080, IsPrimary = true }
        };
        engine.ResetRemotePush(nowMs: 5000);
        engine.EvaluateRemoteMoveAndReturn(0, 540, -8, 0, KvmScreenEdge.Left, single, 5300, out _, out _, out bool r1, out _);
        Assert.False(r1);
        engine.EvaluateRemoteMoveAndReturn(0, 540, 0, 1, KvmScreenEdge.Left, single, 5310, out _, out _, out bool r2, out _);
        Assert.False(r2);
        engine.EvaluateRemoteMoveAndReturn(0, 541, 0, -1, KvmScreenEdge.Left, single, 5320, out _, out _, out bool r3, out _);
        Assert.False(r3);
        engine.EvaluateRemoteMoveAndReturn(0, 540, -12, 0, KvmScreenEdge.Left, single, 5330, out _, out _, out bool r4, out _);
        Assert.True(r4);

        // Pulling inward resets remote return push
        engine.ResetRemotePush(nowMs: 6000);
        engine.EvaluateRemoteMoveAndReturn(0, 540, -10, 0, KvmScreenEdge.Left, single, 6300, out _, out _, out bool rr1, out _);
        Assert.False(rr1);
        engine.EvaluateRemoteMoveAndReturn(0, 540, 2, 0, KvmScreenEdge.Left, single, 6310, out _, out _, out bool rr2, out _);
        Assert.False(rr2);
        engine.EvaluateRemoteMoveAndReturn(0, 540, -10, 0, KvmScreenEdge.Left, single, 6320, out _, out _, out bool rr3, out _);
        Assert.False(rr3);
    }

    [Fact]
    public async Task Loopback_CrossScreenKvm_ClipboardDoesNotStarveMouseDeltaOrReturn()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, Left = 0, Top = 0, Width = 1920, Height = 1080, IsPrimary = true }
        };

        using var repoA = new SqliteClipRepository(Path.Combine(_tempDir, "starve_a.db"));
        using var repoB = new SqliteClipRepository(Path.Combine(_tempDir, "starve_b.db"));
        repoA.Initialize();
        repoB.Initialize();

        var setA = new AppSettingsStore(repoA);
        var setB = new AppSettingsStore(repoB);
        setA.Update(s => { s.AirDropDeviceId = "dev-st-a"; s.AirDropDeviceName = "PC-A"; });
        setB.Update(s => { s.AirDropDeviceId = "dev-st-b"; s.AirDropDeviceName = "PC-B"; });

        var injA = new FakeKvmInjector();
        var injB = new FakeKvmInjector();
        using var airA = new AirDropService(setA);
        using var airB = new AirDropService(setB);
        using var remA = new RemoteDesktopService(setA, airA, () => injA, () => displays);
        using var remB = new RemoteDesktopService(setB, airB, () => injB, () => displays);
        using var kvmA = new CrossScreenKvmService(setA, airA, remA, () => injA, () => displays, enableInputHooks: false);
        using var kvmB = new CrossScreenKvmService(setB, airB, remB, () => injB, () => displays, enableInputHooks: false);

        airA.Activate();
        airB.Activate();
        kvmB.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

        var peerB = new AirDropPeerNode { InstanceId = "ib", DeviceId = "dev-st-b", DeviceName = "PC-B", BestIp = "127.0.0.1", TcpPort = airB.ListeningPort };
        Assert.True((await kvmA.ConnectToPeerAsync(peerB, KvmScreenEdge.Right, CancellationToken.None)).Success);
        await WaitUntilAsync(() => kvmA.State == KvmConnectionState.ConnectedIdle && kvmB.State == KvmConnectionState.ConnectedIdle, 2500);

        int receivedClips = 0;
        kvmB.ClipboardReceived += (_, _) => Interlocked.Increment(ref receivedClips);

        string tempFile = Path.Combine(_tempDir, "clip-payload.bin");
        File.WriteAllBytes(tempFile, new byte[512 * 1024]);
        int filesReceived = 0;
        kvmB.ClipboardFilesReceived += (_, _) => Interlocked.Increment(ref filesReceived);

        Assert.True(kvmA.TryTriggerEdgeCrossingForTest(0.5f));
        await WaitUntilAsync(() => kvmB.State == KvmConnectionState.ControlledByPeer, 2000);
        await Task.Delay(320); // past remote grace period

        // Flood LowQueue with large clipboard text payloads + a 512 KB file batch
        string bigText = new('X', 256 * 1024);
        for (int i = 0; i < 6; i++)
            kvmA.SendClipboard(new RemoteClipboardPayload { OriginNonce = $"n{i}", PlainText = bigText });
        kvmA.SendClipboardFiles(new[] { tempFile });

        // Immediately send mouse movement and then return edge push
        int relMovesBefore = injB.RelativeMoves.Count;
        int absMovesBefore = injB.Moves.Count;
        kvmA.SendMouseDeltaForTest(30, 10);
        await WaitUntilAsync(() => injB.RelativeMoves.Count > relMovesBefore, 1500);
        Assert.Equal(absMovesBefore, injB.Moves.Count);

        kvmA.SendMouseDeltaForTest(-80, 0);
        await WaitUntilAsync(() =>
            kvmA.State == KvmConnectionState.ConnectedIdle &&
            kvmB.State == KvmConnectionState.ConnectedIdle, 1500);

        // LowQueue clipboard payloads and file batch still arrive completely afterwards
        await WaitUntilAsync(() => Volatile.Read(ref receivedClips) == 6 && Volatile.Read(ref filesReceived) == 1, 5000);
    }

    [Fact]
    public async Task Loopback_CrossScreenKvm_UsesNativeRelativeMove_AndLiveCursorPositionForReturn()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, Left = 0, Top = 0, Width = 1920, Height = 1080, IsPrimary = true }
        };

        using var repoA = new SqliteClipRepository(Path.Combine(_tempDir, "rel_a.db"));
        using var repoB = new SqliteClipRepository(Path.Combine(_tempDir, "rel_b.db"));
        repoA.Initialize();
        repoB.Initialize();

        var setA = new AppSettingsStore(repoA);
        var setB = new AppSettingsStore(repoB);
        setA.Update(s => { s.AirDropDeviceId = "dev-rel-a"; s.AirDropDeviceName = "PC-A"; });
        setB.Update(s => { s.AirDropDeviceId = "dev-rel-b"; s.AirDropDeviceName = "PC-B"; });

        var injA = new FakeKvmInjector();
        var injB = new FakeKvmInjector();
        using var airA = new AirDropService(setA);
        using var airB = new AirDropService(setB);
        using var remA = new RemoteDesktopService(setA, airA, () => injA, () => displays);
        using var remB = new RemoteDesktopService(setB, airB, () => injB, () => displays);
        using var kvmA = new CrossScreenKvmService(setA, airA, remA, () => injA, () => displays, enableInputHooks: false);
        using var kvmB = new CrossScreenKvmService(setB, airB, remB, () => injB, () => displays, enableInputHooks: false);

        airA.Activate();
        airB.Activate();
        kvmB.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

        var peerB = new AirDropPeerNode { InstanceId = "ib", DeviceId = "dev-rel-b", DeviceName = "PC-B", BestIp = "127.0.0.1", TcpPort = airB.ListeningPort };
        Assert.True((await kvmA.ConnectToPeerAsync(peerB, KvmScreenEdge.Right, CancellationToken.None)).Success);
        await WaitUntilAsync(() => kvmA.State == KvmConnectionState.ConnectedIdle && kvmB.State == KvmConnectionState.ConnectedIdle, 2500);

        Assert.True(kvmA.TryTriggerEdgeCrossingForTest(0.5f));
        await WaitUntilAsync(() => kvmB.State == KvmConnectionState.ControlledByPeer, 2000);
        Assert.Single(injB.Moves);
        Assert.Equal((KvmEdgeCrossingEngine.EntryInwardNudgePx, 540), injB.Moves[0]);

        // Subsequent deltas must flow through native relative SendInput (never absolute positioning)
        kvmA.SendMouseDeltaForTest(40, 20);
        await WaitUntilAsync(() => injB.RelativeMoves.Count == 1, 1500);
        Assert.Single(injB.Moves);
        Assert.Equal((40, 20), injB.RelativeMoves[0]);

        // Back-to-back small hardware deltas are preserved as distinct packets via the 4-slot ring
        // so Windows EPP nonlinear acceleration is not distorted by premature coalescing.
        kvmA.SendMouseDeltaForTest(6, 0);
        kvmA.SendMouseDeltaForTest(6, 0);
        kvmA.SendMouseDeltaForTest(6, 0);
        await WaitUntilAsync(() => injB.RelativeMoves.Count >= 4, 1500);
        var lastThree = injB.RelativeMoves.Skip(1).Take(3).ToList();
        Assert.Equal(18, lastThree.Sum(m => m.Dx));
        Assert.Equal(0, lastThree.Sum(m => m.Dy));
        Assert.All(lastThree, m => Assert.Equal((6, 0), m));

        // When Secondary's OS cursor (after EPP acceleration) is already at return edge (0, 540),
        // even a small outward push (-20, 0) immediately returns to Master.
        await Task.Delay(320); // past remote grace period
        injB.LiveCursorPosition = (0, 540);
        kvmA.SendMouseDeltaForTest(-20, 0);
        await WaitUntilAsync(() =>
            kvmA.State == KvmConnectionState.ConnectedIdle &&
            kvmB.State == KvmConnectionState.ConnectedIdle, 1500);
    }

    [Fact]
    public void KvmUdpMouseChannel_EncryptDecrypt_TamperReject_AndLossRecovery()
    {
        var keys = RemoteSessionKeys.Derive(
            new byte[32],
            Enumerable.Range(1, 16).Select(i => (byte)i).ToArray(),
            Enumerable.Range(17, 16).Select(i => (byte)i).ToArray(),
            "kvm-udp");
        var wrongKeys = RemoteSessionKeys.Derive(
            Enumerable.Repeat((byte)0x55, 32).ToArray(),
            Enumerable.Range(1, 16).Select(i => (byte)i).ToArray(),
            Enumerable.Range(17, 16).Select(i => (byte)i).ToArray(),
            "kvm-udp");

        using var master = new KvmUdpMouseChannel(System.Net.IPAddress.Loopback, null, keys, isSecondary: false);
        using var secondary = new KvmUdpMouseChannel(System.Net.IPAddress.Loopback, null, keys, isSecondary: true);
        using var attacker = new KvmUdpMouseChannel(System.Net.IPAddress.Loopback, null, wrongKeys, isSecondary: true);

        var buf = new byte[KvmUdpMouseChannel.PacketSize];
        var pkt = new KvmUdpPacket(KvmUdpPacketType.MouseDelta, Epoch: 7, Seq: 42, Dx: -12, Dy: 34, AccX: -120, AccY: 560, TimestampMs: 987654);
        Assert.True(master.TryEncodePacket(pkt, buf));
        Assert.Equal(57, buf.Length);

        // Exact authenticated round-trip
        Assert.True(secondary.TryDecodePacket(buf, buf.Length, out var decoded));
        Assert.Equal(pkt, decoded);

        // KeepAwake packet round-trips cleanly from Secondary to Master
        var keepAwake = new KvmUdpPacket(KvmUdpPacketType.KeepAwake, Epoch: 7, Seq: 99, Dx: 0, Dy: 0, AccX: 0, AccY: 0, TimestampMs: 0);
        Assert.True(secondary.TryEncodePacket(keepAwake, buf));
        Assert.True(master.TryDecodePacket(buf, buf.Length, out var decodedKeepAwake));
        Assert.Equal(keepAwake, decodedKeepAwake);

        // Wrong session key fails MAC verification
        Assert.True(master.TryEncodePacket(pkt, buf));
        Assert.False(attacker.TryDecodePacket(buf, buf.Length, out _));

        // Tampering any byte fails MAC verification
        buf[30] ^= 0x01;
        Assert.False(secondary.TryDecodePacket(buf, buf.Length, out _));

        // Loss recovery splitting always sums to exact missing displacement in <= 4 steps
        var parts = CrossScreenKvmService.SplitRecoveredDelta(19, -11, 6);
        Assert.Equal(4, parts.Length);
        Assert.Equal(19, parts.Sum(p => p.Dx));
        Assert.Equal(-11, parts.Sum(p => p.Dy));
    }

    [Fact]
    public async Task Loopback_CrossScreenKvm_UdpFastPath_ActivatesAndFallsBackCleanly()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, Left = 0, Top = 0, Width = 1920, Height = 1080, IsPrimary = true }
        };

        using var repoA = new SqliteClipRepository(Path.Combine(_tempDir, "udp_a.db"));
        using var repoB = new SqliteClipRepository(Path.Combine(_tempDir, "udp_b.db"));
        repoA.Initialize();
        repoB.Initialize();

        var setA = new AppSettingsStore(repoA);
        var setB = new AppSettingsStore(repoB);
        setA.Update(s => { s.AirDropDeviceId = "dev-udp-a"; s.AirDropDeviceName = "PC-A"; });
        setB.Update(s => { s.AirDropDeviceId = "dev-udp-b"; s.AirDropDeviceName = "PC-B"; });

        var injA = new FakeKvmInjector();
        var injB = new FakeKvmInjector();
        using var airA = new AirDropService(setA);
        using var airB = new AirDropService(setB);
        using var remA = new RemoteDesktopService(setA, airA, () => injA, () => displays);
        using var remB = new RemoteDesktopService(setB, airB, () => injB, () => displays);
        using var kvmA = new CrossScreenKvmService(setA, airA, remA, () => injA, () => displays, enableInputHooks: false, enableUdpFastPath: true);
        using var kvmB = new CrossScreenKvmService(setB, airB, remB, () => injB, () => displays, enableInputHooks: false, enableUdpFastPath: true);

        airA.Activate();
        airB.Activate();
        kvmB.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

        var peerB = new AirDropPeerNode { InstanceId = "ib", DeviceId = "dev-udp-b", DeviceName = "PC-B", BestIp = "127.0.0.1", TcpPort = airB.ListeningPort };
        Assert.True((await kvmA.ConnectToPeerAsync(peerB, KvmScreenEdge.Right, CancellationToken.None)).Success);
        await WaitUntilAsync(() => kvmA.IsUdpFastPathActive && kvmB.IsUdpFastPathActive, 2000);

        Assert.True(kvmA.TryTriggerEdgeCrossingForTest(0.5f));
        await WaitUntilAsync(() => kvmB.State == KvmConnectionState.ControlledByPeer, 2000);

        kvmA.SendMouseDeltaForTest(8, 3);
        kvmA.SendMouseDeltaForTest(8, 3);
        kvmA.SendMouseDeltaForTest(8, 3);
        await WaitUntilAsync(() => injB.RelativeMoves.Count >= 3, 1500);
        Assert.Equal(24, injB.RelativeMoves.Take(3).Sum(m => m.Dx));
        Assert.Equal(9, injB.RelativeMoves.Take(3).Sum(m => m.Dy));

        // Reliable TCP return still works seamlessly
        await Task.Delay(320);
        injB.LiveCursorPosition = (0, 540);
        kvmA.SendMouseDeltaForTest(-25, 0);
        await WaitUntilAsync(() => kvmA.State == KvmConnectionState.ConnectedIdle && kvmB.State == KvmConnectionState.ConnectedIdle, 1500);

        kvmA.Disconnect(disableAutoReconnect: true);
        await WaitUntilAsync(() => !kvmA.IsConnected && !kvmB.IsConnected, 2000);

        // Fallback to pure TCP when UDP is disabled/blocked
        using var kvmAFallback = new CrossScreenKvmService(setA, airA, remA, () => injA, () => displays, enableInputHooks: false, enableUdpFastPath: false);
        Assert.True((await kvmAFallback.ConnectToPeerAsync(peerB, KvmScreenEdge.Right, CancellationToken.None)).Success);
        await WaitUntilAsync(() => kvmAFallback.State == KvmConnectionState.ConnectedIdle && kvmB.State == KvmConnectionState.ConnectedIdle, 2000);
        Assert.False(kvmAFallback.IsUdpFastPathActive);

        injB.RelativeMoves.Clear();
        Assert.True(kvmAFallback.TryTriggerEdgeCrossingForTest(0.5f));
        await WaitUntilAsync(() => kvmB.State == KvmConnectionState.ControlledByPeer, 2000);
        kvmAFallback.SendMouseDeltaForTest(14, -5);
        await WaitUntilAsync(() => injB.RelativeMoves.Count == 1, 1500);
        Assert.Equal((14, -5), injB.RelativeMoves[0]);
    }

    [Fact]
    public async Task Loopback_CrossScreenKvm_FrozenUipiCursor_StillReturnsCleanlyToMaster()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, Left = 0, Top = 0, Width = 1920, Height = 1080, IsPrimary = true }
        };

        using var repoA = new SqliteClipRepository(Path.Combine(_tempDir, "uipi_a.db"));
        using var repoB = new SqliteClipRepository(Path.Combine(_tempDir, "uipi_b.db"));
        repoA.Initialize();
        repoB.Initialize();

        var setA = new AppSettingsStore(repoA);
        var setB = new AppSettingsStore(repoB);
        setA.Update(s => { s.AirDropDeviceId = "dev-uipi-a"; s.AirDropDeviceName = "PC-A"; });
        setB.Update(s => { s.AirDropDeviceId = "dev-uipi-b"; s.AirDropDeviceName = "PC-B"; });

        var injA = new FakeKvmInjector();
        var injB = new FakeKvmInjector();
        using var airA = new AirDropService(setA);
        using var airB = new AirDropService(setB);
        using var remA = new RemoteDesktopService(setA, airA, () => injA, () => displays);
        using var remB = new RemoteDesktopService(setB, airB, () => injB, () => displays);
        using var kvmA = new CrossScreenKvmService(setA, airA, remA, () => injA, () => displays, enableInputHooks: false, enableUdpFastPath: false);
        using var kvmB = new CrossScreenKvmService(setB, airB, remB, () => injB, () => displays, enableInputHooks: false, enableUdpFastPath: false);

        airA.Activate();
        airB.Activate();
        kvmB.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

        var peerB = new AirDropPeerNode { InstanceId = "ib", DeviceId = "dev-uipi-b", DeviceName = "PC-B", BestIp = "127.0.0.1", TcpPort = airB.ListeningPort };
        Assert.True((await kvmA.ConnectToPeerAsync(peerB, KvmScreenEdge.Right, CancellationToken.None)).Success);
        await WaitUntilAsync(() => kvmA.State == KvmConnectionState.ConnectedIdle && kvmB.State == KvmConnectionState.ConnectedIdle, 2500);

        Assert.True(kvmA.TryTriggerEdgeCrossingForTest(0.5f));
        await WaitUntilAsync(() => kvmB.State == KvmConnectionState.ControlledByPeer, 2000);
        await Task.Delay(320); // past remote grace period

        // Simulate UIPI freezing Secondary's real OS cursor at screen center (960, 540).
        // Each leftward push of -200px would stay trapped forever without frozen-cursor virtual fallback!
        injB.LiveCursorPosition = (960, 540);
        for (int i = 0; i < 10 && kvmA.State == KvmConnectionState.ControllingPeer; i++)
        {
            kvmA.SendMouseDeltaForTest(-200, 0);
            await Task.Delay(25);
        }

        await WaitUntilAsync(() =>
            kvmA.State == KvmConnectionState.ConnectedIdle &&
            kvmB.State == KvmConnectionState.ConnectedIdle, 2000);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(20);
        }
        Assert.True(predicate(), $"Timed out waiting for condition after {timeoutMs}ms.");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class FakeKvmInjector : IRemoteInputInjector
    {
        public readonly List<(int X, int Y)> Moves = new();
        public readonly List<(int Dx, int Dy)> RelativeMoves = new();
        public readonly List<(RemoteMouseButtonKind Btn, bool Down)> Buttons = new();
        public readonly List<(short Dy, short Dx)> Wheels = new();
        public readonly List<(ushort Vk, RemoteKeyFlags Flags)> Keys = new();
        public (int X, int Y)? LiveCursorPosition;
        public int WakeCount;
        public int ReleaseCount;

        public void InjectMouseMove(RemoteDisplayInfo display, ushort normX, ushort normY) { }
        public void InjectMouseButton(RemoteDisplayInfo display, ushort normX, ushort normY, RemoteMouseButtonKind button, bool isDown) { }
        public void InjectMouseWheel(RemoteDisplayInfo display, ushort normX, ushort normY, short deltaY, short deltaX) { }
        public void InjectAbsolutePixelMove(int screenX, int screenY) { lock (Moves) Moves.Add((screenX, screenY)); }
        public void InjectRelativeMouseMove(int dx, int dy) { lock (RelativeMoves) RelativeMoves.Add((dx, dy)); }
        public bool TryGetCursorPosition(out int screenX, out int screenY)
        {
            if (LiveCursorPosition.HasValue)
            {
                screenX = LiveCursorPosition.Value.X;
                screenY = LiveCursorPosition.Value.Y;
                return true;
            }
            screenX = 0;
            screenY = 0;
            return false;
        }
        public void InjectCurrentMouseButton(RemoteMouseButtonKind button, bool isDown) { lock (Buttons) Buttons.Add((button, isDown)); }
        public void InjectCurrentMouseWheel(short deltaY, short deltaX) { lock (Wheels) Wheels.Add((deltaY, deltaX)); }
        public void WakeCursorVisibility() => Interlocked.Increment(ref WakeCount);
        public void InjectKey(ushort virtualKey, ushort scanCode, RemoteKeyFlags flags) { lock (Keys) Keys.Add((virtualKey, flags)); }
        public void InjectSpecialShortcut(RemoteSpecialShortcut shortcut) { }
        public void ReleaseAllInputs() => Interlocked.Increment(ref ReleaseCount);
        public bool IsForegroundWindowElevated() => false;
        public bool IsCurrentProcessElevated() => false;
        public bool SecureDesktopActive;
        public bool SystemElevationActive;
        public bool IsSecureDesktopActive() => SecureDesktopActive;
        public bool IsSystemElevationActive() => SystemElevationActive;
    }
}
