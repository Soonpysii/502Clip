using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Win32 security-desktop and UIPI elevation probing helpers, plus active-desktop switching
/// and fresh-DC screen capture for the SYSTEM-launched elevation helper.
/// </summary>
public static class Win32DesktopElevation
{
    public const int ErrorAccessDenied = 5;

    private const uint DESKTOP_READOBJECTS = 0x0001;
    private const uint DESKTOP_ALL_ACCESS = 0x000F01FF;
    private const uint GENERIC_ALL = 0x10000000;
    private const int UOI_NAME = 2;

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenElevation = 20;

    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const uint DIB_RGB_COLORS = 0;
    private const int CURSOR_SHOWING = 0x00000001;
    private const int DI_NORMAL = 0x0003;

    private static readonly uint CurrentProcessId = unchecked((uint)Process.GetCurrentProcess().Id);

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
    private struct POINTAPI { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINTAPI ptScreenPos;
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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, [MarshalAs(UnmanagedType.Bool)] bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, StringBuilder pvInfo, uint nLength, out uint lpnLengthNeeded);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, out int tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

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
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, int rop);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(IntPtr hdc, int xLeft, int yTop, IntPtr hIcon, int cxWidth, int cyHeight, int istepIfAniCur, IntPtr hbrFlickerFreeDraw, int diFlags);

    /// <summary>
    /// Classifies a Win32 process/token probe result. On a Medium-IL process, ERROR_ACCESS_DENIED (5)
    /// when opening a foreground window's process or token indicates an elevated/SYSTEM/UIPI-protected target.
    /// </summary>
    public static bool ClassifyTokenProbeResult(
        bool openProcOk,
        int openProcErr,
        bool openTokenOk,
        int openTokenErr,
        int elevatedFlag)
    {
        if (!openProcOk && openProcErr == ErrorAccessDenied)
            return true;
        if (openProcOk && !openTokenOk && openTokenErr == ErrorAccessDenied)
            return true;
        return openTokenOk && elevatedFlag != 0;
    }

    public static bool IsSecureDesktopActive()
    {
        try
        {
            IntPtr hDesk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
            if (hDesk == IntPtr.Zero)
                return Marshal.GetLastWin32Error() == ErrorAccessDenied;

            try
            {
                string? name = ReadDesktopName(hDesk);
                return !string.IsNullOrEmpty(name) &&
                       !string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                CloseDesktop(hDesk);
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool IsForegroundWindowElevated(bool isSelfElevated)
    {
        if (isSelfElevated)
            return false;
        if (IsSecureDesktopActive())
            return true;

        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero)
                return false;

            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0 || pid == CurrentProcessId)
                return false;

            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
            {
                int procErr = Marshal.GetLastWin32Error();
                return ClassifyTokenProbeResult(false, procErr, false, 0, 0);
            }

            try
            {
                bool tokOk = OpenProcessToken(hProc, TOKEN_QUERY, out IntPtr hToken);
                if (!tokOk || hToken == IntPtr.Zero)
                {
                    int tokErr = Marshal.GetLastWin32Error();
                    return ClassifyTokenProbeResult(true, 0, false, tokErr, 0);
                }

                try
                {
                    bool infoOk = GetTokenInformation(hToken, TokenElevation, out int elevated, sizeof(int), out _);
                    return ClassifyTokenProbeResult(true, 0, infoOk, 0, infoOk ? elevated : 0);
                }
                finally
                {
                    CloseHandle(hToken);
                }
            }
            finally
            {
                CloseHandle(hProc);
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool TryPeekActiveInputDesktop(out string? desktopName, out bool isSecureDesktop)
    {
        desktopName = null;
        isSecureDesktop = false;
        try
        {
            IntPtr hDesk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
            if (hDesk == IntPtr.Zero)
                hDesk = OpenInputDesktop(0, false, GENERIC_ALL);
            if (hDesk == IntPtr.Zero)
            {
                isSecureDesktop = Marshal.GetLastWin32Error() == ErrorAccessDenied;
                return false;
            }

            try
            {
                desktopName = ReadDesktopName(hDesk);
                isSecureDesktop = !string.IsNullOrEmpty(desktopName) &&
                                  !string.Equals(desktopName, "Default", StringComparison.OrdinalIgnoreCase);
                return true;
            }
            finally
            {
                CloseDesktop(hDesk);
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool TrySwitchThreadToActiveInputDesktop(ref string? currentDesktopName, out bool isSecureDesktop) =>
        TrySwitchThreadToActiveInputDesktop(ref currentDesktopName, out isSecureDesktop, out _);

    public static bool TrySwitchThreadToActiveInputDesktop(
        ref string? currentDesktopName,
        out bool isSecureDesktop,
        out bool desktopSwitched)
    {
        isSecureDesktop = false;
        desktopSwitched = false;
        try
        {
            IntPtr hDesk = OpenInputDesktop(0, false, GENERIC_ALL);
            if (hDesk == IntPtr.Zero)
                hDesk = OpenInputDesktop(0, false, DESKTOP_ALL_ACCESS);
            if (hDesk == IntPtr.Zero)
            {
                isSecureDesktop = Marshal.GetLastWin32Error() == ErrorAccessDenied;
                return false;
            }

            try
            {
                string? name = ReadDesktopName(hDesk);
                isSecureDesktop = !string.IsNullOrEmpty(name) &&
                                  !string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);

                if (string.IsNullOrEmpty(name) ||
                    !string.Equals(name, currentDesktopName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!SetThreadDesktop(hDesk))
                        return false;
                    desktopSwitched = !string.Equals(name, currentDesktopName, StringComparison.OrdinalIgnoreCase);
                    currentDesktopName = name;
                }
                return true;
            }
            finally
            {
                CloseDesktop(hDesk);
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Captures the active input desktop attached to the calling thread into a top-down 32bpp BGRA buffer.
    /// Always acquires and releases a fresh screen DC so Default &lt;-&gt; Winlogon switches never read stale pixels.
    /// </summary>
    public static bool CaptureActiveDesktopBgra(
        int left,
        int top,
        int width,
        int height,
        byte[] destBgra,
        bool drawCursor = true)
    {
        if (width <= 0 || height <= 0 || destBgra is null)
            return false;

        int needed = width * 4 * height;
        if (destBgra.Length < needed)
            return false;

        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hDib = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
                return false;

            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero)
                return false;

            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // Top-down BGRA
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };

            hDib = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out IntPtr bitsPtr, IntPtr.Zero, 0);
            if (hDib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
                return false;

            oldObj = SelectObject(memDc, hDib);
            if (!BitBlt(memDc, 0, 0, width, height, screenDc, left, top, SRCCOPY | CAPTUREBLT))
                return false;

            if (drawCursor)
                DrawCursorOntoDc(memDc, left, top, width, height);

            Marshal.Copy(bitsPtr, destBgra, 0, needed);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (hDib != IntPtr.Zero) DeleteObject(hDib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// Fast sub-millisecond cursor overlay onto an existing top-down 32bpp BGRA buffer (e.g. DXGI Winlogon frame)
    /// by copying only the tiny cursor bounding patch into a temporary GDI DIB, calling DrawIconEx, and writing back.
    /// </summary>
    public static void CompositeCursorOntoBgra(byte[] bgra, int left, int top, int width, int height)
    {
        if (bgra is null || width <= 0 || height <= 0 || bgra.Length < width * 4 * height)
            return;

        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hDib = IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            if (!GetCursorInfo(ref ci) || (ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero)
                return;

            int hotX = 0, hotY = 0;
            if (GetIconInfo(ci.hCursor, out var ii))
            {
                hotX = ii.xHotspot;
                hotY = ii.yHotspot;
                if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
                if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
            }

            int drawX = ci.ptScreenPos.x - left - hotX;
            int drawY = ci.ptScreenPos.y - top - hotY;
            const int patchSize = 96;

            int px = Math.Max(0, drawX);
            int py = Math.Max(0, drawY);
            int pw = Math.Min(width, drawX + patchSize) - px;
            int ph = Math.Min(height, drawY + patchSize) - py;
            if (pw <= 0 || ph <= 0)
                return;

            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return;
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return;

            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = pw,
                biHeight = -ph,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            hDib = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out IntPtr bitsPtr, IntPtr.Zero, 0);
            if (hDib == IntPtr.Zero || bitsPtr == IntPtr.Zero) return;

            oldObj = SelectObject(memDc, hDib);
            int fullStride = width * 4;
            int patchStride = pw * 4;
            for (int row = 0; row < ph; row++)
                Marshal.Copy(bgra, (py + row) * fullStride + px * 4, IntPtr.Add(bitsPtr, row * patchStride), patchStride);

            DrawIconEx(memDc, drawX - px, drawY - py, ci.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);

            for (int row = 0; row < ph; row++)
                Marshal.Copy(IntPtr.Add(bitsPtr, row * patchStride), bgra, (py + row) * fullStride + px * 4, patchStride);
        }
        catch { }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (hDib != IntPtr.Zero) DeleteObject(hDib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static string? ReadDesktopName(IntPtr hDesk)
    {
        var sb = new StringBuilder(128);
        if (!GetUserObjectInformationW(hDesk, UOI_NAME, sb, (uint)(sb.Capacity * 2), out _))
            return null;
        return sb.ToString();
    }

    private static void DrawCursorOntoDc(IntPtr memDc, int left, int top, int width, int height)
    {
        try
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            if (!GetCursorInfo(ref ci) || (ci.flags & CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero)
                return;

            int cx = ci.ptScreenPos.x - left;
            int cy = ci.ptScreenPos.y - top;
            if (cx < -32 || cy < -32 || cx > width + 32 || cy > height + 32)
                return;

            int hotX = 0, hotY = 0;
            if (GetIconInfo(ci.hCursor, out var ii))
            {
                hotX = ii.xHotspot;
                hotY = ii.yHotspot;
                if (ii.hbmMask != IntPtr.Zero) DeleteObject(ii.hbmMask);
                if (ii.hbmColor != IntPtr.Zero) DeleteObject(ii.hbmColor);
            }

            DrawIconEx(memDc, cx - hotX, cy - hotY, ci.hCursor, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
        }
        catch { }
    }
}
