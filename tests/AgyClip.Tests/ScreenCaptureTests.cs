using System.Drawing;
using System.Drawing.Imaging;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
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
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, cropped.PngBytes[..8]);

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
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, cropped.PngBytes[..8]);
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
}
