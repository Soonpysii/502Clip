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
    public const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    public const int OBJID_WINDOW = 0;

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
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;
    private const int VK_LBUTTON = 0x01;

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

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    public static bool IsLeftMouseButtonDown() => (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;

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

    /// <summary>
    /// Atomically moves (and optionally resizes) a border overlay in physical screen pixels
    /// via a single Win32 SetWindowPos call, avoiding WPF's 4-step Left/Top/Width/Height layout churn.
    /// </summary>
    public static void MoveOverlayWindowPx(IntPtr overlayHwnd, int x, int y, int width, int height, bool sizeChanged)
    {
        if (overlayHwnd == IntPtr.Zero) return;

        uint flags = SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
        if (!sizeChanged)
            flags |= SWP_NOSIZE;

        SetWindowPos(overlayHwnd, IntPtr.Zero, x, y, width, height, flags);
    }

    public bool IsValidWindow(nint hwnd) => hwnd != 0 && IsWindow((IntPtr)hwnd);

    public bool IsIgnoredShellWindow(nint hwnd) => Win32WindowHook.IsIgnoredSystemShellWindow((IntPtr)hwnd);

    public bool SetTopmost(nint hwnd, bool topmost)
    {
        if (hwnd == 0 || !IsWindow((IntPtr)hwnd))
            return false;

        // SWP_ASYNCWINDOWPOS prevents deadlocking 502Clip's UI thread when the target foreign window
        // is still unwinding its modal drag loop (WM_EXITSIZEMOVE) or waiting on DWM.
        return SetWindowPos(
            (IntPtr)hwnd,
            topmost ? HWND_TOPMOST : HWND_NOTOPMOST,
            0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_ASYNCWINDOWPOS);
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
    /// Moves a dropped window cleanly away from 502Clip in the most suitable visible direction
    /// (Below / Above / Left / Right) without altering its size or Z-order.
    /// </summary>
    public static void PositionWindowAvoidingHost(
        IntPtr targetHwnd,
        IntPtr hostHwnd,
        int hostOuterShadowPx = 12,
        int gapPx = 10)
    {
        if (targetHwnd == IntPtr.Zero || hostHwnd == IntPtr.Zero || !IsWindow(targetHwnd) || !IsWindow(hostHwnd))
            return;

        if (!TryGetVisualBoundsPx(hostHwnd, out var hostRect) ||
            !GetWindowRect(targetHwnd, out var targetRaw) ||
            !TryGetVisualBoundsPx(targetHwnd, out var targetVis))
        {
            return;
        }

        // Inset 502Clip's transparent outer shadow padding to get its true visible shell bounds
        int inset = Math.Max(0, Math.Min(hostOuterShadowPx, Math.Min(hostRect.Width / 4, hostRect.Height / 4)));
        var hostShell = new AgyClip.Services.ScreenRect(
            hostRect.Left + inset,
            hostRect.Top + inset,
            hostRect.Right - inset,
            hostRect.Bottom - inset);

        var targetScreenRect = new AgyClip.Services.ScreenRect(
            targetVis.Left,
            targetVis.Top,
            targetVis.Right,
            targetVis.Bottom);

        var hostCenter = new System.Drawing.Point(
            hostShell.Left + hostShell.Width / 2,
            hostShell.Top + hostShell.Height / 2);
        var wa = System.Windows.Forms.Screen.FromPoint(hostCenter).WorkingArea;
        var workArea = new AgyClip.Services.ScreenRect(wa.Left, wa.Top, wa.Right, wa.Bottom);

        var (desiredVisLeft, desiredVisTop) = AgyClip.Services.WindowPlacementPlanner.ComputeNonOverlappingPosition(
            hostShell, targetScreenRect, workArea, gapPx);

        int invisibleLeftMargin = targetVis.Left - targetRaw.Left;
        int invisibleTopMargin = targetVis.Top - targetRaw.Top;

        SetWindowPos(
            targetHwnd,
            IntPtr.Zero,
            desiredVisLeft - invisibleLeftMargin,
            desiredVisTop - invisibleTopMargin,
            0,
            0,
            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_ASYNCWINDOWPOS);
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
        var profile = Win32WindowHook.ResolveAppFromWindow((IntPtr)hwnd, Net48Compat.CurrentProcessId);
        return profile?.DisplayName ?? profile?.AppKey ?? "窗口";
    }
}
