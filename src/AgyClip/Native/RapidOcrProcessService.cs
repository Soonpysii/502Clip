using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgyClip.Infrastructure;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.Native;

/// <summary>
/// High-precision offline OCR engine backed by RapidOCR-json (PaddleOCR PP-OCRv4/v5 ONNX).
/// Runs as an isolated background pipe worker with 60-second idle auto-shutdown (zero idle RAM overhead).
/// Translates RapidOCR line boxes into proportional word/character OcrWordBox items so existing
/// WeChat-style drag-select &amp; side-panel highlight UI works identically.
/// </summary>
public static class RapidOcrProcessService
{
    private const int IdleShutdownMs = 60_000;
    private const int MaxTileSidePx = 1800;
    private const int TileOverlapPx = 120;

    private static readonly SemaphoreSlim WorkerLock = new(1, 1);
    private static readonly object ProcessSync = new();
    private static Process? _workerProcess;
    private static string? _workerExePath;
    private static System.Threading.Timer? _idleTimer;

    public static bool IsAvailable => OcrEngineManager.InspectInstallation().IsInstalled;

    public static async Task<OcrRecognitionResult?> TryRecognizeBgraAsync(
        byte[] bgraPixels,
        int width,
        int height,
        int stride,
        double scaleX,
        double scaleY)
    {
        var install = OcrEngineManager.InspectInstallation();
        if (!install.IsInstalled)
            return null;

        if (bgraPixels.Length == 0 || width < 4 || height < 4)
            return new OcrRecognitionResult(IsAvailable: true, ErrorKey: "Str_ShotOcrEmpty", Lines: Array.Empty<OcrLineBox>());

        double sx = scaleX > 0 ? scaleX : 1.0;
        double sy = scaleY > 0 ? scaleY : 1.0;

        await WorkerLock.WaitAsync().ConfigureAwait(false);
        try
        {
            CancelIdleTimer();
            var proc = EnsureWorkerStarted(install);
            if (proc is null)
                return null;

            var tiles = WindowsOcrService.BuildTilePlan(width, height, MaxTileSidePx, TileOverlapPx);
            var rawTiledLines = new List<TiledLine>(64);

            foreach (var tile in tiles)
            {
                double upscale = Math.Min(tile.Width, tile.Height) < 520 ? 1.75 : (Math.Max(tile.Width, tile.Height) <= 1200 ? 1.25 : 1.0);
                byte[] pngBytes = EncodeTileToPng(bgraPixels, stride, tile, upscale);
                string base64 = Convert.ToBase64String(pngBytes);
                string requestJson = "{\"image_base64\":\"" + base64 + "\"}";

                string? responseLine = SendRequestAndReadLine(proc, requestJson);
                if (string.IsNullOrWhiteSpace(responseLine))
                {
                    // Worker crashed or stalled -> clean up once and allow fallback
                    KillWorkerUnlocked();
                    return null;
                }

                var tileLines = ParseRapidOcrJsonToLines(
                    responseLine!,
                    offsetX: tile.X,
                    offsetY: tile.Y,
                    upscale: upscale,
                    scaleX: sx,
                    scaleY: sy);

                int tileId = (tile.Y << 16) ^ tile.X;
                foreach (var line in tileLines)
                {
                    double srcX = line.Bounds.X * sx;
                    double srcY = line.Bounds.Y * sy;
                    double srcR = line.Bounds.Right * sx;
                    double srcB = line.Bounds.Bottom * sy;

                    double margin = double.MaxValue;
                    if (tile.Left > 0) margin = Math.Min(margin, srcX - tile.Left);
                    if (tile.Top > 0) margin = Math.Min(margin, srcY - tile.Top);
                    if (tile.Right < width) margin = Math.Min(margin, tile.Right - srcR);
                    if (tile.Bottom < height) margin = Math.Min(margin, tile.Bottom - srcB);

                    rawTiledLines.Add(new TiledLine(line, margin, tileId));
                }
            }

            ScheduleIdleShutdown();

            if (rawTiledLines.Count == 0)
                return new OcrRecognitionResult(IsAvailable: true, ErrorKey: "Str_ShotOcrEmpty", Lines: Array.Empty<OcrLineBox>());

            var merged = tiles.Count > 1
                ? DeduplicateTiledLines(rawTiledLines)
                : rawTiledLines.Select(t => t.Line).ToList();

            var ordered = WindowsOcrService.OrderLinesColumnAware(merged);
            return ordered.Count > 0
                ? new OcrRecognitionResult(IsAvailable: true, ErrorKey: null, Lines: ordered)
                : new OcrRecognitionResult(IsAvailable: true, ErrorKey: "Str_ShotOcrEmpty", Lines: Array.Empty<OcrLineBox>());
        }
        catch (Exception ex)
        {
            AppLogger.LogError("RapidOcrProcessService.TryRecognizeBgraAsync", ex);
            KillWorkerUnlocked();
            return null;
        }
        finally
        {
            WorkerLock.Release();
        }
    }

