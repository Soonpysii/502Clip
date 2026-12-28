using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgyClip.Models;
using Color = System.Drawing.Color;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace AgyClip.Native;

/// <summary>
/// Ultra-fast multi-monitor, high-DPI virtual desktop capture using single-copy Win32 BitBlt
/// into a top-down 32bpp DIBSection, direct O(1) BGRA pixel sampling, and fast region-only PNG/DIB cropping.
/// </summary>
public static class Win32ScreenCapture
{
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const int SRCCOPY = 0x00CC0020;
    private const uint DIB_RGB_COLORS = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref BITMAPINFOHEADER pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(
        IntPtr hdcDest,
        int xDest,
        int yDest,
        int width,
        int height,
        IntPtr hdcSrc,
        int xSrc,
        int ySrc,
        int rop);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint dwAffinity);

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINTAPI ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTAPI
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(
        IntPtr hdc, int xLeft, int yTop, IntPtr hIcon,
        int cxWidth, int cyHeight, int istepIfAniCur, IntPtr hbrFlickerFreeDraw, int diFlags);

    private const int CURSOR_SHOWING = 0x00000001;
    private const int DI_NORMAL = 0x0003;

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OSVERSIONINFOEXW
    {
        public uint dwOSVersionInfoSize;
        public uint dwMajorVersion;
        public uint dwMinorVersion;
        public uint dwBuildNumber;
        public uint dwPlatformId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szCSDVersion;
        public ushort wServicePackMajor;
        public ushort wServicePackMinor;
        public ushort wSuiteMask;
        public byte wProductType;
        public byte wReserved;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int RtlGetVersion(ref OSVERSIONINFOEXW versionInfo);

    private static readonly Lazy<(bool Supported, int Build)> CaptureExclusionOsInfo = new(QueryCaptureExclusionOsInfo);

    private static (bool Supported, int Build) QueryCaptureExclusionOsInfo()
    {
        try
        {
            var info = new OSVERSIONINFOEXW { dwOSVersionInfoSize = (uint)Marshal.SizeOf<OSVERSIONINFOEXW>() };
            if (RtlGetVersion(ref info) != 0)
                return (false, 0);
            int build = unchecked((int)info.dwBuildNumber);
            bool supported = info.dwMajorVersion > 10 || (info.dwMajorVersion == 10 && info.dwBuildNumber >= 19041);
            return (supported, build);
        }
        catch
        {
            return (false, 0);
        }
    }

    public static int GetOsBuildNumber() => CaptureExclusionOsInfo.Value.Build;

    /// <summary>
    /// True on Windows 10 2004 (Build 19041)+ / Windows 11 where WDA_EXCLUDEFROMCAPTURE is natively supported.
    /// </summary>
    public static bool IsCaptureExclusionOsSupported() => CaptureExclusionOsInfo.Value.Supported;

    /// <summary>
    /// Reusable zero-churn GDI DIBSection capturer for high-FPS region screen recording and
    /// rolling long-screenshot stitching. Allocates GDI handles once and disposes deterministically.
    /// </summary>
    public sealed class RegionCapturer : IDisposable
    {
        private readonly Rectangle _screenRectPx;
        private readonly bool _bottomUp;
        private IntPtr _screenDc;
        private IntPtr _memDc;
        private IntPtr _hDib;
        private IntPtr _oldObj;
        private IntPtr _bitsPtr;
        private bool _disposed;

        public int Width => _screenRectPx.Width;
        public int Height => _screenRectPx.Height;
        public int Stride => _screenRectPx.Width * 4;
        public int BufferLength => Stride * Height;

        public RegionCapturer(Rectangle screenRectPx, bool bottomUp = false)
        {
            if (screenRectPx.Width <= 0 || screenRectPx.Height <= 0)
                throw new ArgumentOutOfRangeException(nameof(screenRectPx));

            _screenRectPx = screenRectPx;
            _bottomUp = bottomUp;

            _screenDc = GetDC(IntPtr.Zero);
            _memDc = CreateCompatibleDC(_screenDc);
            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = screenRectPx.Width,
                biHeight = bottomUp ? screenRectPx.Height : -screenRectPx.Height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            };

            _hDib = CreateDIBSection(_memDc, ref bmi, DIB_RGB_COLORS, out _bitsPtr, IntPtr.Zero, 0);
            if (_hDib == IntPtr.Zero || _bitsPtr == IntPtr.Zero)
            {
                Dispose();
                throw new InvalidOperationException("CreateDIBSection failed for region capturer.");
            }

            _oldObj = SelectObject(_memDc, _hDib);
        }

        public bool CaptureFrame(byte[] destination, bool drawCursor = false)
        {
            if (_disposed || destination.Length < BufferLength)
                return false;

            if (!BitBlt(_memDc, 0, 0, Width, Height, _screenDc, _screenRectPx.Left, _screenRectPx.Top, SRCCOPY))
                return false;

            if (drawCursor)
                DrawCursorOntoMemDc();

            Marshal.Copy(_bitsPtr, destination, 0, BufferLength);
            return true;
        }

        private void DrawCursorOntoMemDc()
        {
            try
            {
                var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
                if (!GetCursorInfo(ref ci) || (ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero)
                    return;

                int cx = ci.ptScreenPos.x - _screenRectPx.Left;
                int cy = ci.ptScreenPos.y - _screenRectPx.Top;
                if (cx < -32 || cy < -32 || cx > Width + 32 || cy > Height + 32)
                    return;

                int hotX = 0, hotY = 0;
                if (GetIconInfo(ci.hCursor, out var ii))
                {
                    hotX = ii.xHotspot;
                    hotY = ii.yHotspot;
                    if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
                    if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
                }

                DrawIconEx(_memDc, cx - hotX, cy - hotY, ci.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
            }
            catch
            {
                // Best-effort cursor overlay
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_oldObj != IntPtr.Zero && _memDc != IntPtr.Zero) SelectObject(_memDc, _oldObj);
            if (_hDib != IntPtr.Zero) DeleteObject(_hDib);
            if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
            if (_screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, _screenDc);
            _oldObj = _hDib = _memDc = _screenDc = _bitsPtr = IntPtr.Zero;
        }
    }

    /// <summary>
    /// Excludes a window from screen capture instantaneously via DWM (Windows 10 2004+ / Win11),
    /// eliminating the jarring Hide() + 150ms blank pause before taking a screenshot.
    /// </summary>
    public static bool TrySetExcludeFromCapture(IntPtr hwnd, bool exclude)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            if (exclude && !IsCaptureExclusionOsSupported())
                return false;

            uint desired = exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE;
            if (!SetWindowDisplayAffinity(hwnd, desired))
                return false;

            if (!exclude)
                return true;

            // Kernel-verify affinity so older Win10 (<2004) / unsupported drivers never leak a banner into capture
            return GetWindowDisplayAffinity(hwnd, out uint actual) && actual == WDA_EXCLUDEFROMCAPTURE;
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
        int x = Net48Compat.Clamp(px, 0, Math.Max(0, bitmap.Width - 1));
        int y = Net48Compat.Clamp(py, 0, Math.Max(0, bitmap.Height - 1));
        return bitmap.GetPixel(x, y);
    }

    /// <summary>
    /// O(1) ~2-nanosecond BGRA buffer pixel lookup (zero GDI+ LockBits/GetPixel overhead).
    /// </summary>
    public static Color SamplePixelColor(byte[] bgraPixels, int width, int height, int stride, int px, int py)
    {
        if (bgraPixels.Length == 0 || width <= 0 || height <= 0)
            return Color.Black;

        int x = Net48Compat.Clamp(px, 0, width - 1);
        int y = Net48Compat.Clamp(py, 0, height - 1);
        int idx = y * stride + (x << 2);
        if (idx + 2 >= bgraPixels.Length)
            return Color.Black;

        return Color.FromArgb(255, bgraPixels[idx + 2], bgraPixels[idx + 1], bgraPixels[idx]);
    }

    public sealed class CapturedDesktop : IDisposable
    {
        public Rectangle VirtualBoundsPx { get; }
        public int PixelWidth { get; }
        public int PixelHeight { get; }
        public int Stride { get; }
        public byte[] Pixels { get; private set; }
        public BitmapSource FrozenSource { get; private set; }

        public CapturedDesktop(
            Rectangle virtualBoundsPx,
            int pixelWidth,
            int pixelHeight,
            int stride,
            byte[] pixels,
            BitmapSource frozenSource)
        {
            VirtualBoundsPx = virtualBoundsPx;
            PixelWidth = pixelWidth;
            PixelHeight = pixelHeight;
            Stride = stride;
            Pixels = pixels;
            FrozenSource = frozenSource;
        }

        public Color SamplePixel(int px, int py) =>
            SamplePixelColor(Pixels, PixelWidth, PixelHeight, Stride, px, py);

        public void Dispose()
        {
            Pixels = [];
        }
    }

    public readonly record struct CroppedImageData(byte[] PngBytes, byte[]? DibBytes, int Width, int Height);

    /// <summary>
    /// Captures the full virtual desktop via direct Win32 BitBlt into a top-down 32bpp DIBSection,
    /// avoiding 3x redundant GDI+ Bitmap -> GetHbitmap -> WIC full-screen copies.
    /// </summary>
    public static CapturedDesktop CaptureVirtualDesktop()
    {
        var bounds = SystemInformation.VirtualScreen;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            bounds = new Rectangle(0, 0, 1920, 1080);

        int width = bounds.Width;
        int height = bounds.Height;
        int stride = width * 4;
        var pixels = new byte[stride * height];

        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hDib = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            screenDc = GetDC(IntPtr.Zero);
            memDc = CreateCompatibleDC(screenDc);

            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // Top-down BGRA layout matching WPF PixelFormats.Bgr32
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            };

            hDib = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out IntPtr bitsPtr, IntPtr.Zero, 0);
            if (hDib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
                throw new InvalidOperationException("CreateDIBSection failed during desktop capture.");

            oldObj = SelectObject(memDc, hDib);
            BitBlt(memDc, 0, 0, width, height, screenDc, bounds.Left, bounds.Top, SRCCOPY);
            Marshal.Copy(bitsPtr, pixels, 0, pixels.Length);
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero)
                SelectObject(memDc, oldObj);
            if (hDib != IntPtr.Zero)
                DeleteObject(hDib);
            if (memDc != IntPtr.Zero)
                DeleteDC(memDc);
            if (screenDc != IntPtr.Zero)
                ReleaseDC(IntPtr.Zero, screenDc);
        }

        // Opaque Bgr32 skips unnecessary per-pixel alpha compositing on the full-screen background image
        var source = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgr32,
            null,
            pixels,
            stride);
        source.Freeze();

        return new CapturedDesktop(bounds, width, height, stride, pixels, source);
    }

    /// <summary>
    /// Fast region-only crop directly from captured BGRA buffer using WPF WIC PngBitmapEncoder
    /// + zero-GDI+ CF_DIB assembly (safe to execute on any background thread).
    /// </summary>
    public static CroppedImageData CropToPngAndDib(CapturedDesktop desktop, Rectangle cropPx)
    {
        return CropToPngAndDib(desktop.Pixels, desktop.PixelWidth, desktop.PixelHeight, desktop.Stride, cropPx);
    }

    public static CroppedImageData CropToPngAndDib(
        byte[] bgraPixels,
        int srcWidth,
        int srcHeight,
        int srcStride,
        Rectangle cropPx,
        IReadOnlyList<ScreenshotAnnotation>? annotations = null,
        double scaleX = 1.0,
        double scaleY = 1.0,
        ScreenshotFrameOptions? frame = null)
    {
        int x = Net48Compat.Clamp(cropPx.X, 0, Math.Max(0, srcWidth - 1));
        int y = Net48Compat.Clamp(cropPx.Y, 0, Math.Max(0, srcHeight - 1));
        int w = Net48Compat.Clamp(cropPx.Width, 1, srcWidth - x);
        int h = Net48Compat.Clamp(cropPx.Height, 1, srcHeight - y);

        int dstStride = w * 4;
        var croppedPixels = new byte[dstStride * h];

        for (int row = 0; row < h; row++)
        {
            int srcOffset = (y + row) * srcStride + (x << 2);
            int dstOffset = row * dstStride;
            Buffer.BlockCopy(bgraPixels, srcOffset, croppedPixels, dstOffset, dstStride);
        }

        if (annotations is { Count: > 0 })
        {
            ScreenshotAnnotationRenderer.RenderOntoBgra(croppedPixels, w, h, dstStride, annotations, scaleX, scaleY);
        }

        byte[] finalPixels = croppedPixels;
        int finalW = w;
        int finalH = h;
        int finalStride = dstStride;

        if (frame is { Style: not ScreenshotFrameStyle.None })
        {
            double avgScale = ((scaleX > 0 ? scaleX : 1.0) + (scaleY > 0 ? scaleY : 1.0)) * 0.5;
            var framed = ScreenshotFrameRenderer.ApplyFrame(croppedPixels, w, h, dstStride, frame, avgScale);
            finalPixels = framed.Pixels;
            finalW = framed.Width;
            finalH = framed.Height;
            finalStride = framed.Stride;
        }

        // Fast native WIC PNG encoder (faster than GDI+ Bitmap.Save(Png), thread-safe)
        byte[] pngBytes = EncodeBgraToPng(finalPixels, finalW, finalH, finalStride);

        // Assemble standard bottom-up 24bpp BI_RGB CF_DIB directly in memory (opaque in all Windows apps, 25% smaller)
        byte[] dibBytes = BuildCfDib24(finalPixels, finalW, finalH, finalStride);
        return new CroppedImageData(pngBytes, dibBytes, finalW, finalH);
    }

    public static byte[] SliceRegionBgra(
        byte[] bgraPixels,
        int srcWidth,
        int srcHeight,
        int srcStride,
        Rectangle cropPx,
        out int outWidth,
        out int outHeight,
        out int outStride)
    {
        int x = Net48Compat.Clamp(cropPx.X, 0, Math.Max(0, srcWidth - 1));
        int y = Net48Compat.Clamp(cropPx.Y, 0, Math.Max(0, srcHeight - 1));
        outWidth = Net48Compat.Clamp(cropPx.Width, 1, srcWidth - x);
        outHeight = Net48Compat.Clamp(cropPx.Height, 1, srcHeight - y);
        outStride = outWidth * 4;

        var slice = new byte[outStride * outHeight];
        for (int row = 0; row < outHeight; row++)
        {
            int srcOffset = (y + row) * srcStride + (x << 2);
            Buffer.BlockCopy(bgraPixels, srcOffset, slice, row * outStride, outStride);
        }
        return slice;
    }

    public static byte[] EncodeBgraToPng(byte[] bgraPixels, int width, int height, int stride)
    {
        var bitmapSource = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bgraPixels, stride);
        bitmapSource.Freeze();

        using var pngMs = new MemoryStream(Math.Max(4096, (width * height) / 4));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmapSource));
        encoder.Save(pngMs);
        return pngMs.ToArray();
    }

    public static byte[] CreateThumbnailPng(byte[] pngBytes, int maxWidth = 360)
    {
        if (pngBytes.Length == 0) return pngBytes;
        try
        {
            using var ms = new MemoryStream(pngBytes);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            if (frame.PixelWidth <= maxWidth)
                return pngBytes;

            double ratio = (double)maxWidth / frame.PixelWidth;
            var scaled = new TransformedBitmap(frame, new ScaleTransform(ratio, ratio));
            scaled.Freeze();

            using var outMs = new MemoryStream();
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(scaled));
            enc.Save(outMs);
            return outMs.ToArray();
        }
        catch
        {
            return pngBytes;
        }
    }

    public static (byte[] BgraPixels, int Width, int Height, int Stride, BitmapSource FrozenSource) DecodePngToBgra(byte[] pngBytes)
    {
        using var ms = new MemoryStream(pngBytes);
        var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource src = decoder.Frames[0];
        if (src.Format != PixelFormats.Bgr32 && src.Format != PixelFormats.Bgra32)
        {
            src = new FormatConvertedBitmap(src, PixelFormats.Bgr32, null, 0);
        }

        int w = src.PixelWidth;
        int h = src.PixelHeight;
        int stride = w * 4;
        var pixels = new byte[stride * h];
        src.CopyPixels(pixels, stride, 0);

        var frozen = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, pixels, stride);
        frozen.Freeze();
        return (pixels, w, h, stride, frozen);
    }

    public static CroppedImageData CropToPngAndDib(Bitmap source, Rectangle cropPx)
    {
        int x = Net48Compat.Clamp(cropPx.X, 0, Math.Max(0, source.Width - 1));
        int y = Net48Compat.Clamp(cropPx.Y, 0, Math.Max(0, source.Height - 1));
        int w = Net48Compat.Clamp(cropPx.Width, 1, source.Width - x);
        int h = Net48Compat.Clamp(cropPx.Height, 1, source.Height - y);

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
                dibBytes = new byte[rawBmp.Length - 14];
                Buffer.BlockCopy(rawBmp, 14, dibBytes, 0, dibBytes.Length);
            }
        }

        return new CroppedImageData(pngBytes, dibBytes, w, h);
    }

    private static byte[] BuildCfDib24(byte[] topDownBgra, int width, int height, int srcStride)
    {
        const int headerSize = 40;
        int dstStride = (width * 3 + 3) & ~3;
        int imageBytes = dstStride * height;
        var dib = new byte[headerSize + imageBytes];

        Net48Compat.WriteInt32LE(dib, 0, headerSize);
        Net48Compat.WriteInt32LE(dib, 4, width);
        Net48Compat.WriteInt32LE(dib, 8, height); // Positive = standard bottom-up CF_DIB
        Net48Compat.WriteUInt16LE(dib, 12, 1); // biPlanes
        Net48Compat.WriteUInt16LE(dib, 14, 24); // biBitCount (universally opaque)
        Net48Compat.WriteInt32LE(dib, 16, 0); // BI_RGB
        Net48Compat.WriteInt32LE(dib, 20, imageBytes);

        for (int row = 0; row < height; row++)
        {
            int srcRow = (height - 1 - row) * srcStride;
            int dstRow = headerSize + row * dstStride;
            for (int col = 0; col < width; col++)
            {
                int s = srcRow + (col << 2);
                int d = dstRow + col * 3;
                dib[d] = topDownBgra[s];
                dib[d + 1] = topDownBgra[s + 1];
                dib[d + 2] = topDownBgra[s + 2];
            }
        }

        return dib;
    }
}
