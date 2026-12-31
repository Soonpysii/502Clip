using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using AgyClip.Cli;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;
using AgyClip.Services.RemoteDesktop;
using AgyClip.Storage;
using Xunit;

namespace AgyClip.Tests;

[Collection("LanLoopback")]
public sealed class AgentCliTests
{
    [Fact]
    public void RemoteKeyChordParser_ParsesChordsExtendedAndErrors()
    {
        Assert.True(RemoteKeyChordParser.TryParseChord("Ctrl+Shift+Esc", out var cse, out var sp1, out _));
        Assert.Null(sp1);
        Assert.Equal(3, cse.Count);
        Assert.Equal((ushort)0xA2, cse[0].Vk);
        Assert.Equal((ushort)0xA0, cse[1].Vk);
        Assert.Equal((ushort)0x1B, cse[2].Vk);

        var seq = RemoteKeyChordParser.BuildChordEvents(cse);
        Assert.Equal(6, seq.Count);
        Assert.Equal(RemoteKeyFlags.None, seq[0].Flags);
        Assert.Equal((ushort)0x1B, seq[3].Vk);
        Assert.Equal(RemoteKeyFlags.KeyUp, seq[3].Flags);
        Assert.Equal((ushort)0xA2, seq[5].Vk);
        Assert.Equal(RemoteKeyFlags.KeyUp, seq[5].Flags);

        Assert.True(RemoteKeyChordParser.TryParseChord("Alt+F4", out var af4, out _, out _));
        Assert.Equal(new[] { ((ushort)0xA4, false), ((ushort)0x73, false) }, af4);

        Assert.True(RemoteKeyChordParser.TryParseChord("Win+R", out var wr, out _, out _));
        Assert.Equal(new[] { ((ushort)0x5B, true), ((ushort)0x52, false) }, wr);

        Assert.True(RemoteKeyChordParser.TryParseChord("Win+L", out _, out var spWinL, out _));
        Assert.Equal(RemoteSpecialShortcut.WinL, spWinL);

        Assert.True(RemoteKeyChordParser.TryParseSingleKey("PageDown", out ushort pgdn, out bool pgdnExt));
        Assert.Equal((ushort)0x22, pgdn);
        Assert.True(pgdnExt);

        Assert.False(RemoteKeyChordParser.TryParseChord("Ctrl+NotAKey", out _, out _, out string? err));
        Assert.False(string.IsNullOrWhiteSpace(err));
        Assert.False(RemoteKeyChordParser.TryParseChord("   ", out _, out _, out _));
    }

    [Fact]
    public void Win32RemoteInputInjector_UnicodeFlags_ProduceKeyEventFUnicode()
    {
        var down = Win32RemoteInputInjector.BuildKeyboardInputParams(0, '中', RemoteKeyFlags.Unicode);
        Assert.Equal((ushort)0, down.EffectiveVk);
        Assert.Equal((ushort)'中', down.EffectiveScan);
        Assert.Equal((uint)0x0004, down.DwFlags); // KEYEVENTF_UNICODE

        var up = Win32RemoteInputInjector.BuildKeyboardInputParams(0, '中', RemoteKeyFlags.Unicode | RemoteKeyFlags.KeyUp);
        Assert.Equal((ushort)0, up.EffectiveVk);
        Assert.Equal((ushort)'中', up.EffectiveScan);
        Assert.Equal((uint)0x0006, up.DwFlags); // KEYEVENTF_UNICODE | KEYEVENTF_KEYUP
    }

    [Fact]
    public void AgentRemoteController_BuildAgentOnboardingPrompt_IncludesExactPathsInBothLanguages()
    {
        string zh = AgentRemoteController.BuildAgentOnboardingPrompt(@"C:\Program Files\502Clip", isEnglish: false);
        Assert.Contains(@"C:\Program Files\502Clip\502clip-cli.exe", zh);
        Assert.Contains(@"C:\Program Files\502Clip\skills\502clip-remote\SKILL.md", zh);
        Assert.Contains("remote connect", zh);
        Assert.Contains("remote screenshot --grid", zh);

        string en = AgentRemoteController.BuildAgentOnboardingPrompt(@"D:\Portable\502Clip", isEnglish: true);
        Assert.Contains(@"D:\Portable\502Clip\502clip-cli.exe", en);
        Assert.Contains(@"D:\Portable\502Clip\skills\502clip-remote\SKILL.md", en);
        Assert.Contains("without disturbing my local mouse", en);
    }

