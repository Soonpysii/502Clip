using System.Runtime.InteropServices;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Converts captured remote cursor BGRA32 pixels into real native Win32 HCURSOR handles
/// so WM_SETCURSOR renders the remote cursor at 0 ms OS hardware latency with zero WPF lag.
/// </summary>
public static class Win32RemoteCursorHelper
{
    private const uint BI_RGB = 0;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, byte[]? lpBits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    public static IntPtr CreateCursorFromBgra(byte[] bgra, int width, int height, int hotX, int hotY)
    {
        if (bgra is null || width <= 0 || height <= 0 || width > 256 || height > 256)
            return IntPtr.Zero;

        int byteCount = width * height * 4;
        if (bgra.Length < byteCount)
            return IntPtr.Zero;

        IntPtr hColor = IntPtr.Zero;
        IntPtr hMask = IntPtr.Zero;
        try
        {
            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB
            };

            hColor = CreateDIBSection(IntPtr.Zero, ref bmi, DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
            if (hColor == IntPtr.Zero || bits == IntPtr.Zero)
                return IntPtr.Zero;

            Marshal.Copy(bgra, 0, bits, byteCount);

            // 1-bpp monochrome AND mask (all 0s => alpha channel in hColor controls transparency)
            int maskStride = ((width + 15) / 16) * 2;
            var maskBits = new byte[maskStride * height];
            hMask = CreateBitmap(width, height, 1, 1, maskBits);
            if (hMask == IntPtr.Zero)
                return IntPtr.Zero;

            var ii = new ICONINFO
            {
                fIcon = false,
                xHotspot = Math.Max(0, Math.Min(width - 1, hotX)),
                yHotspot = Math.Max(0, Math.Min(height - 1, hotY)),
                hbmMask = hMask,
                hbmColor = hColor
            };

            return CreateIconIndirect(ref ii);
        }
        catch
        {
            return IntPtr.Zero;
        }
        finally
        {
            if (hMask != IntPtr.Zero) DeleteObject(hMask);
            if (hColor != IntPtr.Zero) DeleteObject(hColor);
        }
    }

    public static void DestroyCursorSafe(IntPtr hCursor)
    {
        if (hCursor != IntPtr.Zero)
        {
            try { DestroyIcon(hCursor); } catch { }
        }
    }
}
