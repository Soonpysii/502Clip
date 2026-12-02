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
}
