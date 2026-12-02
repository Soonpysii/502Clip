using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Microsoft.Win32.SafeHandles;
using WpfCursor = System.Windows.Input.Cursor;

namespace AgyClip.Native;

/// <summary>
/// Builds a high-contrast, hardware-rendered colorful crosshair cursor (502Clip Orange + Electric Cyan
/// with crisp white & dark contrast halos) so it remains unmistakably visible on any background color.
/// </summary>
public static class Win32CursorHelper
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO iconInfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    private sealed class SafeIconHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeIconHandle(IntPtr handle) : base(ownsHandle: true) => SetHandle(handle);
        protected override bool ReleaseHandle() => DestroyIcon(handle);
    }

    public static WpfCursor? TryCreateColorfulCrosshairCursor()
    {
        const int size = 32;
        const int c = 16;

        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            // Outer dark shadow + crisp white halo so cursor pops on both pure white and pure black
            DrawCrossArms(g, c, Color.FromArgb(140, 0, 0, 0), width: 6f, gap: 4f, length: 14f);
            DrawCrossArms(g, c, Color.White, width: 4.2f, gap: 4f, length: 13.5f);

            // Vibrant dual-tone arms: Vertical = 502Clip Orange (#FF6B00), Horizontal = Electric Cyan (#00B8D9)
            using (var orangePen = new Pen(Color.FromArgb(255, 255, 107, 0), 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(orangePen, c, c - 13f, c, c - 4.5f);
                g.DrawLine(orangePen, c, c + 4.5f, c, c + 13f);
            }

            using (var cyanPen = new Pen(Color.FromArgb(255, 0, 184, 217), 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLine(cyanPen, c - 13f, c, c - 4.5f, c);
                g.DrawLine(cyanPen, c + 4.5f, c, c + 13f, c);
            }

            // Crisp pinpoint center ring (golden yellow with subtle dark rim, transparent 2px core)
            using var outerDotPen = new Pen(Color.FromArgb(210, 29, 29, 31), 1.2f);
            using var goldPen = new Pen(Color.FromArgb(255, 255, 214, 10), 1.2f);
            g.DrawEllipse(outerDotPen, c - 3.2f, c - 3.2f, 6.4f, 6.4f);
            g.DrawEllipse(goldPen, c - 2.2f, c - 2.2f, 4.4f, 4.4f);
        }

        IntPtr hBitmap = bmp.GetHbitmap();
        IntPtr hMask = IntPtr.Zero;
        try
        {
            using var maskBmp = new Bitmap(size, size, PixelFormat.Format1bppIndexed);
            hMask = maskBmp.GetHbitmap();

            var info = new ICONINFO
            {
                fIcon = false,
                xHotspot = c,
                yHotspot = c,
                hbmMask = hMask,
                hbmColor = hBitmap
            };

            IntPtr hCursor = CreateIconIndirect(ref info);
            if (hCursor == IntPtr.Zero)
                return null;

            return CursorInteropHelper.Create(new SafeIconHandle(hCursor));
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (hMask != IntPtr.Zero) DeleteObject(hMask);
        }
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
