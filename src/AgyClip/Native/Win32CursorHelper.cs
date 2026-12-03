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

    /// <summary>
    /// Returns a process-wide cached hardware crosshair cursor so Alt+A screenshot launch
    /// never pays GDI+ drawing / CreateDIBSection / CreateIconIndirect overhead more than once.
    /// </summary>
    public static WpfCursor? GetSharedColorfulCrosshairCursor()
    {
        return _cachedCrosshair ??= TryCreateColorfulCrosshairCursor();
    }

    public static WpfCursor? TryCreateColorfulCrosshairCursor()
    {
        const int size = 40;
        const int c = 20;

        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            // Bold pure-black + crisp white double outline for maximum contrast on ANY background
            DrawCrossArms(g, c, Color.FromArgb(255, 18, 18, 22), width: 6.8f, gap: 5f, length: 18f);
            DrawCrossArms(g, c, Color.FromArgb(255, 255, 255, 255), width: 4.8f, gap: 5f, length: 17.5f);

            // Vivid 100% opaque saturated arms: Vertical = Neon Red-Orange, Horizontal = Vivid Cyan
            using (var orangePen = new Pen(Color.FromArgb(255, 255, 68, 0), 3.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(orangePen, c, c - 17f, c, c - 5.2f);
                g.DrawLine(orangePen, c, c + 5.2f, c, c + 17f);
            }

            using (var cyanPen = new Pen(Color.FromArgb(255, 0, 198, 255), 3.0f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(cyanPen, c - 17f, c, c - 5.2f, c);
                g.DrawLine(cyanPen, c + 5.2f, c, c + 17f, c);
            }

            // High-visibility center ring (black rim + bright neon yellow inner ring, transparent 2px center)
            using var darkRim = new Pen(Color.FromArgb(255, 18, 18, 22), 1.8f);
            using var yellowRing = new Pen(Color.FromArgb(255, 255, 230, 0), 1.6f);
            g.DrawEllipse(darkRim, c - 3.8f, c - 3.8f, 7.6f, 7.6f);
            g.DrawEllipse(yellowRing, c - 2.6f, c - 2.6f, 5.2f, 5.2f);
        }

        IntPtr hColor = IntPtr.Zero;
        IntPtr hMask = IntPtr.Zero;
        try
        {
            hColor = CreateTrueAlphaDib(bmp);
            if (hColor == IntPtr.Zero)
                return null;

            hMask = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
            if (hMask == IntPtr.Zero)
                return null;

            var info = new ICONINFO
            {
                fIcon = false,
                xHotspot = c,
                yHotspot = c,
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