    public static void Shutdown()
    {
        lock (ProcessSync)
        {
            CancelIdleTimer();
            KillWorkerUnlocked();
        }
    }

    private readonly record struct TiledLine(OcrLineBox Line, double SeamMarginPx, int TileIndex);

    /// <summary>
    /// Parses a RapidOCR-json stdout payload into AgyClip OcrLineBox items with proportional
    /// character/token OcrWordBox bounds. Pure and unit-testable.
    /// </summary>
    public static List<OcrLineBox> ParseRapidOcrJsonToLines(
        string json,
        int offsetX,
        int offsetY,
        double upscale,
        double scaleX,
        double scaleY)
    {
        var lines = new List<OcrLineBox>();
        if (string.IsNullOrWhiteSpace(json))
            return lines;

        double invUp = upscale > 0 ? 1.0 / upscale : 1.0;
        double sx = scaleX > 0 ? scaleX : 1.0;
        double sy = scaleY > 0 ? scaleY : 1.0;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("code", out var codeProp) || codeProp.GetInt32() != 100)
            return lines;

        if (!root.TryGetProperty("data", out var dataProp) || dataProp.ValueKind != JsonValueKind.Array)
            return lines;

        foreach (var item in dataProp.EnumerateArray())
        {
            if (!item.TryGetProperty("text", out var textProp) || textProp.ValueKind != JsonValueKind.String)
                continue;

            var text = textProp.GetString();
            if (string.IsNullOrWhiteSpace(text))
                continue;

            if (!item.TryGetProperty("box", out var boxProp) || boxProp.ValueKind != JsonValueKind.Array)
                continue;

            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;
            int pts = 0;

            foreach (var pt in boxProp.EnumerateArray())
            {
                if (pt.ValueKind != JsonValueKind.Array || pt.GetArrayLength() < 2) continue;
                double px = pt[0].GetDouble();
                double py = pt[1].GetDouble();
                if (px < minX) minX = px;
                if (py < minY) minY = py;
                if (px > maxX) maxX = px;
                if (py > maxY) maxY = py;
                pts++;
            }

            if (pts < 2 || maxX <= minX || maxY <= minY)
                continue;

            double srcX = offsetX + minX * invUp;
            double srcY = offsetY + minY * invUp;
            double srcW = Math.Max(4.0, (maxX - minX) * invUp);
            double srcH = Math.Max(6.0, (maxY - minY) * invUp);

            var lineRect = new OcrRect(
                Math.Max(0, srcX / sx),
                Math.Max(0, srcY / sy),
                Math.Max(4.0, srcW / sx),
                Math.Max(8.0, srcH / sy));

            var words = SplitTextLineIntoWords(text!, lineRect);
            if (words.Count > 0)
                lines.Add(new OcrLineBox(text!, lineRect, words));
        }

