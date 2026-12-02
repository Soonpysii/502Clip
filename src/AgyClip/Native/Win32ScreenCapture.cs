using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace AgyClip.Native;

/// <summary>
/// Multi-monitor, high-DPI virtual desktop capture and lossless PNG/DIB cropping helper.
/// </summary>
public static class Win32ScreenCapture
{
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    /// <summary>
    /// Excludes a window from screen capture instantaneously via DWM (Windows 10 2004+ / Win11),
    /// eliminating the jarring Hide() + 150ms blank pause before taking a screenshot.
    /// </summary>
    public static bool TrySetExcludeFromCapture(IntPtr hwnd, bool exclude)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            return SetWindowDisplayAffinity(hwnd, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
        }
        catch
        {
            return false;
        }
    }

    public static void FlushDwmFrame()
    {
        try { _ = DwmFlush(); } catch { }
    }

    public static Color SamplePixelColor(Bitmap bitmap, int px, int py)
    {
        int x = Math.Clamp(px, 0, Math.Max(0, bitmap.Width - 1));
        int y = Math.Clamp(py, 0, Math.Max(0, bitmap.Height - 1));
        return bitmap.GetPixel(x, y);
    }

    public sealed class CapturedDesktop : IDisposable
    {
        public Rectangle VirtualBoundsPx { get; }
        public Bitmap Bitmap { get; }
        public BitmapSource FrozenSource { get; }

        public CapturedDesktop(Rectangle virtualBoundsPx, Bitmap bitmap, BitmapSource frozenSource)
        {
            VirtualBoundsPx = virtualBoundsPx;
            Bitmap = bitmap;
            FrozenSource = frozenSource;
        }

        public void Dispose() => Bitmap.Dispose();
    }

    public readonly record struct CroppedImageData(byte[] PngBytes, byte[]? DibBytes, int Width, int Height);

    public static CapturedDesktop CaptureVirtualDesktop()
    {
        var bounds = SystemInformation.VirtualScreen;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            bounds = new Rectangle(0, 0, 1920, 1080);

        var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }

        var source = CreateFrozenBitmapSource(bmp);
        return new CapturedDesktop(bounds, bmp, source);
    }

    public static CroppedImageData CropToPngAndDib(Bitmap source, Rectangle cropPx)
    {
        int x = Math.Clamp(cropPx.X, 0, Math.Max(0, source.Width - 1));
        int y = Math.Clamp(cropPx.Y, 0, Math.Max(0, source.Height - 1));
        int w = Math.Clamp(cropPx.Width, 1, source.Width - x);
        int h = Math.Clamp(cropPx.Height, 1, source.Height - y);

        var safeRect = new Rectangle(x, y, w, h);
        using var cropped = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(cropped))
        {
            g.DrawImage(source, new Rectangle(0, 0, w, h), safeRect, GraphicsUnit.Pixel);
        }

        byte[] pngBytes;
        using (var pngMs = new MemoryStream())
        {
            cropped.Save(pngMs, ImageFormat.Png);
            pngBytes = pngMs.ToArray();
        }

        byte[]? dibBytes = null;
        using (var bmpMs = new MemoryStream())
        {
            cropped.Save(bmpMs, ImageFormat.Bmp);
            var rawBmp = bmpMs.ToArray();
            if (rawBmp.Length > 14)
            {
                // Strip 14-byte BITMAPFILEHEADER to obtain standard CF_DIB payload
                dibBytes = new byte[rawBmp.Length - 14];
                Buffer.BlockCopy(rawBmp, 14, dibBytes, 0, dibBytes.Length);
            }
        }

        return new CroppedImageData(pngBytes, dibBytes, w, h);
    }

    private static BitmapSource CreateFrozenBitmapSource(Bitmap bmp)
    {
        IntPtr hBitmap = bmp.GetHbitmap();
        try
        {
            var src = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }
}
