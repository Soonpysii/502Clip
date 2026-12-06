using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using AgyClip.Models;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace AgyClip.Native;

/// <summary>
/// Offline, zero-model-bloat OCR engine powered by Windows 10/11 built-in WinRT Windows.Media.Ocr.
/// Eliminates ClearType RGB color fringing via perceptual grayscale normalization, auto-inverts
/// dark-mode UI captures, stretches contrast, and applies adaptive bicubic upscaling + white quiet zone.
/// </summary>
public static class WindowsOcrService
{
    private const int QuietZonePadPx = 32;

    public static async Task<OcrRecognitionResult> RecognizeBgraAsync(
        byte[] bgraPixels,
        int width,
        int height,
        int stride,
        double scaleX,
        double scaleY)
    {
        if (bgraPixels.Length == 0 || width < 4 || height < 4)
            return new OcrRecognitionResult(IsAvailable: true, ErrorKey: "Str_ShotOcrEmpty", Lines: Array.Empty<OcrLineBox>());

        double sx = scaleX > 0 ? scaleX : 1.0;
        double sy = scaleY > 0 ? scaleY : 1.0;

        try
        {
            var engine = ResolveEngine();
            if (engine is null)
            {
                return new OcrRecognitionResult(IsAvailable: false, ErrorKey: "Str_ShotOcrUnavailable", Lines: Array.Empty<OcrLineBox>());
            }

            int maxDim = (int)Math.Min(4096, Math.Max(1024, OcrEngine.MaxImageDimension));
            var prepared = PreprocessForOcr(bgraPixels, width, height, stride, maxDim);

            var ibuffer = prepared.Pixels.AsBuffer();
            using var softBmp = SoftwareBitmap.CreateCopyFromBuffer(
                ibuffer,
                BitmapPixelFormat.Bgra8,
                prepared.Width,
                prepared.Height,
                BitmapAlphaMode.Premultiplied);

            var ocrResult = await engine.RecognizeAsync(softBmp).AsTask().ConfigureAwait(false);
            if (ocrResult is null || ocrResult.Lines.Count == 0)
            {
                return new OcrRecognitionResult(IsAvailable: true, ErrorKey: "Str_ShotOcrEmpty", Lines: Array.Empty<OcrLineBox>());
            }

            double invScaleX = 1.0 / (prepared.Upscale * sx);
            double invScaleY = 1.0 / (prepared.Upscale * sy);
            int pad = prepared.PadPx;

            var rawLines = new List<OcrLineBox>(ocrResult.Lines.Count);
            foreach (var line in ocrResult.Lines)
            {
                var words = new List<OcrWordBox>(line.Words.Count);
                foreach (var w in line.Words)
                {
                    if (string.IsNullOrWhiteSpace(w.Text)) continue;
                    var r = w.BoundingRect;
                    double dipX = Math.Max(0, (r.X - pad) * invScaleX);
                    double dipY = Math.Max(0, (r.Y - pad) * invScaleY);
                    double dipW = Math.Max(4, r.Width * invScaleX);
                    double dipH = Math.Max(8, r.Height * invScaleY);
                    words.Add(new OcrWordBox(w.Text, new OcrRect(dipX, dipY, dipW, dipH)));
                }

                if (words.Count == 0) continue;
                words.Sort((a, b) => a.Bounds.X.CompareTo(b.Bounds.X));
                rawLines.Add(BuildLineBox(words));
            }

            var orderedLines = NormalizeAndSortLines(rawLines);
            return orderedLines.Count > 0
                ? new OcrRecognitionResult(IsAvailable: true, ErrorKey: null, Lines: orderedLines)
                : new OcrRecognitionResult(IsAvailable: true, ErrorKey: "Str_ShotOcrEmpty", Lines: Array.Empty<OcrLineBox>());
        }
        catch
        {
            return new OcrRecognitionResult(IsAvailable: false, ErrorKey: "Str_ShotOcrUnavailable", Lines: Array.Empty<OcrLineBox>());
        }
    }

    private readonly record struct PreparedOcrBitmap(byte[] Pixels, int Width, int Height, double Upscale, int PadPx);