    [Fact]
    public void CliCommandParser_ParsesAllMajorCommands()
    {
        var ping = CliCommandParser.Parse(new[] { "ping", "--pretty" });
        Assert.Null(ping.Error);
        Assert.Equal("ping", ping.Command);
        Assert.True(ping.Pretty);

        var peers = CliCommandParser.Parse(new[] { "peers", "--refresh", "--wait-ms", "500" });
        Assert.Null(peers.Error);
        Assert.Equal("peers", peers.Command);
        Assert.Equal(true, peers.Args["refresh"]);
        Assert.Equal(500, peers.Args["waitMs"]);

        var conn = CliCommandParser.Parse(new[] { "remote", "connect", "192.168.1.50", "--watch", "--privacy" });
        Assert.Null(conn.Error);
        Assert.Equal("remote.connect", conn.Command);
        Assert.Equal("192.168.1.50", conn.Args["target"]);
        Assert.Equal(true, conn.Args["watch"]);
        Assert.Equal(true, conn.Args["privacy"]);

        var shot = CliCommandParser.Parse(new[] { "remote", "screenshot", "-o", "out.png", "--grid", "--grid-step", "100", "--region", "10,20,300,200", "--max-width", "800" });
        Assert.Null(shot.Error);
        Assert.Equal("remote.screenshot", shot.Command);
        Assert.Equal("out.png", shot.Args["output"]);
        Assert.Equal(true, shot.Args["grid"]);
        Assert.Equal(100, shot.Args["gridStep"]);
        Assert.Equal("10,20,300,200", shot.Args["region"]);
        Assert.Equal(800, shot.Args["maxWidth"]);

        var ocr = CliCommandParser.Parse(new[] { "remote", "ocr", "--find", "OK", "--region", "0,0,500,400" });
        Assert.Null(ocr.Error);
        Assert.Equal("remote.ocr", ocr.Command);
        Assert.Equal("OK", ocr.Args["find"]);

        var click = CliCommandParser.Parse(new[] { "remote", "click", "0.5", "0.25", "--double", "--norm", "--button", "right" });
        Assert.Null(click.Error);
        Assert.Equal("remote.click", click.Command);
        Assert.Equal(0.5, click.Args["x"]);
        Assert.Equal(0.25, click.Args["y"]);
        Assert.Equal(true, click.Args["double"]);
        Assert.Equal(true, click.Args["norm"]);
        Assert.Equal("right", click.Args["button"]);

        var drag = CliCommandParser.Parse(new[] { "remote", "drag", "10", "20", "100", "200", "--steps", "8" });
        Assert.Null(drag.Error);
        Assert.Equal("remote.drag", drag.Command);
        Assert.Equal(8, drag.Args["steps"]);

        var scroll = CliCommandParser.Parse(new[] { "remote", "scroll", "100", "200", "-240", "--delta-x", "120" });
        Assert.Null(scroll.Error);
        Assert.Equal("remote.scroll", scroll.Command);
        Assert.Equal(-240, scroll.Args["deltaY"]);
        Assert.Equal(120, scroll.Args["deltaX"]);

        var key = CliCommandParser.Parse(new[] { "remote", "key", "Ctrl+S" });
        Assert.Null(key.Error);
        Assert.Equal("remote.key", key.Command);
        Assert.Equal("Ctrl+S", key.Args["keys"]);

        var type = CliCommandParser.Parse(new[] { "remote", "type", "--stdin", "--paste", "--enter" }, readStdin: () => "你好");
        Assert.Null(type.Error);
        Assert.Equal("remote.type", type.Command);
        Assert.Equal("你好", type.Args["text"]);
        Assert.Equal(true, type.Args["paste"]);
        Assert.Equal(true, type.Args["enter"]);

        var dashType = CliCommandParser.Parse(new[] { "remote", "type", "--", "--json" });
        Assert.Null(dashType.Error);
        Assert.Equal("--json", dashType.Args["text"]);

        var clipGet = CliCommandParser.Parse(new[] { "remote", "clip-get", "--copy", "--wait-ms", "600" });
        Assert.Null(clipGet.Error);
        Assert.Equal("remote.clip_get", clipGet.Command);
        Assert.Equal(true, clipGet.Args["copy"]);
        Assert.Equal(600, clipGet.Args["waitMs"]);

        var sendFile = CliCommandParser.Parse(new[] { "remote", "send-file", "a.txt", "b.exe", "--peer", "PC2" });
        Assert.Null(sendFile.Error);
        Assert.Equal("remote.send_file", sendFile.Command);
        Assert.Equal("PC2", sendFile.Args["peer"]);
        Assert.Equal(new[] { "a.txt", "b.exe" }, (List<string>)sendFile.Args["paths"]!);
    }

