using System.Runtime.InteropServices;
using System.Text;
using AgyClip.Models;

namespace AgyClip.Native;

/// <summary>
/// Win32 APIs for Always-On-Top external window pinning, DWM pixel-accurate bounds,
/// click-through highlight overlays, and window drag event hooks.
/// </summary>
public sealed class Win32TopmostWindow : IWindowTopmostPlatform
{
    public const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A;
    public const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const uint GA_ROOT = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Math.Max(0, Right - Left);
        public int Height => Math.Max(0, Bottom - Top);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    public static IntPtr GetRootWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        var root = GetAncestor(hwnd, GA_ROOT);
        return root != IntPtr.Zero ? root : hwnd;
    }

    public static bool IsVisibleAndNotMinimized(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && IsWindow(hwnd) && IsWindowVisible(hwnd) && !IsIconic(hwnd);

    public static bool TryGetVisualBoundsPx(IntPtr hwnd, out RECT rect)
    {
        rect = default;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return false;

        // DWMWA_EXTENDED_FRAME_BOUNDS eliminates Windows 10/11's invisible 7px resize shadow borders
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<RECT>()) == 0 &&
            rect.Width > 0 && rect.Height > 0)
        {
            return true;
        }

        return GetWindowRect(hwnd, out rect) && rect.Width > 0 && rect.Height > 0;
    }

    public static void ApplyClickThroughBorderStyles(IntPtr hwnd)
    {
        long style = Win32WindowStyles.GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        style |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        Win32WindowStyles.SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style));
    }

    public bool IsValidWindow(nint hwnd) => hwnd != 0 && IsWindow((IntPtr)hwnd);

    public bool IsIgnoredShellWindow(nint hwnd) => Win32WindowHook.IsIgnoredSystemShellWindow((IntPtr)hwnd);

    public bool SetTopmost(nint hwnd, bool topmost)
    {
        if (hwnd == 0 || !IsWindow((IntPtr)hwnd))
            return false;

        return SetWindowPos(
            (IntPtr)hwnd,
            topmost ? HWND_TOPMOST : HWND_NOTOPMOST,
            0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    public static void EnsureWindowOnTop(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return;

        SetWindowPos(
            hwnd,
            HWND_TOPMOST,
            0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>
    /// Moves a newly pinned floating window cleanly below 502Clip (preserving its original size)
    /// so the two windows never overlap. Falls back above 502Clip if near the bottom of the screen.
    /// </summary>
    public static void PositionWindowBelowHost(IntPtr targetHwnd, IntPtr hostHwnd, int gapPx = 0)
    {
        if (targetHwnd == IntPtr.Zero || hostHwnd == IntPtr.Zero || !IsWindow(targetHwnd) || !IsWindow(hostHwnd))
            return;

        if (!TryGetVisualBoundsPx(hostHwnd, out var hostRect) ||
            !GetWindowRect(targetHwnd, out var targetRaw) ||
            !TryGetVisualBoundsPx(targetHwnd, out var targetVis))
        {
            return;
        }

        int invisibleTopMargin = targetVis.Top - targetRaw.Top;
        var hostCenter = new System.Drawing.Point(
            hostRect.Left + hostRect.Width / 2,
            hostRect.Top + hostRect.Height / 2);
        var workArea = System.Windows.Forms.Screen.FromPoint(hostCenter).WorkingArea;

        int desiredVisualTop = hostRect.Bottom + gapPx;
        if (desiredVisualTop + 120 > workArea.Bottom)
        {
            // 502Clip is near the bottom edge of the screen; place pinned window cleanly above it instead
            desiredVisualTop = Math.Max(workArea.Top + 4, hostRect.Top - targetVis.Height - gapPx);
        }

        int newRawTop = desiredVisualTop - invisibleTopMargin;
        int newRawLeft = targetRaw.Left;

        // Keep at least 120px of the pinned window horizontally inside the monitor work area
        if (newRawLeft > workArea.Right - 120)
            newRawLeft = workArea.Right - Math.Min(targetRaw.Width, workArea.Width);
        if (newRawLeft + targetRaw.Width < workArea.Left + 120)
            newRawLeft = workArea.Left;

        SetWindowPos(
            targetHwnd,
            IntPtr.Zero,
            newRawLeft,
            newRawTop,
            0,
            0,
            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
    }

    public void RaiseTopmost(nint hwnd) => EnsureWindowOnTop((IntPtr)hwnd);

    public string GetWindowTitle(nint hwnd)
    {
        if (hwnd == 0) return string.Empty;
        var sb = new StringBuilder(256);
        int len = GetWindowText((IntPtr)hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len).Trim() : string.Empty;
    }

    public string GetProcessName(nint hwnd)
    {
        var profile = Win32WindowHook.ResolveAppFromWindow((IntPtr)hwnd, Environment.ProcessId);
        return profile?.DisplayName ?? profile?.AppKey ?? "窗口";
    }
}
