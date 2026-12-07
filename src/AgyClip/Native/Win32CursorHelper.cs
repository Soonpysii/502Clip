using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32.SafeHandles;
using WpfCursor = System.Windows.Input.Cursor;

namespace AgyClip.Native;

/// <summary>
/// Builds a vivid, full-saturation 32-bit true-alpha hardware crosshair cursor using CreateDIBSection
/// (avoiding GDI GetHbitmap alpha washout) so it pops sharply on both light and dark screens.
/// </summary>
public static class Win32CursorHelper
{
    private const uint DIB_RGB_COLORS = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO iconInfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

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
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, IntPtr lpBits);

    private sealed class SafeIconHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeIconHandle(IntPtr handle) : base(ownsHandle: true) => SetHandle(handle);
        protected override bool ReleaseHandle() => DestroyIcon(handle);
    }

    private static WpfCursor? _cachedCrosshair;
    private static WpfCursor? _cachedTranslucentDot;

    /// <summary>
    /// Returns a process-wide cached hardware crosshair cursor so Alt+A screenshot launch
    /// never pays GDI+ drawing / CreateDIBSection / CreateIconIndirect overhead more than once.
    /// </summary>
    public static WpfCursor? GetSharedColorfulCrosshairCursor()
    {
        return _cachedCrosshair ??= TryCreateColorfulCrosshairCursor();
    }

    /// <summary>
    /// Returns a subtle, unobtrusive translucent small dot cursor for hovering over desktop pets
    /// so the pet sprite stays completely visible instead of being obscured by a bulky SizeAll cross.
    /// </summary>
    public static WpfCursor? GetSharedTranslucentDotCursor()
    {
        return _cachedTranslucentDot ??= TryCreateTranslucentDotCursor();
    }

    public static WpfCursor? TryCreateTranslucentDotCursor()
    {
        const int size = 16;
        const int c = 8;

        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            // Soft semi-transparent dark core + translucent white halo so it reads cleanly on both light & dark themes
            using var outerGlow = new SolidBrush(Color.FromArgb(95, 255, 255, 255));
            using var innerDot = new SolidBrush(Color.FromArgb(118, 255, 107, 0));
            using var rimPen = new Pen(Color.FromArgb(145, 255, 255, 255), 1.1f);
            g.FillEllipse(outerGlow, c - 4.5f, c - 4.5f, 9.0f, 9.0f);
            g.FillEllipse(innerDot, c - 3.2f, c - 3.2f, 6.4f, 6.4f);
            g.DrawEllipse(rimPen, c - 3.6f, c - 3.6f, 7.2f, 7.2f);
        }

        return CreateCursorFromBitmap(bmp, c, c);
    }

    public static WpfCursor? TryCreateColorfulCrosshairCursor()
    {
        const int size = 36;
        const int c = 18;

        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            // Crisp dark contrast outline + pure brand-orange (#FF6B00) precision crosshair arms
            DrawCrossArms(g, c, Color.FromArgb(230, 18, 18, 22), width: 4.4f, gap: 3.6f, length: 15.5f);
            DrawCrossArms(g, c, Color.FromArgb(255, 255, 107, 0), width: 2.2f, gap: 3.6f, length: 15.0f);

            // Subtle open center pixel reticle so the exact sampled pixel stays unobstructed
            using var centerOutline = new Pen(Color.FromArgb(235, 18, 18, 22), 2.0f);
            using var centerOrange = new Pen(Color.FromArgb(255, 255, 107, 0), 1.2f);
            g.DrawRectangle(centerOutline, c - 2.5f, c - 2.5f, 5.0f, 5.0f);
            g.DrawRectangle(centerOrange, c - 2.5f, c - 2.5f, 5.0f, 5.0f);
        }

        return CreateCursorFromBitmap(bmp, c, c);
    }

    /// <summary>
    /// Converts a 32-bit ARGB GDI+ Bitmap into a crisp, true-alpha System.Drawing.Icon
    /// using CreateDIBSection + CreateIconIndirect (zero alpha washout, proper HICON cleanup).
    /// </summary>
    public static Icon? CreateTrueAlphaIconFromBitmap(Bitmap bmp)
    {
        if (bmp is null || bmp.Width <= 0 || bmp.Height <= 0)
            return null;

        IntPtr hColor = IntPtr.Zero;
        IntPtr hMask = IntPtr.Zero;
        IntPtr hIcon = IntPtr.Zero;
        try
        {
            hColor = CreateTrueAlphaDib(bmp);
            if (hColor == IntPtr.Zero)
                return null;

            hMask = CreateBitmap(bmp.Width, bmp.Height, 1, 1, IntPtr.Zero);
            if (hMask == IntPtr.Zero)
                return null;

            var info = new ICONINFO
            {
                fIcon = true,
                xHotspot = 0,
                yHotspot = 0,
                hbmMask = hMask,
                hbmColor = hColor
            };

            hIcon = CreateIconIndirect(ref info);
            if (hIcon == IntPtr.Zero)
                return null;

            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
            if (hColor != IntPtr.Zero) DeleteObject(hColor);
            if (hMask != IntPtr.Zero) DeleteObject(hMask);
        }
    }

    private static WpfCursor? CreateCursorFromBitmap(Bitmap bmp, int hotspotX, int hotspotY)
    {
        IntPtr hColor = IntPtr.Zero;
        IntPtr hMask = IntPtr.Zero;
        try
        {
            hColor = CreateTrueAlphaDib(bmp);
            if (hColor == IntPtr.Zero)
                return null;

            hMask = CreateBitmap(bmp.Width, bmp.Height, 1, 1, IntPtr.Zero);
            if (hMask == IntPtr.Zero)
                return null;

            var info = new ICONINFO
            {
                fIcon = false,
                xHotspot = hotspotX,
                yHotspot = hotspotY,
                hbmMask = hMask,
                hbmColor = hColor
            };

            IntPtr hCursor = CreateIconIndirect(ref info);
            return hCursor == IntPtr.Zero ? null : CursorInteropHelper.Create(new SafeIconHandle(hCursor));
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hColor != IntPtr.Zero) DeleteObject(hColor);
            if (hMask != IntPtr.Zero) DeleteObject(hMask);
        }
    }

    private static IntPtr CreateTrueAlphaDib(Bitmap bmp)
    {
        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = bmp.Width,
            biHeight = -bmp.Height, // Top-down DIB matching Bitmap.LockBits stride order
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };

        IntPtr hDib = CreateDIBSection(IntPtr.Zero, ref bmi, DIB_RGB_COLORS, out IntPtr bitsPtr, IntPtr.Zero, 0);
        if (hDib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
            return IntPtr.Zero;

        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int byteCount = Math.Abs(data.Stride) * bmp.Height;
            var buffer = new byte[byteCount];
            Marshal.Copy(data.Scan0, buffer, 0, byteCount);
            Marshal.Copy(buffer, 0, bitsPtr, byteCount);
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        return hDib;
    }

    private static void DrawCrossArms(Graphics g, int c, Color color, float width, float gap, float length)
    {
        using var pen = new Pen(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(pen, c, c - length, c, c - gap);
        g.DrawLine(pen, c, c + gap, c, c + length);
        g.DrawLine(pen, c - length, c, c - gap, c);
        g.DrawLine(pen, c + gap, c, c + length, c);
    }
}
