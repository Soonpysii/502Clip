using System.Diagnostics;
using System.Drawing;
using System.IO;
using AgyClip.Infrastructure;

namespace AgyClip.Native;

public readonly record struct ScreenRecordingResult(
    string FilePath,
    int Width,
    int Height,
    TimeSpan Duration,
    long FileSizeBytes,
    bool HasAudio);

/// <summary>
/// Manages single-slot temporary screen recording cache:
/// every new recording permanently deletes any previous unsaved recording cache before starting.
/// </summary>
public static class ScreenRecordingCacheManager
{
    public const string TempFolderName = "temp_recordings";
    public const string TempFileName = "last_recording.mp4";

    public static string GetTempDirectory(string? rootDirectory = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(Path.GetTempPath(), "502Clip")
            : rootDirectory!;
        return Path.Combine(baseDir, TempFolderName);
    }

    /// <summary>
    /// Permanently deletes all previous cached recordings in the temp folder and returns the fresh output path.
    /// </summary>
    public static string PrepareFreshRecordingPath(string? rootDirectory = null)
    {
        var dir = GetTempDirectory(rootDirectory);
        PurgePreviousCache(rootDirectory);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, TempFileName);
    }

    public static void PurgePreviousCache(string? rootDirectory = null)
    {
        var dir = GetTempDirectory(rootDirectory);
        if (!Directory.Exists(dir)) return;

        foreach (var file in Directory.EnumerateFiles(dir))
        {
            try { File.Delete(file); } catch { }
        }
    }
}

/// <summary>
/// Lightweight background region screen recorder combining zero-churn GDI BitBlt,
/// native Media Foundation H.264 MP4 encoding, and optional on-demand WASAPI audio.
/// </summary>
public sealed class Win32ScreenRecorder : IDisposable
{
    private readonly Rectangle _captureRectPx;
    private readonly string _outputPath;
    private readonly int _fps;
    private readonly ScreenRecordAudioMode _audioMode;

    private Thread? _workerThread;
    private volatile bool _stopRequested;
    private volatile bool _isPaused;
    private long _elapsedMs;
    private int _recordedWidth;
    private int _recordedHeight;
    private bool _audioActive;
    private Exception? _fatalError;
    private bool _disposed;

    public bool IsPaused => _isPaused;
    public TimeSpan Elapsed => TimeSpan.FromMilliseconds(Interlocked.Read(ref _elapsedMs));
    public bool AudioActive => _audioActive;

    public Win32ScreenRecorder(Rectangle screenRectPx, string outputMp4Path, ScreenRecordAudioMode audioMode = ScreenRecordAudioMode.None, int fps = 24)
    {
        int evenW = Math.Max(16, screenRectPx.Width & ~1);
        int evenH = Math.Max(16, screenRectPx.Height & ~1);
        _captureRectPx = new Rectangle(screenRectPx.Left, screenRectPx.Top, evenW, evenH);
        _outputPath = outputMp4Path;
        _audioMode = audioMode;
        _fps = Math.Max(15, Math.Min(30, fps));
        _recordedWidth = evenW;
        _recordedHeight = evenH;
    }

    public void Start()
    {
        if (_workerThread is not null) return;
        _stopRequested = false;
        _isPaused = false;
        Interlocked.Exchange(ref _elapsedMs, 0);

        _workerThread = new Thread(RecordLoop)
        {
            IsBackground = true,
            Name = "502Clip-ScreenRecorder",
            Priority = ThreadPriority.AboveNormal
        };
        _workerThread.SetApartmentState(ApartmentState.MTA);
        _workerThread.Start();
    }

    public void TogglePause() => _isPaused = !_isPaused;

    public ScreenRecordingResult? Stop()
    {
        _stopRequested = true;
        _workerThread?.Join(TimeSpan.FromSeconds(5));
        _workerThread = null;

        if (_fatalError is not null)
        {
            AppLogger.LogError("Win32ScreenRecorder.RecordLoop", _fatalError);
            return null;
        }

        if (!File.Exists(_outputPath))
            return null;

        var len = new FileInfo(_outputPath).Length;
        if (len <= 0)
            return null;

        return new ScreenRecordingResult(
            _outputPath,
            _recordedWidth,
            _recordedHeight,
            Elapsed,
            len,
            _audioActive);
    }

    private void RecordLoop()
    {
        Win32ScreenCapture.RegionCapturer? capturer = null;
        WasapiAudioCapturer? audio = null;
        MediaFoundationMp4Writer? writer = null;

        try
        {
            capturer = new Win32ScreenCapture.RegionCapturer(_captureRectPx, bottomUp: true);
            if (_audioMode != ScreenRecordAudioMode.None)
                audio = WasapiAudioCapturer.TryCreate(_audioMode);

            bool wantAudio = audio is { IsActive: true };
            writer = new MediaFoundationMp4Writer(_outputPath, capturer.Width, capturer.Height, _fps, enableAudio: wantAudio);
            _audioActive = writer.HasAudio && wantAudio;
            if (!_audioActive)
            {
                audio?.Dispose();
                audio = null;
            }

            var frameBuffer = new byte[capturer.BufferLength];
            long frameIntervalMs = Math.Max(15, 1000 / _fps);
            long frameDuration100Ns = 10_000_000L / _fps;
            long videoTimestamp100Ns = 0;
            long audioTimestamp100Ns = 0;
            const long bytesPerSecondPcm = WasapiAudioCapturer.TargetSampleRate * WasapiAudioCapturer.TargetChannels * 2;

            var sw = Stopwatch.StartNew();
            long nextFrameDueMs = 0;
            long activeRecordedMs = 0;
            long lastTickMs = 0;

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

                if (capturer.CaptureFrame(frameBuffer, drawCursor: true))
                {
                    long dur100Ns = Math.Max(frameDuration100Ns / 2, deltaMs * 10_000L);
                    writer.WriteVideoFrame(frameBuffer, videoTimestamp100Ns, dur100Ns);
                    videoTimestamp100Ns += dur100Ns;
                }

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
            capturer?.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopRequested = true;
        try { _workerThread?.Join(TimeSpan.FromSeconds(2)); } catch { }
        _workerThread = null;
    }
}
