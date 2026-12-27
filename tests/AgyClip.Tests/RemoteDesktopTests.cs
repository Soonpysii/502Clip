using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;
using AgyClip.Services.RemoteDesktop;
using AgyClip.Storage;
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
        Assert.InRange(targetBitrate, 30_000_000U, 50_000_000U);
        Assert.InRange(MfH264StreamEncoder.RecommendBitrateForResolution(2560, 1600, 60), 50_000_000U, 70_000_000U);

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
        public int MouseMovesCount;
        public int KeyEventsCount;
        public int ReleaseAllCount;

        public string[] GetKeyTrace()
        {
            lock (_traceLock) return _keyTrace.ToArray();
        }

        public void InjectMouseMove(RemoteDisplayInfo display, ushort normX, ushort normY) => Interlocked.Increment(ref MouseMovesCount);
        public void InjectMouseButton(RemoteDisplayInfo display, ushort normX, ushort normY, RemoteMouseButtonKind button, bool isDown) { }
        public void InjectMouseWheel(RemoteDisplayInfo display, ushort normX, ushort normY, short deltaY, short deltaX) { }
        public void InjectKey(ushort virtualKey, ushort scanCode, RemoteKeyFlags flags)
        {
            Interlocked.Increment(ref KeyEventsCount);
            lock (_traceLock)
                _keyTrace.Add($"{virtualKey:X2}:{((flags & RemoteKeyFlags.KeyUp) != 0 ? "U" : "D")}");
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
