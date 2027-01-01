using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Windows.Controls;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;
using AgyClip.Services.RemoteDesktop;
using AgyClip.Views.Controllers;
using Xunit;
using MenuItem = System.Windows.Controls.MenuItem;

namespace AgyClip.Tests;

public sealed class RemoteSubtitleTests
{
    [Fact]
    public void TinyAsrTranscriptAssembler_JoinsChineseWithoutSpaces_AndPreservesEnglishSpacing_AndHandlesEou()
    {
        var asm = new TinyAsrTranscriptAssembler();

        // Partial event combining Chinese characters (join=true) and English word (no join)
        const string partialJson =
            "[{\"type\":\"partial\",\"open\":[{\"text\":\"你\",\"start\":0.00,\"end\":0.04},{\"text\":\"好\",\"start\":0.10,\"end\":0.20,\"join\":true},{\"text\":\"Edge\",\"start\":0.30,\"end\":0.50},{\"text\":\"浏\",\"start\":0.55,\"end\":0.65}],\"tail\":[]}]";
        var pEvents = asm.ProcessEventsJson(partialJson);
        Assert.Single(pEvents);
        Assert.False(pEvents[0].IsFinal);
        Assert.Equal("你好 Edge 浏", pEvents[0].Text);
        Assert.Equal(1, pEvents[0].UtteranceId);

        // Commit without sentence punctuation stays open until EOU > 0.5
        const string commitMid =
            "[{\"type\":\"commit\",\"words\":[{\"text\":\"请\",\"start\":0.0,\"end\":0.1},{\"text\":\"打\",\"start\":0.1,\"end\":0.2,\"join\":true},{\"text\":\"开\",\"start\":0.2,\"end\":0.3,\"join\":true},{\"text\":\"Settings\",\"start\":0.3,\"end\":0.6}]}]";
        var cEvents = asm.ProcessEventsJson(commitMid);
        Assert.Single(cEvents);
        Assert.False(cEvents[0].IsFinal);
        Assert.Equal("请打开 Settings", cEvents[0].Text);

        // EOU <= 0.5 must NOT finalize
        var eouLow = asm.ProcessEventsJson("[{\"type\":\"eou\",\"at\":1.0,\"p\":0.35}]");
        Assert.Empty(eouLow);

        // EOU > 0.5 finalizes and increments utterance ID
        var eouHigh = asm.ProcessEventsJson("[{\"type\":\"eou\",\"at\":1.4,\"p\":0.92}]");
        Assert.Single(eouHigh);
        Assert.True(eouHigh[0].IsFinal);
        Assert.Equal("请打开 Settings", eouHigh[0].Text);
        Assert.Equal(1, eouHigh[0].UtteranceId);
        Assert.Equal(2, asm.CurrentUtteranceId);

        // Commit ending in sentence punctuation finalizes immediately
        const string commitEnd =
            "[{\"type\":\"commit\",\"words\":[{\"text\":\"OK，\",\"start\":2.0,\"end\":2.2},{\"text\":\"没\",\"start\":2.2,\"end\":2.3,\"join\":true},{\"text\":\"问\",\"start\":2.3,\"end\":2.4,\"join\":true},{\"text\":\"题。\",\"start\":2.4,\"end\":2.6,\"join\":true}]}]";
        var endEvents = asm.ProcessEventsJson(commitEnd);
        Assert.Single(endEvents);
        Assert.True(endEvents[0].IsFinal);
        Assert.Equal("OK，没问题。", endEvents[0].Text);
        Assert.Equal(2, endEvents[0].UtteranceId);
        Assert.Equal(3, asm.CurrentUtteranceId);

        // Finish flushes leftover committed words
        asm.ProcessEventsJson("[{\"type\":\"commit\",\"words\":[{\"text\":\"好\",\"start\":3.0,\"end\":3.1}]}]");
        var flushed = asm.FinishAndFlush("[]");
        Assert.Single(flushed);
        Assert.True(flushed[0].IsFinal);
        Assert.Equal("好", flushed[0].Text);
        Assert.Equal(3, flushed[0].UtteranceId);
    }

