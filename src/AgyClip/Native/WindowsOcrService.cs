using System.Runtime.InteropServices.WindowsRuntime;
using AgyClip.Models;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace AgyClip.Native;

/// <summary>
/// Offline, zero-model-bloat OCR engine powered by Windows 10/11 built-in WinRT Windows.Media.Ocr.
/// Converts raw BGRA pixels directly into SoftwareBitmap without PNG round-trip overhead.
/// </summary>
public static class WindowsOcrService
{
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

            // Ensure tightly packed BGRA buffer with opaque alpha for optimal WinRT OCR accuracy
            byte[] packed = PrepareOpaqueBgra(bgraPixels, width, height, stride);
            var ibuffer = packed.AsBuffer();
            using var softBmp = SoftwareBitmap.CreateCopyFromBuffer(
                ibuffer,
                BitmapPixelFormat.Bgra8,
                width,
                height,
                BitmapAlphaMode.Premultiplied);

            var ocrResult = await engine.RecognizeAsync(softBmp).AsTask().ConfigureAwait(false);
            if (ocrResult is null || ocrResult.Lines.Count == 0)
            {
                return new OcrRecognitionResult(IsAvailable: true, ErrorKey: "Str_ShotOcrEmpty", Lines: Array.Empty<OcrLineBox>());
            }

            var lines = new List<OcrLineBox>(ocrResult.Lines.Count);
            foreach (var line in ocrResult.Lines)
            {
                var words = new List<OcrWordBox>(line.Words.Count);
                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;

                foreach (var w in line.Words)
                {
                    if (string.IsNullOrWhiteSpace(w.Text)) continue;
                    var r = w.BoundingRect;
                    var dipRect = new OcrRect(r.X / sx, r.Y / sy, Math.Max(4, r.Width / sx), Math.Max(8, r.Height / sy));
                    words.Add(new OcrWordBox(w.Text, dipRect));

                    if (dipRect.X < minX) minX = dipRect.X;
                    if (dipRect.Y < minY) minY = dipRect.Y;
                    if (dipRect.X + dipRect.Width > maxX) maxX = dipRect.X + dipRect.Width;
                    if (dipRect.Y + dipRect.Height > maxY) maxY = dipRect.Y + dipRect.Height;
                }

                if (words.Count == 0) continue;

                var lineBounds = new OcrRect(
                    minX,
                    minY,
                    Math.Max(8, maxX - minX),
                    Math.Max(12, maxY - minY));
                lines.Add(new OcrLineBox(line.Text, lineBounds, words));
            }

            return lines.Count > 0
                ? new OcrRecognitionResult(IsAvailable: true, ErrorKey: null, Lines: lines)
                : new OcrRecognitionResult(IsAvailable: true, ErrorKey: "Str_ShotOcrEmpty", Lines: Array.Empty<OcrLineBox>());
        }
        catch
        {
            return new OcrRecognitionResult(IsAvailable: false, ErrorKey: "Str_ShotOcrUnavailable", Lines: Array.Empty<OcrLineBox>());
        }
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

    private static byte[] PrepareOpaqueBgra(byte[] bgraPixels, int width, int height, int stride)
    {
        int tightStride = width * 4;
        var output = new byte[tightStride * height];

        for (int row = 0; row < height; row++)
        {
            int srcOff = row * stride;
            int dstOff = row * tightStride;
            Buffer.BlockCopy(bgraPixels, srcOff, output, dstOff, tightStride);
            for (int col = 3; col < tightStride; col += 4)
            {
                output[dstOff + col] = 255;
            }
        }

        return output;
    }
}
