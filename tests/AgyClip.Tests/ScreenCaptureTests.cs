using System.Drawing;
using System.Drawing.Imaging;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Views;
using AgyClip.Views.Controllers;
using Xunit;

namespace AgyClip.Tests;

public sealed class ScreenCaptureTests
{
    [Fact]
    public void CropToPngAndDib_ProducesValidPngAndDib_WithExactDimensions()
    {
        using var bmp = new Bitmap(200, 120, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            using var brush = new SolidBrush(Color.FromArgb(255, 107, 0));
            g.FillRectangle(brush, 30, 20, 80, 50);
        }

        var cropped = Win32ScreenCapture.CropToPngAndDib(bmp, new Rectangle(30, 20, 80, 50));

        Assert.Equal(80, cropped.Width);
        Assert.Equal(50, cropped.Height);
        Assert.NotNull(cropped.PngBytes);
        Assert.True(cropped.PngBytes.Length > 8);
        // PNG magic signature: 89 50 4E 47 0D 0A 1A 0A
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, cropped.PngBytes.Take(8).ToArray());

        Assert.NotNull(cropped.DibBytes);
        Assert.True(cropped.DibBytes!.Length >= 40);
        Assert.Equal(40, BitConverter.ToInt32(cropped.DibBytes, 0)); // BITMAPINFOHEADER size
        Assert.Equal(80, BitConverter.ToInt32(cropped.DibBytes, 4)); // biWidth
        Assert.Equal(50, Math.Abs(BitConverter.ToInt32(cropped.DibBytes, 8))); // biHeight
    }

    [Fact]
    public void CropToPngAndDib_ClampsOutOfBoundsRectangleSafely()
    {
        using var bmp = new Bitmap(100, 60, PixelFormat.Format32bppArgb);

        var cropped = Win32ScreenCapture.CropToPngAndDib(bmp, new Rectangle(-20, -10, 500, 500));

        Assert.Equal(100, cropped.Width);
        Assert.Equal(60, cropped.Height);
        Assert.NotEmpty(cropped.PngBytes);
        Assert.NotNull(cropped.DibBytes);
    }

    [Fact]
    public void CroppedScreenshot_IntegratesWithClipboardCaptureProcessor_AsImageClip()
    {
        using var bmp = new Bitmap(320, 180, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(245, 245, 247));
        }

        var cropped = Win32ScreenCapture.CropToPngAndDib(bmp, new Rectangle(10, 10, 160, 90));
        var formats = new List<ClipFormatData>
        {
            new() { FormatId = 49152, FormatName = "PNG", IsCustom = true, RawData = cropped.PngBytes },
            new() { FormatId = ClipboardFormatIds.Dib, FormatName = "CF_DIB", IsCustom = false, RawData = cropped.DibBytes! }
        };

        var item = ClipboardCaptureProcessor.BuildClipItem(formats, "global", "default", truncatedOversized: false);

        Assert.NotNull(item);
        Assert.Equal(ClipContentType.Image, item!.ContentType);
        Assert.NotNull(item.ThumbnailPng);
        Assert.Contains("160 × 90", item.PreviewText);
    }

    [Fact]
    public void SelectionGeometry_HitTestsCornersEdgesInteriorAndOutsideAccurately()
    {
        var box = new SelectionBounds(100, 100, 200, 150);

        Assert.Equal(SelectionDragMode.ResizeNW, ScreenshotSelectionGeometry.HitTest(box, 102, 101));
        Assert.Equal(SelectionDragMode.ResizeNE, ScreenshotSelectionGeometry.HitTest(box, 298, 102));
        Assert.Equal(SelectionDragMode.ResizeSW, ScreenshotSelectionGeometry.HitTest(box, 101, 248));
        Assert.Equal(SelectionDragMode.ResizeSE, ScreenshotSelectionGeometry.HitTest(box, 299, 251));
        Assert.Equal(SelectionDragMode.ResizeN, ScreenshotSelectionGeometry.HitTest(box, 200, 101));
        Assert.Equal(SelectionDragMode.ResizeS, ScreenshotSelectionGeometry.HitTest(box, 200, 249));
        Assert.Equal(SelectionDragMode.ResizeW, ScreenshotSelectionGeometry.HitTest(box, 101, 175));
        Assert.Equal(SelectionDragMode.ResizeE, ScreenshotSelectionGeometry.HitTest(box, 299, 175));
        Assert.Equal(SelectionDragMode.MoveSelection, ScreenshotSelectionGeometry.HitTest(box, 200, 175));
        Assert.Equal(SelectionDragMode.NewSelection, ScreenshotSelectionGeometry.HitTest(box, 50, 50));
    }

    [Fact]
    public void SelectionGeometry_ResizesWithFlipAndMovesClampedInsideScreen()
    {
        var origin = new SelectionBounds(100, 100, 200, 150);

        // Resize SE outward
        var enlarged = ScreenshotSelectionGeometry.ApplyDrag(
            SelectionDragMode.ResizeSE, origin, 300, 250, 420, 310, 1920, 1080);
        Assert.Equal(new SelectionBounds(100, 100, 320, 210), enlarged);

        // Dragging NW corner past SE corner flips smoothly without negative dimensions
        var flipped = ScreenshotSelectionGeometry.ApplyDrag(
            SelectionDragMode.ResizeNW, origin, 100, 100, 350, 300, 1920, 1080);
        Assert.Equal(new SelectionBounds(300, 250, 50, 50), flipped);

        // Moving past screen edge clamps cleanly while preserving exact box dimensions
        var moved = ScreenshotSelectionGeometry.ApplyDrag(
            SelectionDragMode.MoveSelection, origin, 150, 150, 2500, -200, 1920, 1080);
        Assert.Equal(new SelectionBounds(1720, 0, 200, 150), moved);
    }

    [Fact]
    public void SamplePixelColor_And_ColorfulCrosshairCursor_SucceedWithoutError()
    {
        using var bmp = new Bitmap(20, 20, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.Clear(Color.FromArgb(255, 255, 107, 0));

        var sampled = Win32ScreenCapture.SamplePixelColor(bmp, 50, -10);
        Assert.Equal(255, sampled.R);
        Assert.Equal(107, sampled.G);
        Assert.Equal(0, sampled.B);

        using var cursor = Win32CursorHelper.TryCreateColorfulCrosshairCursor();
        Assert.NotNull(cursor);
    }

    [Fact]
    public void RawBgraBuffer_SampleAndCrop_ProduceValidPngAnd24BitDib()
    {
        const int w = 64;
        const int h = 48;
        const int stride = w * 4;
        var bgra = new byte[stride * h];
        // Fill with BGR = (0, 107, 255) -> RGB(255, 107, 0) brand orange
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 0;
            bgra[i + 1] = 107;
            bgra[i + 2] = 255;
            bgra[i + 3] = 255;
        }

        var sampled = Win32ScreenCapture.SamplePixelColor(bgra, w, h, stride, 10, 12);
        Assert.Equal(255, sampled.R);
        Assert.Equal(107, sampled.G);
        Assert.Equal(0, sampled.B);

        var cropped = Win32ScreenCapture.CropToPngAndDib(bgra, w, h, stride, new Rectangle(8, 6, 33, 25));
        Assert.Equal(33, cropped.Width);
        Assert.Equal(25, cropped.Height);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, cropped.PngBytes.Take(8).ToArray());
        Assert.NotNull(cropped.DibBytes);
        Assert.Equal(40, BitConverter.ToInt32(cropped.DibBytes!, 0));
        Assert.Equal(33, BitConverter.ToInt32(cropped.DibBytes!, 4));
        Assert.Equal(25, BitConverter.ToInt32(cropped.DibBytes!, 8));
        Assert.Equal((ushort)24, BitConverter.ToUInt16(cropped.DibBytes!, 14));

        var shared1 = Win32CursorHelper.GetSharedColorfulCrosshairCursor();
        var shared2 = Win32CursorHelper.GetSharedColorfulCrosshairCursor();
        Assert.NotNull(shared1);
        Assert.Same(shared1, shared2);
    }

    [Fact]
    public void ScreenshotAnnotationRenderer_BurnsAllAnnotationToolsIntoCroppedPngAndDib()
    {
        const int w = 240;
        const int h = 160;
        const int stride = w * 4;
        var bgra = new byte[stride * h];

        // Fill with distinct checkerboard so Mosaic visibly averages neighboring pixels
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = y * stride + (x << 2);
                bool dark = ((x / 2) + (y / 2)) % 2 == 0;
                bgra[idx] = dark ? (byte)20 : (byte)230;
                bgra[idx + 1] = dark ? (byte)20 : (byte)230;
                bgra[idx + 2] = dark ? (byte)20 : (byte)230;
                bgra[idx + 3] = 255;
            }
        }

        var annotations = new ScreenshotAnnotation[]
        {
            new(AnnotationTool.Rectangle, 0xFFFF3B30, 3.5, new(10, 10), new(80, 60)),
            new(AnnotationTool.Ellipse, 0xFF007AFF, 3.5, new(90, 10), new(160, 60)),
            new(AnnotationTool.Arrow, 0xFFFF6B00, 4.0, new(15, 90), new(120, 130)),
            new(AnnotationTool.Freehand, 0xFF34C759, 3.0, new(130, 80), new(180, 110),
                Points: [new(130, 80), new(150, 95), new(180, 110)]),
            new(AnnotationTool.Mosaic, 0xFFFF3B30, 4.0, new(170, 10), new(220, 60)),
            new(AnnotationTool.Text, 0xFFFFCC00, 3.5, new(20, 125), new(20, 125), Text: "502Clip"),
            new(AnnotationTool.StepNumber, 0xFFFF6B00, 3.5, new(50, 130), new(50, 130), StepNumber: 1),
            new(AnnotationTool.StepNumber, 0xFF007AFF, 3.5, new(90, 130), new(90, 130), StepNumber: 12)
        };

        var plain = Win32ScreenCapture.CropToPngAndDib(bgra, w, h, stride, new Rectangle(0, 0, w, h));
        var annotated = Win32ScreenCapture.CropToPngAndDib(bgra, w, h, stride, new Rectangle(0, 0, w, h), annotations, 1.0, 1.0);

        Assert.Equal(w, annotated.Width);
        Assert.Equal(h, annotated.Height);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, annotated.PngBytes.Take(8).ToArray());
        Assert.NotNull(annotated.DibBytes);
        Assert.False(plain.PngBytes.AsSpan().SequenceEqual(annotated.PngBytes));
        Assert.False(plain.DibBytes.AsSpan().SequenceEqual(annotated.DibBytes));
    }

    [Theory]
    [InlineData(ScreenshotFrameStyle.None, 0, 0)]
    [InlineData(ScreenshotFrameStyle.Minimal, 4, 4)]
    [InlineData(ScreenshotFrameStyle.Card, 24, 24)]
    [InlineData(ScreenshotFrameStyle.Elevated, 40, 46)]
    public void ScreenshotFrameRenderer_AppliesAllFramePresets_WithExpectedDimensions(
        ScreenshotFrameStyle style,
        int expectedExtraW,
        int expectedExtraH)
    {
        const int w = 120;
        const int h = 80;
        const int stride = w * 4;
        var bgra = new byte[stride * h];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 240;
            bgra[i + 1] = 180;
            bgra[i + 2] = 60;
            bgra[i + 3] = 255;
        }

        var frame = new ScreenshotFrameOptions(style, 0xFFD1D1D6, 2);
        var result = Win32ScreenCapture.CropToPngAndDib(
            bgra, w, h, stride, new Rectangle(0, 0, w, h),
            annotations: null, scaleX: 1.0, scaleY: 1.0, frame: frame);

        Assert.Equal(w + expectedExtraW, result.Width);
        Assert.Equal(h + expectedExtraH, result.Height);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, result.PngBytes.Take(8).ToArray());
        Assert.NotNull(result.DibBytes);
        Assert.Equal(result.Width, BitConverter.ToInt32(result.DibBytes!, 4));
        Assert.Equal(result.Height, Math.Abs(BitConverter.ToInt32(result.DibBytes!, 8)));
        Assert.Equal((ushort)24, BitConverter.ToUInt16(result.DibBytes!, 14));
    }

    [Fact]
    public void BigBangTokenizer_SupportsSmartPhraseAndCharSplit_AndJoinsCleanly()
    {
        var lines = new List<OcrLineBox>
        {
            new("测试的502Clip功能", new OcrRect(0, 0, 220, 20),
            [
                new("测", new OcrRect(0, 0, 16, 20)),
                new("试", new OcrRect(16, 0, 16, 20)),
                new("的", new OcrRect(32, 0, 16, 20)),
                new("502Clip", new OcrRect(52, 0, 70, 20)),
                new("功", new OcrRect(126, 0, 16, 20)),
                new("能", new OcrRect(142, 0, 16, 20))
            ]),
            new("Hello World", new OcrRect(0, 26, 120, 20),
            [
                new("Hello", new OcrRect(0, 26, 52, 20)),
                new("World", new OcrRect(60, 26, 56, 20))
            ])
        };

        var phrases = BigBangTokenizer.Tokenize(lines, charMode: false);
        Assert.Equal(["测试", "的", "502Clip", "功能", "Hello", "World"], phrases.Select(t => t.Text).ToArray());

        var chars = BigBangTokenizer.Tokenize(lines, charMode: true);
        Assert.Contains(chars, t => t.Text == "测");
        Assert.Contains(chars, t => t.Text == "试");
        Assert.Contains(chars, t => t.Text == "功");
        Assert.Contains(chars, t => t.Text == "502Clip");
        Assert.Contains(chars, t => t.Text == "Hello");

        var joined = BigBangTokenizer.JoinSelectedTokens([phrases[0], phrases[2], phrases[4], phrases[5]]);
        Assert.Equal($"测试502Clip{Environment.NewLine}Hello World", joined);
    }

    [Fact]
    public async Task WindowsOcrService_RecognizesRenderedHighContrastTextAsync()
    {
        using var bmp = new Bitmap(480, 140, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var font = new Font("Segoe UI", 36f, FontStyle.Bold, GraphicsUnit.Pixel);
            g.DrawString("Hello 502Clip", font, Brushes.Black, 24f, 40f);
        }

        // Convert to raw BGRA bytes via PNG round-trip helper
        var cropped = Win32ScreenCapture.CropToPngAndDib(bmp, new Rectangle(0, 0, 480, 140));
        var decoded = Win32ScreenCapture.DecodePngToBgra(cropped.PngBytes);
        Assert.Equal(480, decoded.Width);
        Assert.Equal(140, decoded.Height);

        var result = await WindowsOcrService.RecognizeBgraAsync(
            decoded.BgraPixels, decoded.Width, decoded.Height, decoded.Stride,
            scaleX: 1.0, scaleY: 1.0);

        if (!result.IsAvailable)
            return; // Graceful skip on minimal Windows Server / headless images without OCR language packs

        Assert.NotEmpty(result.Lines);
        var fullText = BigBangTokenizer.JoinAllLines(result.Lines);
        Assert.Contains("502", fullText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WindowsOcrService_UpscalingAndDarkThemeInversion_RecognizeSmallUiFontsAccuratelyAsync()
    {
        // Simulate a compact 16px dark-mode UI screenshot (verifies monochrome ClearType cleanup + dark inversion + upscaling)
        using var bmp = new Bitmap(620, 115, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(30, 32, 36));
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using var font = new Font("Microsoft YaHei UI", 16f, FontStyle.Regular, GraphicsUnit.Pixel);
            g.DrawString("502Clip 截图记录与离线识别", font, Brushes.WhiteSmoke, 16f, 20f);
            g.DrawString("GitHub Release Setup 3.23 MB", font, Brushes.WhiteSmoke, 16f, 60f);
        }

        var cropped = Win32ScreenCapture.CropToPngAndDib(bmp, new Rectangle(0, 0, 620, 115));
        var decoded = Win32ScreenCapture.DecodePngToBgra(cropped.PngBytes);

        var result = await WindowsOcrService.RecognizeBgraAsync(
            decoded.BgraPixels, decoded.Width, decoded.Height, decoded.Stride,
            scaleX: 1.0, scaleY: 1.0);

        if (!result.IsAvailable)
            return;

        Assert.True(result.Lines.Count >= 2);
        var fullText = BigBangTokenizer.JoinAllLines(result.Lines);
        Assert.Contains("502", fullText);
        Assert.Contains("截图记录与离线识别", fullText);
        Assert.Contains("GitHub", fullText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Setup", fullText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ComputeFitZoomScale_HandlesLargeUpscaleSmallCapAndLongImages()
    {
        // Large image shrunk to fit viewport
        double largeFit = ScreenshotEditorWindow.ComputeFitZoomScale(800, 500, 1600, 1000, allowUpscale: false);
        Assert.Equal(0.5, largeFit, 3);

        // Maximized window upscales smaller image proportionally to fill viewport
        double maxUpscale = ScreenshotEditorWindow.ComputeFitZoomScale(1600, 900, 800, 450, allowUpscale: true);
        Assert.Equal(2.0, maxUpscale, 3);

        // Non-maximized window caps small image at 1.0
        double normalCap = ScreenshotEditorWindow.ComputeFitZoomScale(1200, 800, 600, 400, allowUpscale: false);
        Assert.Equal(1.0, normalCap, 3);

        // Long image fits viewport width
        double longFit = ScreenshotEditorWindow.ComputeFitZoomScale(620, 800, 300, 1500, allowUpscale: true);
        Assert.Equal(2.0, longFit, 3);
    }

    [Fact]
    public void ComputeTextBoxLayout_ClampsRightEdgeAndBoundsWrapWidth()
    {
        var (x, y, wrapW) = ScreenshotAnnotationCanvasController.ComputeTextBoxLayout(
            clickX: 380, clickY: 50, canvasWidth: 400, canvasHeight: 200, fontDip: 20);

        Assert.Equal(280.0, x, 3);
        Assert.True(wrapW > 0);
        Assert.True(x + wrapW <= 400.0);
        Assert.InRange(y, 2.0, 170.0);
    }

    [Fact]
    public void RenderOntoBgra_TextAnnotationWrapsLongTextAcrossMultipleRowsWithinBounds()
    {
        const int w = 240;
        const int h = 160;
        const int stride = w * 4;
        var bgra = new byte[stride * h];
        // Fill pure white background
        for (int i = 0; i < bgra.Length; i++)
            bgra[i] = 255;

        var ann = new ScreenshotAnnotation(
            AnnotationTool.Text,
            ArgbColor: 0xFFFF3B30,
            StrokeWidth: 3.5,
            Start: new AnnotationPoint(110, 12),
            End: new AnnotationPoint(232, 12),
            Text: "这是一段比较长的标注文字需要自动换行并且不能超出图片边界显示");

        ScreenshotAnnotationRenderer.RenderOntoBgra(bgra, w, h, stride, [ann], scaleX: 1.0, scaleY: 1.0);

        int rowsWithTextInk = 0;
        int minY = h, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            bool rowHasInk = false;
            int rowOff = y * stride;
            for (int x = 105; x < w; x++)
            {
                int idx = rowOff + (x << 2);
                if (bgra[idx] < 200 || bgra[idx + 1] < 200 || bgra[idx + 2] < 200)
                {
                    rowHasInk = true;
                    break;
                }
            }
            if (rowHasInk)
            {
                rowsWithTextInk++;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        // Single line at ~21px font fits in ~28-35px height; wrapped multi-line spans > 45px vertically
        Assert.True(rowsWithTextInk > 35 && (maxY - minY) > 45,
            $"Expected wrapped multi-line ink span > 45px, got rows={rowsWithTextInk}, span={maxY - minY}");
    }
}
