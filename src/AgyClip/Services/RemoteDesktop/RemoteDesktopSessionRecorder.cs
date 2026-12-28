using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text.RegularExpressions;
using AgyClip.Infrastructure;
using AgyClip.Native;

namespace AgyClip.Services.RemoteDesktop;

/// <summary>
/// Background 30 FPS MP4 session recorder for LAN Remote Desktop viewer windows.
/// Reads frames via a pluggable grabber (D3D11 GPU staging readback or CPU fallback buffer),
/// keeps a clean un-composited frame buffer so repeating idle frames never double-blends the cursor,
/// and encodes directly via Windows Media Foundation H.264 MP4.
/// </summary>
public sealed class RemoteDesktopSessionRecorder : IDisposable
{
    private const byte BgB = 0x12;
    private const byte BgG = 0x10;
    private const byte BgR = 0x0E;
    private const byte BgA = 0xFF;

    private readonly Func<byte[], int, int, (bool Ok, Rectangle DestRect, int SrcW, int SrcH)> _frameGrabber;
    private readonly Func<(bool HasCursor, RemoteCursorSnapshot Cursor)>? _cursorProvider;
    private readonly Action? _onStoppedCleanup;
    private readonly string _outputPath;
    private readonly int _initialSrcWidth;
    private readonly int _initialSrcHeight;
    private readonly ScreenRecordAudioMode _audioMode;
    private readonly int _fps;

    private Thread? _workerThread;
    private volatile bool _stopRequested;
    private volatile bool _isPaused;
    private long _elapsedMs;
    private int _recordedWidth;
    private int _recordedHeight;
    private int _framesWritten;
    private bool _audioActive;
    private Exception? _fatalError;
    private int _cleanedUp;
    private bool _disposed;

    public string OutputPath => _outputPath;
    public TimeSpan Elapsed => TimeSpan.FromMilliseconds(Interlocked.Read(ref _elapsedMs));
    public int FramesWritten => Volatile.Read(ref _framesWritten);
    public bool IsPaused => _isPaused;
    public bool AudioActive => _audioActive;
    public ScreenRecordAudioMode AudioMode => _audioMode;

    public RemoteDesktopSessionRecorder(
        Func<byte[], int, int, (bool Ok, Rectangle DestRect, int SrcW, int SrcH)> frameGrabber,
        Func<(bool HasCursor, RemoteCursorSnapshot Cursor)>? cursorProvider,
        Action? onStoppedCleanup,
        string outputPath,
        int initialSrcWidth,
        int initialSrcHeight,
        ScreenRecordAudioMode audioMode = ScreenRecordAudioMode.None,
        int fps = 30)
    {
        _frameGrabber = frameGrabber ?? throw new ArgumentNullException(nameof(frameGrabber));
        _cursorProvider = cursorProvider;
        _onStoppedCleanup = onStoppedCleanup;
        _outputPath = outputPath ?? throw new ArgumentNullException(nameof(outputPath));
        _initialSrcWidth = Math.Max(16, initialSrcWidth);
        _initialSrcHeight = Math.Max(16, initialSrcHeight);
        _audioMode = audioMode;
        _fps = Math.Max(15, Math.Min(60, fps));
        var (rw, rh) = ComputeRecordingSize(_initialSrcWidth, _initialSrcHeight);
        _recordedWidth = rw;
        _recordedHeight = rh;
    }

    public void TogglePause() => _isPaused = !_isPaused;

    public static (int Width, int Height) ComputeRecordingSize(int srcWidth, int srcHeight, int maxWidth = 1920, int maxHeight = 1080)
    {
        int sw = Math.Max(16, srcWidth);
        int sh = Math.Max(16, srcHeight);
        double scale = Math.Min(1.0, Math.Min((double)maxWidth / sw, (double)maxHeight / sh));
        int w = Math.Max(16, ((int)Math.Round(sw * scale)) & ~1);
        int h = Math.Max(16, ((int)Math.Round(sh * scale)) & ~1);
        return (w, h);
    }