        return lines;
    }

    /// <summary>
    /// Splits a recognized line into selectable word/character boxes with visual-width-weighted X bounds
    /// (individual CJK characters, cohesive Latin/number/% tokens) so drag selection matches pixel glyphs tightly.
    /// </summary>
    public static List<OcrWordBox> SplitTextLineIntoWords(string text, OcrRect lineRect)
    {
        var result = new List<OcrWordBox>();
        if (string.IsNullOrEmpty(text))
            return result;

        // Compute visual weight of every character in the line
        var weights = new double[text.Length];
        double totalWeight = 0;
        for (int i = 0; i < text.Length; i++)
        {
            double w = GetCharVisualWeight(text[i]);
            weights[i] = w;
            totalWeight += w;
        }
        if (totalWeight <= 0) totalWeight = text.Length;

        // Tokenize into CJK single chars, Latin/number/%/symbol runs, and skip pure whitespace
        int idx = 0;
        double accWeight = 0;

        while (idx < text.Length)
        {
            char ch = text[idx];
            if (char.IsWhiteSpace(ch))
            {
                accWeight += weights[idx];
                idx++;
                continue;
            }

            int start = idx;
            double tokenStartW = accWeight;
            double tokenW = 0;

            if (IsCjkOrFullWidth(ch))
            {
                tokenW = weights[idx];
                accWeight += weights[idx];
                idx++;
            }
            else if (IsTokenBodyChar(ch))
            {
                while (idx < text.Length && IsTokenBodyChar(text[idx]))
                {
                    tokenW += weights[idx];
                    accWeight += weights[idx];
                    idx++;
                }
            }
            else
            {
                tokenW = weights[idx];
                accWeight += weights[idx];
                idx++;
            }

            string token = text.Substring(start, idx - start);
            double x = lineRect.X + lineRect.Width * (tokenStartW / totalWeight);
            double w = Math.Max(3.0, lineRect.Width * (tokenW / totalWeight));
            result.Add(new OcrWordBox(token, new OcrRect(x, lineRect.Y, w, lineRect.Height)));
        }

        return result;
    }

    private static bool IsCjkOrFullWidth(char ch)
    {
        int code = ch;
        return (code >= 0x4E00 && code <= 0x9FFF) ||
               (code >= 0x3400 && code <= 0x4DBF) ||
               (code >= 0x3000 && code <= 0x303F) ||
               (code >= 0xFF00 && code <= 0xFFEF);
    }

    private static bool IsTokenBodyChar(char ch) =>
        (ch >= 'A' && ch <= 'Z') ||
        (ch >= 'a' && ch <= 'z') ||
        (ch >= '0' && ch <= '9') ||
        ch is '%' or '.' or '_' or '-' or '+' or '/' or ':' or '#' or '@';

    private static double GetCharVisualWeight(char ch)
    {
        if (char.IsWhiteSpace(ch)) return 0.36;
        if (IsCjkOrFullWidth(ch)) return 1.00;
        if (ch is 'i' or 'l' or 'I' or '!' or '|' or '.' or ',' or '\'' or ':' or ';') return 0.34;
        if (ch is 'm' or 'M' or 'w' or 'W' or '%') return 0.78;
        if ((ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9')) return 0.62;
        return 0.52;
    }

    private static List<OcrLineBox> DeduplicateTiledLines(List<TiledLine> lines)
    {
        lines.Sort((a, b) => b.SeamMarginPx.CompareTo(a.SeamMarginPx));
        var kept = new List<TiledLine>(lines.Count);

        foreach (var cand in lines)
        {
            var cb = cand.Line.Bounds;
            double cCx = cb.X + cb.Width * 0.5;
            double cCy = cb.Y + cb.Height * 0.5;
            bool dup = false;

            for (int i = 0; i < kept.Count; i++)
            {
                var ex = kept[i];
                if (ex.TileIndex == cand.TileIndex) continue;

                var eb = ex.Line.Bounds;
                double interL = Math.Max(cb.X, eb.X);
                double interT = Math.Max(cb.Y, eb.Y);
                double interR = Math.Min(cb.Right, eb.Right);
                double interB = Math.Min(cb.Bottom, eb.Bottom);
                if (interR <= interL || interB <= interT) continue;

                double interArea = (interR - interL) * (interB - interT);
                double cArea = Math.Max(1.0, cb.Width * cb.Height);
                double eArea = Math.Max(1.0, eb.Width * eb.Height);
                double iou = interArea / (cArea + eArea - interArea);
                double contain = interArea / Math.Min(cArea, eArea);
                bool centerInside = cCx >= eb.X && cCx <= eb.Right && cCy >= eb.Y && cCy <= eb.Bottom;

                if (iou >= 0.35 || contain >= 0.60 || (centerInside && interArea / cArea >= 0.45))
                {
                    dup = true;
                    break;
                }
            }

            if (!dup)
                kept.Add(cand);
        }

        return kept.Select(k => k.Line).ToList();
    }

    private static Process? EnsureWorkerStarted(OcrEngineInstallation install)
    {
        lock (ProcessSync)
        {
            if (_workerProcess is not null && !_workerProcess.HasExited &&
                string.Equals(_workerExePath, install.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            {
                return _workerProcess;
            }

            KillWorkerUnlocked();

            var workDir = Path.GetDirectoryName(install.ExecutablePath) ?? install.EngineDirectory;
            string modelsArg = string.Equals(
                Path.GetFullPath(install.ModelsDirectory).TrimEnd('\\', '/'),
                Path.GetFullPath(Path.Combine(workDir, "models")).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase)
                ? "models"
                : string.Equals(
                    Path.GetFullPath(install.ModelsDirectory).TrimEnd('\\', '/'),
                    Path.GetFullPath(workDir).TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase)
                    ? "."
                    : $"\"{install.ModelsDirectory}\"";

            int threads = Math.Max(2, Math.Min(6, Environment.ProcessorCount / 2));
            var args = new StringBuilder();
            args.Append("--ensureAscii=1 ");
            args.Append($"--models={modelsArg} ");
            args.Append($"--det={install.DetModelFile} ");
            if (!string.IsNullOrEmpty(install.ClsModelFile))
                args.Append($"--cls={install.ClsModelFile} ");
            args.Append($"--rec={install.RecModelFile} ");
            args.Append($"--keys={install.KeysFile} ");
            args.Append($"--doAngle=0 --mostAngle=0 --numThread={threads} --padding=36 --maxSideLen=2048 --boxScoreThresh=0.45 --boxThresh=0.25 --unClipRatio=1.6");

            var psi = new ProcessStartInfo
            {
                FileName = install.ExecutablePath,
                Arguments = args.ToString(),
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            var proc = new Process { StartInfo = psi };
            if (!proc.Start())
                return null;

            // Drain stderr asynchronously so buffer never deadlocks
            proc.BeginErrorReadLine();

            // Wait for "OCR init completed." ready marker (with 10s safety timeout)
            var sw = Stopwatch.StartNew();
            bool ready = false;
            while (sw.ElapsedMilliseconds < 10_000 && !proc.HasExited)
            {
                var readTask = proc.StandardOutput.ReadLineAsync();
                if (!readTask.Wait(Math.Max(200, 10_000 - (int)sw.ElapsedMilliseconds)))
                    break;
                var line = readTask.Result;
                if (line is null) break;
                if (line.IndexOf("OCR init completed", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    ready = true;
                    break;
                }
            }

            if (!ready)
            {
                try { if (!proc.HasExited) proc.Kill(); } catch { }
                proc.Dispose();
                return null;
            }

            _workerProcess = proc;
            _workerExePath = install.ExecutablePath;
            return proc;
        }
    }

    private static string? SendRequestAndReadLine(Process proc, string requestJson)
    {
        if (proc.HasExited) return null;

        proc.StandardInput.WriteLine(requestJson);
        proc.StandardInput.Flush();

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 25_000 && !proc.HasExited)
        {
            var readTask = proc.StandardOutput.ReadLineAsync();
            if (!readTask.Wait(Math.Max(200, 25_000 - (int)sw.ElapsedMilliseconds)))
                return null;

            var line = readTask.Result;
            if (line is null) return null;
            var trimmed = line.Trim();
            if (trimmed.StartsWith("{", StringComparison.Ordinal))
                return trimmed;
        }

        return null;
    }

    private static byte[] EncodeTileToPng(byte[] fullBgra, int fullStride, Rectangle tile, double upscale)
    {
        int srcW = tile.Width;
        int srcH = tile.Height;
        int outW = Math.Max(4, (int)Math.Round(srcW * upscale));
        int outH = Math.Max(4, (int)Math.Round(srcH * upscale));

        using var srcBmp = new Bitmap(srcW, srcH, PixelFormat.Format32bppArgb);
        var srcData = srcBmp.LockBits(new Rectangle(0, 0, srcW, srcH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int rowBytes = srcW * 4;
            for (int y = 0; y < srcH; y++)
            {
                int srcOff = (tile.Y + y) * fullStride + (tile.X << 2);
                Marshal.Copy(fullBgra, srcOff, IntPtr.Add(srcData.Scan0, y * srcData.Stride), rowBytes);
            }
        }
        finally
        {
            srcBmp.UnlockBits(srcData);
        }

        using var ms = new MemoryStream();
        if (outW == srcW && outH == srcH)
        {
            srcBmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }

        using var dstBmp = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(dstBmp))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(srcBmp, new Rectangle(0, 0, outW, outH), 0, 0, srcW, srcH, GraphicsUnit.Pixel);
        }
        dstBmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static void ScheduleIdleShutdown()
    {
        lock (ProcessSync)
        {
            _idleTimer?.Dispose();
            _idleTimer = new System.Threading.Timer(_ => Shutdown(), null, IdleShutdownMs, Timeout.Infinite);
        }
    }

    private static void CancelIdleTimer()
    {
        lock (ProcessSync)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
        }
    }

    private static void KillWorkerUnlocked()
    {
        if (_workerProcess is not null)
        {
            try
            {
                if (!_workerProcess.HasExited)
                    _workerProcess.Kill();
            }
            catch { }
            try { _workerProcess.Dispose(); } catch { }
            _workerProcess = null;
            _workerExePath = null;
        }
    }
}