    [Fact]
    public async Task EndToEnd_HeadlessAgentController_AndPipeServer_WorkOverLoopback()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "502Clip_AgentCliTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        using var hostRepo = new SqliteClipRepository(Path.Combine(tempRoot, "host.db"));
        using var viewerRepo = new SqliteClipRepository(Path.Combine(tempRoot, "viewer.db"));
        hostRepo.Initialize();
        viewerRepo.Initialize();

        var hostSettings = new AppSettingsStore(hostRepo);
        var viewerSettings = new AppSettingsStore(viewerRepo);
        hostSettings.Update(s =>
        {
            s.AirDropEnabled = true;
            s.AirDropDeviceId = "host-cli-test";
            s.AirDropDeviceName = "HostPC";
            s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb;
        });
        viewerSettings.Update(s =>
        {
            s.AirDropEnabled = true;
            s.AirDropDeviceId = "viewer-cli-test";
            s.AirDropDeviceName = "ViewerPC";
            s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb;
            s.AgentCliEnabled = true;
        });

        var recorder = new RecordingInjector();
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, Left = 0, Top = 0, Width = 320, Height = 200, IsPrimary = true }
        };

        using var hostAirDrop = new AirDropService(hostSettings);
        using var viewerAirDrop = new AirDropService(viewerSettings);
        using var hostRemote = new RemoteDesktopService(
            hostSettings, hostAirDrop,
            injectorFactory: () => recorder,
            displayEnumerator: () => displays,
            capturerFactory: d => new SolidFrameCapturer(d.Width, d.Height));
        using var viewerRemote = new RemoteDesktopService(viewerSettings, viewerAirDrop);

        hostRemote.AuthorizeDevice("viewer-cli-test", "ViewerPC", RemoteAccessPermission.Control);
        hostAirDrop.Activate();
        viewerAirDrop.Activate();
        Assert.True(hostAirDrop.ListeningPort > 0);

        RemoteClipboardPayload? hostReceivedClip = null;
        hostRemote.HostClipboardReceived += (_, c) => hostReceivedClip = c;

        using var controller = new AgentRemoteController(
            viewerSettings,
            viewerAirDrop,
            viewerRemote,
            ocrRecognizer: (_, _, _, _, _, _) => Task.FromResult(new OcrRecognitionResult(
                IsAvailable: true,
                ErrorKey: null,
                Lines: new[]
                {
                    new OcrLineBox("Submit Button", new OcrRect(10, 20, 100, 30), Array.Empty<OcrWordBox>())
                })));

        // 1. Ping over real AgentCliServer Named Pipe using CliPipeClient (exercises exact CLI pipe client!)
        string pipeName = "502Clip_TestAgentCli_" + Guid.NewGuid().ToString("N");
        using var cliServer = new AgentCliServer(controller.ExecuteJsonAsync, pipeName);
        cliServer.Start();
        await Task.Delay(80);
        string? pipeResp = await CliPipeClient.SendRequestAsync(pipeName, "{\"command\":\"ping\"}", 5000);
        Assert.NotNull(pipeResp);
        using (var pingDoc = JsonDocument.Parse(pipeResp!))
        {
            Assert.True(pingDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(pingDoc.RootElement.GetProperty("running").GetBoolean());
            Assert.True(pingDoc.RootElement.GetProperty("agentCliEnabled").GetBoolean());
        }

        try
        {
            // 2. Connect headlessly to HostPC via loopback IP:port
            var connDoc = await ExecAsync(controller, new { command = "remote.connect", args = new { target = $"127.0.0.1:{hostAirDrop.ListeningPort}" } });
            Assert.True(connDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(connDoc.RootElement.GetProperty("supportsUnicode").GetBoolean());
            Assert.Equal(320, connDoc.RootElement.GetProperty("width").GetInt32());
            Assert.Equal(200, connDoc.RootElement.GetProperty("height").GetInt32());

            // 3. Status
            var statusDoc = await ExecAsync(controller, new { command = "remote.status" });
            Assert.True(statusDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("Control", statusDoc.RootElement.GetProperty("permission").GetString());

            // 4. Screenshot with --grid, --region, and --format jpg normalization
            string shotPath = Path.Combine(tempRoot, "shot_grid.png");
            var shotDoc = await ExecAsync(controller, new
            {
                command = "remote.screenshot",
                args = new { output = shotPath, grid = true, gridStep = 100, region = "50,40,200,120" }
            });
            Assert.True(shotDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(File.Exists(shotPath));
            using (var img = Image.FromFile(shotPath))
            {
                Assert.Equal(200, img.Width);
                Assert.Equal(120, img.Height);
            }

            string jpgPath = Path.Combine(tempRoot, "shot_test.jpg");
            var jpgDoc = await ExecAsync(controller, new
            {
                command = "remote.screenshot",
                args = new { output = jpgPath, format = "jpg", quality = 80 }
            });
            Assert.True(jpgDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("jpeg", jpgDoc.RootElement.GetProperty("format").GetString());
            byte[] jpgHeader = File.ReadAllBytes(jpgPath);
            Assert.True(jpgHeader.Length > 2 && jpgHeader[0] == 0xFF && jpgHeader[1] == 0xD8);

            // 5. OCR with region offset & --find
            var ocrDoc = await ExecAsync(controller, new
            {
                command = "remote.ocr",
                args = new { region = "50,40,200,120", find = "submit" }
            });
            Assert.True(ocrDoc.RootElement.GetProperty("ok").GetBoolean());
            var match = ocrDoc.RootElement.GetProperty("matches")[0];
            Assert.Equal(60.0, match.GetProperty("bounds").GetProperty("x").GetDouble()); // 50 + 10
            Assert.Equal(60.0, match.GetProperty("bounds").GetProperty("y").GetDouble()); // 40 + 20
            Assert.Equal(110, match.GetProperty("center").GetProperty("x").GetInt32());   // 60 + 50
            Assert.Equal(75, match.GetProperty("center").GetProperty("y").GetInt32());    // 60 + 15

            // 6. Click, drag, scroll, key, Unicode type
            var clickDoc = await ExecAsync(controller, new { command = "remote.click", args = new { x = 160, y = 100, button = "left" } });
            Assert.True(clickDoc.RootElement.GetProperty("ok").GetBoolean());
            var dragDoc = await ExecAsync(controller, new { command = "remote.drag", args = new { x1 = 10, y1 = 10, x2 = 100, y2 = 80, steps = 4, durationMs = 20 } });
            Assert.True(dragDoc.RootElement.GetProperty("ok").GetBoolean());
            var scrollDoc = await ExecAsync(controller, new { command = "remote.scroll", args = new { x = 100, y = 100, deltaY = -120 } });
            Assert.True(scrollDoc.RootElement.GetProperty("ok").GetBoolean());
            var keyDoc = await ExecAsync(controller, new { command = "remote.key", args = new { keys = "Ctrl+S" } });
            Assert.True(keyDoc.RootElement.GetProperty("ok").GetBoolean());
            var typeDoc = await ExecAsync(controller, new { command = "remote.type", args = new { text = "你好A", delayMs = 0 } });
            Assert.True(typeDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("unicode", typeDoc.RootElement.GetProperty("method").GetString());

            await WaitUntilAsync(() => recorder.UnicodeChars.Count >= 3 && recorder.ButtonClicks >= 2 && recorder.WheelCount >= 1, 3000);
            Assert.Equal(new[] { '你', '好', 'A' }, recorder.UnicodeChars.Take(3).ToArray());

            // 7. Isolated clipboard set & get (never touches local clipboard)
            var setClipDoc = await ExecAsync(controller, new { command = "remote.clip_set", args = new { text = "remote-only-secret" } });
            Assert.True(setClipDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(setClipDoc.RootElement.GetProperty("isolated").GetBoolean());
            await WaitUntilAsync(() => hostReceivedClip?.PlainText == "remote-only-secret", 3000);

            hostRemote.SendClipboardToActiveHostViewer(new RemoteClipboardPayload { OriginNonce = "h1", PlainText = "from-host-pc" });
            await WaitUntilAsync(async () =>
            {
                var doc = await ExecAsync(controller, new { command = "remote.clip_get" });
                return doc.RootElement.GetProperty("text").GetString() == "from-host-pc";
            }, 3000);

            // 8. CliDisabled gate
            viewerSettings.Update(s => s.AgentCliEnabled = false);
            var disabledDoc = await ExecAsync(controller, new { command = "remote.status" });
            Assert.False(disabledDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("CliDisabled", disabledDoc.RootElement.GetProperty("code").GetString());
            viewerSettings.Update(s => s.AgentCliEnabled = true);

            // 9. Verify DetachGpuRendererAndResumeHeadless resets cleanly without blocking on idle or ended sessions
            var detachSw = System.Diagnostics.Stopwatch.StartNew();
            var activeSession = viewerRemote.GetActiveViewerSessions().Single();
            activeSession.DetachGpuRendererAndResumeHeadless();
            detachSw.Stop();
            Assert.True(detachSw.ElapsedMilliseconds < 500, $"Detach took {detachSw.ElapsedMilliseconds}ms");
            var postDetachShot = await ExecAsync(controller, new { command = "remote.screenshot", args = new { format = "png" } });
            Assert.True(postDetachShot.RootElement.GetProperty("ok").GetBoolean());

            // 10. Verify UI visibility API (GetActiveViewerSessionInfos + ViewerSessionsChanged + manual DisconnectViewerSession)
            int viewerChanges = 0;
            viewerRemote.ViewerSessionsChanged += (_, _) => Interlocked.Increment(ref viewerChanges);
            var activeInfos = viewerRemote.GetActiveViewerSessionInfos();
            Assert.Single(activeInfos);
            Assert.Equal(RemoteAccessPermission.Control, activeInfos[0].Permission);

            // Manual UI cut-off disconnects the Agent CLI headless session cleanly
            Assert.True(viewerRemote.DisconnectViewerSession(activeInfos[0].HostDeviceId, "ManualDisconnect"));
            Assert.Empty(viewerRemote.GetActiveViewerSessionInfos());
            Assert.True(Volatile.Read(ref viewerChanges) >= 1);
            // Calling DetachGpuRendererAndResumeHeadless on an ended session must stay safe & instant
            activeSession.DetachGpuRendererAndResumeHeadless();
            await WaitUntilAsync(
                () => hostRemote.ActiveHostSessionInfo is null,
                8000,
                () => $"hostActive={hostRemote.ActiveHostSessionInfo?.SessionId}/{hostRemote.ActiveHostSessionInfo?.ViewerDeviceId}/{hostRemote.ActiveHostSessionInfo?.ViewerName} viewerSessions={viewerRemote.GetActiveViewerSessions().Count}");

            var viewDoc = await ExecAsync(controller, new
            {
                command = "remote.connect",
                args = new { target = $"127.0.0.1:{hostAirDrop.ListeningPort}", viewOnly = true }
            });
            Assert.True(viewDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("ViewOnly", viewDoc.RootElement.GetProperty("permission").GetString());
            Assert.Single(viewerRemote.GetActiveViewerSessionInfos());

            var blockedClick = await ExecAsync(controller, new { command = "remote.click", args = new { x = 10, y = 10 } });
            Assert.False(blockedClick.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("ViewOnly", blockedClick.RootElement.GetProperty("code").GetString());

            var blockedClipSet = await ExecAsync(controller, new { command = "remote.clip_set", args = new { text = "blocked" } });
            Assert.False(blockedClipSet.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("ViewOnly", blockedClipSet.RootElement.GetProperty("code").GetString());

            _ = await ExecAsync(controller, new { command = "remote.disconnect", args = new { all = true } });
            Assert.Empty(viewerRemote.GetActiveViewerSessionInfos());
        }
        finally
        {
            hostRemote.DisconnectAllSessions("TestEnd");
            viewerRemote.DisconnectAllSessions("TestEnd");
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task<JsonDocument> ExecAsync(AgentRemoteController controller, object payload)
    {
        string req = JsonSerializer.Serialize(payload);
        string resp = await controller.ExecuteJsonAsync(req, CancellationToken.None);
        return JsonDocument.Parse(resp);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs, Func<string>? detail = null)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(25);
        }
        string extra = detail is not null ? " " + detail() : string.Empty;
        Assert.True(predicate(), $"Timed out after {timeoutMs}ms.{extra}");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await predicate()) return;
            await Task.Delay(25);
        }
        Assert.True(await predicate(), $"Timed out after {timeoutMs}ms.");
    }

    private sealed class RecordingInjector : IRemoteInputInjector
    {
        private readonly object _lock = new();
        public int ButtonClicks;
        public int WheelCount;
        public readonly List<char> UnicodeChars = new();

        public void InjectMouseMove(RemoteDisplayInfo display, ushort normX, ushort normY) { }
        public void InjectMouseButton(RemoteDisplayInfo display, ushort normX, ushort normY, RemoteMouseButtonKind button, bool isDown)
        {
            if (isDown) Interlocked.Increment(ref ButtonClicks);
        }
        public void InjectMouseWheel(RemoteDisplayInfo display, ushort normX, ushort normY, short deltaY, short deltaX) =>
            Interlocked.Increment(ref WheelCount);
        public void InjectAbsolutePixelMove(int screenX, int screenY) { }
        public void InjectRelativeMouseMove(int dx, int dy) { }
        public bool TryGetCursorPosition(out int screenX, out int screenY) { screenX = 10; screenY = 20; return true; }
        public void InjectCurrentMouseButton(RemoteMouseButtonKind button, bool isDown) { }
        public void InjectCurrentMouseWheel(short deltaY, short deltaX) { }
        public void WakeCursorVisibility() { }
        public void InjectKey(ushort virtualKey, ushort scanCode, RemoteKeyFlags flags)
        {
            if ((flags & RemoteKeyFlags.Unicode) != 0 && (flags & RemoteKeyFlags.KeyUp) == 0)
            {
                lock (_lock) UnicodeChars.Add((char)scanCode);
            }
        }
        public void InjectSpecialShortcut(RemoteSpecialShortcut shortcut) { }
        public void ReleaseAllInputs() { }
        public bool IsForegroundWindowElevated() => false;
        public bool IsCurrentProcessElevated() => false;
        public bool IsSecureDesktopActive() => false;
        public bool IsSystemElevationActive() => false;
    }

    private sealed class SolidFrameCapturer : IRemoteScreenCapturer
    {
        private bool _sent;
        public int Width { get; }
        public int Height { get; }
        public int Stride => Width * 4;
        public bool IsHardwareAccelerated => false;
        public bool SupportsSeparateCursor => false;

        public SolidFrameCapturer(int w, int h)
        {
            Width = w;
            Height = h;
        }

        public CaptureFrameStatus TryCaptureFrame(int timeoutMs, byte[] destinationBgra, List<Rectangle> dirtyRectsOut, out RemoteCapturedCursor? cursorUpdate)
        {
            dirtyRectsOut.Clear();
            cursorUpdate = null;
            if (_sent)
            {
                Thread.Sleep(Math.Min(15, Math.Max(5, timeoutMs)));
                return CaptureFrameStatus.NoChange;
            }
            _sent = true;
            for (int i = 0; i < destinationBgra.Length; i += 4)
            {
                destinationBgra[i] = 40;
                destinationBgra[i + 1] = 120;
                destinationBgra[i + 2] = 220;
                destinationBgra[i + 3] = 255;
            }
            dirtyRectsOut.Add(new Rectangle(0, 0, Width, Height));
            return CaptureFrameStatus.Updated;
        }

        public void Dispose() { }
    }
}