    [Fact]
    public void RemoteSubtitleTrackState_MaintainsTwoIndependentTracks_OverwritesPartials_AndExpiresAfterSilence()
    {
        var state = new RemoteSubtitleTrackState();

        state.ApplyUpdate(new RemoteLiveSubtitlePayload
        {
            SpeakerRole = RemoteSubtitleSpeakerRole.Viewer,
            SpeakerName = "Alice",
            UtteranceId = 1,
            Sequence = 1,
            Text = "你好",
            IsFinal = false
        }, 1000);

        state.ApplyUpdate(new RemoteLiveSubtitlePayload
        {
            SpeakerRole = RemoteSubtitleSpeakerRole.Host,
            SpeakerName = "Bob",
            UtteranceId = 1,
            Sequence = 1,
            Text = "收到，我看一下",
            IsFinal = true
        }, 1200);

        // Stale sequence on Viewer utterance 1 must be ignored
        state.ApplyUpdate(new RemoteLiveSubtitlePayload
        {
            SpeakerRole = RemoteSubtitleSpeakerRole.Viewer,
            UtteranceId = 1,
            Sequence = 0,
            Text = "旧数据",
            IsFinal = false
        }, 1300);

        // Finalize Viewer utterance 1
        state.ApplyUpdate(new RemoteLiveSubtitlePayload
        {
            SpeakerRole = RemoteSubtitleSpeakerRole.Viewer,
            SpeakerName = "Alice",
            UtteranceId = 1,
            Sequence = 2,
            Text = "你好，帮我打开 Edge。",
            IsFinal = true
        }, 1400);

        // Partial arriving after final for the SAME utterance must be ignored
        state.ApplyUpdate(new RemoteLiveSubtitlePayload
        {
            SpeakerRole = RemoteSubtitleSpeakerRole.Viewer,
            UtteranceId = 1,
            Sequence = 3,
            Text = "迟到的 partial",
            IsFinal = false
        }, 1500);

        var snap = state.GetVisibleSnapshot(2000, expireMs: 7500, fadeMs: 350);
        Assert.True(snap.HasAnyVisible);
        Assert.True(snap.HasViewerLine);
        Assert.Equal("你好，帮我打开 Edge。", snap.ViewerText);
        Assert.True(snap.ViewerIsFinal);
        Assert.Equal(1.0, snap.ViewerOpacity);
        Assert.True(snap.HasHostLine);
        Assert.Equal("收到，我看一下", snap.HostText);
        Assert.True(snap.HostIsFinal);

        // During fade-out window for Host (age = 1200 -> 8525 = 7325ms, 175ms left / 350ms fade = 0.5)
        var fading = state.GetVisibleSnapshot(8525, expireMs: 7500, fadeMs: 350);
        Assert.True(fading.HasHostLine);
        Assert.InRange(fading.HostOpacity, 0.45, 0.55);
        Assert.Equal(1.0, fading.ViewerOpacity);

        // Both expired
        var expired = state.GetVisibleSnapshot(10000, expireMs: 7500, fadeMs: 350);
        Assert.False(expired.HasAnyVisible);
    }

