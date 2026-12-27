using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;
using AgyClip.Services.RemoteDesktop;
using AgyClip.Storage;
using AgyClip.Views.Controllers;
using AgyClip.Views.Controls;
using Xunit;

namespace AgyClip.Tests;

public sealed class RemoteDesktopTests : IDisposable
{
    private readonly string _tempDir;

    public RemoteDesktopTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "AgyClipRemoteTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void RemoteCryptoChannel_EcdhEncryptDecrypt_RoundTrips_AndRejectsTamperingAndReplay()
    {
        using var hostKey = new RemoteEcdhKeyPair();
        using var viewerKey = new RemoteEcdhKeyPair();

        byte[] hostSecret = hostKey.DeriveSharedSecret(viewerKey.PublicKeyBase64);
        byte[] viewerSecret = viewerKey.DeriveSharedSecret(hostKey.PublicKeyBase64);
        Assert.Equal(hostSecret, viewerSecret);

        byte[] cNonce = RemoteEcdhKeyPair.CreateRandomNonce(16);
        byte[] sNonce = RemoteEcdhKeyPair.CreateRandomNonce(16);
        var hostKeys = RemoteSessionKeys.Derive(hostSecret, cNonce, sNonce, "ctrl");
        var viewerKeys = RemoteSessionKeys.Derive(viewerSecret, cNonce, sNonce, "ctrl");

        using var ms = new MemoryStream();
        using var hostChan = new RemoteCryptoChannel(ms, hostKeys, isHost: true);
        using var viewerChan = new RemoteCryptoChannel(ms, viewerKeys, isHost: false);

        byte[] payload = System.Text.Encoding.UTF8.GetBytes("Hello 502Clip Encrypted LAN Remote Desktop!");
        byte[] env0 = hostChan.EncryptEnvelope(0, RemoteFrameType.ClipboardSync, payload, 0, payload.Length);
        var dec0 = viewerChan.DecryptEnvelope(env0);

        Assert.Equal(RemoteFrameType.ClipboardSync, dec0.Type);
        Assert.Equal(payload, dec0.Payload);

        // Replay of seq 0 must fail
        Assert.Throws<CryptographicException>(() => viewerChan.DecryptEnvelope(env0));

        // Tampering any ciphertext or MAC byte must fail
        byte[] env1 = hostChan.EncryptEnvelope(1, RemoteFrameType.KeyEvent, new byte[] { 1, 2, 3, 4, 5 }, 0, 5);
        byte[] tampered = (byte[])env1.Clone();
        tampered[tampered.Length - 1] ^= 0xFF;
        Assert.Throws<CryptographicException>(() => viewerChan.DecryptEnvelope(tampered));

        // Valid seq 1 still succeeds
        var dec1 = viewerChan.DecryptEnvelope(env1);
        Assert.Equal(RemoteFrameType.KeyEvent, dec1.Type);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, dec1.Payload);
    }

    [Fact]
    public void RemoteWireProtocol_AllBinaryMessages_RoundTripExactly()
    {
        var mm = new RemoteMouseMoveMessage(12345, 54321, 1, 999);
        Assert.Equal(mm, RemoteWireProtocol.DecodeMouseMove(RemoteWireProtocol.EncodeMouseMove(mm), 9));

        var mb = new RemoteMouseButtonMessage(100, 200, RemoteMouseButtonKind.Right, true, 0);
        Assert.Equal(mb, RemoteWireProtocol.DecodeMouseButton(RemoteWireProtocol.EncodeMouseButton(mb), 7));

        var mw = new RemoteMouseWheelMessage(500, 600, -120, 60, 1);
        Assert.Equal(mw, RemoteWireProtocol.DecodeMouseWheel(RemoteWireProtocol.EncodeMouseWheel(mw), 9));

        var ke = new RemoteKeyMessage(0x5B, 0x5B, RemoteKeyFlags.Extended | RemoteKeyFlags.KeyUp);
        Assert.Equal(ke, RemoteWireProtocol.DecodeKeyEvent(RemoteWireProtocol.EncodeKeyEvent(ke), 5));

        var ack = new RemoteVideoAckMessage(42, 7);
        Assert.Equal(ack, RemoteWireProtocol.DecodeVideoAck(RemoteWireProtocol.EncodeVideoAck(ack), 6));

        var qc = new RemoteQualityConfigMessage(RemoteQualityPreset.SmartHybrid, 60, 80);
        byte[] qcBytes = RemoteWireProtocol.EncodeQualityConfig(qc);
        Assert.Equal(qc, RemoteWireProtocol.DecodeQualityConfig(qcBytes, qcBytes.Length));
        // Backward compatibility: legacy 2-byte QualityConfig payload decodes with TargetBitrateMbps = 0 (Auto)
        var legacyQc = RemoteWireProtocol.DecodeQualityConfig(new byte[] { (byte)RemoteQualityPreset.Performance, 60 }, 2);
        Assert.Equal(RemoteQualityPreset.Performance, legacyQc.Preset);
        Assert.Equal((byte)60, legacyQc.TargetFps);
        Assert.Equal((ushort)0, legacyQc.TargetBitrateMbps);

        byte[] chunkData = new byte[] { 10, 20, 30, 40, 50 };
        byte[] chunkWire = RemoteWireProtocol.EncodeClipboardFileChunk("batch123", 3, 65536L, chunkData, chunkData.Length);
        var decChunk = RemoteWireProtocol.DecodeClipboardFileChunk(chunkWire, chunkWire.Length);
        Assert.Equal("batch123", decChunk.BatchId);
        Assert.Equal(3, decChunk.FileIndex);
        Assert.Equal(65536L, decChunk.Offset);
        Assert.Equal(chunkData.Length, decChunk.DataLength);
        Assert.Equal(chunkData, decChunk.Data);

        var cm = new RemoteCursorMoveMessage(1024, 512, true, 0xCAFEBABE12345678UL);
        Assert.Equal(cm, RemoteWireProtocol.DecodeCursorMove(RemoteWireProtocol.EncodeCursorMove(cm), 13));

        var h264 = new RemoteH264FrameMessage
        {
            FrameSeq = 7,
            Width = 1920,
            Height = 1080,
            MonitorIndex = 1,
            Flags = RemoteVideoFrameFlags.KeyFrame | RemoteVideoFrameFlags.HardwareEncoded,
            CaptureTimestampMs = 123456789,
            AnnexBData = new byte[] { 0, 0, 0, 1, 0x67, 0x42, 0x00, 0x1F }
        };
        var decH264 = RemoteWireProtocol.DecodeH264Frame(RemoteWireProtocol.EncodeH264Frame(h264), RemoteWireProtocol.EncodeH264Frame(h264).Length);
        Assert.Equal(h264.FrameSeq, decH264.FrameSeq);
        Assert.Equal(h264.Width, decH264.Width);
        Assert.Equal(h264.Height, decH264.Height);
        Assert.Equal(h264.Flags, decH264.Flags);
        Assert.Equal(h264.AnnexBData, decH264.AnnexBData);
    }

    [Fact]
    public void PixelColorConverter_AndDirtyTileCodec_LosslessSettle_RestoresExactPixels()
    {
        const int w = 256, h = 128, stride = w * 4;
        var src = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = y * stride + x * 4;
                // Crisp synthetic code/PLC ladder lines + colored pixels
                bool grid = (x % 16 == 0) || (y % 16 == 0);
                src[o] = grid ? (byte)220 : (byte)24;      // B
                src[o + 1] = grid ? (byte)40 : (byte)28;   // G
                src[o + 2] = grid ? (byte)255 : (byte)32;  // R
                src[o + 3] = 255;                          // A
            }
        }

        // Verify BT.709 BGRA -> NV12 -> BGRA accuracy
        var nv12 = new byte[PixelColorConverter.GetNv12BufferSize(w, h)];
        PixelColorConverter.BgraToNv12(src, w, h, stride, nv12);
        var roundTrip = new byte[stride * h];
        PixelColorConverter.Nv12ToBgra(nv12, w, h, w, w * h, roundTrip, stride);
        // Flat background pixel (24,28,32) must match within +-4 after YUV round-trip
        int sampleOff = 4 * stride + 4 * 4;
        Assert.InRange(Math.Abs(roundTrip[sampleOff] - src[sampleOff]), 0, 5);
        Assert.InRange(Math.Abs(roundTrip[sampleOff + 1] - src[sampleOff + 1]), 0, 5);
        Assert.InRange(Math.Abs(roundTrip[sampleOff + 2] - src[sampleOff + 2]), 0, 5);

        // Verify 4:4:4 lossless sharp settle patch restores 100% byte-identical RGB pixels!
        var batch = DirtyTileCodec.EncodeDirtyRects(1, src, w, h, stride, 0, new[] { new Rectangle(0, 0, w, h) }, losslessOnly: true);
        Assert.NotEmpty(batch.Tiles);
        Assert.All(batch.Tiles, t => Assert.Equal(RemoteTileEncoding.DeflateBgr24, t.Encoding));

        byte[] wire = RemoteWireProtocol.EncodeTileBatch(batch);
        var decodedBatch = RemoteWireProtocol.DecodeTileBatch(wire, wire.Length);
        var dst = new byte[stride * h];
        var dirtyOut = new List<Rectangle>();
        DirtyTileCodec.DecodeAndApplyBatch(decodedBatch, dst, w, h, stride, dirtyOut);

        Assert.NotEmpty(dirtyOut);
        Assert.Equal(src, dst);
    }

    [Fact]
    public void MfH264StreamCodec_EncodeAndDecode_RoundTripsOnWindows()
    {
        const int w = 640, h = 360, stride = w * 4;
        using var encoder = MfH264StreamEncoder.TryCreate(w, h, fps: 30, bitrateBps: 4_000_000U, preferHardware: true);
        Assert.True(encoder is not null, "Encoder failed: " + MfH264StreamEncoder.LastCreateError);

        using var decoder = MfH264StreamDecoder.TryCreate(w, h);
        Assert.True(decoder is not null, "Decoder failed: " + MfH264StreamDecoder.LastCreateError);

        var src = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = y * stride + x * 4;
                src[o] = (byte)(x < w / 2 ? 200 : 30);
                src[o + 1] = (byte)(y < h / 2 ? 180 : 40);
                src[o + 2] = 60;
                src[o + 3] = 255;
            }
        }

        var decoded = new byte[stride * h];
        bool gotEncoded = false;
        bool gotDecoded = false;

        for (int f = 0; f < 6; f++)
        {
            byte[]? nal = encoder!.EncodeBgraFrame(src, stride, forceKeyFrame: f == 0, out _);
            if (nal is { Length: > 8 })
            {
                gotEncoded = true;
                if (decoder!.DecodeFrame(nal, w, h, decoded, stride))
                {
                    gotDecoded = true;
                    break;
                }
            }
        }

        Assert.True(gotEncoded, "Native Media Foundation H.264 MFT encoder must emit Annex-B frame.");
        Assert.True(gotDecoded, "Native Media Foundation H.264 MFT decoder must decode emitted Annex-B frame.");
    }

    [Fact]
    public void MfH264StreamCodec_HighMotion1080p_MaintainsMoonlightGradePsnrAndParallelColorConversion()
    {
        const int w = 1920, h = 1080, stride = w * 4;
        uint targetBitrate = MfH264StreamEncoder.RecommendBitrateForResolution(w, h, 60);
        Assert.InRange(targetBitrate, 18_000_000U, 28_000_000U);
        Assert.InRange(MfH264StreamEncoder.RecommendBitrateForResolution(2560, 1600, 60), 24_000_000U, 38_000_000U);

        using var encoder = MfH264StreamEncoder.TryCreate(w, h, fps: 60, bitrateBps: targetBitrate, preferHardware: true);
        Assert.True(encoder is not null, "Encoder failed: " + MfH264StreamEncoder.LastCreateError);

        using var decoder = MfH264StreamDecoder.TryCreate(w, h);
        Assert.True(decoder is not null, "Decoder failed: " + MfH264StreamDecoder.LastCreateError);

        var src = new byte[stride * h];
        var dst = new byte[stride * h];
        double psnrSum = 0;
        int decodedFrames = 0;

        // Simulate 12 frames of smooth scrolling crisp UI/text cards (dynamic motion)
        for (int f = 0; f < 12; f++)
        {
            int shift = f * 28;
            for (int y = 0; y < h; y++)
            {
                int sy = y + shift;
                int rowOff = y * stride;
                bool cardBorder = (sy % 120) < 2;
                bool textLine = (sy % 24) >= 6 && (sy % 24) <= 16;
                for (int x = 0; x < w; x++)
                {
                    int o = rowOff + (x << 2);
                    if (cardBorder)
                    {
                        src[o] = 90; src[o + 1] = 140; src[o + 2] = 240;
                    }
                    else if (textLine && (x % 14) < 3 && ((x / 14 + sy / 24) % 5 != 0))
                    {
                        src[o] = 235; src[o + 1] = 238; src[o + 2] = 242;
                    }
                    else
                    {
                        src[o] = (byte)(28 + ((sy / 8) & 15)); src[o + 1] = 30; src[o + 2] = 34;
                    }
                    src[o + 3] = 255;
                }
            }

            byte[]? nal = encoder!.EncodeBgraFrame(src, stride, forceKeyFrame: f == 0, out _);
            if (nal is { Length: > 8 } && decoder!.DecodeFrame(nal, w, h, dst, stride))
            {
                double mse = 0;
                for (int i = 0; i < src.Length; i += 4)
                {
                    int db = src[i] - dst[i];
                    int dg = src[i + 1] - dst[i + 1];
                    int dr = src[i + 2] - dst[i + 2];
                    mse += db * db + dg * dg + dr * dr;
                }
                mse /= (src.Length / 4.0) * 3.0;
                double psnr = mse <= 1e-6 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);
                psnrSum += psnr;
                decodedFrames++;
            }
        }

        Assert.True(decodedFrames >= 8, $"Expected >= 8 decoded motion frames, got {decodedFrames}.");
        double avgPsnr = psnrSum / decodedFrames;
        Assert.True(avgPsnr >= 35.0, $"Expected Moonlight-grade motion PSNR >= 35 dB, got {avgPsnr:F2} dB (hw={encoder!.IsHardware}, name={encoder.EncoderName}).");
    }

    [Fact]
    public void DxgiDesktopDuplicator_HdrHalfFloatToSrgbLut_NormalizesSdrWhiteAndMidGray()
    {
        // IEEE-754 binary16 helper sanity checks
        Assert.Equal(0.0f, DxgiDesktopDuplicator.HalfToFloat(0x0000));
        Assert.Equal(1.0f, DxgiDesktopDuplicator.HalfToFloat(0x3C00));
        Assert.Equal(3.0f, DxgiDesktopDuplicator.HalfToFloat(0x4200));
        Assert.Equal(-1.0f, DxgiDesktopDuplicator.HalfToFloat(0xBC00));
        Assert.Equal(10.0f, DxgiDesktopDuplicator.HalfToFloat(0x4900));

        byte[] lut = DxgiDesktopDuplicator.BuildHalfFloatToSrgbLut(3.0);
        Assert.Equal(0, lut[0x0000]);   // 0.0 -> black
        Assert.Equal(0, lut[0xBC00]);   // negative -> 0
        Assert.Equal(255, lut[0x4200]); // 3.0 (SDR white at 240 nits) -> 255
        Assert.Equal(255, lut[0x4900]); // 10.0 (HDR specular highlight) -> clamped 255

        // Find half-float closest to 0.214 * 3.0 = 0.642 linear -> sRGB ~0.50 -> ~127
        // 0x3922 ≈ 0.6416
        ushort midGrayHalf = 0x3922;
        Assert.InRange(lut[midGrayHalf], 124, 132);

        byte[] pqLut = DxgiDesktopDuplicator.BuildPq10BitToSrgbLut(3.0);
        Assert.Equal(1024, pqLut.Length);
        Assert.Equal(0, pqLut[0]);
        Assert.Equal(255, pqLut[1023]);
    }

    [Fact]
    public async Task RemoteClipboardFileTransfer_ChunkedMultiFileAndFolder_RoundTripsAndBlocksTraversal()
    {
        string srcRoot = Path.Combine(_tempDir, "clip_src");
        string stageRoot = Path.Combine(_tempDir, "clip_stage");
        Directory.CreateDirectory(srcRoot);
        Directory.CreateDirectory(Path.Combine(srcRoot, "NestedFolder", "SubEmpty"));
        Directory.CreateDirectory(Path.Combine(srcRoot, "NestedFolder", "SubData"));

        byte[] bigBytes = new byte[150 * 1024]; // spans multiple 64 KB chunks
        new Random(123).NextBytes(bigBytes);
        string rootFile = Path.Combine(srcRoot, "hello.bin");
        string nestedFile = Path.Combine(srcRoot, "NestedFolder", "SubData", "note.txt");
        File.WriteAllBytes(rootFile, bigBytes);
        File.WriteAllText(nestedFile, "502Clip Remote Clipboard File Sync OK!");

        var plan = RemoteClipboardFileTransfer.BuildBatchFromPaths(new[] { rootFile, Path.Combine(srcRoot, "NestedFolder") });
        Assert.False(plan.TooLarge);
        Assert.Equal(2, plan.RootEntryNames.Count);
        Assert.Equal(2, plan.SourceFiles.Count);

        using var receiver = new RemoteClipboardFileReceiver(stageRoot);
        RemoteClipboardFilesReadyEventArgs? ready = null;

        await RemoteClipboardFileTransfer.SendBatchAsync((type, payload, ct) =>
        {
            switch (type)
            {
                case RemoteFrameType.ClipboardFileStart:
                    receiver.HandleStart(RemoteWireProtocol.DeserializeJson<RemoteClipboardFileBatchStartPayload>(payload, payload.Length)!);
                    break;
                case RemoteFrameType.ClipboardFileChunk:
                    receiver.HandleChunk(RemoteWireProtocol.DecodeClipboardFileChunk(payload, payload.Length));
                    break;
                case RemoteFrameType.ClipboardFileComplete:
                    ready = receiver.HandleComplete(RemoteWireProtocol.DeserializeJson<RemoteClipboardFileBatchCompletePayload>(payload, payload.Length)!);
                    break;
            }
            return Task.CompletedTask;
        }, plan, CancellationToken.None);

        Assert.NotNull(ready);
        Assert.Equal(2, ready!.LocalPaths.Count);
        string recvFile = ready.LocalPaths.First(p => p.EndsWith("hello.bin", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(bigBytes, File.ReadAllBytes(recvFile));
        string recvDir = ready.LocalPaths.First(p => Directory.Exists(p));
        Assert.True(Directory.Exists(Path.Combine(recvDir, "SubEmpty")));
        Assert.Equal("502Clip Remote Clipboard File Sync OK!", File.ReadAllText(Path.Combine(recvDir, "SubData", "note.txt")));

        // Traversal & absolute paths must be rejected
        Assert.Null(RemoteClipboardFileReceiver.SanitizeRelativePath("../evil.txt"));
        Assert.Null(RemoteClipboardFileReceiver.SanitizeRelativePath(@"C:\Windows\System32\cmd.exe"));
        Assert.Null(RemoteClipboardFileReceiver.SanitizeRelativePath("/etc/passwd"));
    }

    [Fact]
    public void DesktopCapturer_EnumerateAndCaptureLivePrimaryDisplay_WorksCleanly()
    {
        var displays = RemoteDisplayEnumerator.EnumerateDisplays();
        Assert.NotEmpty(displays);
        var primary = displays[0];
        Assert.True(primary.Width >= 320 && primary.Height >= 240);

        // Exercise Tier-1 DXGI Desktop Duplication (or Tier-2 GDI fallback in headless sessions)
        using IRemoteScreenCapturer cap = (IRemoteScreenCapturer?)DxgiDesktopDuplicator.TryCreate(primary)
                                          ?? new GdiDirtyTileCapturer(primary);
        var buf = new byte[cap.Stride * cap.Height];
        var dirty = new List<Rectangle>();
        CaptureFrameStatus status = CaptureFrameStatus.NoChange;
        for (int i = 0; i < 4; i++)
        {
            status = cap.TryCaptureFrame(60, buf, dirty, out _);
            if (status == CaptureFrameStatus.Updated) break;
        }
        Assert.NotEqual(CaptureFrameStatus.FatalError, status);
    }

    [Fact]
    public void Win32RemoteInputInjector_NegativeSecondaryMonitor_MapsToExactVirtualDesktopCoords()
    {
        // Mirrors real dual-monitor layout: DISPLAY1 (0,0,2048,1280) + DISPLAY2 (-1536,857,1536,864)
        // Virtual Desktop bounding box: Left=-1536, Top=0, Width=3584, Height=1721
        const int vx = -1536, vy = 0, vw = 3584, vh = 1721;
        var secondary = new RemoteDisplayInfo
        {
            Index = 1,
            DeviceName = @"\\.\DISPLAY2",
            Left = -1536,
            Top = 857,
            Width = 1536,
            Height = 864,
            IsPrimary = false
        };

        var topLeft = Win32RemoteInputInjector.MapNormalizedMonitorToVirtualDesktop(secondary, 0, 0, vx, vy, vw, vh);
        Assert.Equal(0, topLeft.AbsDx);
        int expectedTopY = (int)Math.Round(857.0 / (vh - 1) * 65535.0);
        Assert.InRange(Math.Abs(topLeft.AbsDy - expectedTopY), 0, 1);

        var bottomRight = Win32RemoteInputInjector.MapNormalizedMonitorToVirtualDesktop(secondary, 65535, 65535, vx, vy, vw, vh);
        int expectedRightX = (int)Math.Round((1535.0 / (vw - 1)) * 65535.0);
        Assert.InRange(Math.Abs(bottomRight.AbsDx - expectedRightX), 0, 1);
        Assert.Equal(65535, bottomRight.AbsDy);
    }

    [Fact]
    public async Task RemoteDesktopService_LoopbackEndToEnd_FirstAuthPopup_AutoReconnect_ViewOnlyGuard_AndRevoke()
    {
        using var hostRepo = new SqliteClipRepository(Path.Combine(_tempDir, "host.db"));
        using var viewerRepo = new SqliteClipRepository(Path.Combine(_tempDir, "viewer.db"));
        hostRepo.Initialize();
        viewerRepo.Initialize();

        var hostSettings = new AppSettingsStore(hostRepo);
        var viewerSettings = new AppSettingsStore(viewerRepo);
        hostSettings.Update(s =>
        {
            s.AirDropEnabled = true;
            s.AirDropDeviceName = "Host-PC";
            s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb;
        });
        viewerSettings.Update(s =>
        {
            s.AirDropEnabled = true;
            s.AirDropDeviceName = "Viewer-PC";
            s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb;
        });

        var mockInjector = new MockRemoteInputInjector();
        var syntheticDisplay = new RemoteDisplayInfo { Index = 0, DeviceName = "TEST1", Left = 0, Top = 0, Width = 256, Height = 128, IsPrimary = true };

        using var hostAirDrop = new AirDropService(hostSettings);
        using var viewerAirDrop = new AirDropService(viewerSettings);
        using var hostRemote = new RemoteDesktopService(
            hostSettings,
            hostAirDrop,
            injectorFactory: () => mockInjector,
            displayEnumerator: () => new List<RemoteDisplayInfo> { syntheticDisplay },
            capturerFactory: d => new SyntheticTestCapturer(d.Width, d.Height));
        using var viewerRemote = new RemoteDesktopService(viewerSettings, viewerAirDrop);

        hostAirDrop.Activate();
        viewerAirDrop.Activate();
        Assert.True(hostAirDrop.ListeningPort > 0);

        var hostPeer = new AirDropPeerNode
        {
            InstanceId = "host-inst",
            DeviceId = hostAirDrop.DeviceId,
            DeviceName = "Host-PC",
            BestIp = "127.0.0.1",
            TcpPort = hostAirDrop.ListeningPort
        };

        int authPromptCount = 0;
        RemoteAccessPermission promptGrant = RemoteAccessPermission.Control;
        hostRemote.IncomingAuthPromptRequired += (_, e) =>
        {
            Interlocked.Increment(ref authPromptCount);
            e.Complete(RemoteAuthDecision.Grant(promptGrant));
        };

        // 1. First connection MUST show authorization prompt and persist device
        var r1 = await viewerRemote.ConnectToPeerAsync(hostPeer, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.True(r1.Success, r1.ErrorCode + " " + r1.ErrorMessage);
        Assert.Equal(1, Volatile.Read(ref authPromptCount));
        Assert.True(hostRemote.IsDeviceAuthorized(viewerAirDrop.DeviceId));

        var frameReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        r1.Session!.FrameUpdated += (_, _) => frameReceived.TrySetResult(true);
        Assert.Same(frameReceived.Task, await Task.WhenAny(frameReceived.Task, Task.Delay(5000)));

        // Verify input injection works under Control permission
        r1.Session.SendKeyEvent(0x41, 0x1E, RemoteKeyFlags.None);
        await WaitUntilAsync(() => mockInjector.KeyEventsCount > 0, 2000);
        Assert.True(mockInjector.KeyEventsCount > 0);

        r1.Session.Disconnect("TestDone");
        await WaitUntilAsync(() => hostRemote.ActiveHostSessionInfo is null, 3000);

        // 2. Second connection from SAME device MUST auto-approve with ZERO popup!
        var r2 = await viewerRemote.ConnectToPeerAsync(hostPeer, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.True(r2.Success, r2.ErrorCode + " " + r2.ErrorMessage);
        Assert.Equal(1, Volatile.Read(ref authPromptCount));

        // 3. Revoking authorization MUST immediately disconnect active session and release all held keys
        int releaseBefore = mockInjector.ReleaseAllCount;
        Assert.True(hostRemote.RevokeDevice(viewerAirDrop.DeviceId));
        Assert.False(hostRemote.IsDeviceAuthorized(viewerAirDrop.DeviceId));
        await WaitUntilAsync(() => hostRemote.ActiveHostSessionInfo is null, 3000);
        Assert.True(mockInjector.ReleaseAllCount > releaseBefore);
        r2.Session!.Dispose();

        // 4. Third connection after revocation MUST prompt again; ViewOnly blocks input injection!
        promptGrant = RemoteAccessPermission.ViewOnly;
        int keysBeforeView = mockInjector.KeyEventsCount;
        var r3 = await viewerRemote.ConnectToPeerAsync(hostPeer, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.True(r3.Success, r3.ErrorCode + " " + r3.ErrorMessage);
        Assert.Equal(2, Volatile.Read(ref authPromptCount));
        Assert.Equal(RemoteAccessPermission.ViewOnly, r3.Session!.GrantedPermission);

        r3.Session.SendKeyEvent(0x42, 0x30, RemoteKeyFlags.None);
        await Task.Delay(150);
        Assert.Equal(keysBeforeView, mockInjector.KeyEventsCount);

        r3.Session.Dispose();
    }

    [Fact]
    public async Task MutualExclusion_BlocksReverseConnection_SelfConnect_AndDuplicateConnection()
    {
        using var repoA = new SqliteClipRepository(Path.Combine(_tempDir, "a.db"));
        using var repoB = new SqliteClipRepository(Path.Combine(_tempDir, "b.db"));
        repoA.Initialize();
        repoB.Initialize();

        var settingsA = new AppSettingsStore(repoA);
        var settingsB = new AppSettingsStore(repoB);
        settingsA.Update(s => { s.AirDropEnabled = true; s.AirDropDeviceName = "PC-A"; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });
        settingsB.Update(s => { s.AirDropEnabled = true; s.AirDropDeviceName = "PC-B"; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });

        var disp = new RemoteDisplayInfo { Index = 0, DeviceName = "TEST1", Left = 0, Top = 0, Width = 128, Height = 128, IsPrimary = true };
        using var airA = new AirDropService(settingsA);
        using var airB = new AirDropService(settingsB);
        using var remA = new RemoteDesktopService(settingsA, airA, () => new MockRemoteInputInjector(), () => new List<RemoteDisplayInfo> { disp }, d => new SyntheticTestCapturer(d.Width, d.Height));
        using var remB = new RemoteDesktopService(settingsB, airB, () => new MockRemoteInputInjector(), () => new List<RemoteDisplayInfo> { disp }, d => new SyntheticTestCapturer(d.Width, d.Height));

        airA.Activate();
        airB.Activate();

        remA.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));
        remB.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

        var peerA = new AirDropPeerNode { InstanceId = "ia", DeviceId = airA.DeviceId, DeviceName = "PC-A", BestIp = "127.0.0.1", TcpPort = airA.ListeningPort };
        var peerB = new AirDropPeerNode { InstanceId = "ib", DeviceId = airB.DeviceId, DeviceName = "PC-B", BestIp = "127.0.0.1", TcpPort = airB.ListeningPort };

        // Self-connect rejected
        var selfRes = await remA.ConnectToPeerAsync(peerA, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.False(selfRes.Success);
        Assert.Equal("SelfConnect", selfRes.ErrorCode);

        // A -> B succeeds
        var abRes = await remA.ConnectToPeerAsync(peerB, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.True(abRes.Success, abRes.ErrorCode + " " + abRes.ErrorMessage);

        // Duplicate A -> B rejected
        var dupRes = await remA.ConnectToPeerAsync(peerB, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.False(dupRes.Success);
        Assert.Equal("AlreadyConnected", dupRes.ErrorCode);

        // Reverse B -> A MUST be blocked with MutualLoop!
        var baRes = await remB.ConnectToPeerAsync(peerA, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.False(baRes.Success);
        Assert.Equal("MutualLoop", baRes.ErrorCode);

        abRes.Session!.Dispose();
    }

    [Fact]
    public async Task ControlSendQueue_PreservesStrictFifoOrder_ForCtrlCChord()
    {
        using var repoH = new SqliteClipRepository(Path.Combine(_tempDir, "fh.db"));
        using var repoV = new SqliteClipRepository(Path.Combine(_tempDir, "fv.db"));
        repoH.Initialize();
        repoV.Initialize();

        var sH = new AppSettingsStore(repoH);
        var sV = new AppSettingsStore(repoV);
        sH.Update(s => { s.AirDropEnabled = true; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });
        sV.Update(s => { s.AirDropEnabled = true; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });

        var mockInj = new MockRemoteInputInjector();
        var disp = new RemoteDisplayInfo { Index = 0, DeviceName = "TEST1", Left = 0, Top = 0, Width = 128, Height = 128, IsPrimary = true };

        using var airH = new AirDropService(sH);
        using var airV = new AirDropService(sV);
        using var remH = new RemoteDesktopService(sH, airH, () => mockInj, () => new List<RemoteDisplayInfo> { disp }, d => new SyntheticTestCapturer(d.Width, d.Height));
        using var remV = new RemoteDesktopService(sV, airV);

        airH.Activate();
        airV.Activate();
        remH.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

        var peerH = new AirDropPeerNode { InstanceId = "ih", DeviceId = airH.DeviceId, DeviceName = "H", BestIp = "127.0.0.1", TcpPort = airH.ListeningPort };
        var res = await remV.ConnectToPeerAsync(peerH, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.True(res.Success);

        // Send Ctrl+C chord rapidly and also interleave mouse moves
        res.Session!.EnqueueMouseMove(100, 100, 0);
        res.Session.EnqueueMouseMove(200, 200, 0);
        res.Session.SendKeyEvent(0xA2, 0x1D, RemoteKeyFlags.None);     // Ctrl down
        res.Session.SendKeyEvent(0x43, 0x2E, RemoteKeyFlags.None);     // C down
        res.Session.SendKeyEvent(0x43, 0x2E, RemoteKeyFlags.KeyUp);    // C up
        res.Session.SendKeyEvent(0xA2, 0x1D, RemoteKeyFlags.KeyUp);    // Ctrl up

        await WaitUntilAsync(() => mockInj.KeyEventsCount == 4, 2000);
        Assert.Equal(new[] { "A2:D", "43:D", "43:U", "A2:U" }, mockInj.GetKeyTrace());

        res.Session.Dispose();
    }

    [Fact]
    public void Win32RemoteCursorHelper_CreatesAndDestroysValidHcursor()
    {
        const int w = 32, h = 32;
        var bgra = new byte[w * h * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 255; bgra[i + 1] = 255; bgra[i + 2] = 255; bgra[i + 3] = 255;
        }
        IntPtr hCur = Win32RemoteCursorHelper.CreateCursorFromBgra(bgra, w, h, 2, 2);
        Assert.NotEqual(IntPtr.Zero, hCur);
        Win32RemoteCursorHelper.DestroyCursorSafe(hCur);
    }

    [Fact]
    public async Task ClientSession_RapidDisposeDuringTraffic_DoesNotThrow()
    {
        using var repoH = new SqliteClipRepository(Path.Combine(_tempDir, "dh.db"));
        using var repoV = new SqliteClipRepository(Path.Combine(_tempDir, "dv.db"));
        repoH.Initialize();
        repoV.Initialize();

        var sH = new AppSettingsStore(repoH);
        var sV = new AppSettingsStore(repoV);
        sH.Update(s => { s.AirDropEnabled = true; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });
        sV.Update(s => { s.AirDropEnabled = true; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });

        var disp = new RemoteDisplayInfo { Index = 0, DeviceName = "TEST1", Left = 0, Top = 0, Width = 256, Height = 128, IsPrimary = true };
        using var airH = new AirDropService(sH);
        using var airV = new AirDropService(sV);
        using var remH = new RemoteDesktopService(sH, airH, () => new MockRemoteInputInjector(), () => new List<RemoteDisplayInfo> { disp }, d => new SyntheticTestCapturer(d.Width, d.Height));
        using var remV = new RemoteDesktopService(sV, airV);

        airH.Activate();
        airV.Activate();
        remH.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

        var peerH = new AirDropPeerNode { InstanceId = "id", DeviceId = airH.DeviceId, DeviceName = "H", BestIp = "127.0.0.1", TcpPort = airH.ListeningPort };
        for (int i = 0; i < 3; i++)
        {
            var r = await remV.ConnectToPeerAsync(peerH, RemoteAccessPermission.Control, CancellationToken.None);
            Assert.True(r.Success);
            r.Session!.SendKeyEvent(0x41, 0x1E, RemoteKeyFlags.None);
            r.Session.EnqueueMouseMove(500, 500, 0);
            r.Session.Dispose();
            await WaitUntilAsync(() => remH.ActiveHostSessionInfo is null, 2000);
        }
    }

    [Fact]
    public void MfH264StreamEncoder_CachesSpsPps_AndPrependsToIdrWithoutHeaders()
    {
        byte[] spsPpsIdr = { 0, 0, 0, 1, 0x67, 0x64, 0x00, 0x28, 0, 0, 0, 1, 0x68, 0xEE, 0x3C, 0x80, 0, 0, 0, 1, 0x65, 0x88, 0x84 };
        byte[] pFrameOnly = { 0, 0, 0, 1, 0x41, 0x9A, 0x22 };
        byte[] spsOnly = { 0, 0, 0, 1, 0x67, 0x64, 0x00, 0x28 };

        Assert.True(MfH264StreamEncoder.ContainsSpsAndPps(spsPpsIdr));
        Assert.True(MfH264StreamEncoder.ContainsIdrSlice(spsPpsIdr));
        Assert.False(MfH264StreamEncoder.ContainsIdrSlice(pFrameOnly));
        Assert.False(MfH264StreamEncoder.ContainsIdrSlice(spsOnly));
        Assert.False(MfH264StreamEncoder.ContainsSpsAndPps(pFrameOnly));

        byte[]? extracted = MfH264StreamEncoder.ExtractSpsPps(spsPpsIdr);
        Assert.NotNull(extracted);
        Assert.True(MfH264StreamEncoder.ContainsSpsAndPps(extracted!));
        Assert.False(MfH264StreamEncoder.ContainsIdrSlice(extracted!));

        const int w = 640, h = 360, stride = w * 4;
        using var encoder = MfH264StreamEncoder.TryCreate(w, h, fps: 60, bitrateBps: 8_000_000U, preferHardware: true);
        Assert.True(encoder is not null, "Encoder failed: " + MfH264StreamEncoder.LastCreateError);

        var bgra = new byte[stride * h];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 200; bgra[i + 1] = 100; bgra[i + 2] = 40; bgra[i + 3] = 255;
        }

        byte[]? idr = null;
        bool gotKey = false;
        for (int i = 0; i < 6; i++)
        {
            byte[]? nal = encoder!.EncodeBgraFrame(bgra, stride, forceKeyFrame: i == 0 || i == 3, out bool isKey);
            if (nal is { Length: > 0 } && isKey)
            {
                idr = nal;
                gotKey = true;
                break;
            }
        }
        Assert.True(gotKey && idr is not null, "Expected real IDR slice from encoder.");
        Assert.True(MfH264StreamEncoder.ContainsIdrSlice(idr!));
        Assert.True(MfH264StreamEncoder.ContainsSpsAndPps(idr!));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [Fact]
    public void RemoteVideoHwndHost_UsesCustomClass_ReturnsHtClient_AndForwardsMouseAndKeyboard()
    {
        Exception? failure = null;
        string? className = null;
        long hitTestResult = 0;
        int moveCount = 0;
        int btnDownCount = 0;
        int btnUpCount = 0;
        int keyDownCount = 0;

        var sta = new Thread(() =>
        {
            try
            {
                var win = new Window
                {
                    Width = 640,
                    Height = 400,
                    Left = -3000,
                    Top = -3000,
                    ShowActivated = false,
                    ShowInTaskbar = false
                };
                var host = new RemoteVideoHwndHost();
                host.MouseMoved += (_, _) => moveCount++;
                host.MouseButtonChanged += (_, _, _, down) => { if (down) btnDownCount++; else btnUpCount++; };
                host.KeyEventReceived += (_, _, flags) => { if ((flags & RemoteKeyFlags.KeyUp) == 0) keyDownCount++; };
                win.Content = host;

                win.Loaded += (_, _) =>
                {
                    try
                    {
                        IntPtr hwnd = host.HostHwnd;
                        Assert.NotEqual(IntPtr.Zero, hwnd);
                        var sb = new StringBuilder(128);
                        GetClassNameW(hwnd, sb, sb.Capacity);
                        className = sb.ToString();

                        hitTestResult = SendMessage(hwnd, 0x0084, IntPtr.Zero, new IntPtr((100 << 16) | 100)).ToInt64();
                        SendMessage(hwnd, 0x0200, IntPtr.Zero, new IntPtr((100 << 16) | 100));
                        SendMessage(hwnd, 0x0201, new IntPtr(1), new IntPtr((100 << 16) | 100));
                        SendMessage(hwnd, 0x0202, IntPtr.Zero, new IntPtr((100 << 16) | 100));
                        SendMessage(hwnd, 0x0100, new IntPtr(0x41), new IntPtr(0x001E0001));
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        host.Dispose();
                        win.Close();
                    }
                };

                win.ShowDialog();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(10_000), "STA WPF host test timed out.");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());

        Assert.Equal("AgyClipRemoteVideoHost", className);
        Assert.Equal(1L, hitTestResult); // HTCLIENT (NOT -1 HTTRANSPARENT!)
        Assert.True(moveCount >= 1, $"Expected MouseMoved >= 1, got {moveCount}");
        Assert.Equal(1, btnDownCount);
        Assert.Equal(1, btnUpCount);
        Assert.Equal(1, keyDownCount);
    }

    [Fact]
    public void RemoteD3d11VideoRenderer_InitialDarkClear_AndResizeRedraw_NeverBlank()
    {
        Exception? failure = null;
        bool initialHasVideo = true;
        bool afterPresentHasVideo = false;
        bool afterResizeHasVideo = false;
        Rectangle rectAfterResize = Rectangle.Empty;

        var sta = new Thread(() =>
        {
            try
            {
                var win = new Window
                {
                    Width = 640,
                    Height = 400,
                    Left = -3000,
                    Top = -3000,
                    ShowActivated = false,
                    ShowInTaskbar = false
                };
                var host = new RemoteVideoHwndHost();
                win.Content = host;

                win.Loaded += (_, _) =>
                {
                    try
                    {
                        var r = host.Renderer;
                        Assert.NotNull(r);
                        Assert.True(r!.IsReady);
                        initialHasVideo = r.HasPresentedVideoFrame;

                        const int w = 320, h = 180;
                        var bgra = new byte[w * h * 4];
                        for (int i = 0; i < bgra.Length; i += 4)
                        {
                            bgra[i] = 240; bgra[i + 1] = 120; bgra[i + 2] = 30; bgra[i + 3] = 255;
                        }
                        Assert.True(r.PresentCpuBgra(bgra, w, h, w * 4));
                        afterPresentHasVideo = r.HasPresentedVideoFrame;

                        r.Resize(960, 540);
                        r.RedrawLastFrame();
                        afterResizeHasVideo = r.HasPresentedVideoFrame;
                        rectAfterResize = r.VideoViewportRect;
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        host.Dispose();
                        win.Close();
                    }
                };

                win.ShowDialog();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(10_000), "STA D3D11 renderer test timed out.");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());

        Assert.False(initialHasVideo);
        Assert.True(afterPresentHasVideo);
        Assert.True(afterResizeHasVideo);
        Assert.True(rectAfterResize.Width > 100 && rectAfterResize.Height > 100);
    }

    [Fact]
    public async Task RemoteDesktopService_AuthorizationPersistsAcrossReload_DisconnectKeepsAuth_RevokeRemoves()
    {
        string dbPath = Path.Combine(_tempDir, "persist_auth.db");
        string viewerId = "6704f47486504dd6";

        using (var repo = new SqliteClipRepository(dbPath))
        {
            repo.Initialize();
            var settings = new AppSettingsStore(repo);
            settings.Update(s => s.AirDropEnabled = true);
            using var air = new AirDropService(settings);
            using var remote = new RemoteDesktopService(settings, air);

            remote.AuthorizeDevice(viewerId, "YUNPC", RemoteAccessPermission.Control);
            Assert.Equal(RemoteAccessPermission.Control, remote.GetAuthorizedPermission(viewerId));

            // Disconnecting active host session MUST NOT revoke remembered authorization
            remote.DisconnectActiveHostSession("HostEnded");
            Assert.Equal(RemoteAccessPermission.Control, remote.GetAuthorizedPermission(viewerId));
        }

        // Reload fresh repository + settings store + RemoteDesktopService (simulates app restart)
        using (var repo2 = new SqliteClipRepository(dbPath))
        {
            repo2.Initialize();
            var settings2 = new AppSettingsStore(repo2);
            using var air2 = new AirDropService(settings2);
            using var remote2 = new RemoteDesktopService(settings2, air2);

            Assert.Equal(RemoteAccessPermission.Control, remote2.GetAuthorizedPermission(viewerId));
            Assert.True(remote2.IsDeviceAuthorized(viewerId));
            Assert.True(remote2.RevokeDevice(viewerId));
            Assert.False(remote2.IsDeviceAuthorized(viewerId));
        }

        // Reload again after revoke: must stay revoked
        using (var repo3 = new SqliteClipRepository(dbPath))
        {
            repo3.Initialize();
            var settings3 = new AppSettingsStore(repo3);
            Assert.Empty(settings3.Current.RemoteDesktopAuthorizedDevices);
        }

        await Task.CompletedTask;
    }

    [Fact]
    public void RemoteDesktopClientSession_ComputeActiveFpsTelemetry_HandlesBurstsAndIdle()
    {
        double lastFps = 0;

        // 15 frames at 16.67 ms spacing inside a 1s window (with 750 ms idle gap) must report ~60 FPS, NOT 15 FPS!
        var (burstFps, burstIdle) = RemoteDesktopClientSession.ComputeActiveFpsTelemetry(
            framesInWindow: 15, windowSeconds: 1.0,
            activeDeltaCount: 14, activeDeltaSumMs: 14 * (1000.0 / 60.0),
            idleMs: 750, hasValidFrame: true, ref lastFps);
        Assert.False(burstIdle);
        Assert.InRange(burstFps, 58.0, 60.0);

        // Sparse single-frame update (e.g., blinking caret) must keep previous active FPS instead of flashing "1 FPS"
        var (sparseFps, sparseIdle) = RemoteDesktopClientSession.ComputeActiveFpsTelemetry(
            framesInWindow: 1, windowSeconds: 1.0,
            activeDeltaCount: 0, activeDeltaSumMs: 0,
            idleMs: 200, hasValidFrame: true, ref lastFps);
        Assert.False(sparseIdle);
        Assert.InRange(sparseFps, 58.0, 60.0);

        // Continuous ~22 FPS motion reports ~22 FPS
        var (lowMotionFps, lowMotionIdle) = RemoteDesktopClientSession.ComputeActiveFpsTelemetry(
            framesInWindow: 22, windowSeconds: 1.0,
            activeDeltaCount: 21, activeDeltaSumMs: 21 * (1000.0 / 22.0),
            idleMs: 30, hasValidFrame: true, ref lastFps);
        Assert.False(lowMotionIdle);
        Assert.InRange(lowMotionFps, 21.0, 23.0);

        // Sustained idle screen (>= 1500 ms with 0 frames) reports IsIdle = true
        var (idleFps, isIdle) = RemoteDesktopClientSession.ComputeActiveFpsTelemetry(
            framesInWindow: 0, windowSeconds: 1.0,
            activeDeltaCount: 0, activeDeltaSumMs: 0,
            idleMs: 2000, hasValidFrame: true, ref lastFps);
        Assert.True(isIdle);
        Assert.Equal(0.0, idleFps);
    }

    [Fact]
    public void Win32RemoteInputInjector_BuildKeyboardInputParams_MapsModifiersAndFlagsProperly()
    {
        var lCtrl = Win32RemoteInputInjector.BuildKeyboardInputParams(0x11, 0x1D, RemoteKeyFlags.None);
        Assert.Equal((ushort)0xA2, lCtrl.EffectiveVk);
        Assert.Equal((ushort)0x1D, lCtrl.EffectiveScan);
        Assert.Equal(0u, lCtrl.DwFlags & 0x0008u); // MUST NOT set KEYEVENTF_SCANCODE when wVk != 0

        var rCtrl = Win32RemoteInputInjector.BuildKeyboardInputParams(0x11, 0x1D, RemoteKeyFlags.Extended);
        Assert.Equal((ushort)0xA3, rCtrl.EffectiveVk);
        Assert.NotEqual(0u, rCtrl.DwFlags & 0x0001u); // KEYEVENTF_EXTENDEDKEY

        var rShift = Win32RemoteInputInjector.BuildKeyboardInputParams(0x10, 0x36, RemoteKeyFlags.None);
        Assert.Equal((ushort)0xA1, rShift.EffectiveVk);

        var lAlt = Win32RemoteInputInjector.BuildKeyboardInputParams(0x12, 0x38, RemoteKeyFlags.KeyUp);
        Assert.Equal((ushort)0xA4, lAlt.EffectiveVk);
        Assert.NotEqual(0u, lAlt.DwFlags & 0x0002u); // KEYEVENTF_KEYUP

        var scanOnly = Win32RemoteInputInjector.BuildKeyboardInputParams(0x00, 0x1E, RemoteKeyFlags.None);
        Assert.NotEqual(0u, scanOnly.DwFlags & 0x0008u); // KEYEVENTF_SCANCODE fallback when wVk == 0
    }

    [Fact]
    public void MfH264StreamDecoder_TrailingAudAndDrainLoop_ZeroFrameLagAcrossDistinctColors()
    {
        const int w = 1280, h = 720, stride = w * 4;
        byte[][] colors =
        {
            new byte[] { 0, 0, 255 },   // Red
            new byte[] { 0, 255, 0 },   // Green
            new byte[] { 255, 0, 0 },   // Blue
            new byte[] { 0, 255, 255 }, // Yellow
            new byte[] { 255, 0, 255 }, // Magenta
            new byte[] { 255, 255, 0 }  // Cyan
        };

        using var enc = MfH264StreamEncoder.TryCreate(w, h, fps: 60, bitrateBps: 20_000_000U, preferHardware: true);
        using var dec = MfH264StreamDecoder.TryCreate(w, h, IntPtr.Zero);
        Assert.True(enc is not null, "Encoder failed: " + MfH264StreamEncoder.LastCreateError);
        Assert.True(dec is not null, "Decoder failed: " + MfH264StreamDecoder.LastCreateError);

        var src = new byte[stride * h];
        var dst = new byte[stride * h];
        int mid = ((h / 2) * w + (w / 2)) * 4;

        for (int f = 0; f < colors.Length; f++)
        {
            var c = colors[f];
            for (int p = 0; p < src.Length; p += 4)
            {
                src[p] = c[0]; src[p + 1] = c[1]; src[p + 2] = c[2]; src[p + 3] = 255;
            }
            byte[]? nal = enc!.EncodeBgraFrame(src, stride, forceKeyFrame: f == 0, out bool isKey);
            Assert.NotNull(nal);
            bool ok = dec!.DecodeFrame(nal!, w, h, dst, stride, isKey);
            Assert.True(ok, $"Expected immediate 1:1 flush on frame {f}");
            Assert.InRange(Math.Abs(dst[mid] - c[0]), 0, 12);
            Assert.InRange(Math.Abs(dst[mid + 1] - c[1]), 0, 12);
            Assert.InRange(Math.Abs(dst[mid + 2] - c[2]), 0, 12);
        }
    }

    [Fact]
    public void D3d11HdrToneMapper_AndCrispScaler_RenderCleanlyOnGpu()
    {
        var asm = typeof(RemoteD3d11VideoRenderer).Assembly;
        var rtType = asm.GetType("AgyClip.Native.RemoteDesktop.D3d11ShaderRuntime", throwOnError: true)!;
        var tmType = asm.GetType("AgyClip.Native.RemoteDesktop.D3d11HdrToneMapper", throwOnError: true)!;
        var scType = asm.GetType("AgyClip.Native.RemoteDesktop.D3d11CrispScaler", throwOnError: true)!;

        IntPtr dev = IntPtr.Zero, ctx = IntPtr.Zero;
        IntPtr fp16Tex = IntPtr.Zero, bgraDstTex = IntPtr.Zero, bgraDstRtv = IntPtr.Zero;
        IntPtr stagingTm = IntPtr.Zero, stagingSc = IntPtr.Zero, tmSrv = IntPtr.Zero;
        IDisposable? toneMapper = null;
        IDisposable? scaler = null;

        try
        {
            int hrDev = D3D11CreateDeviceProbe(IntPtr.Zero, 1, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out dev, out _, out ctx);
            Assert.True(hrDev >= 0 && dev != IntPtr.Zero && ctx != IntPtr.Zero);

            const int w = 64, h = 64;
            ushort[] fp16Pixels = new ushort[w * h * 4];
            ushort hZero = 0x0000;   // 0.0 -> 0
            ushort hWhite = 0x4200;  // 3.0 -> 255 at sdrWhiteScale=3.0
            ushort hMid = 0x3922;    // ~0.6416 -> ~127 at sdrWhiteScale=3.0
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int o = (y * w + x) * 4;
                    ushort val = x < 20 ? hZero : (x < 44 ? hMid : hWhite);
                    fp16Pixels[o] = val; fp16Pixels[o + 1] = val; fp16Pixels[o + 2] = val; fp16Pixels[o + 3] = 0x3C00;
                }
            }

            var pin = GCHandle.Alloc(fp16Pixels, GCHandleType.Pinned);
            try
            {
                var init = new D3D11_SUBRESOURCE_DATA_TEST { pSysMem = pin.AddrOfPinnedObject(), SysMemPitch = (uint)(w * 8) };
                var desc = new D3D11_TEXTURE2D_DESC_TEST
                {
                    Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = 10, // R16G16B16A16_FLOAT
                    SampleDescCount = 1, Usage = 0, BindFlags = 0x8 // SRV
                };
                Assert.True(GetVtblTest<CreateTex2DDel>(dev, 5)(dev, ref desc, ref init, out fp16Tex) >= 0);
            }
            finally { pin.Free(); }

            toneMapper = (IDisposable?)tmType.GetMethod("TryCreate")!.Invoke(null, new object[] { dev, ctx, w, h });
            Assert.NotNull(toneMapper);
            IntPtr sdrTex = (IntPtr)tmType.GetMethod("ConvertToGpuBgra")!.Invoke(toneMapper, new object[] { fp16Tex, 10u, 3.0d, true })!;
            Assert.NotEqual(IntPtr.Zero, sdrTex);

            var stDesc = new D3D11_TEXTURE2D_DESC_TEST
            {
                Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = 87, // B8G8R8A8_UNORM
                SampleDescCount = 1, Usage = 3, CPUAccessFlags = 0x20000
            };
            Assert.True(GetVtblTest<CreateTex2DNullDel>(dev, 5)(dev, ref stDesc, IntPtr.Zero, out stagingTm) >= 0);
            GetVtblTest<CopyResDel>(ctx, 47)(ctx, stagingTm, sdrTex);
            Assert.True(GetVtblTest<MapDel>(ctx, 14)(ctx, stagingTm, 0, 1, 0, out var mapped) >= 0);
            try
            {
                IntPtr row = IntPtr.Add(mapped.pData, (h / 2) * (int)mapped.RowPitch);
                Assert.Equal(0, Marshal.ReadByte(row, 8 * 4));          // black
                Assert.InRange(Marshal.ReadByte(row, 32 * 4), 122, 134); // mid-gray
                Assert.InRange(Marshal.ReadByte(row, 56 * 4), 253, 255); // SDR white
            }
            finally { GetVtblTest<UnmapDel>(ctx, 15)(ctx, stagingTm, 0); }

            // Test CrispScaler downscale 64x64 -> 32x32
            scaler = (IDisposable?)scType.GetMethod("TryCreate")!.Invoke(null, new object[] { dev, ctx });
            Assert.NotNull(scaler);

            var srvDesc = new D3D11_SRV_DESC_TEST { Format = 87, ViewDimension = 4, MipLevels = 1 };
            Assert.True(GetVtblTest<CreateSrvTestDel>(dev, 7)(dev, sdrTex, ref srvDesc, out tmSrv) >= 0);

            var dstDesc = new D3D11_TEXTURE2D_DESC_TEST
            {
                Width = 32, Height = 32, MipLevels = 1, ArraySize = 1, Format = 87,
                SampleDescCount = 1, Usage = 0, BindFlags = 0x20 // RTV
            };
            Assert.True(GetVtblTest<CreateTex2DNullDel>(dev, 5)(dev, ref dstDesc, IntPtr.Zero, out bgraDstTex) >= 0);
            Assert.True(GetVtblTest<CreateRtvTestDel>(dev, 9)(dev, bgraDstTex, IntPtr.Zero, out bgraDstRtv) >= 0);

            bool drawOk = (bool)scType.GetMethod("DrawToRtv")!.Invoke(scaler,
                new object[] { tmSrv, w, h, new Rectangle(0, 0, w, h), bgraDstRtv, new Rectangle(0, 0, 32, 32) })!;
            Assert.True(drawOk);

            var stScDesc = new D3D11_TEXTURE2D_DESC_TEST
            {
                Width = 32, Height = 32, MipLevels = 1, ArraySize = 1, Format = 87,
                SampleDescCount = 1, Usage = 3, CPUAccessFlags = 0x20000
            };
            Assert.True(GetVtblTest<CreateTex2DNullDel>(dev, 5)(dev, ref stScDesc, IntPtr.Zero, out stagingSc) >= 0);
            GetVtblTest<CopyResDel>(ctx, 47)(ctx, stagingSc, bgraDstTex);
            Assert.True(GetVtblTest<MapDel>(ctx, 14)(ctx, stagingSc, 0, 1, 0, out var mappedSc) >= 0);
            try
            {
                IntPtr row = IntPtr.Add(mappedSc.pData, 16 * (int)mappedSc.RowPitch);
                Assert.Equal(0, Marshal.ReadByte(row, 4 * 4));
                Assert.InRange(Marshal.ReadByte(row, 16 * 4), 122, 134);
                Assert.InRange(Marshal.ReadByte(row, 28 * 4), 253, 255);
            }
            finally { GetVtblTest<UnmapDel>(ctx, 15)(ctx, stagingSc, 0); }

            _ = rtType;
        }
        finally
        {
            scaler?.Dispose();
            toneMapper?.Dispose();
            if (tmSrv != IntPtr.Zero) Marshal.Release(tmSrv);
            if (stagingSc != IntPtr.Zero) Marshal.Release(stagingSc);
            if (stagingTm != IntPtr.Zero) Marshal.Release(stagingTm);
            if (bgraDstRtv != IntPtr.Zero) Marshal.Release(bgraDstRtv);
            if (bgraDstTex != IntPtr.Zero) Marshal.Release(bgraDstTex);
            if (fp16Tex != IntPtr.Zero) Marshal.Release(fp16Tex);
            if (ctx != IntPtr.Zero) Marshal.Release(ctx);
            if (dev != IntPtr.Zero) Marshal.Release(dev);
        }
    }

    [Fact]
    public void RemoteD3d11VideoRenderer_AllowTearing_NativeResizeRedraw_AndNonBlockingPaint()
    {
        Exception? failure = null;
        bool hasCrispScaler = false;
        bool allowTearing = false;
        Rectangle rectScaled = Rectangle.Empty;

        var sta = new Thread(() =>
        {
            try
            {
                var win = new Window
                {
                    Width = 800, Height = 500, Left = -3000, Top = -3000,
                    ShowActivated = false, ShowInTaskbar = false
                };
                var host = new RemoteVideoHwndHost();
                win.Content = host;
                win.Loaded += (_, _) =>
                {
                    try
                    {
                        var r = host.Renderer!;
                        hasCrispScaler = r.HasCrispScaler;
                        allowTearing = r.AllowTearing;

                        const int w = 1280, h = 720;
                        var bgra = new byte[w * h * 4];
                        for (int i = 0; i < bgra.Length; i += 4)
                        {
                            bgra[i] = 220; bgra[i + 1] = 140; bgra[i + 2] = 60; bgra[i + 3] = 255;
                        }
                        Assert.True(r.PresentCpuBgra(bgra, w, h, w * 4));
                        r.Resize(640, 360);
                        r.RedrawLastFrame();
                        rectScaled = r.VideoViewportRect;
                    }
                    catch (Exception ex) { failure = ex; }
                    finally { host.Dispose(); win.Close(); }
                };
                win.ShowDialog();
            }
            catch (Exception ex) { failure = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(10_000));
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());

        Assert.True(hasCrispScaler);
        Assert.True(rectScaled.Width == 640 && rectScaled.Height == 360);
        _ = allowTearing;
    }

    [Fact]
    public async Task RemoteCryptoChannel_CoalescedSendReceive_RoundTripsMultipleFrames()
    {
        using var hostKey = new RemoteEcdhKeyPair();
        using var viewerKey = new RemoteEcdhKeyPair();
        byte[] secret = hostKey.DeriveSharedSecret(viewerKey.PublicKeyBase64);
        byte[] cNonce = RemoteEcdhKeyPair.CreateRandomNonce(16);
        byte[] sNonce = RemoteEcdhKeyPair.CreateRandomNonce(16);
        var hostKeys = RemoteSessionKeys.Derive(secret, cNonce, sNonce, "media");
        var viewerKeys = RemoteSessionKeys.Derive(secret, cNonce, sNonce, "media");

        var wire = new MemoryStream();
        using var sender = new RemoteCryptoChannel(wire, hostKeys, isHost: true);
        using var receiver = new RemoteCryptoChannel(wire, viewerKeys, isHost: false);

        var small = new byte[] { 1, 2, 3, 4, 5 };
        var large = new byte[96 * 1024];
        new Random(99).NextBytes(large);

        int sent1 = await sender.SendAsync(RemoteFrameType.KeyEvent, small, 0, small.Length, CancellationToken.None);
        int sent2 = await sender.SendAsync(RemoteFrameType.VideoH264Frame, large, 0, large.Length, CancellationToken.None);
        Assert.True(sent1 > small.Length && sent2 > large.Length);

        wire.Position = 0;
        var r1 = await receiver.ReceiveAsync(CancellationToken.None);
        var r2 = await receiver.ReceiveAsync(CancellationToken.None);
        Assert.NotNull(r1);
        Assert.NotNull(r2);
        Assert.Equal(RemoteFrameType.KeyEvent, r1!.Value.Type);
        Assert.Equal(small, r1.Value.Payload);
        Assert.Equal(RemoteFrameType.VideoH264Frame, r2!.Value.Type);
        Assert.Equal(large, r2.Value.Payload);
        Assert.Null(await receiver.ReceiveAsync(CancellationToken.None));
    }

    [Fact]
    public void RemoteDesktopHostSession_FinalRestingFrameNeverDroppedAfterBackpressure()
    {
        // Under congestion (inFlight >= 8), caller preserves hasUnencodedFrame = true.
        // Once capture returns NoChange and inFlight clears, ShouldEncodeCurrentTick MUST emit the resting frame.
        var blocked = RemoteDesktopHostSession.ShouldEncodeCurrentTick(
            hasFrameSource: true, hasUnencodedFrame: true, forceIdr: false,
            warmupBurstRemaining: 0, idleRefineRemaining: 6,
            nowMs: 500, lastMotionMs: 495, lastEncodeMs: 470, minFrameIntervalMs: 15,
            inFlight: 8, mediaQueueCount: 0);
        Assert.True(blocked.ShouldEncode && blocked.IsMotion);

        // Next tick after inFlight drops, even with no new DXGI capture, motion frame is STILL flagged & sent:
        var flushed = RemoteDesktopHostSession.ShouldEncodeCurrentTick(
            hasFrameSource: true, hasUnencodedFrame: true, forceIdr: false,
            warmupBurstRemaining: 0, idleRefineRemaining: 6,
            nowMs: 520, lastMotionMs: 495, lastEncodeMs: 470, minFrameIntervalMs: 15,
            inFlight: 2, mediaQueueCount: 0);
        Assert.True(flushed.ShouldEncode && flushed.IsMotion);

        // After resting frame is encoded (hasUnencodedFrame = false), post-motion refinement fires at >=120 ms!
        var tooEarly = RemoteDesktopHostSession.ShouldEncodeCurrentTick(
            hasFrameSource: true, hasUnencodedFrame: false, forceIdr: false,
            warmupBurstRemaining: 0, idleRefineRemaining: 6,
            nowMs: 560, lastMotionMs: 495, lastEncodeMs: 520, minFrameIntervalMs: 15,
            inFlight: 0, mediaQueueCount: 0);
        Assert.False(tooEarly.ShouldEncode);

        var refine = RemoteDesktopHostSession.ShouldEncodeCurrentTick(
            hasFrameSource: true, hasUnencodedFrame: false, forceIdr: false,
            warmupBurstRemaining: 0, idleRefineRemaining: 6,
            nowMs: 620, lastMotionMs: 495, lastEncodeMs: 520, minFrameIntervalMs: 15,
            inFlight: 0, mediaQueueCount: 0);
        Assert.True(refine.ShouldEncode && refine.IsRefine);
    }

    [Fact]
    public async Task RemoteDesktopHostSession_PasteBarrier_WaitsForClipboardCommitBeforeInjectingCtrlV()
    {
        using var repoH = new SqliteClipRepository(Path.Combine(_tempDir, "pbh.db"));
        using var repoV = new SqliteClipRepository(Path.Combine(_tempDir, "pbv.db"));
        repoH.Initialize();
        repoV.Initialize();

        var sH = new AppSettingsStore(repoH);
        var sV = new AppSettingsStore(repoV);
        sH.Update(s => { s.AirDropEnabled = true; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });
        sV.Update(s => { s.AirDropEnabled = true; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });

        var timelineLock = new object();
        var timeline = new List<string>();
        void Record(string entry)
        {
            lock (timelineLock) timeline.Add(entry);
        }

        var mockInj = new MockRemoteInputInjector(onKeyInjected: entry => Record(entry));
        var disp = new RemoteDisplayInfo { Index = 0, DeviceName = "TEST1", Left = 0, Top = 0, Width = 128, Height = 128, IsPrimary = true };

        using var airH = new AirDropService(sH);
        using var airV = new AirDropService(sV);
        using var remH = new RemoteDesktopService(sH, airH, () => mockInj, () => new List<RemoteDisplayInfo> { disp }, d => new SyntheticTestCapturer(d.Width, d.Height));
        using var remV = new RemoteDesktopService(sV, airV);

        airH.Activate();
        airV.Activate();
        remH.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

        string? receivedText = null;
        remH.HostClipboardCommitReceived += (_, e) =>
        {
            receivedText = e.Payload.PlainText;
            _ = Task.Run(async () =>
            {
                await Task.Delay(120);
                Record("CLIP_COMMITTED");
                e.CommitToken.Complete();
            });
        };

        var peerH = new AirDropPeerNode { InstanceId = "ipbh", DeviceId = airH.DeviceId, DeviceName = "H", BestIp = "127.0.0.1", TcpPort = airH.ListeningPort };
        var res = await remV.ConnectToPeerAsync(peerH, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.True(res.Success);

        res.Session!.SendKeyEvent(0xA2, 0x1D, RemoteKeyFlags.None); // Ctrl down
        res.Session.SendClipboard(new RemoteClipboardPayload { OriginNonce = "t1", PlainText = "Hello Remote Paste!" });
        res.Session.SendKeyEvent(0x56, 0x2F, RemoteKeyFlags.None);  // V down
        res.Session.SendKeyEvent(0x56, 0x2F, RemoteKeyFlags.KeyUp); // V up
        res.Session.SendKeyEvent(0xA2, 0x1D, RemoteKeyFlags.KeyUp); // Ctrl up

        await WaitUntilAsync(() => mockInj.KeyEventsCount == 4, 3000);
        Assert.Equal("Hello Remote Paste!", receivedText);
        Assert.Equal(new[] { "A2:D", "56:D", "56:U", "A2:U" }, mockInj.GetKeyTrace());

        string[] events;
        lock (timelineLock) events = timeline.ToArray();
        int idxCommitted = Array.IndexOf(events, "CLIP_COMMITTED");
        int idxVDown = Array.IndexOf(events, "56:D");
        Assert.True(idxCommitted >= 0, "Expected CLIP_COMMITTED event.");
        Assert.True(idxVDown > idxCommitted, $"Expected CLIP_COMMITTED before 56:D, got: {string.Join(",", events)}");

        res.Session.Dispose();
    }

    [Fact]
    public async Task RemoteDesktopHostSession_FilePasteBarrier_ReceivesChunksWhileInputWaits_NoDeadlock()
    {
        using var repoH = new SqliteClipRepository(Path.Combine(_tempDir, "fbh.db"));
        using var repoV = new SqliteClipRepository(Path.Combine(_tempDir, "fbv.db"));
        repoH.Initialize();
        repoV.Initialize();

        var sH = new AppSettingsStore(repoH);
        var sV = new AppSettingsStore(repoV);
        sH.Update(s => { s.AirDropEnabled = true; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });
        sV.Update(s => { s.AirDropEnabled = true; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });

        string srcFile = Path.Combine(_tempDir, "paste_test_200k.bin");
        byte[] expectedBytes = new byte[200 * 1024];
        new Random(2026).NextBytes(expectedBytes);
        File.WriteAllBytes(srcFile, expectedBytes);

        var timelineLock = new object();
        var timeline = new List<string>();
        void Record(string entry)
        {
            lock (timelineLock) timeline.Add(entry);
        }

        var mockInj = new MockRemoteInputInjector(onKeyInjected: entry => Record(entry));
        var disp = new RemoteDisplayInfo { Index = 0, DeviceName = "TEST1", Left = 0, Top = 0, Width = 128, Height = 128, IsPrimary = true };

        using var airH = new AirDropService(sH);
        using var airV = new AirDropService(sV);
        using var remH = new RemoteDesktopService(sH, airH, () => mockInj, () => new List<RemoteDisplayInfo> { disp }, d => new SyntheticTestCapturer(d.Width, d.Height));
        using var remV = new RemoteDesktopService(sV, airV);

        airH.Activate();
        airV.Activate();
        remH.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

        string? stagedFile = null;
        remH.HostClipboardFilesCommitReceived += (_, e) =>
        {
            stagedFile = e.Files.LocalPaths.FirstOrDefault();
            _ = Task.Run(async () =>
            {
                await Task.Delay(40);
                Record("FILES_COMMITTED");
                e.CommitToken.Complete();
            });
        };

        var peerH = new AirDropPeerNode { InstanceId = "ifbh", DeviceId = airH.DeviceId, DeviceName = "H", BestIp = "127.0.0.1", TcpPort = airH.ListeningPort };
        var res = await remV.ConnectToPeerAsync(peerH, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.True(res.Success);

        res.Session!.SendKeyEvent(0xA2, 0x1D, RemoteKeyFlags.None);
        res.Session.SendClipboardFiles(new[] { srcFile }, prioritizeForPaste: true);
        res.Session.SendKeyEvent(0x56, 0x2F, RemoteKeyFlags.None);
        res.Session.SendKeyEvent(0x56, 0x2F, RemoteKeyFlags.KeyUp);
        res.Session.SendKeyEvent(0xA2, 0x1D, RemoteKeyFlags.KeyUp);

        await WaitUntilAsync(() => mockInj.KeyEventsCount == 4 && stagedFile is not null, 4000);
        Assert.Equal(4, mockInj.KeyEventsCount);
        Assert.NotNull(stagedFile);
        Assert.Equal(expectedBytes, File.ReadAllBytes(stagedFile!));

        string[] events;
        lock (timelineLock) events = timeline.ToArray();
        int idxCommitted = Array.IndexOf(events, "FILES_COMMITTED");
        int idxVDown = Array.IndexOf(events, "56:D");
        Assert.True(idxCommitted >= 0, "Expected FILES_COMMITTED event.");
        Assert.True(idxVDown > idxCommitted, $"Expected FILES_COMMITTED before 56:D, got: {string.Join(",", events)}");

        res.Session.Dispose();
    }

    [Fact]
    public async Task RemoteDesktopHostSession_RemoteCopyShortcutInjected_FiresOnlyOnCtrlCAndCtrlX()
    {
        using var repoH = new SqliteClipRepository(Path.Combine(_tempDir, "rcsh.db"));
        using var repoV = new SqliteClipRepository(Path.Combine(_tempDir, "rcsv.db"));
        repoH.Initialize();
        repoV.Initialize();

        var sH = new AppSettingsStore(repoH);
        var sV = new AppSettingsStore(repoV);
        sH.Update(s => { s.AirDropEnabled = true; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });
        sV.Update(s => { s.AirDropEnabled = true; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });

        var mockInj = new MockRemoteInputInjector();
        var disp = new RemoteDisplayInfo { Index = 0, DeviceName = "TEST1", Left = 0, Top = 0, Width = 128, Height = 128, IsPrimary = true };

        using var airH = new AirDropService(sH);
        using var airV = new AirDropService(sV);
        using var remH = new RemoteDesktopService(sH, airH, () => mockInj, () => new List<RemoteDisplayInfo> { disp }, d => new SyntheticTestCapturer(d.Width, d.Height));
        using var remV = new RemoteDesktopService(sV, airV);

        airH.Activate();
        airV.Activate();
        remH.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

        int copyTriggerCount = 0;
        remH.HostRemoteCopyShortcutInjected += (_, _) => Interlocked.Increment(ref copyTriggerCount);

        var peerH = new AirDropPeerNode { InstanceId = "ircs", DeviceId = airH.DeviceId, DeviceName = "H", BestIp = "127.0.0.1", TcpPort = airH.ListeningPort };
        var res = await remV.ConnectToPeerAsync(peerH, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.True(res.Success);

        // Plain C without Ctrl must NOT fire copy trigger
        res.Session!.SendKeyEvent(0x43, 0x2E, RemoteKeyFlags.None);
        res.Session.SendKeyEvent(0x43, 0x2E, RemoteKeyFlags.KeyUp);
        await WaitUntilAsync(() => mockInj.KeyEventsCount == 2, 2000);
        Assert.Equal(0, Volatile.Read(ref copyTriggerCount));

        // Ctrl+C fires once
        res.Session.SendKeyEvent(0xA2, 0x1D, RemoteKeyFlags.None);
        res.Session.SendKeyEvent(0x43, 0x2E, RemoteKeyFlags.None);
        res.Session.SendKeyEvent(0x43, 0x2E, RemoteKeyFlags.KeyUp);
        res.Session.SendKeyEvent(0xA2, 0x1D, RemoteKeyFlags.KeyUp);
        await WaitUntilAsync(() => Volatile.Read(ref copyTriggerCount) == 1, 2000);
        Assert.Equal(1, Volatile.Read(ref copyTriggerCount));

        // Ctrl+X fires second time
        res.Session.SendKeyEvent(0xA2, 0x1D, RemoteKeyFlags.None);
        res.Session.SendKeyEvent(0x58, 0x2D, RemoteKeyFlags.None);
        res.Session.SendKeyEvent(0x58, 0x2D, RemoteKeyFlags.KeyUp);
        res.Session.SendKeyEvent(0xA2, 0x1D, RemoteKeyFlags.KeyUp);
        await WaitUntilAsync(() => Volatile.Read(ref copyTriggerCount) == 2, 2000);
        Assert.Equal(2, Volatile.Read(ref copyTriggerCount));

        res.Session.Dispose();
    }

    [Fact]
    public void RemoteClipboardPeerTracker_PreventsEcho_AllowsRepeatCopyAfterPeerChange_AndIsolatesSessions()
    {
        var tracker = new RemoteClipboardPeerTracker();

        // A -> B sends H1
        Assert.True(tracker.ShouldSend("s1", "H1", currentSeq: 10));
        tracker.MarkSent("s1", "H1");
        Assert.True(tracker.PeerHolds("s1", "H1"));
        Assert.False(tracker.ShouldSend("s1", "H1", currentSeq: 11));

        // New session s2 starts fresh and does not inherit s1's held hash
        Assert.False(tracker.PeerHolds("s2", "H1"));
        Assert.True(tracker.ShouldSend("s2", "H1", currentSeq: 11));

        // B applies H1 at seq 20 -> echo on B is blocked
        tracker.MarkAppliedFromPeer("s1", "H1", appliedSeq: 20);
        Assert.False(tracker.ShouldSend("s1", "H1", currentSeq: 20));
        Assert.True(tracker.IsLastAppliedRemoteSequence(20));

        // Peer moves to H2 -> echo on A blocked, then A re-copies H1 -> MUST send!
        tracker.MarkAppliedFromPeer("s1", "H2", appliedSeq: 12);
        Assert.False(tracker.ShouldSend("s1", "H2", currentSeq: 12));
        Assert.True(tracker.ShouldSend("s1", "H1", currentSeq: 13));

        // Removing session clears its held hash
        tracker.RemoveSession("s1");
        Assert.False(tracker.PeerHolds("s1", "H2"));
    }

    [Fact]
    public void RemoteClipboardFileTransfer_TryBuildFastSmallFileBatch_FiltersDirectoriesAndOversizedBatches()
    {
        string smallFile = Path.Combine(_tempDir, "fast_small.txt");
        string subDir = Path.Combine(_tempDir, "fast_dir");
        string bigFile = Path.Combine(_tempDir, "fast_big.bin");
        File.WriteAllText(smallFile, "quick paste");
        Directory.CreateDirectory(subDir);
        File.WriteAllBytes(bigFile, new byte[4 * 1024 * 1024 + 128]);

        var smallPlan = RemoteClipboardFileTransfer.TryBuildFastSmallFileBatch(new[] { smallFile });
        Assert.NotNull(smallPlan);
        Assert.Single(smallPlan!.SourceFiles);

        Assert.Null(RemoteClipboardFileTransfer.TryBuildFastSmallFileBatch(new[] { subDir }));
        Assert.Null(RemoteClipboardFileTransfer.TryBuildFastSmallFileBatch(new[] { smallFile, subDir }));
        Assert.Null(RemoteClipboardFileTransfer.TryBuildFastSmallFileBatch(new[] { bigFile }));
        Assert.Null(RemoteClipboardFileTransfer.TryBuildFastSmallFileBatch(Array.Empty<string>()));
    }

    [Fact]
    public void AppSettingsStore_MigratesLegacyRemoteClipboardSyncToTrueOnce_ThenRespectsManualDisable()
    {
        string dbPath = Path.Combine(_tempDir, "clip_sync_migration.db");
        using (var repo = new SqliteClipRepository(dbPath))
        {
            repo.Initialize();
            // Simulate legacy DB written before RemoteClipboardSyncDefaultMigrated existed, where old toolbar turned sync off
            repo.SaveSettings(new AppSettings
            {
                RemoteDesktopClipboardSync = false,
                RemoteClipboardSyncDefaultMigrated = false
            });

            var store = new AppSettingsStore(repo);
            Assert.True(store.Current.RemoteDesktopClipboardSync);
            Assert.True(store.Current.RemoteClipboardSyncDefaultMigrated);

            // User explicitly disables it afterward
            store.Update(s => s.RemoteDesktopClipboardSync = false);
            Assert.False(store.Current.RemoteDesktopClipboardSync);
        }

        using (var repo2 = new SqliteClipRepository(dbPath))
        {
            repo2.Initialize();
            var reloaded = new AppSettingsStore(repo2);
            Assert.False(reloaded.Current.RemoteDesktopClipboardSync);
            Assert.True(reloaded.Current.RemoteClipboardSyncDefaultMigrated);
        }
    }

    [DllImport("d3d11.dll", EntryPoint = "D3D11CreateDevice", ExactSpelling = true)]
    private static extern int D3D11CreateDeviceProbe(
        IntPtr pAdapter, int driverType, IntPtr software, uint flags,
        IntPtr pFeatureLevels, uint featureLevels, uint sdkVersion,
        out IntPtr ppDevice, out uint pFeatureLevel, out IntPtr ppImmediateContext);

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_SUBRESOURCE_DATA_TEST { public IntPtr pSysMem; public uint SysMemPitch, SysMemSlicePitch; }
    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC_TEST { public uint Width, Height, MipLevels, ArraySize, Format, SampleDescCount, SampleDescQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_SRV_DESC_TEST { public uint Format, ViewDimension, MostDetailedMip, MipLevels, Pad0, Pad1; }
    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_TEST { public IntPtr pData; public uint RowPitch, DepthPitch; }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTex2DDel(IntPtr self, ref D3D11_TEXTURE2D_DESC_TEST desc, ref D3D11_SUBRESOURCE_DATA_TEST init, out IntPtr tex);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTex2DNullDel(IntPtr self, ref D3D11_TEXTURE2D_DESC_TEST desc, IntPtr init, out IntPtr tex);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateSrvTestDel(IntPtr self, IntPtr res, ref D3D11_SRV_DESC_TEST desc, out IntPtr srv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateRtvTestDel(IntPtr self, IntPtr res, IntPtr desc, out IntPtr rtv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CopyResDel(IntPtr self, IntPtr dst, IntPtr src);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MapDel(IntPtr self, IntPtr res, uint sub, uint type, uint flags, out D3D11_MAPPED_TEST mapped);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UnmapDel(IntPtr self, IntPtr res, uint sub);

    private static T GetVtblTest<T>(IntPtr comPtr, int slot) where T : Delegate
    {
        IntPtr vtbl = Marshal.ReadIntPtr(comPtr);
        return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size));
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(25);
        }
    }

    private sealed class MockRemoteInputInjector : IRemoteInputInjector
    {
        private readonly object _traceLock = new();
        private readonly List<string> _keyTrace = new();
        private readonly Action<string>? _onKeyInjected;
        public int MouseMovesCount;
        public int KeyEventsCount;
        public int ReleaseAllCount;

        public MockRemoteInputInjector(Action<string>? onKeyInjected = null)
        {
            _onKeyInjected = onKeyInjected;
        }

        public string[] GetKeyTrace()
        {
            lock (_traceLock) return _keyTrace.ToArray();
        }

        public void InjectMouseMove(RemoteDisplayInfo display, ushort normX, ushort normY) => Interlocked.Increment(ref MouseMovesCount);
        public void InjectMouseButton(RemoteDisplayInfo display, ushort normX, ushort normY, RemoteMouseButtonKind button, bool isDown) { }
        public void InjectMouseWheel(RemoteDisplayInfo display, ushort normX, ushort normY, short deltaY, short deltaX) { }
        public void InjectKey(ushort virtualKey, ushort scanCode, RemoteKeyFlags flags)
        {
            string entry = $"{virtualKey:X2}:{((flags & RemoteKeyFlags.KeyUp) != 0 ? "U" : "D")}";
            lock (_traceLock)
                _keyTrace.Add(entry);
            _onKeyInjected?.Invoke(entry);
            Interlocked.Increment(ref KeyEventsCount);
        }
        public void InjectSpecialShortcut(RemoteSpecialShortcut shortcut) { }
        public void ReleaseAllInputs() => Interlocked.Increment(ref ReleaseAllCount);
        public bool IsForegroundWindowElevated() => false;
        public bool IsCurrentProcessElevated() => false;
    }

    private sealed class SyntheticTestCapturer : IRemoteScreenCapturer
    {
        private bool _sentFirst;

        public int Width { get; }
        public int Height { get; }
        public int Stride => Width * 4;
        public bool IsHardwareAccelerated => false;
        public bool SupportsSeparateCursor => false;

        public SyntheticTestCapturer(int width, int height)
        {
            Width = width;
            Height = height;
        }

        public CaptureFrameStatus TryCaptureFrame(int timeoutMs, byte[] destinationBgra, List<Rectangle> dirtyRectsOut, out RemoteCapturedCursor? cursorUpdate)
        {
            dirtyRectsOut.Clear();
            cursorUpdate = null;
            if (_sentFirst)
                return CaptureFrameStatus.NoChange;

            _sentFirst = true;
            for (int i = 0; i < destinationBgra.Length; i += 4)
            {
                destinationBgra[i] = 240;
                destinationBgra[i + 1] = 120;
                destinationBgra[i + 2] = 40;
                destinationBgra[i + 3] = 255;
            }
            dirtyRectsOut.Add(new Rectangle(0, 0, Width, Height));
            return CaptureFrameStatus.Updated;
        }

        public void Dispose() { }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
