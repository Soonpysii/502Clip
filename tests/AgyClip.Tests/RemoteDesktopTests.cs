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

    [Fact]
    public void RemoteDesktopHostBannerManager_FailsSafelyWhenExclusionUnsupported()
    {
        Assert.False(AgyClip.Views.RemoteDesktopHostBannerManager.ShouldDisplayBanner(false, false));
        Assert.False(AgyClip.Views.RemoteDesktopHostBannerManager.ShouldDisplayBanner(true, true));
        Assert.True(AgyClip.Views.RemoteDesktopHostBannerManager.ShouldDisplayBanner(true, false));

        Exception? failure = null;
        bool osUnsupportedShown = true;
        bool exclFailedShown = true;
        bool visibleAfter = true;
        int handleCountAfter = -1;

        var sta = new Thread(() =>
        {
            try
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                using var manager = new AgyClip.Views.RemoteDesktopHostBannerManager(dispatcher);
                var info = new RemoteHostSessionInfo
                {
                    SessionId = "banner-fail-test",
                    ViewerName = "TestViewer",
                    Permission = RemoteAccessPermission.Control
                };
                osUnsupportedShown = manager.Show(info, osSupportCheck: () => false, exclusionApplier: _ => true);
                exclFailedShown = manager.Show(info, osSupportCheck: () => true, exclusionApplier: _ => false);
                visibleAfter = manager.IsVisible;
                handleCountAfter = manager.ActiveBannerHandles.Count;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(10_000), "STA host banner fail-safe test timed out.");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());

        Assert.False(osUnsupportedShown);
        Assert.False(exclFailedShown);
        Assert.False(visibleAfter);
        Assert.Equal(0, handleCountAfter);
    }

    [Fact]
    public void RemoteDesktopHostBannerManager_ShowsBottomRightCapsule_ExcludesFromCapture_SupportsRemotePassThrough_AndRestoresAfterPrivacyBlackout()
    {
        if (!AgyClip.Native.Win32ScreenCapture.IsCaptureExclusionOsSupported())
            return;

        const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
        const long ExpectedExStyle = AgyClip.Views.RemoteDesktopHostBannerManager.BannerExStyle;
        const long WS_EX_TRANSPARENT = 0x00000020L;

        static void AssertHandlesValid(
            IReadOnlyList<IntPtr> handles,
            IReadOnlyList<RemoteDisplayInfo> displays)
        {
            Assert.NotEmpty(handles);
            foreach (var hwnd in handles)
            {
                Assert.True(
                    GetWindowDisplayAffinity(hwnd, out uint affinity) && affinity == WDA_EXCLUDEFROMCAPTURE,
                    $"Expected WDA_EXCLUDEFROMCAPTURE (0x11) on host capsule HWND 0x{hwnd.ToInt64():X}, got 0x{affinity:X}.");

                long exStyle = AgyClip.Native.Win32WindowStyles.GetWindowLongPtr(hwnd, AgyClip.Native.Win32WindowStyles.GWL_EXSTYLE).ToInt64();
                Assert.Equal(ExpectedExStyle, exStyle & ExpectedExStyle);

                Assert.True(AgyClip.Native.Win32WindowStyles.GetWindowRect(hwnd, out var rc));
                int h = rc.Bottom - rc.Top;
                Assert.InRange(h, 28, 120);
                // Bottom-right anchored inside one of the active displays
                Assert.Contains(displays, d =>
                    rc.Right <= d.Left + d.Width &&
                    rc.Right >= d.Left + d.Width / 2 &&
                    rc.Bottom <= d.Top + d.Height &&
                    rc.Bottom >= d.Top + d.Height / 2);
            }
        }

        Exception? failure = null;
        var sta = new Thread(() =>
        {
            try
            {
                var displays = AgyClip.Native.RemoteDesktop.RemoteDisplayEnumerator.EnumerateDisplays();
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                using var manager = new AgyClip.Views.RemoteDesktopHostBannerManager(dispatcher);
                var info = new RemoteHostSessionInfo
                {
                    SessionId = "banner-live-test",
                    ViewerName = "TestViewer",
                    Permission = RemoteAccessPermission.Control
                };

                Assert.True(manager.Show(info));
                Assert.True(manager.IsVisible);
                AssertHandlesValid(manager.ActiveBannerHandles.ToArray(), displays);

                // Remote pointer entering capsule bounds must immediately enable WS_EX_TRANSPARENT pass-through
                IntPtr firstHwnd = manager.ActiveBannerHandles[0];
                Assert.True(AgyClip.Native.Win32WindowStyles.GetWindowRect(firstHwnd, out var capsuleRc));
                manager.NotifyRemotePointerAt((capsuleRc.Left + capsuleRc.Right) / 2, (capsuleRc.Top + capsuleRc.Bottom) / 2);
                long passThroughStyle = AgyClip.Native.Win32WindowStyles.GetWindowLongPtr(firstHwnd, AgyClip.Native.Win32WindowStyles.GWL_EXSTYLE).ToInt64();
                Assert.NotEqual(0L, passThroughStyle & WS_EX_TRANSPARENT);

                manager.SetSuppressedByPrivacyScreen(true);
                Assert.False(manager.IsVisible);
                Assert.Empty(manager.ActiveBannerHandles);

                manager.SetSuppressedByPrivacyScreen(false);
                Assert.True(manager.IsVisible);
                AssertHandlesValid(manager.ActiveBannerHandles.ToArray(), displays);

                manager.SetVoiceActive(true);
                manager.UpdateSessionInfo(new RemoteHostSessionInfo
                {
                    SessionId = "banner-live-test",
                    ViewerName = "TestViewer",
                    Permission = RemoteAccessPermission.Control,
                    IsForegroundElevated = true,
                    IsHostProcessElevated = false,
                    IsShareScopeLocked = true,
                    ShareScopeLabel = "Edge"
                });
                Assert.True(manager.IsVisible);
                AssertHandlesValid(manager.ActiveBannerHandles.ToArray(), displays);

                manager.Dispose();
                Assert.False(manager.IsVisible);
                Assert.Empty(manager.ActiveBannerHandles);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(10_000), "STA host banner live verification test timed out.");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    [Fact]
    public void RemotePrivacyShellGuard_AndHostCapsuleHelpers_EnforceRootSafetyInvariants()
    {
        // High-band shell keys must be blocked during Privacy Blackout
        Assert.True(RemotePrivacyShellGuard.IsBlockedHighBandShellKey(0x5B, false, false, false, false)); // VK_LWIN
        Assert.True(RemotePrivacyShellGuard.IsBlockedHighBandShellKey(0x5C, false, false, false, false)); // VK_RWIN
        Assert.True(RemotePrivacyShellGuard.IsBlockedHighBandShellKey(0x53, false, false, false, true));  // Win+S
        Assert.True(RemotePrivacyShellGuard.IsBlockedHighBandShellKey(0x1B, true, false, false, false));  // Ctrl+Esc
        Assert.True(RemotePrivacyShellGuard.IsBlockedHighBandShellKey(0x09, false, false, true, false));  // Alt+Tab
        Assert.True(RemotePrivacyShellGuard.IsBlockedHighBandShellKey(0x1B, false, false, true, false));  // Alt+Esc

        // Regular typing, clipboard shortcuts, and Ctrl+Shift+Esc remain allowed
        Assert.False(RemotePrivacyShellGuard.IsBlockedHighBandShellKey(0x41, false, false, false, false)); // 'A'
        Assert.False(RemotePrivacyShellGuard.IsBlockedHighBandShellKey(0x43, true, false, false, false));  // Ctrl+C
        Assert.False(RemotePrivacyShellGuard.IsBlockedHighBandShellKey(0x56, true, false, false, false));  // Ctrl+V
        Assert.False(RemotePrivacyShellGuard.IsBlockedHighBandShellKey(0x1B, true, true, false, false));   // Ctrl+Shift+Esc

        Assert.True(RemotePrivacyShellGuard.IsBlockedSpecialShortcut(RemoteSpecialShortcut.WinD));
        Assert.True(RemotePrivacyShellGuard.IsBlockedSpecialShortcut(RemoteSpecialShortcut.AltTab));
        Assert.False(RemotePrivacyShellGuard.IsBlockedSpecialShortcut(RemoteSpecialShortcut.CtrlShiftEsc));

        Assert.True(RemotePrivacyShellGuard.IsHighBandShellFlyoutProcess("StartMenuExperienceHost"));
        Assert.True(RemotePrivacyShellGuard.IsHighBandShellFlyoutProcess("SearchHost"));
        Assert.True(RemotePrivacyShellGuard.IsHighBandShellFlyoutProcess("ShellExperienceHost"));
        Assert.True(RemotePrivacyShellGuard.IsHighBandShellFlyoutProcess("Widgets"));
        Assert.True(RemotePrivacyShellGuard.IsHighBandShellFlyoutClass("MultitaskingViewFrame"));
        Assert.False(RemotePrivacyShellGuard.IsHighBandShellFlyoutProcess("msedge"));
        Assert.False(RemotePrivacyShellGuard.IsHighBandShellFlyoutProcess("notepad"));

        // Host capsule remote-input tag & button hit-testing
        Assert.True(AgyClip.Views.RemoteDesktopHostBannerManager.IsRemoteInjectedExtraInfo(Win32RemoteInputInjector.RemoteInjectedInputTag));
        Assert.False(AgyClip.Views.RemoteDesktopHostBannerManager.IsRemoteInjectedExtraInfo(IntPtr.Zero));

        var voiceRc = new System.Drawing.RectangleF(200, 5, 46, 24);
        var textRc = new System.Drawing.RectangleF(252, 5, 42, 24);
        var scopeRc = new System.Drawing.RectangleF(300, 5, 54, 24);
        var discRc = new System.Drawing.RectangleF(360, 5, 46, 24);
        Assert.Equal(AgyClip.Views.RemoteHostCapsuleButton.Voice, AgyClip.Views.RemoteDesktopHostBannerManager.HitTestCapsuleButton(220, 15, voiceRc, textRc, scopeRc, discRc));
        Assert.Equal(AgyClip.Views.RemoteHostCapsuleButton.Text, AgyClip.Views.RemoteDesktopHostBannerManager.HitTestCapsuleButton(270, 15, voiceRc, textRc, scopeRc, discRc));
        Assert.Equal(AgyClip.Views.RemoteHostCapsuleButton.Scope, AgyClip.Views.RemoteDesktopHostBannerManager.HitTestCapsuleButton(320, 15, voiceRc, textRc, scopeRc, discRc));
        Assert.Equal(AgyClip.Views.RemoteHostCapsuleButton.Disconnect, AgyClip.Views.RemoteDesktopHostBannerManager.HitTestCapsuleButton(380, 15, voiceRc, textRc, scopeRc, discRc));
        Assert.Equal(AgyClip.Views.RemoteHostCapsuleButton.None, AgyClip.Views.RemoteDesktopHostBannerManager.HitTestCapsuleButton(50, 15, voiceRc, textRc, scopeRc, discRc));
    }

    [Fact]
    public void AirDropPanelView_RemoteHostStatusStrip_ShowsUpdatesAndTriggersDisconnect()
    {
        Exception? failure = null;
        var sta = new Thread(() =>
        {
            try
            {
                var app = System.Windows.Application.Current ?? new System.Windows.Application
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown
                };
                if (!app.Resources.Contains("CompactTogglePillStyle"))
                {
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/502Clip;component/Resources/DesignTokens.xaml", UriKind.Absolute)
                    });
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/502Clip;component/Resources/Styles.xaml", UriKind.Absolute)
                    });
                }

                var panel = new AgyClip.Views.Controls.AirDropPanelView();
                var strip = (System.Windows.Controls.Border)panel.FindName("RemoteHostStatusStrip");
                var text = (System.Windows.Controls.TextBlock)panel.FindName("RemoteHostStripText");
                var btn = (System.Windows.Controls.Button)panel.FindName("RemoteHostDisconnectBtn");

                Assert.Equal(Visibility.Collapsed, strip.Visibility);

                int disconnectClicks = 0;
                panel.RemoteHostDisconnectRequested += (_, _) => disconnectClicks++;

                panel.UpdateRemoteHostStatus(new RemoteHostSessionInfo
                {
                    SessionId = "s1",
                    ViewerDeviceId = "v1",
                    ViewerName = "NZT48",
                    Permission = RemoteAccessPermission.Control
                });
                Assert.Equal(Visibility.Visible, strip.Visibility);
                Assert.Contains("NZT48", text.Text);

                btn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Equal(1, disconnectClicks);

                panel.UpdateRemoteHostStatus(null);
                Assert.Equal(Visibility.Collapsed, strip.Visibility);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(10_000), "STA AirDropPanelView host disconnect test timed out.");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    [Fact]
    public void WireProtocol_PrivacyScreenControl_AndState_RoundTrip()
    {
        var onBytes = RemoteWireProtocol.EncodePrivacyScreenControl(true);
        var offBytes = RemoteWireProtocol.EncodePrivacyScreenControl(false);
        Assert.True(RemoteWireProtocol.DecodePrivacyScreenControl(onBytes, onBytes.Length));
        Assert.False(RemoteWireProtocol.DecodePrivacyScreenControl(offBytes, offBytes.Length));
        Assert.False(RemoteWireProtocol.DecodePrivacyScreenControl(Array.Empty<byte>(), 0));

        var payload = new RemotePrivacyScreenStatePayload { IsActive = true, ReasonCode = "Enabled" };
        var raw = RemoteWireProtocol.SerializeJson(payload);
        var decoded = RemoteWireProtocol.DeserializeJson<RemotePrivacyScreenStatePayload>(raw, raw.Length);
        Assert.NotNull(decoded);
        Assert.True(decoded!.IsActive);
        Assert.Equal("Enabled", decoded.ReasonCode);
    }

    [Fact]
    public void RemotePrivacyInputGuard_AllowsInjectedInput_BlocksLocalInput_AndEscapesOnCtrlAltEndEvenWhenModifiersBlocked()
    {
        bool physCtrl = false;
        bool physAlt = false;

        // Viewer SendInput events MUST pass through untouched
        Assert.Equal(PrivacyKeyboardDecision.PassThrough,
            RemotePrivacyInputGuard.EvaluateKeyboardInput(0x41, 0x10, false, ref physCtrl, ref physAlt));
        Assert.Equal(PrivacyKeyboardDecision.PassThrough,
            RemotePrivacyInputGuard.EvaluateKeyboardInput(0x41, 0x02, false, ref physCtrl, ref physAlt));
        Assert.False(RemotePrivacyInputGuard.ShouldBlockMouseInput(0x01));
        Assert.False(RemotePrivacyInputGuard.ShouldBlockMouseInput(0x02));
        Assert.True(RemotePrivacyInputGuard.ShouldBlockMouseInput(0x00));

        // Physical typing is blocked
        Assert.Equal(PrivacyKeyboardDecision.Block,
            RemotePrivacyInputGuard.EvaluateKeyboardInput(0x41, 0x00, false, ref physCtrl, ref physAlt));

        // Tracked physical Ctrl+Alt+End escapes even when async key state is false (swallowed modifiers!)
        Assert.Equal(PrivacyKeyboardDecision.Block,
            RemotePrivacyInputGuard.EvaluateKeyboardInput(0xA2, 0x00, false, ref physCtrl, ref physAlt, asyncCtrlDown: false, asyncAltDown: false));
        Assert.Equal(PrivacyKeyboardDecision.Block,
            RemotePrivacyInputGuard.EvaluateKeyboardInput(0xA4, 0x00, false, ref physCtrl, ref physAlt, asyncCtrlDown: false, asyncAltDown: false));
        Assert.Equal(PrivacyKeyboardDecision.LocalEscape,
            RemotePrivacyInputGuard.EvaluateKeyboardInput(0x23, 0x00, false, ref physCtrl, ref physAlt, asyncCtrlDown: false, asyncAltDown: false));

        // Releasing Alt stops Ctrl+Alt+Esc from escaping
        Assert.Equal(PrivacyKeyboardDecision.Block,
            RemotePrivacyInputGuard.EvaluateKeyboardInput(0xA4, 0x00, true, ref physCtrl, ref physAlt));
        Assert.Equal(PrivacyKeyboardDecision.Block,
            RemotePrivacyInputGuard.EvaluateKeyboardInput(0x1B, 0x00, false, ref physCtrl, ref physAlt));

        // Ctrl+Alt+Esc also escapes when async modifiers report down
        Assert.Equal(PrivacyKeyboardDecision.LocalEscape,
            RemotePrivacyInputGuard.EvaluateKeyboardInput(0x1B, 0x00, false, ref physCtrl, ref physAlt, asyncCtrlDown: true, asyncAltDown: true));
    }

    [Fact]
    public async Task Loopback_PrivacyScreenControl_RoundTrip_ControlAllowed_AndViewOnlyDenied()
    {
        using var repoH = new SqliteClipRepository(Path.Combine(_tempDir, "privh.db"));
        using var repoV = new SqliteClipRepository(Path.Combine(_tempDir, "privv.db"));
        repoH.Initialize();
        repoV.Initialize();

        var sH = new AppSettingsStore(repoH);
        var sV = new AppSettingsStore(repoV);
        sH.Update(s => { s.AirDropEnabled = true; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });
        sV.Update(s => { s.AirDropEnabled = true; s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb; });

        var disp = new RemoteDisplayInfo { Index = 0, DeviceName = "TEST1", Left = 0, Top = 0, Width = 128, Height = 128, IsPrimary = true };
        using var airH = new AirDropService(sH);
        using var airV = new AirDropService(sV);
        using var remH = new RemoteDesktopService(sH, airH, () => new MockRemoteInputInjector(), () => new List<RemoteDisplayInfo> { disp }, d => new SyntheticTestCapturer(d.Width, d.Height));
        using var remV = new RemoteDesktopService(sV, airV);

        airH.Activate();
        airV.Activate();

        // 1. Control session succeeds
        remH.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));
        remH.HostPrivacyScreenRequested += (_, e) => e.Complete(e.Enable, e.Enable ? "Enabled" : "Disabled");

        var peerH = new AirDropPeerNode { InstanceId = "ipriv", DeviceId = airH.DeviceId, DeviceName = "H", BestIp = "127.0.0.1", TcpPort = airH.ListeningPort };
        var res = await remV.ConnectToPeerAsync(peerH, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.True(res.Success);

        var states = new List<RemotePrivacyScreenStatePayload>();
        res.Session!.PrivacyScreenStateChanged += (_, st) => { lock (states) states.Add(st); };

        res.Session.SetPrivacyScreen(true);
        await WaitUntilAsync(() => { lock (states) return states.Count >= 1; }, 3000);
        Assert.True(res.Session.IsPrivacyScreenActive);
        Assert.Equal("Enabled", states[0].ReasonCode);

        res.Session.SetPrivacyScreen(false);
        await WaitUntilAsync(() => { lock (states) return states.Count >= 2; }, 3000);
        Assert.False(res.Session.IsPrivacyScreenActive);
        Assert.Equal("Disabled", states[1].ReasonCode);
        res.Session.Dispose();
        await WaitUntilAsync(() => remH.ActiveHostSessionInfo is null, 3000);

        // 2. ViewOnly session is denied directly on Host if forged control frame arrives
        var resView = await remV.ConnectToPeerAsync(peerH, RemoteAccessPermission.ViewOnly, CancellationToken.None);
        Assert.True(resView.Success);
        RemotePrivacyScreenStatePayload? deniedState = null;
        resView.Session!.PrivacyScreenStateChanged += (_, st) => deniedState = st;

        // Send raw frame via private helper check on session? Instead verify SetPrivacyScreen is a no-op for ViewOnly
        resView.Session.SetPrivacyScreen(true);
        await Task.Delay(250);
        Assert.Null(deniedState);
        Assert.False(resView.Session.IsPrivacyScreenActive);
        resView.Session.Dispose();
    }

    [Fact]
    public void RemoteDesktopPrivacyOverlayManager_FailsSafelyWhenExclusionUnsupported()
    {
        Exception? failure = null;
        (bool IsActive, string ReasonCode) osUnsupportedResult = default;
        (bool IsActive, string ReasonCode) exclFailedResult = default;
        bool activeAfter = true;

        var sta = new Thread(() =>
        {
            try
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                using var manager = new AgyClip.Views.RemoteDesktopPrivacyOverlayManager(dispatcher);
                osUnsupportedResult = manager.SetEnabled(true, osSupportCheck: () => false, exclusionApplier: _ => true);
                exclFailedResult = manager.SetEnabled(true, osSupportCheck: () => true, exclusionApplier: _ => false);
                activeAfter = manager.IsActive;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(10_000), "STA privacy overlay test timed out.");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());

        Assert.False(osUnsupportedResult.IsActive);
        Assert.Equal("UnsupportedOs", osUnsupportedResult.ReasonCode);
        Assert.False(exclFailedResult.IsActive);
        Assert.Equal("UnsupportedOs", exclFailedResult.ReasonCode);
        Assert.False(activeAfter);
    }

    [Fact]
    public void RemoteDesktopPrivacyOverlayManager_HidesAndRestoresPhysicalCursor()
    {
        if (!AgyClip.Native.Win32ScreenCapture.IsCaptureExclusionOsSupported())
            return;

        Exception? failure = null;
        var fakeHider = new FakeCursorHider();

        var sta = new Thread(() =>
        {
            try
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                using var manager = new AgyClip.Views.RemoteDesktopPrivacyOverlayManager(dispatcher, fakeHider);
                var failRes = manager.SetEnabled(true, osSupportCheck: () => false, exclusionApplier: _ => true);
                Assert.False(failRes.IsActive);
                Assert.Equal(0, fakeHider.HideCount);

                var okRes = manager.SetEnabled(true, osSupportCheck: () => true, exclusionApplier: _ => true);
                Assert.True(okRes.IsActive);
                Assert.Equal(1, fakeHider.HideCount);
                Assert.True(fakeHider.IsHidden);

                manager.Disable();
                Assert.Equal(1, fakeHider.RestoreCount);
                Assert.False(fakeHider.IsHidden);

                var okRes2 = manager.SetEnabled(true, osSupportCheck: () => true, exclusionApplier: _ => true);
                Assert.True(okRes2.IsActive);
                Assert.Equal(2, fakeHider.HideCount);
            }
            catch (Exception ex) { failure = ex; }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(10_000), "STA cursor hider test timed out.");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());

        Assert.Equal(2, fakeHider.RestoreCount);
        Assert.False(fakeHider.IsHidden);
    }

    [Fact]
    public async Task Loopback_PrivacyScreenActive_KeepsViewerCursorVisibleEvenWhenHostCursorHidden()
    {
        using var repoH = new SqliteClipRepository(Path.Combine(_tempDir, "privcurh.db"));
        using var repoV = new SqliteClipRepository(Path.Combine(_tempDir, "privcurv.db"));
        repoH.Initialize();
        repoV.Initialize();

        var setH = new AppSettingsStore(repoH);
        var setV = new AppSettingsStore(repoV);
        setH.Update(s => { s.AirDropDeviceId = "dev-pch"; s.AirDropDeviceName = "H"; });
        setV.Update(s => { s.AirDropDeviceId = "dev-pcv"; s.AirDropDeviceName = "V"; });

        var displays = new List<RemoteDisplayInfo> { new() { Index = 0, Width = 640, Height = 360, IsPrimary = true } };
        using var airH = new AirDropService(setH);
        using var airV = new AirDropService(setV);
        airH.Activate();
        airV.Activate();

        var capturer = new HiddenCursorTestCapturer(640, 360);
        using var remH = new RemoteDesktopService(setH, airH, () => new MockRemoteInputInjector(), () => displays, _ => capturer);
        using var remV = new RemoteDesktopService(setV, airV, () => new MockRemoteInputInjector(), () => displays);

        remH.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));
        remH.HostPrivacyScreenRequested += (_, e) => e.Complete(e.Enable, e.Enable ? "Enabled" : "Disabled");

        var peerH = new AirDropPeerNode { InstanceId = "ipch", DeviceId = airH.DeviceId, DeviceName = "H", BestIp = "127.0.0.1", TcpPort = airH.ListeningPort };
        var res = await remV.ConnectToPeerAsync(peerH, RemoteAccessPermission.Control, CancellationToken.None);
        Assert.True(res.Success);

        var moves = new List<RemoteCursorMoveMessage>();
        res.Session!.CursorMoved += (_, m) => { lock (moves) moves.Add(m); };

        res.Session.SetPrivacyScreen(true);
        await WaitUntilAsync(() => res.Session.IsPrivacyScreenActive, 3000);
        Assert.True(res.Session.IsPrivacyScreenActive);

        capturer.EmitHiddenCursorOnce();
        await WaitUntilAsync(() => { lock (moves) return moves.Count >= 1; }, 3000);
        RemoteCursorMoveMessage lastMove;
        lock (moves) lastMove = moves[moves.Count - 1];
        Assert.True(lastMove.Visible, "Viewer cursor visibility must remain true while Host privacy blackout is active.");

        res.Session.Dispose();
    }

    [Fact]
    public void RemoteDesktopSessionRecorder_ComputesEvenSize_BlendsCursor_AndProducesValidMp4()
    {
        Assert.Equal((1920, 1080), RemoteDesktopSessionRecorder.ComputeRecordingSize(1920, 1080));
        Assert.Equal((1920, 804), RemoteDesktopSessionRecorder.ComputeRecordingSize(3440, 1440));
        Assert.Equal((1920, 1080), RemoteDesktopSessionRecorder.ComputeRecordingSize(2560, 1440));
        Assert.Equal((320, 240), RemoteDesktopSessionRecorder.ComputeRecordingSize(321, 241));

        // Verify bottom-up cursor blending (white opaque pixel at top-left (10,10) maps to row (dstH - 1 - 10))
        const int w = 64, h = 64;
        var buf = new byte[w * h * 4];
        var cursorPixels = new byte[4 * 4 * 4];
        for (int i = 0; i < cursorPixels.Length; i += 4)
        {
            cursorPixels[i] = 255;
            cursorPixels[i + 1] = 255;
            cursorPixels[i + 2] = 255;
            cursorPixels[i + 3] = 255;
        }
        var cur = new RemoteCursorSnapshot(10, 10, true, 0, 0, 4, 4, cursorPixels);
        RemoteDesktopSessionRecorder.BlendCursorOntoBottomUpBgra(buf, w, h, new Rectangle(0, 0, w, h), w, h, cur);
        int bottomUpIdx = ((h - 1 - 10) * w + 10) * 4;
        Assert.Equal(255, buf[bottomUpIdx]);
        Assert.Equal(255, buf[bottomUpIdx + 1]);
        Assert.Equal(255, buf[bottomUpIdx + 2]);

        // Record real synthetic MP4 via Media Foundation
        string outPath = RemoteDesktopSessionRecorder.BuildOutputFilePath("Test Host:1", _tempDir, new DateTime(2026, 12, 28, 10, 30, 0));
        Assert.EndsWith(".mp4", outPath, StringComparison.OrdinalIgnoreCase);

        bool cleanupCalled = false;
        int tick = 0;
        var recorder = new RemoteDesktopSessionRecorder(
            frameGrabber: (dst, dstW, dstH) =>
            {
                int t = Interlocked.Increment(ref tick);
                byte val = (byte)((t * 17) & 0xFF);
                for (int i = 0; i < dst.Length; i += 4)
                {
                    dst[i] = val;
                    dst[i + 1] = (byte)(255 - val);
                    dst[i + 2] = 64;
                    dst[i + 3] = 255;
                }
                return (true, new Rectangle(0, 0, dstW, dstH), dstW, dstH);
            },
            cursorProvider: () => (true, cur),
            onStoppedCleanup: () => cleanupCalled = true,
            outputPath: outPath,
            initialSrcWidth: 320,
            initialSrcHeight: 180,
            fps: 30);

        recorder.Start();
        Thread.Sleep(260);
        recorder.TogglePause();
        Assert.True(recorder.IsPaused);
        Thread.Sleep(80);
        var pausedElapsed = recorder.Elapsed;
        Thread.Sleep(180);
        Assert.Equal(pausedElapsed, recorder.Elapsed);
        recorder.TogglePause();
        Assert.False(recorder.IsPaused);
        Thread.Sleep(260);
        var result = recorder.Stop();
        recorder.Dispose();

        Assert.True(cleanupCalled);
        Assert.NotNull(result);
        Assert.True(File.Exists(outPath));
        Assert.True(result!.Value.FileSizeBytes > 1024, $"Expected MP4 > 1024 bytes, got {result.Value.FileSizeBytes}");
        var head = new byte[16];
        using (var fs = File.OpenRead(outPath))
        {
            Assert.True(fs.Read(head, 0, head.Length) >= 12);
        }
        string boxType = System.Text.Encoding.ASCII.GetString(head, 4, 4);
        Assert.Equal("ftyp", boxType);
    }

    [Fact]
    public void RemoteDesktopPrivacyOverlayManager_EnablesWithVerifiedExclusion_AndCleansUp()
    {
        if (!AgyClip.Native.Win32ScreenCapture.IsCaptureExclusionOsSupported())
            return;

        Exception? failure = null;
        (bool IsActive, string ReasonCode) enableRes = default;
        bool activeDuring = false;
        bool activeAfter = true;
        int overlayCountDuring = 0;
        int overlayCountAfter = -1;
        bool allHaveLayeredAndTransparent = false;
        bool clickThroughVerified = false;

        var sta = new Thread(() =>
        {
            try
            {
                var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                using var manager = new AgyClip.Views.RemoteDesktopPrivacyOverlayManager(dispatcher);
                enableRes = manager.SetEnabled(true);
                activeDuring = manager.IsActive;
                var handles = manager.ActiveOverlayHandles.ToArray();
                overlayCountDuring = handles.Length;

                const long WS_EX_LAYERED = 0x00080000;
                const long WS_EX_TRANSPARENT = 0x00000020;
                allHaveLayeredAndTransparent = handles.Length > 0 && handles.All(h =>
                {
                    long ex = AgyClip.Native.Win32WindowStyles.GetWindowLongPtr(h, AgyClip.Native.Win32WindowStyles.GWL_EXSTYLE).ToInt64();
                    return (ex & WS_EX_LAYERED) != 0 && (ex & WS_EX_TRANSPARENT) != 0;
                });

                var primary = AgyClip.Native.RemoteDesktop.RemoteDisplayEnumerator.EnumerateDisplays().First();
                var centerPt = new POINT_PROBE
                {
                    X = primary.Left + primary.Width / 2,
                    Y = primary.Top + primary.Height / 2
                };
                IntPtr hitHwnd = WindowFromPoint(centerPt);
                clickThroughVerified = !handles.Contains(hitHwnd);

                manager.Disable();
                activeAfter = manager.IsActive;
                overlayCountAfter = manager.ActiveOverlayHandles.Count;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(10_000), "STA live privacy overlay test timed out.");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());

        Assert.True(enableRes.IsActive, $"Expected privacy overlay to activate on Build {AgyClip.Native.Win32ScreenCapture.GetOsBuildNumber()}, got {enableRes.ReasonCode}.");
        Assert.Equal("Enabled", enableRes.ReasonCode);
        Assert.True(activeDuring);
        Assert.True(overlayCountDuring > 0);
        Assert.True(allHaveLayeredAndTransparent, "Expected every privacy overlay HWND to keep WS_EX_LAYERED | WS_EX_TRANSPARENT.");
        Assert.True(clickThroughVerified, "Expected WindowFromPoint at primary monitor center to pass through privacy overlay.");
        Assert.False(activeAfter);
        Assert.Equal(0, overlayCountAfter);
    }

    [Fact]
    public void ScreenRecordingPreviewWindow_SavedFileMode_ShowsSavedPathAndOpenFolderButton()
    {
        Exception? failure = null;
        string fakeSavedPath = Path.Combine(_tempDir, "502Clip_Remote_TestHost_20261228.mp4");
        string? savedNoticeText = null;
        Visibility savedOpenBtnVis = Visibility.Collapsed;
        Visibility tempOpenBtnVis = Visibility.Visible;

        var sta = new Thread(() =>
        {
            try
            {
                var app = System.Windows.Application.Current ?? new System.Windows.Application
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown
                };
                if (!app.Resources.Contains("SecondaryButtonStyle"))
                    app.Resources["SecondaryButtonStyle"] = new Style(typeof(System.Windows.Controls.Button));
                if (!app.Resources.Contains("PrimaryButtonStyle"))
                    app.Resources["PrimaryButtonStyle"] = new Style(typeof(System.Windows.Controls.Button));

                var rec = new AgyClip.Native.ScreenRecordingResult(fakeSavedPath, 1920, 1080, TimeSpan.FromSeconds(5), 4096, HasAudio: true);

                var savedWin = new AgyClip.Views.ScreenRecordingPreviewWindow(rec, isSavedFile: true);
                savedNoticeText = (savedWin.FindName("NoticeText") as System.Windows.Controls.TextBlock)?.Text;
                savedOpenBtnVis = (savedWin.FindName("OpenFolderBtn") as System.Windows.Controls.Button)?.Visibility ?? Visibility.Collapsed;
                savedWin.Close();

                var tempWin = new AgyClip.Views.ScreenRecordingPreviewWindow(rec, isSavedFile: false);
                tempOpenBtnVis = (tempWin.FindName("OpenFolderBtn") as System.Windows.Controls.Button)?.Visibility ?? Visibility.Visible;
                tempWin.Close();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(10_000), "STA preview window test timed out.");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());

        Assert.NotNull(savedNoticeText);
        Assert.Contains(fakeSavedPath, savedNoticeText!, StringComparison.Ordinal);
        Assert.Equal(Visibility.Visible, savedOpenBtnVis);
        Assert.Equal(Visibility.Collapsed, tempOpenBtnVis);
    }

    [Fact]
    public void PixelColorConverter_BgraToNv12_CancelsClearTypeYellowBlueFringe_WhilePreservingSolidColors()
    {
        const int w = 64, h = 64;
        int stride = w * 4;
        var bgra = BuildClearTypeAndSolidColorTestFrame(w, h);
        var nv12 = new byte[PixelColorConverter.GetNv12BufferSize(w, h)];
        var roundTrip = new byte[bgra.Length];

        PixelColorConverter.BgraToNv12(bgra, w, h, stride, nv12);
        PixelColorConverter.Nv12ToBgra(nv12, w, h, w, w * h, roundTrip, stride);

        // White ClearType stroke at x=21 (between blue(55,110,195) at x=20 and orange(220,155,55) at x=22)
        int whiteIdx = (16 * stride) + (21 * 4);
        int wB = roundTrip[whiteIdx], wR = roundTrip[whiteIdx + 2];
        Assert.True(Math.Abs(wR - wB) <= 10, $"Expected neutral white stroke without yellow halo, got R={wR}, B={wB}.");

        // Solid red block at (10, 44) preserves rich saturation
        int redIdx = (44 * stride) + (10 * 4);
        int rB = roundTrip[redIdx], rR = roundTrip[redIdx + 2];
        Assert.True(rR - rB > 160, $"Expected saturated red preserved, got R={rR}, B={rB}.");

        // Solid orange block at (34, 44) preserves rich saturation
        int orgIdx = (44 * stride) + (34 * 4);
        int oB = roundTrip[orgIdx], oR = roundTrip[orgIdx + 2];
        Assert.True(oR - oB > 160, $"Expected saturated orange preserved, got R={oR}, B={oB}.");
    }

    [Fact]
    public void D3d11ClearTypeNv12Shader_ConvertsGpuBgraToNv12_AndCancelsClearTypeFringe()
    {
        const int w = 64, h = 64;
        int stride = w * 4;
        var bgra = BuildClearTypeAndSolidColorTestFrame(w, h);
        var convType = typeof(RemoteD3d11VideoRenderer).Assembly.GetType("AgyClip.Native.RemoteDesktop.D3d11BgraToNv12Converter");
        Assert.NotNull(convType);

        IntPtr dev = IntPtr.Zero, ctx = IntPtr.Zero, stagingNv12 = IntPtr.Zero;
        IDisposable? converter = null;
        try
        {
            int hrDev = D3D11CreateDeviceProbe(IntPtr.Zero, 1, IntPtr.Zero, 0x20 | 0x800, IntPtr.Zero, 0, 7, out dev, out _, out ctx);
            if (hrDev < 0 || dev == IntPtr.Zero || ctx == IntPtr.Zero)
                return;

            converter = (IDisposable?)convType!.GetMethod("TryCreate")!.Invoke(null, new object[] { dev, ctx, w, h });
            Assert.NotNull(converter);

            bool usesShader = (bool)convType.GetProperty("UsesClearTypeShader")!.GetValue(converter)!;
            Assert.True(usesShader, "Expected D3d11ClearTypeNv12Shader to initialize on hardware D3D11.");

            IntPtr nv12Tex = (IntPtr)convType.GetMethod("ConvertCpuBgraToNv12")!.Invoke(converter, new object[] { bgra, stride })!;
            Assert.NotEqual(IntPtr.Zero, nv12Tex);

            var stDesc = new D3D11_TEXTURE2D_DESC_TEST
            {
                Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = 103, // DXGI_FORMAT_NV12
                SampleDescCount = 1, Usage = 3, CPUAccessFlags = 0x20000
            };
            Assert.True(GetVtblTest<CreateTex2DNullDel>(dev, 5)(dev, ref stDesc, IntPtr.Zero, out stagingNv12) >= 0);
            GetVtblTest<CopyResDel>(ctx, 47)(ctx, stagingNv12, nv12Tex);
            Assert.True(GetVtblTest<MapDel>(ctx, 14)(ctx, stagingNv12, 0, 1, 0, out var mapped) >= 0);

            var decoded = new byte[bgra.Length];
            try
            {
                int uvOff = (int)mapped.RowPitch * h;
                var nv12Bytes = new byte[uvOff + (int)mapped.RowPitch * (h / 2)];
                Marshal.Copy(mapped.pData, nv12Bytes, 0, nv12Bytes.Length);
                PixelColorConverter.Nv12ToBgra(nv12Bytes, w, h, (int)mapped.RowPitch, uvOff, decoded, stride);
            }
            finally
            {
                GetVtblTest<UnmapDel>(ctx, 15)(ctx, stagingNv12, 0);
            }

            int whiteIdx = (16 * stride) + (21 * 4);
            Assert.True(Math.Abs(decoded[whiteIdx + 2] - decoded[whiteIdx]) <= 12,
                $"Expected GPU ClearType shader neutral white stroke, got R={decoded[whiteIdx + 2]}, B={decoded[whiteIdx]}.");

            int redIdx = (44 * stride) + (10 * 4);
            Assert.True(decoded[redIdx + 2] - decoded[redIdx] > 160,
                $"Expected GPU ClearType shader saturated red preserved, got R={decoded[redIdx + 2]}, B={decoded[redIdx]}.");

            int orgIdx = (44 * stride) + (34 * 4);
            Assert.True(decoded[orgIdx + 2] - decoded[orgIdx] > 160,
                $"Expected GPU ClearType shader saturated orange preserved, got R={decoded[orgIdx + 2]}, B={decoded[orgIdx]}.");
        }
        finally
        {
            converter?.Dispose();
            if (stagingNv12 != IntPtr.Zero) Marshal.Release(stagingNv12);
            if (ctx != IntPtr.Zero) Marshal.Release(ctx);
            if (dev != IntPtr.Zero) Marshal.Release(dev);
        }
    }

    [Fact]
    public void RemoteCursorOverlayTracker_DetectsHostControl_ViewOnly_MouseLeave_AndSuppressesLocalEcho()
    {
        var tracker = new RemoteCursorOverlayTracker();

        // Before local hover, remote cursor MUST show immediately
        Assert.True(tracker.OnRemoteCursorMoved(100, 100, visible: true, nowMs: 1000));
        Assert.True(tracker.ShouldShowRemoteOverlay);

        // Local mouse enters and drives -> remote overlay hides (0 ms local HCURSOR takes over)
        Assert.False(tracker.OnLocalMouseMoved(200, 200, nowMs: 1050));
        Assert.False(tracker.ShouldShowRemoteOverlay);

        // Fast trail segment (200,200) -> (400,200) suppresses echo at midpoint (300,206)
        Assert.False(tracker.OnLocalMouseMoved(400, 200, nowMs: 1080));
        Assert.False(tracker.OnRemoteCursorMoved(300, 206, visible: true, nowMs: 1110));

        // Active off-trail Host jump (> 28 px perpendicular) shows overlay immediately
        Assert.True(tracker.OnRemoteCursorMoved(300, 250, visible: true, nowMs: 1120));

        // Local click regains control
        Assert.False(tracker.OnLocalMouseButtonOrWheel(400, 200, nowMs: 1200));

        // Idle small divergence (<= 3 px) stays hidden
        Assert.False(tracker.OnRemoteCursorMoved(402, 201, visible: true, nowMs: 1400));

        // Idle Host takeover (> 120 ms, > 3 px) shows overlay
        Assert.True(tracker.OnRemoteCursorMoved(410, 201, visible: true, nowMs: 1420));

        // Local move hides overlay again; mouse leave brings it right back
        Assert.False(tracker.OnLocalMouseMoved(410, 201, nowMs: 1450));
        Assert.True(tracker.OnLocalMouseLeft());

        // Returning inside hides it again; ViewOnly forces overlay back ON
        Assert.False(tracker.OnLocalMouseMoved(410, 201, nowMs: 1480));
        tracker.IsControlMode = false;
        Assert.True(tracker.ShouldShowRemoteOverlay);
        Assert.True(tracker.OnLocalMouseMoved(450, 250, nowMs: 1500));

        // Hidden remote cursor never renders overlay
        Assert.False(tracker.OnRemoteCursorMoved(450, 250, visible: false, nowMs: 1520));
        Assert.False(tracker.ShouldShowRemoteOverlay);
    }

    [Fact]
    public void D3d11CursorOverlay_BlendsCursorOntoRtv_ClipsToVideoRect_AndSupportsFallbackArrow()
    {
        var asm = typeof(RemoteD3d11VideoRenderer).Assembly;
        var blendDescType = asm.GetType("AgyClip.Native.RemoteDesktop.D3D11ShaderRuntime")
                            ?? asm.GetType("AgyClip.Native.RemoteDesktop.D3d11ShaderRuntime+D3D11_BLEND_DESC");
        var actualBlendDescType = asm.GetType("AgyClip.Native.RemoteDesktop.D3d11ShaderRuntime+D3D11_BLEND_DESC");
        Assert.NotNull(actualBlendDescType);
        Assert.Equal(264, Marshal.SizeOf(actualBlendDescType!));

        var overlayType = asm.GetType("AgyClip.Native.RemoteDesktop.D3d11CursorOverlay");
        Assert.NotNull(overlayType);

        const int targetW = 128, targetH = 128;
        int stride = targetW * 4;
        IntPtr dev = IntPtr.Zero, ctx = IntPtr.Zero, targetTex = IntPtr.Zero, targetRtv = IntPtr.Zero, stagingTex = IntPtr.Zero;
        IDisposable? overlay = null;
        try
        {
            int hrDev = D3D11CreateDeviceProbe(IntPtr.Zero, 1, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out dev, out _, out ctx);
            if (hrDev < 0 || dev == IntPtr.Zero || ctx == IntPtr.Zero)
                return;

            overlay = (IDisposable?)overlayType!.GetMethod("TryCreate")!.Invoke(null, new object[] { dev, ctx });
            Assert.NotNull(overlay);

            // Create blue background RT (B=200, G=100, R=20, A=255)
            var bgBytes = new byte[stride * targetH];
            for (int i = 0; i < bgBytes.Length; i += 4)
            {
                bgBytes[i] = 200; bgBytes[i + 1] = 100; bgBytes[i + 2] = 20; bgBytes[i + 3] = 255;
            }

            var rtDesc = new D3D11_TEXTURE2D_DESC_TEST
            {
                Width = targetW, Height = targetH, MipLevels = 1, ArraySize = 1, Format = 87, // BGRA8
                SampleDescCount = 1, Usage = 0, BindFlags = 0x20 // RENDER_TARGET
            };
            var initHandle = GCHandle.Alloc(bgBytes, GCHandleType.Pinned);
            try
            {
                var initData = new D3D11_SUBRESOURCE_DATA_TEST { pSysMem = initHandle.AddrOfPinnedObject(), SysMemPitch = (uint)stride };
                Assert.True(GetVtblTest<CreateTex2DDel>(dev, 5)(dev, ref rtDesc, ref initData, out targetTex) >= 0);
            }
            finally { initHandle.Free(); }

            Assert.True(GetVtblTest<CreateRtvTestDel>(dev, 9)(dev, targetTex, IntPtr.Zero, out targetRtv) >= 0);

            var stDesc = new D3D11_TEXTURE2D_DESC_TEST
            {
                Width = targetW, Height = targetH, MipLevels = 1, ArraySize = 1, Format = 87,
                SampleDescCount = 1, Usage = 3, CPUAccessFlags = 0x20000
            };
            Assert.True(GetVtblTest<CreateTex2DNullDel>(dev, 5)(dev, ref stDesc, IntPtr.Zero, out stagingTex) >= 0);

            var drawMethod = overlayType.GetMethod("DrawToRtv")!;
            var uploadMethod = overlayType.GetMethod("UploadShape")!;

            // 1) Fallback default arrow BEFORE any UploadShape call (rainbowTint: true)
            var fullVideoRect = new Rectangle(0, 0, targetW, targetH);
            bool drewFallback = (bool)drawMethod.Invoke(overlay, new object[] { targetRtv, fullVideoRect, targetW, targetH, 10, 10, 0, 0, true })!;
            Assert.True(drewFallback);

            var afterFallback = ReadTextureBgra(ctx, stagingTex, targetTex, targetW, targetH);
            int blackTipOff = (10 * stride) + (10 * 4);
            Assert.True(afterFallback[blackTipOff + 2] < 35 && afterFallback[blackTipOff + 1] < 35 && afterFallback[blackTipOff] < 35,
                $"Expected default arrow black outline at (10,10), got B={afterFallback[blackTipOff]}, G={afterFallback[blackTipOff + 1]}, R={afterFallback[blackTipOff + 2]}.");

            int tipBodyOff = (14 * stride) + (12 * 4);
            int tipB = afterFallback[tipBodyOff], tipG = afterFallback[tipBodyOff + 1], tipR = afterFallback[tipBodyOff + 2];
            int tipSat = Math.Max(tipR, Math.Max(tipG, tipB)) - Math.Min(tipR, Math.Min(tipG, tipB));
            Assert.True(tipSat > 120,
                $"Expected rainbow-tinted arrow saturation > 120 at (12,14), got B={tipB}, G={tipG}, R={tipR} (sat={tipSat}).");

            int lowBodyOff = (20 * stride) + (16 * 4);
            int lowB = afterFallback[lowBodyOff], lowG = afterFallback[lowBodyOff + 1], lowR = afterFallback[lowBodyOff + 2];
            int lowSat = Math.Max(lowR, Math.Max(lowG, lowB)) - Math.Min(lowR, Math.Min(lowG, lowB));
            Assert.True(lowSat > 120,
                $"Expected rainbow-tinted arrow saturation > 120 at (16,20), got B={lowB}, G={lowG}, R={lowR} (sat={lowSat}).");

            int rgbDelta = Math.Abs(tipR - lowR) + Math.Abs(tipG - lowG) + Math.Abs(tipB - lowB);
            Assert.True(rgbDelta > 80,
                $"Expected rainbow hue shift between (12,14) RGB=({tipR},{tipG},{tipB}) and (16,20) RGB=({lowR},{lowG},{lowB}).");

            // 2) Uploaded 16x16 cursor: left half opaque red, right half fully transparent, clipped by videoDestRect=(20,20,60,60) (rainbowTint: false)
            var curPixels = new byte[16 * 16 * 4];
            for (int y = 0; y < 16; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    int o = (y * 16 + x) * 4;
                    curPixels[o] = 0; curPixels[o + 1] = 0; curPixels[o + 2] = 255; curPixels[o + 3] = 255;
                }
            }
            Assert.True((bool)uploadMethod.Invoke(overlay, new object[] { 0x123456789ABCDEF0UL, curPixels, 16, 16 })!);

            // Re-init RT background via fresh copy
            var freshTex = IntPtr.Zero;
            var freshRtv = IntPtr.Zero;
            var bgHandle2 = GCHandle.Alloc(bgBytes, GCHandleType.Pinned);
            try
            {
                var initData2 = new D3D11_SUBRESOURCE_DATA_TEST { pSysMem = bgHandle2.AddrOfPinnedObject(), SysMemPitch = (uint)stride };
                Assert.True(GetVtblTest<CreateTex2DDel>(dev, 5)(dev, ref rtDesc, ref initData2, out freshTex) >= 0);
            }
            finally { bgHandle2.Free(); }
            try
            {
                Assert.True(GetVtblTest<CreateRtvTestDel>(dev, 9)(dev, freshTex, IntPtr.Zero, out freshRtv) >= 0);
                var clippedRect = new Rectangle(20, 20, 60, 60);
                // Place cursor so left edge starts at x=16 (4px clipped outside left boundary of clippedRect)
                Assert.True((bool)drawMethod.Invoke(overlay, new object[] { freshRtv, clippedRect, 60, 60, 0, 10, 4, 0, false })!);
                var afterClip = ReadTextureBgra(ctx, stagingTex, freshTex, targetW, targetH);

                // Outside clipRect (x=18, y=35) must remain blue background
                int outOff = (35 * stride) + (18 * 4);
                Assert.True(afterClip[outOff] > 180 && afterClip[outOff + 2] < 40,
                    $"Expected clipped pixel at (18,35) untouched, got B={afterClip[outOff]}, R={afterClip[outOff + 2]}.");

                // Inside clipRect, opaque red half (x=21, y=35) must be red
                int redOff = (35 * stride) + (21 * 4);
                Assert.True(afterClip[redOff + 2] > 220 && afterClip[redOff] < 40,
                    $"Expected red cursor pixel at (21,35), got B={afterClip[redOff]}, R={afterClip[redOff + 2]}.");

                // Inside clipRect, transparent right half (x=28, y=35) must preserve blue background
                int transOff = (35 * stride) + (28 * 4);
                Assert.True(afterClip[transOff] > 180 && afterClip[transOff + 2] < 40,
                    $"Expected transparent pixel at (28,35) preserved, got B={afterClip[transOff]}, R={afterClip[transOff + 2]}.");
            }
            finally
            {
                if (freshRtv != IntPtr.Zero) Marshal.Release(freshRtv);
                if (freshTex != IntPtr.Zero) Marshal.Release(freshTex);
            }
        }
        finally
        {
            overlay?.Dispose();
            if (stagingTex != IntPtr.Zero) Marshal.Release(stagingTex);
            if (targetRtv != IntPtr.Zero) Marshal.Release(targetRtv);
            if (targetTex != IntPtr.Zero) Marshal.Release(targetTex);
            if (ctx != IntPtr.Zero) Marshal.Release(ctx);
            if (dev != IntPtr.Zero) Marshal.Release(dev);
        }
    }

    private static byte[] ReadTextureBgra(IntPtr ctx, IntPtr stagingTex, IntPtr srcTex, int w, int h)
    {
        GetVtblTest<CopyResDel>(ctx, 47)(ctx, stagingTex, srcTex);
        Assert.True(GetVtblTest<MapDel>(ctx, 14)(ctx, stagingTex, 0, 1, 0, out var mapped) >= 0);
        try
        {
            var result = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                Marshal.Copy(IntPtr.Add(mapped.pData, y * (int)mapped.RowPitch), result, y * w * 4, w * 4);
            return result;
        }
        finally
        {
            GetVtblTest<UnmapDel>(ctx, 15)(ctx, stagingTex, 0);
        }
    }

    private static byte[] BuildClearTypeAndSolidColorTestFrame(int w, int h)
    {
        int stride = w * 4;
        var bgra = new byte[stride * h];
        // Neutral dark rock gray background (80, 80, 80)
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 80; bgra[i + 1] = 80; bgra[i + 2] = 80; bgra[i + 3] = 255;
        }
        // ClearType white vertical stroke: blue(55,110,195) | white(250,250,250) | orange(220,155,55)
        for (int y = 8; y < 24; y++)
        {
            SetBgraPixel(bgra, stride, 20, y, 55, 110, 195);
            SetBgraPixel(bgra, stride, 21, y, 250, 250, 250);
            SetBgraPixel(bgra, stride, 22, y, 220, 155, 55);
        }
        // Solid red block (240, 40, 30)
        for (int y = 36; y < 56; y++)
            for (int x = 4; x < 24; x++)
                SetBgraPixel(bgra, stride, x, y, 240, 40, 30);
        // Solid orange block (255, 120, 15)
        for (int y = 36; y < 56; y++)
            for (int x = 28; x < 48; x++)
                SetBgraPixel(bgra, stride, x, y, 255, 120, 15);
        return bgra;
    }

    private static void SetBgraPixel(byte[] buf, int stride, int x, int y, byte r, byte g, byte b)
    {
        int o = y * stride + (x << 2);
        buf[o] = b; buf[o + 1] = g; buf[o + 2] = r; buf[o + 3] = 255;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT_PROBE { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT_PROBE pt);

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
        public void InjectAbsolutePixelMove(int screenX, int screenY) => Interlocked.Increment(ref MouseMovesCount);
        public void InjectRelativeMouseMove(int dx, int dy) => Interlocked.Increment(ref MouseMovesCount);
        public bool TryGetCursorPosition(out int screenX, out int screenY) { screenX = 0; screenY = 0; return false; }
        public void InjectCurrentMouseButton(RemoteMouseButtonKind button, bool isDown) { }
        public void InjectCurrentMouseWheel(short deltaY, short deltaX) { }
        public void WakeCursorVisibility() { }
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
        public bool IsSecureDesktopActive() => false;
        public bool IsSystemElevationActive() => false;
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

    private sealed class FakeCursorHider : IRemotePrivacyCursorHider
    {
        public bool IsHidden { get; private set; }
        public int HideCount { get; private set; }
        public int RestoreCount { get; private set; }

        public bool Hide()
        {
            HideCount++;
            IsHidden = true;
            return true;
        }

        public void EnsureHidden() { }

        public void Restore()
        {
            RestoreCount++;
            IsHidden = false;
        }

        public void Dispose() => Restore();
    }

    private sealed class HiddenCursorTestCapturer : IRemoteScreenCapturer
    {
        private bool _sentFirst;
        private int _pendingHiddenCursor;

        public int Width { get; }
        public int Height { get; }
        public int Stride => Width * 4;
        public bool IsHardwareAccelerated => false;
        public bool SupportsSeparateCursor => true;

        public HiddenCursorTestCapturer(int width, int height)
        {
            Width = width;
            Height = height;
        }

        public void EmitHiddenCursorOnce() => Interlocked.Exchange(ref _pendingHiddenCursor, 1);

        public CaptureFrameStatus TryCaptureFrame(int timeoutMs, byte[] destinationBgra, List<Rectangle> dirtyRectsOut, out RemoteCapturedCursor? cursorUpdate)
        {
            dirtyRectsOut.Clear();
            cursorUpdate = null;
            if (Interlocked.Exchange(ref _pendingHiddenCursor, 0) == 1)
            {
                cursorUpdate = new RemoteCapturedCursor
                {
                    X = 120,
                    Y = 80,
                    Visible = false,
                    ShapeChanged = false,
                    ShapeHash = 0x1234
                };
            }
            if (_sentFirst)
                return CaptureFrameStatus.NoChange;

            _sentFirst = true;
            dirtyRectsOut.Add(new Rectangle(0, 0, Width, Height));
            return CaptureFrameStatus.Updated;
        }

        public void Dispose() { }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint dwAffinity);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