    [Fact]
    public async Task HostAndClientSession_Loopback_SyncsLiveSubtitlesBidirectionally_AndEnforcesSpeakerRole()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, DeviceName = "MON1", Left = 0, Top = 0, Width = 640, Height = 480, IsPrimary = true }
        };

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var ctrlClient = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        var mediaClient = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

        var acceptCtrlTask = listener.AcceptSocketAsync();
        await ctrlClient.ConnectAsync(IPAddress.Loopback, port);
        var ctrlHost = await acceptCtrlTask;
        ctrlHost.NoDelay = true;

        var acceptMediaTask = listener.AcceptSocketAsync();
        await mediaClient.ConnectAsync(IPAddress.Loopback, port);
        var mediaHost = await acceptMediaTask;
        mediaHost.NoDelay = true;
        listener.Stop();

        using var hostEcdh = new RemoteEcdhKeyPair();
        using var clientEcdh = new RemoteEcdhKeyPair();
        byte[] shared = hostEcdh.DeriveSharedSecret(clientEcdh.PublicKeyBase64);
        byte[] cNonce = RemoteEcdhKeyPair.CreateRandomNonce(16);
        byte[] sNonce = RemoteEcdhKeyPair.CreateRandomNonce(16);
        var ctrlKeys = RemoteSessionKeys.Derive(shared, cNonce, sNonce, "ctrl");
        var mediaKeys = RemoteSessionKeys.Derive(shared, cNonce, sNonce, "media");

        var hostCtrlChan = new RemoteCryptoChannel(new NetworkStream(ctrlHost, ownsSocket: false), ctrlKeys, isHost: true);
        var hostMediaChan = new RemoteCryptoChannel(new NetworkStream(mediaHost, ownsSocket: false), mediaKeys, isHost: true);
        var clientCtrlChan = new RemoteCryptoChannel(new NetworkStream(ctrlClient, ownsSocket: false), ctrlKeys, isHost: false);
        var clientMediaChan = new RemoteCryptoChannel(new NetworkStream(mediaClient, ownsSocket: false), mediaKeys, isHost: false);

        using var host = new RemoteDesktopHostSession(
            "sess-sub",
            "tok-sub",
            "viewer-1",
            "ViewerPC",
            "127.0.0.1",
            RemoteAccessPermission.Control,
            RemoteQualityPreset.CrispRgb,
            0,
            ctrlHost,
            hostCtrlChan,
            mediaKeys,
            new NoopInjector(),
            displays,
            () => displays,
            d => new StaticCapturer(d.Width, d.Height),
            helperFrameCapturer: (_, _) => false);

        host.AttachMediaChannel(mediaHost, hostMediaChan);

        var accept = new RemoteControlAcceptPayload
        {
            ProtocolVersion = 2,
            SessionId = "sess-sub",
            MediaToken = "tok-sub",
            HostDeviceId = "host-1",
            HostName = "HostPC",
            GrantedPermission = RemoteAccessPermission.Control,
            InitialCodec = RemoteVideoCodecKind.DirtyTilesRgb,
            Topology = host.BuildTopologyPayload()
        };
        var peer = new AirDropPeerNode
        {
            InstanceId = "host-inst",
            DeviceId = "host-1",
            DeviceName = "HostPC",
            BestIp = "127.0.0.1",
            TcpPort = port
        };

        using var client = new RemoteDesktopClientSession("sess-sub", peer, accept, ctrlClient, clientCtrlChan, mediaClient, clientMediaChan);
        var cts = new CancellationTokenSource();
        var hostTask = Task.Run(() => host.RunAsync(cts.Token));
        client.Start();

        try
        {
            var hostReceived = new TaskCompletionSource<RemoteLiveSubtitlePayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clientReceived = new TaskCompletionSource<RemoteLiveSubtitlePayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.SubtitleReceived += (_, p) => hostReceived.TrySetResult(p);
            client.SubtitleReceived += (_, p) => clientReceived.TrySetResult(p);

            // Intentionally send spoofed SpeakerRole to verify receiver enforces canonical role!
            client.SendLiveSubtitle(new RemoteLiveSubtitlePayload
            {
                SpeakerRole = RemoteSubtitleSpeakerRole.Host,
                SpeakerName = "Alice",
                UtteranceId = 7,
                Sequence = 3,
                Text = "  请点一下 Settings  ",
                IsFinal = true
            });
            host.SendLiveSubtitle(new RemoteLiveSubtitlePayload
            {
                SpeakerRole = RemoteSubtitleSpeakerRole.Viewer,
                SpeakerName = "Bob",
                UtteranceId = 9,
                Sequence = 1,
                Text = "好的，马上打开。",
                IsFinal = true,
                IsTyped = true
            });

            Assert.Same(hostReceived.Task, await Task.WhenAny(hostReceived.Task, Task.Delay(3000)));
            Assert.Same(clientReceived.Task, await Task.WhenAny(clientReceived.Task, Task.Delay(3000)));

            var hSub = await hostReceived.Task;
            var cSub = await clientReceived.Task;

            Assert.Equal(RemoteSubtitleSpeakerRole.Viewer, hSub.SpeakerRole);
            Assert.Equal("请点一下 Settings", hSub.Text);
            Assert.Equal(7, hSub.UtteranceId);
            Assert.True(hSub.IsFinal);

            Assert.Equal(RemoteSubtitleSpeakerRole.Host, cSub.SpeakerRole);
            Assert.Equal("好的，马上打开。", cSub.Text);
            Assert.Equal(9, cSub.UtteranceId);
            Assert.True(cSub.IsTyped);
        }
        finally
        {
            client.Dispose();
            host.Stop("TestDone");
            cts.Cancel();
            try { hostTask.Wait(1500); } catch { }
            cts.Dispose();
        }
    }

    [Fact]
    public void TinyAsrModelManager_InspectAndImportLocalFiles_WorksInTempDirectory()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AgyClipTinyAsrTests_" + Guid.NewGuid().ToString("N"));
        string srcDir = Path.Combine(tempRoot, "src");
        string dstDir = Path.Combine(tempRoot, "models");
        Directory.CreateDirectory(srcDir);

        try
        {
            var initial = TinyAsrModelManager.InspectInstallation(dstDir);
            Assert.False(initial.HasAsrModel);
            Assert.False(initial.HasVadModel);
            Assert.False(initial.IsReady);

            string asrGz = Path.Combine(srcDir, "zh.tzf.gz");
            string vadGz = Path.Combine(srcDir, "silero_vad.onnx.gz");
            WriteGzipFile(asrGz, new byte[] { 1, 2, 3, 4, 5 });
            WriteGzipFile(vadGz, new byte[] { 6, 7, 8, 9 });

            var (ok, err, installed) = TinyAsrModelManager.ImportLocalFiles(new[] { asrGz, vadGz }, dstDir);
            Assert.True(ok, err);
            Assert.True(installed.HasAsrModel);
            Assert.True(installed.HasVadModel);
            Assert.Equal(9, installed.TotalBytes);

            TinyAsrModelManager.UninstallModels(dstDir);
            var after = TinyAsrModelManager.InspectInstallation(dstDir);
            Assert.False(after.HasAsrModel);
            Assert.False(after.HasVadModel);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TinyAsrNative_LoadsDllAndReportsVersion10()
    {
        bool ok = TinyAsrNative.EnsureLoaded(out string? err);
        Assert.True(ok, err);
        Assert.Equal(TinyAsrNative.ExpectedApiVersion, TinyAsrNative.tinyasr_version());
    }

    [Fact]
    public void TrayContextMenu_ActiveHostWithSubtitleCallbacks_IncludesSubtitleMicAndQuickTextItems()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string prevLang = AppLocalization.CurrentLanguage;
                try
                {
                    AppLocalization.SetLanguage("zh-CN");
                    bool toggled = false;
                    bool quickText = false;
                    var state = new TrayMenuSnapshot
                    {
                        ActiveRemoteViewerName = "HOST-A",
                        IsHostSubtitleMicActive = true,
                        TranslateHotkey = "Alt×2"
                    };
                    var callbacks = new TrayMenuCallbacks
                    {
                        OnToggleHostSubtitleMic = () => toggled = true,
                        OnSendHostTypedSubtitle = () => quickText = true
                    };

                    var zhMenu = TrayContextMenuBuilder.Build(state, callbacks);
                    var zhItems = zhMenu.Items.OfType<MenuItem>().ToList();
                    Assert.Equal(18, zhItems.Count);
                    Assert.True(zhItems[1].IsCheckable && zhItems[1].IsChecked);
                    Assert.Equal(AppLocalization.T("Str_TrayHostSubtitleMic"), zhItems[1].Header);
                    Assert.Equal(AppLocalization.T("Str_TrayHostSubtitleText"), zhItems[2].Header);
                    zhItems[1].RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent, zhItems[1]));
                    zhItems[2].RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent, zhItems[2]));
                    Assert.True(toggled);
                    Assert.True(quickText);

                    AppLocalization.SetLanguage("en-US");
                    var enMenu = TrayContextMenuBuilder.Build(state, callbacks);
                    var enItems = enMenu.Items.OfType<MenuItem>().ToList();
                    Assert.Equal("Remote Voice Subtitles", enItems[1].Header);
                    Assert.Equal("Send Text Subtitle…", enItems[2].Header);
                }
                finally
                {
                    AppLocalization.SetLanguage(prevLang);
                }
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw failure;
    }

    [Fact]
    public void TinyAsrTranscriptAssembler_SuppressesStraySpacesAfterCjkPunctuationAndBetweenAdjacentCjk()
    {
        var asm = new TinyAsrTranscriptAssembler();

        // Simulate chunk boundary where TinyASR omits join=true after CJK punctuation or between CJK chars
        const string json =
            "[{\"type\":\"commit\",\"words\":[" +
            "{\"text\":\"你好，\",\"start\":0.0,\"end\":0.2}," +
            "{\"text\":\"帮\",\"start\":0.2,\"end\":0.3}," +
            "{\"text\":\"我\",\"start\":0.3,\"end\":0.4}," +
            "{\"text\":\"打开\",\"start\":0.4,\"end\":0.6}," +
            "{\"text\":\"Edge\",\"start\":0.6,\"end\":0.8}," +
            "{\"text\":\"浏览器。\",\"start\":0.8,\"end\":1.1}]}]";

        var events = asm.ProcessEventsJson(json);
        Assert.Single(events);
        Assert.True(events[0].IsFinal);
        Assert.Equal("你好，帮我打开 Edge 浏览器。", events[0].Text);

        // Long continuous multi-sentence partial must roll off old sentences instead of overflowing 3+ lines
        const string longParagraph =
            "从那地去打算正式调整良机等，怎么听谋冉默默说片刻，发现我们挺感兴趣？哎，在家吗！不在家，在什么意呢？气中了，还在送这种，准备回来呀，回坐地铁回来呀。坐地铁过去了啊！赶紧回去多长时间？啊，坐地铁大概40分钟，40分钟我40分钟到你家啊啊！";
        string trimmed = TinyAsrTranscriptAssembler.TrimStreamingCaption(longParagraph, maxUnits: 44);
        Assert.True(TinyAsrTranscriptAssembler.EstimateDisplayUnits(trimmed) <= 44.5);
        Assert.Contains("40分钟到你家", trimmed);
        Assert.DoesNotContain("从那地去", trimmed);
    }

    [Fact]
    public void TinyAsrTranscriptAssembler_FinalizesUnpunctuatedLongCommit_AndTrimsEouAndFlush()
    {
        var asm = new TinyAsrTranscriptAssembler();
        string longNoPunct = new string('一', 52);
        string commitJson = "[{\"type\":\"commit\",\"words\":[{\"text\":\"" + longNoPunct + "\",\"start\":0.0,\"end\":4.0}]}]";
        var events = asm.ProcessEventsJson(commitJson);
        Assert.Single(events);
        Assert.True(events[0].IsFinal);
        Assert.True(asm.CurrentUtteranceId >= 2);
        Assert.True(TinyAsrTranscriptAssembler.EstimateDisplayUnits(events[0].Text) <= 46.5);

        // Verify EOU and FinishAndFlush also stay bounded within the 2-line caption window
        var asm2 = new TinyAsrTranscriptAssembler();
        string midCommit = "[{\"type\":\"commit\",\"words\":[{\"text\":\"" + new string('二', 30) + "\",\"start\":0.0,\"end\":2.0}]}]";
        Assert.Single(asm2.ProcessEventsJson(midCommit));
        var eouEvents = asm2.ProcessEventsJson("[{\"type\":\"eou\",\"at\":2.5,\"p\":0.95}]");
        Assert.Single(eouEvents);
        Assert.True(eouEvents[0].IsFinal);
        Assert.True(TinyAsrTranscriptAssembler.EstimateDisplayUnits(eouEvents[0].Text) <= 46.5);
        Assert.Equal(2, asm2.CurrentUtteranceId);
    }

    [Fact]
    public void SubtitleUtteranceSequencer_StaysStrictlyMonotonic_AcrossTypedSubtitlesAndMicRestarts()
    {
        var seq = new SubtitleUtteranceSequencer();
        var track = new RemoteSubtitleTrackState();
        long msgSeq = 0;

        // 1. User sends a typed subtitle first
        long typed1 = seq.NextTypedUtteranceId();
        track.ApplyUpdate(new RemoteLiveSubtitlePayload
        {
            SpeakerRole = RemoteSubtitleSpeakerRole.Viewer,
            UtteranceId = typed1,
            Sequence = ++msgSeq,
            Text = "先看这里",
            IsFinal = true,
            IsTyped = true
        }, 1000);

        // 2. Voice mic starts (local ASR utterance ID starts at 1) -> must NOT be dropped by track
        long lastLocal = -1;
        long mapped = 0;
        mapped = seq.MapVoiceUtteranceId(1, ref lastLocal, mapped);
        Assert.True(mapped > typed1);
        track.ApplyUpdate(new RemoteLiveSubtitlePayload
        {
            SpeakerRole = RemoteSubtitleSpeakerRole.Viewer,
            UtteranceId = mapped,
            Sequence = ++msgSeq,
            Text = "打开设置",
            IsFinal = false
        }, 1100);
        Assert.Equal("打开设置", track.GetVisibleSnapshot(1150).ViewerText);

        // 3. Another typed subtitle arrives mid-utterance -> subsequent final of local utterance 1 must supersede it
        long typed2 = seq.NextTypedUtteranceId();
        track.ApplyUpdate(new RemoteLiveSubtitlePayload
        {
            SpeakerRole = RemoteSubtitleSpeakerRole.Viewer,
            UtteranceId = typed2,
            Sequence = ++msgSeq,
            Text = "补充文字",
            IsFinal = true,
            IsTyped = true
        }, 1200);
        Assert.Equal("补充文字", track.GetVisibleSnapshot(1250).ViewerText);

        long mappedAfterTyped = seq.MapVoiceUtteranceId(1, ref lastLocal, mapped);
        Assert.True(mappedAfterTyped > typed2);
        track.ApplyUpdate(new RemoteLiveSubtitlePayload
        {
            SpeakerRole = RemoteSubtitleSpeakerRole.Viewer,
            UtteranceId = mappedAfterTyped,
            Sequence = ++msgSeq,
            Text = "打开设置页面。",
            IsFinal = true
        }, 1300);
        Assert.Equal("打开设置页面。", track.GetVisibleSnapshot(1350).ViewerText);

        // 4. Mic stops and restarts (local ASR utterance ID resets to 1 again) -> still monotonic
        long restartedLastLocal = -1;
        long restartedMapped = seq.MapVoiceUtteranceId(1, ref restartedLastLocal, 0);
        Assert.True(restartedMapped > mappedAfterTyped);
    }

    [Fact]
    public void TinyAsrModelManager_ImportLocalFiles_RejectsCorruptNonGzipFile()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "AgyClipTinyAsrCorrupt_" + Guid.NewGuid().ToString("N"));
        string srcDir = Path.Combine(tempRoot, "src");
        string dstDir = Path.Combine(tempRoot, "models");
        Directory.CreateDirectory(srcDir);

        try
        {
            // Plain text disguised as .tzf.gz (e.g. CDN HTML error page or already-decompressed stream)
            string fakeGz = Path.Combine(srcDir, "zh.tzf.gz");
            File.WriteAllText(fakeGz, "<html>502 Bad Gateway</html>");

            var (ok, err, installed) = TinyAsrModelManager.ImportLocalFiles(new[] { fakeGz }, dstDir);
            Assert.False(ok);
            Assert.False(string.IsNullOrWhiteSpace(err));
            Assert.False(installed.HasAsrModel);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void WriteGzipFile(string path, byte[] data)
    {
        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, CompressionMode.Compress);
        gz.Write(data, 0, data.Length);
    }

    private sealed class StaticCapturer : IRemoteScreenCapturer
    {
        public int Width { get; }
        public int Height { get; }
        public int Stride => Width * 4;
        public bool IsHardwareAccelerated => false;
        public bool SupportsSeparateCursor => false;
        public StaticCapturer(int w, int h) { Width = w; Height = h; }
        public CaptureFrameStatus TryCaptureFrame(int timeoutMs, byte[] destinationBgra, List<Rectangle> dirtyRectsOut, out RemoteCapturedCursor? cursorUpdate)
        {
            dirtyRectsOut.Clear();
            cursorUpdate = null;
            return CaptureFrameStatus.NoChange;
        }
        public void Dispose() { }
    }

    private sealed class NoopInjector : IRemoteInputInjector
    {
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
        public bool IsForegroundWindowElevated() => false;
        public bool IsCurrentProcessElevated() => false;
        public bool IsSecureDesktopActive() => false;
        public bool IsSystemElevationActive() => false;
    }
}