    public static string GetDefaultOutputDirectory()
    {
        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrWhiteSpace(videos))
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            videos = Path.Combine(profile, "Videos");
        }
        return Path.Combine(videos, "502Clip");
    }

    public static string BuildOutputFilePath(string hostName, string? outputDirectory = null, DateTime? timestamp = null)
    {
        string dir = string.IsNullOrWhiteSpace(outputDirectory) ? GetDefaultOutputDirectory() : outputDirectory!;
        string safeHost = SanitizeFileNameSegment(hostName);
        string stamp = (timestamp ?? DateTime.Now).ToString("yyyyMMdd_HHmmss");
        return Path.Combine(dir, $"502Clip_Remote_{safeHost}_{stamp}.mp4");
    }

    private static string SanitizeFileNameSegment(string? name)
    {
        string raw = string.IsNullOrWhiteSpace(name) ? "Host" : name!.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray());
        cleaned = Regex.Replace(cleaned, "_+", "_").Trim('_', '.');
        if (string.IsNullOrEmpty(cleaned)) cleaned = "Host";
        return cleaned.Length > 32 ? cleaned.Substring(0, 32) : cleaned;
    }

    public static Rectangle ComputeUniformFitRect(int srcW, int srcH, int dstW, int dstH)
    {
        if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0)
            return new Rectangle(0, 0, Math.Max(0, dstW), Math.Max(0, dstH));

        double scale = Math.Min((double)dstW / srcW, (double)dstH / srcH);
        int rw = Math.Max(1, Math.Min(dstW, (int)Math.Round(srcW * scale)));
        int rh = Math.Max(1, Math.Min(dstH, (int)Math.Round(srcH * scale)));
        int rx = (dstW - rw) / 2;
        int ry = (dstH - rh) / 2;
        return new Rectangle(rx, ry, rw, rh);
    }

    public static unsafe void BlitTopDownBgraToBottomUp(
        IntPtr srcTopDownPtr,
        int srcRowPitch,
        int srcW,
        int srcH,
        byte[] dstBottomUp,
        int dstW,
        int dstH,
        out Rectangle destRect)
    {
        destRect = Rectangle.Empty;
        if (srcTopDownPtr == IntPtr.Zero || srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0 || srcRowPitch < srcW * 4)
            return;

        int dstRowBytes = dstW * 4;
        if (dstBottomUp.Length < dstRowBytes * dstH)
            return;

        byte* srcBase = (byte*)srcTopDownPtr;
        fixed (byte* dstBase = dstBottomUp)
        {
            if (srcW == dstW && srcH == dstH)
            {
                destRect = new Rectangle(0, 0, dstW, dstH);
                for (int y = 0; y < srcH; y++)
                {
                    byte* sRow = srcBase + (long)y * srcRowPitch;
                    byte* dRow = dstBase + (long)(dstH - 1 - y) * dstRowBytes;
                    Buffer.MemoryCopy(sRow, dRow, dstRowBytes, dstRowBytes);
                }
                return;
            }

            // Fill dark background (#0E1012) for letterbox/pillarbox margins
            uint bgPixel = (uint)BgB | ((uint)BgG << 8) | ((uint)BgR << 16) | ((uint)BgA << 24);
            uint* dstU32 = (uint*)dstBase;
            int totalPixels = dstW * dstH;
            for (int i = 0; i < totalPixels; i++)
                dstU32[i] = bgPixel;

            destRect = ComputeUniformFitRect(srcW, srcH, dstW, dstH);
            int rx = destRect.X;
            int ry = destRect.Y;
            int rw = destRect.Width;
            int rh = destRect.Height;
            if (rw <= 0 || rh <= 0) return;

            int srcMaxX = srcW - 1;
            int srcMaxY = srcH - 1;
            // Fixed-point 16.16 bilinear coordinates for crisp, fast scaling
            long stepX = rw > 1 ? (((long)srcMaxX << 16) / (rw - 1)) : 0;
            long stepY = rh > 1 ? (((long)srcMaxY << 16) / (rh - 1)) : 0;

            for (int dy = 0; dy < rh; dy++)
            {
                long syFx = dy * stepY;
                int sy0 = (int)(syFx >> 16);
                int sy1 = sy0 < srcMaxY ? sy0 + 1 : srcMaxY;
                int wy = (int)(syFx & 0xFFFF);
                int iwy = 65536 - wy;

                byte* sRow0 = srcBase + (long)sy0 * srcRowPitch;
                byte* sRow1 = srcBase + (long)sy1 * srcRowPitch;
                byte* dRow = dstBase + (long)(dstH - 1 - (ry + dy)) * dstRowBytes + (rx << 2);

                for (int dx = 0; dx < rw; dx++)
                {
                    long sxFx = dx * stepX;
                    int sx0 = (int)(sxFx >> 16);
                    int sx1 = sx0 < srcMaxX ? sx0 + 1 : srcMaxX;
                    int wx = (int)(sxFx & 0xFFFF);
                    int iwx = 65536 - wx;

                    byte* p00 = sRow0 + (sx0 << 2);
                    byte* p10 = sRow0 + (sx1 << 2);
                    byte* p01 = sRow1 + (sx0 << 2);
                    byte* p11 = sRow1 + (sx1 << 2);

                    long w00 = ((long)iwx * iwy) >> 16;
                    long w10 = ((long)wx * iwy) >> 16;
                    long w01 = ((long)iwx * wy) >> 16;
                    long w11 = ((long)wx * wy) >> 16;

                    int dOff = dx << 2;
                    dRow[dOff] = (byte)((p00[0] * w00 + p10[0] * w10 + p01[0] * w01 + p11[0] * w11 + 32768) >> 16);
                    dRow[dOff + 1] = (byte)((p00[1] * w00 + p10[1] * w10 + p01[1] * w01 + p11[1] * w11 + 32768) >> 16);
                    dRow[dOff + 2] = (byte)((p00[2] * w00 + p10[2] * w10 + p01[2] * w01 + p11[2] * w11 + 32768) >> 16);
                    dRow[dOff + 3] = 255;
                }
            }
        }
    }

    public static void BlendCursorOntoBottomUpBgra(
        byte[] dstBottomUp,
        int dstW,
        int dstH,
        Rectangle videoRect,
        int remoteW,
        int remoteH,
        RemoteCursorSnapshot cursor)
    {
        if (!cursor.Visible || cursor.Width <= 0 || cursor.Height <= 0 ||
            remoteW <= 0 || remoteH <= 0 || videoRect.Width <= 0 || videoRect.Height <= 0 ||
            cursor.BgraPixels is null || cursor.BgraPixels.Length < cursor.Width * cursor.Height * 4 ||
            dstBottomUp.Length < dstW * dstH * 4)
        {
            return;
        }

        double scaleX = (double)videoRect.Width / remoteW;
        double scaleY = (double)videoRect.Height / remoteH;
        int dstStartX = videoRect.X + (int)Math.Round((cursor.X - cursor.HotX) * scaleX);
        int dstStartY = videoRect.Y + (int)Math.Round((cursor.Y - cursor.HotY) * scaleY);
        int curDrawW = Math.Max(1, (int)Math.Round(cursor.Width * scaleX));
        int curDrawH = Math.Max(1, (int)Math.Round(cursor.Height * scaleY));

        int clipMinX = Math.Max(0, videoRect.X);
        int clipMinY = Math.Max(0, videoRect.Y);
        int clipMaxX = Math.Min(dstW, videoRect.Right);
        int clipMaxY = Math.Min(dstH, videoRect.Bottom);

        int drawMinX = Math.Max(clipMinX, dstStartX);
        int drawMinY = Math.Max(clipMinY, dstStartY);
        int drawMaxX = Math.Min(clipMaxX, dstStartX + curDrawW);
        int drawMaxY = Math.Min(clipMaxY, dstStartY + curDrawH);
        if (drawMinX >= drawMaxX || drawMinY >= drawMaxY)
            return;

        int dstRowBytes = dstW * 4;
        int curRowBytes = cursor.Width * 4;

        for (int dy = drawMinY; dy < drawMaxY; dy++)
        {
            int sy = (int)(((long)(dy - dstStartY) * cursor.Height) / curDrawH);
            if ((uint)sy >= (uint)cursor.Height) continue;
            int dstRowOff = (dstH - 1 - dy) * dstRowBytes;
            int srcRowOff = sy * curRowBytes;

            for (int dx = drawMinX; dx < drawMaxX; dx++)
            {
                int sx = (int)(((long)(dx - dstStartX) * cursor.Width) / curDrawW);
                if ((uint)sx >= (uint)cursor.Width) continue;

                int sOff = srcRowOff + (sx << 2);
                byte a = cursor.BgraPixels[sOff + 3];
                if (a == 0) continue;

                int dOff = dstRowOff + (dx << 2);
                if (a == 255)
                {
                    dstBottomUp[dOff] = cursor.BgraPixels[sOff];
                    dstBottomUp[dOff + 1] = cursor.BgraPixels[sOff + 1];
                    dstBottomUp[dOff + 2] = cursor.BgraPixels[sOff + 2];
                    dstBottomUp[dOff + 3] = 255;
                }
                else
                {
                    int invA = 255 - a;
                    dstBottomUp[dOff] = (byte)((cursor.BgraPixels[sOff] * a + dstBottomUp[dOff] * invA + 127) / 255);
                    dstBottomUp[dOff + 1] = (byte)((cursor.BgraPixels[sOff + 1] * a + dstBottomUp[dOff + 1] * invA + 127) / 255);
                    dstBottomUp[dOff + 2] = (byte)((cursor.BgraPixels[sOff + 2] * a + dstBottomUp[dOff + 2] * invA + 127) / 255);
                    dstBottomUp[dOff + 3] = 255;
                }
            }
        }
    }

    public void Start()
    {
        if (_workerThread is not null || _disposed) return;
        _stopRequested = false;
        _isPaused = false;
        _audioActive = false;
        Interlocked.Exchange(ref _elapsedMs, 0);
        Interlocked.Exchange(ref _framesWritten, 0);

        _workerThread = new Thread(RecordLoop)
        {
            IsBackground = true,
            Name = "502Clip-RemoteRecorder",
            Priority = ThreadPriority.AboveNormal
        };
        _workerThread.SetApartmentState(ApartmentState.MTA);
        _workerThread.Start();
    }

    public ScreenRecordingResult? Stop()
    {
        _stopRequested = true;
        try { _workerThread?.Join(TimeSpan.FromSeconds(5)); } catch { }
        _workerThread = null;
        InvokeCleanupOnce();

        if (_fatalError is not null)
        {
            AppLogger.LogError("RemoteDesktopSessionRecorder.RecordLoop", _fatalError);
            TryDeletePartialFile();
            return null;
        }

        if (Volatile.Read(ref _framesWritten) <= 0 || !File.Exists(_outputPath))
        {
            TryDeletePartialFile();
            return null;
        }

        long len = new FileInfo(_outputPath).Length;
        if (len <= 0)
        {
            TryDeletePartialFile();
            return null;
        }

        return new ScreenRecordingResult(
            _outputPath,
            _recordedWidth,
            _recordedHeight,
            Elapsed,
            len,
            HasAudio: _audioActive);
    }

    private MediaFoundationMp4Writer CreateWriterWithFallback(bool enableAudio, out int recW, out int recH)
    {
        string? dir = Path.GetDirectoryName(_outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        (recW, recH) = ComputeRecordingSize(_initialSrcWidth, _initialSrcHeight);
        uint bitrate = (uint)Math.Max(4_000_000L, Math.Min(12_000_000L, (long)recW * recH * 6));
        try
        {
            return new MediaFoundationMp4Writer(_outputPath, recW, recH, _fps, enableAudio: enableAudio, customBitrate: bitrate);
        }
        catch
        {
            (recW, recH) = ComputeRecordingSize(_initialSrcWidth, _initialSrcHeight, 1280, 720);
            uint fallbackBitrate = (uint)Math.Max(2_500_000L, Math.Min(8_000_000L, (long)recW * recH * 5));
            return new MediaFoundationMp4Writer(_outputPath, recW, recH, _fps, enableAudio: enableAudio, customBitrate: fallbackBitrate);
        }
    }

    private void RecordLoop()
    {
        WasapiAudioCapturer? audio = null;
        MediaFoundationMp4Writer? writer = null;
        try
        {
            if (_audioMode != ScreenRecordAudioMode.None)
                audio = WasapiAudioCapturer.TryCreate(_audioMode);

            bool wantAudio = audio is { IsActive: true };
            writer = CreateWriterWithFallback(wantAudio, out int recW, out int recH);
            _audioActive = writer.HasAudio && wantAudio;
            if (!_audioActive)
            {
                audio?.Dispose();
                audio = null;
            }

            _recordedWidth = recW;
            _recordedHeight = recH;

            int bufLen = recW * recH * 4;
            var cleanFrame = new byte[bufLen];
            var compositeFrame = _cursorProvider is not null ? new byte[bufLen] : cleanFrame;
            bool hasFirstFrame = false;
            Rectangle lastDestRect = new(0, 0, recW, recH);
            int lastSrcW = _initialSrcWidth;
            int lastSrcH = _initialSrcHeight;

            var firstFrameSw = Stopwatch.StartNew();
            while (!_stopRequested && !hasFirstFrame && firstFrameSw.ElapsedMilliseconds < 3000)
            {
                audio?.DiscardBuffered();
                var (ok, destRect, srcW, srcH) = _frameGrabber(cleanFrame, recW, recH);
                if (ok)
                {
                    hasFirstFrame = true;
                    lastDestRect = destRect;
                    lastSrcW = srcW > 0 ? srcW : _initialSrcWidth;
                    lastSrcH = srcH > 0 ? srcH : _initialSrcHeight;
                    break;
                }
                Thread.Sleep(25);
            }

            if (!hasFirstFrame)
                return;

            long frameIntervalMs = Math.Max(15, 1000 / _fps);
            long frameDuration100Ns = 10_000_000L / _fps;
            long videoTimestamp100Ns = 0;
            long audioTimestamp100Ns = 0;
            const long bytesPerSecondPcm = WasapiAudioCapturer.TargetSampleRate * WasapiAudioCapturer.TargetChannels * 2;

            var sw = Stopwatch.StartNew();
            long nextFrameDueMs = 0;
            long activeRecordedMs = 0;
            long lastTickMs = 0;
            long frameIndex = 0;

            while (!_stopRequested)
            {
                long nowMs = sw.ElapsedMilliseconds;
                if (_isPaused)
                {
                    audio?.DiscardBuffered();
                    lastTickMs = nowMs;
                    nextFrameDueMs = nowMs + frameIntervalMs;
                    Thread.Sleep(30);
                    continue;
                }

                if (nowMs < nextFrameDueMs)
                {
                    int sleepMs = (int)Math.Min(15, nextFrameDueMs - nowMs);
                    if (sleepMs > 0) Thread.Sleep(sleepMs);
                    continue;
                }

                long deltaMs = lastTickMs == 0 ? frameIntervalMs : Math.Max(1, Math.Min(250, nowMs - lastTickMs));
                lastTickMs = nowMs;
                activeRecordedMs += deltaMs;
                Interlocked.Exchange(ref _elapsedMs, activeRecordedMs);

                var (ok, destRect, srcW, srcH) = _frameGrabber(cleanFrame, recW, recH);
                if (ok)
                {
                    lastDestRect = destRect;
                    if (srcW > 0) lastSrcW = srcW;
                    if (srcH > 0) lastSrcH = srcH;
                }

                byte[] frameToWrite = cleanFrame;
                if (_cursorProvider is not null)
                {
                    Buffer.BlockCopy(cleanFrame, 0, compositeFrame, 0, bufLen);
                    var (hasCursor, cursor) = _cursorProvider();
                    if (hasCursor)
                        BlendCursorOntoBottomUpBgra(compositeFrame, recW, recH, lastDestRect, lastSrcW, lastSrcH, cursor);
                    frameToWrite = compositeFrame;
                }

                long dur100Ns = frameIndex == 0 ? frameDuration100Ns : Math.Max(frameDuration100Ns / 2, deltaMs * 10_000L);
                writer.WriteVideoFrame(frameToWrite, videoTimestamp100Ns, dur100Ns);
                videoTimestamp100Ns += dur100Ns;
                frameIndex++;
                Interlocked.Exchange(ref _framesWritten, (int)Math.Min(int.MaxValue, frameIndex));

                if (audio is not null && _audioActive)
                {
                    int pcmLen = audio.DrainToPcm16(out var pcm);
                    if (pcmLen > 0)
                    {
                        long audioDur100Ns = Math.Max(10_000L, (pcmLen * 10_000_000L) / bytesPerSecondPcm);
                        long sampleTs = Math.Max(audioTimestamp100Ns, Math.Max(0L, activeRecordedMs * 10_000L - audioDur100Ns));
                        writer.WriteAudioPcm(pcm, pcmLen, sampleTs, audioDur100Ns);
                        audioTimestamp100Ns = sampleTs + audioDur100Ns;
                    }
                }

                nextFrameDueMs = nowMs + frameIntervalMs;
            }

            writer.FinalizeFile();
        }
        catch (Exception ex)
        {
            _fatalError = ex;
        }
        finally
        {
            writer?.Dispose();
            audio?.Dispose();
            InvokeCleanupOnce();
        }
    }

    private void InvokeCleanupOnce()
    {
        if (Interlocked.Exchange(ref _cleanedUp, 1) == 0)
        {
            try { _onStoppedCleanup?.Invoke(); } catch { }
        }
    }

    private void TryDeletePartialFile()
    {
        try
        {
            if (File.Exists(_outputPath))
                File.Delete(_outputPath);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopRequested = true;
        try { _workerThread?.Join(TimeSpan.FromSeconds(2)); } catch { }
        _workerThread = null;
        InvokeCleanupOnce();
    }
}