    private static PreparedOcrBitmap PreprocessForOcr(byte[] srcBgra, int srcW, int srcH, int srcStride, int maxDim)
    {
        int maxSrcSide = Math.Max(srcW, srcH);
        double targetUpscale = maxSrcSide <= 1200 ? 2.5
            : maxSrcSide <= 1800 ? 2.0
            : maxSrcSide <= 2600 ? 1.5
            : 1.0;

        int pad = maxSrcSide <= 2600 ? QuietZonePadPx : 16;
        double maxAllowedUpscale = Math.Max(1.0, (maxDim - pad * 2) / (double)maxSrcSide);
        double upscale = Math.Min(targetUpscale, maxAllowedUpscale);

        int scaledW = Math.Max(4, (int)Math.Round(srcW * upscale));
        int scaledH = Math.Max(4, (int)Math.Round(srcH * upscale));
        int outW = Math.Min(maxDim, scaledW + pad * 2);
        int outH = Math.Min(maxDim, scaledH + pad * 2);

        // Step 1: Convert to clean perceptual grayscale BEFORE scaling to eliminate ClearType RGB fringing,
        // auto-invert dark themes to dark-ink-on-light-paper, and gently normalize dynamic range.
        byte[] cleanMono = BuildCleanNormalizedMonochromeBgra(srcBgra, srcW, srcH, srcStride, out byte bgGray);

        int outStride = outW * 4;
        var outPixels = new byte[outStride * outH];

        using (var srcBmp = new Bitmap(srcW, srcH, PixelFormat.Format32bppArgb))
        {
            var srcData = srcBmp.LockBits(new Rectangle(0, 0, srcW, srcH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                Marshal.Copy(cleanMono, 0, srcData.Scan0, cleanMono.Length);
            }
            finally
            {
                srcBmp.UnlockBits(srcData);
            }

            using var dstBmp = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(dstBmp))
            {
                g.Clear(Color.FromArgb(255, bgGray, bgGray, bgGray));
                g.CompositingMode = CompositingMode.SourceCopy;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                using var attrs = new ImageAttributes();
                attrs.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(
                    srcBmp,
                    new Rectangle(pad, pad, scaledW, scaledH),
                    0, 0, srcW, srcH,
                    GraphicsUnit.Pixel,
                    attrs);
            }

            var dstData = dstBmp.LockBits(new Rectangle(0, 0, outW, outH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                if (dstData.Stride == outStride)
                {
                    Marshal.Copy(dstData.Scan0, outPixels, 0, outPixels.Length);
                }
                else
                {
                    for (int row = 0; row < outH; row++)
                        Marshal.Copy(IntPtr.Add(dstData.Scan0, row * dstData.Stride), outPixels, row * outStride, outStride);
                }
            }
            finally
            {
                dstBmp.UnlockBits(dstData);
            }
        }

        for (int i = 3; i < outPixels.Length; i += 4)
            outPixels[i] = 255;

        return new PreparedOcrBitmap(outPixels, outW, outH, upscale, pad);
    }

    private static byte[] BuildCleanNormalizedMonochromeBgra(
        byte[] srcBgra,
        int width,
        int height,
        int stride,
        out byte borderGray)
    {
        int pixelCount = width * height;
        var luma = new byte[pixelCount];
        var hist = new int[256];
        long sum = 0;

        int dst = 0;
        for (int y = 0; y < height; y++)
        {
            int rowOff = y * stride;
            for (int x = 0; x < width; x++)
            {
                int off = rowOff + (x << 2);
                int b = srcBgra[off];
                int g = srcBgra[off + 1];
                int r = srcBgra[off + 2];
                // Perceptual BT.601 luminance cleanly collapses ClearType RGB subpixel fringes into crisp gray
                byte v = (byte)((r * 77 + g * 150 + b * 29) >> 8);
                luma[dst++] = v;
                hist[v]++;
                sum += v;
            }
        }

        bool isDarkTheme = (sum / (double)Math.Max(1, pixelCount)) < 118.0;

        // Compute gentle 1%..99% contrast stretch bounds to make low-contrast UI text crisp without harsh clipping
        int loTarget = Math.Max(1, pixelCount / 100);
        int hiTarget = Math.Max(1, pixelCount - loTarget);
        int acc = 0, lo = 0, hi = 255;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc >= loTarget) { lo = i; break; }
        }
        acc = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc >= hiTarget) { hi = i; break; }
        }

        double range = Math.Max(24.0, hi - lo);
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double norm = (i - lo) / range;
            if (norm < 0) norm = 0;
            else if (norm > 1) norm = 1;
            int mapped = (int)Math.Round(norm * 255.0);
            if (isDarkTheme) mapped = 255 - mapped;
            lut[i] = (byte)mapped;
        }

        // Sample average border gray after normalization for seamless quiet-zone padding
        long borderSum = 0;
        int borderCount = 0;
        int stepX = Math.Max(1, width / 24);
        int stepY = Math.Max(1, height / 24);
        for (int x = 0; x < width; x += stepX)
        {
            borderSum += lut[luma[x]];
            borderSum += lut[luma[(height - 1) * width + x]];
            borderCount += 2;
        }
        for (int y = 0; y < height; y += stepY)
        {
            borderSum += lut[luma[y * width]];
            borderSum += lut[luma[y * width + (width - 1)]];
            borderCount += 2;
        }
        borderGray = borderCount > 0 ? (byte)(borderSum / borderCount) : (byte)255;

        var monoBgra = new byte[pixelCount * 4];
        for (int i = 0; i < pixelCount; i++)
        {
            byte v = lut[luma[i]];
            int o = i << 2;
            monoBgra[o] = v;
            monoBgra[o + 1] = v;
            monoBgra[o + 2] = v;
            monoBgra[o + 3] = 255;
        }

        return monoBgra;
    }

    private static List<OcrLineBox> NormalizeAndSortLines(List<OcrLineBox> rawLines)
    {
        if (rawLines.Count <= 1) return rawLines;

        // Sort strictly top-to-bottom, then left-to-right
        rawLines.Sort((a, b) =>
        {
            double midAY = a.Bounds.Y + a.Bounds.Height * 0.5;
            double midBY = b.Bounds.Y + b.Bounds.Height * 0.5;
            double bandTol = Math.Max(5.0, Math.Min(a.Bounds.Height, b.Bounds.Height) * 0.45);
            if (Math.Abs(midAY - midBY) <= bandTol)
                return a.Bounds.X.CompareTo(b.Bounds.X);
            return midAY.CompareTo(midBY);
        });

        // Merge fragments that WinRT split across the same horizontal text line
        var merged = new List<OcrLineBox>(rawLines.Count);
        foreach (var line in rawLines)
        {
            if (merged.Count > 0)
            {
                var prev = merged[merged.Count - 1];
                double prevMidY = prev.Bounds.Y + prev.Bounds.Height * 0.5;
                double currMidY = line.Bounds.Y + line.Bounds.Height * 0.5;
                double tol = Math.Max(5.0, Math.Min(prev.Bounds.Height, line.Bounds.Height) * 0.45);
                bool sameRow = Math.Abs(prevMidY - currMidY) <= tol && line.Bounds.X >= prev.Bounds.X;

                if (sameRow)
                {
                    var combinedWords = new List<OcrWordBox>(prev.Words.Count + line.Words.Count);
                    combinedWords.AddRange(prev.Words);
                    combinedWords.AddRange(line.Words);
                    combinedWords.Sort((a, b) => a.Bounds.X.CompareTo(b.Bounds.X));
                    merged[merged.Count - 1] = BuildLineBox(combinedWords);
                    continue;
                }
            }

            merged.Add(line);
        }

        return merged;
    }

    private static OcrLineBox BuildLineBox(List<OcrWordBox> words)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;

        foreach (var w in words)
        {
            if (w.Bounds.X < minX) minX = w.Bounds.X;
            if (w.Bounds.Y < minY) minY = w.Bounds.Y;
            if (w.Bounds.X + w.Bounds.Width > maxX) maxX = w.Bounds.X + w.Bounds.Width;
            if (w.Bounds.Y + w.Bounds.Height > maxY) maxY = w.Bounds.Y + w.Bounds.Height;
        }

        var bounds = new OcrRect(minX, minY, Math.Max(8, maxX - minX), Math.Max(12, maxY - minY));
        string text = string.Join(" ", words.Select(w => w.Text));
        return new OcrLineBox(text, bounds, words);
    }

    private static OcrEngine? ResolveEngine()
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is not null)
            return engine;

        var langs = OcrEngine.AvailableRecognizerLanguages;
        if (langs.Count > 0)
            return OcrEngine.TryCreateFromLanguage(langs[0]);

        return null;
    }
}
