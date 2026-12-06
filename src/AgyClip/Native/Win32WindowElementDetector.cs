using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace AgyClip.Native;

/// <summary>
/// Fast, single-pass Z-order Win32 window and child-control bounds scanner used by ScreenshotOverlayWindow
/// to automatically highlight and snap to windows or UI panels under the cursor with zero per-frame P/Invoke cost.
/// </summary>
public static class Win32WindowElementDetector
{
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_TRANSPARENT = 0x00000020L;
    private const int MaxTopLevelWindows = 18;
    private const int MaxChildRectsPerWindow = 40;
    private const int MinElementSizePx = 24;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern IntPtr GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    public readonly record struct SnapTarget(Rectangle BoundsPx, bool IsChildControl);

    /// <summary>
    /// Captures visible windows (and major child panes) in front-to-back Z-order, converted into
    /// coordinates relative to virtualBoundsPx (0,0 = top-left of captured desktop bitmap).
    /// </summary>
    public static IReadOnlyList<SnapTarget> CaptureVisibleTargets(Rectangle virtualBoundsPx, IntPtr excludeHwnd)
    {
        var targets = new List<SnapTarget>(64);
        var seen = new HashSet<(int X, int Y, int W, int H)>();
        int topCount = 0;

        EnumWindows((hwnd, _) =>
        {
            if (topCount >= MaxTopLevelWindows)
                return false;

            if (hwnd == excludeHwnd || !IsWindowVisible(hwnd) || IsIconic(hwnd))
                return true;

            if (IsCloakedWindow(hwnd) || ShouldSkipShellClass(hwnd))
                return true;

            long exStyle = GetWindowLongPtrCompat(hwnd).ToInt64();
            if ((exStyle & WS_EX_TRANSPARENT) != 0 && (exStyle & WS_EX_TOOLWINDOW) != 0)
                return true;

            if (!TryGetVisualBounds(hwnd, out var rawRect))
                return true;

            var clipped = Rectangle.Intersect(rawRect, virtualBoundsPx);
            if (clipped.Width < MinElementSizePx || clipped.Height < MinElementSizePx)
                return true;

            var relTop = new Rectangle(
                clipped.X - virtualBoundsPx.X,
                clipped.Y - virtualBoundsPx.Y,
                clipped.Width,
                clipped.Height);

            topCount++;

            // Scan major visible child controls inside this top-level window first (so inner panes win hover before parent frame)
            int childAdded = 0;
            var childCandidates = new List<Rectangle>();
            EnumChildWindows(hwnd, (childHwnd, _) =>
            {
                if (childAdded >= MaxChildRectsPerWindow)
                    return false;
                if (!IsWindowVisible(childHwnd))
                    return true;
                if (!GetWindowRect(childHwnd, out var cr))
                    return true;

                var cRect = Rectangle.FromLTRB(cr.Left, cr.Top, cr.Right, cr.Bottom);
                var cClipped = Rectangle.Intersect(cRect, clipped);
                if (cClipped.Width < MinElementSizePx || cClipped.Height < MinElementSizePx)
                    return true;

                // Skip children essentially identical to the parent window
                if (Math.Abs(cClipped.Width - clipped.Width) <= 8 && Math.Abs(cClipped.Height - clipped.Height) <= 8)
                    return true;

                var relChild = new Rectangle(
                    cClipped.X - virtualBoundsPx.X,
                    cClipped.Y - virtualBoundsPx.Y,
                    cClipped.Width,
                    cClipped.Height);

                if (seen.Add((relChild.X, relChild.Y, relChild.Width, relChild.Height)))
                {
                    childCandidates.Add(relChild);
                    childAdded++;
                }
                return true;
            }, IntPtr.Zero);

            // Sort child controls smallest-area-first so nested UI panes win over containers
            childCandidates.Sort((a, b) => ((long)a.Width * a.Height).CompareTo((long)b.Width * b.Height));
            foreach (var c in childCandidates)
                targets.Add(new SnapTarget(c, IsChildControl: true));

            if (seen.Add((relTop.X, relTop.Y, relTop.Width, relTop.Height)))
                targets.Add(new SnapTarget(relTop, IsChildControl: false));

            return true;
        }, IntPtr.Zero);

        return targets;
    }

    /// <summary>
    /// Finds the topmost visible window (or its innermost child pane) containing the virtual-desktop pixel point.
    /// Respects Z-order strictly: an occluded window behind a foreground window is never selected through it.
    /// </summary>
    public static Rectangle? FindBestTargetAt(IReadOnlyList<SnapTarget> targets, int px, int py)
    {
        if (targets.Count == 0)
            return null;

        // Walk front-to-back in Z-order: targets are emitted as [children of W0 (smallest first), W0, children of W1, W1, ...]
        // The first matching entry belongs to the topmost window covering (px, py) and prefers its tightest child pane.
        for (int i = 0; i < targets.Count; i++)
        {
            var rect = targets[i].BoundsPx;
            if (px >= rect.Left && px < rect.Right && py >= rect.Top && py < rect.Bottom)
                return rect;
        }

        return null;
    }

    private static bool TryGetVisualBounds(IntPtr hwnd, out Rectangle bounds)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT dwmRect, Marshal.SizeOf<RECT>()) == 0)
        {
            bounds = Rectangle.FromLTRB(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom);
            if (bounds.Width > 0 && bounds.Height > 0)
                return true;
        }

        if (GetWindowRect(hwnd, out RECT wr))
        {
            bounds = Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
            return bounds.Width > 0 && bounds.Height > 0;
        }

        bounds = Rectangle.Empty;
        return false;
    }

    private static bool IsCloakedWindow(IntPtr hwnd)
    {
        try
        {
            return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool ShouldSkipShellClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(64);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        if (len <= 0) return false;
        var cls = sb.ToString();
        return cls is "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "ApplicationManager_ImmersiveShellWindow";
    }

    private static IntPtr GetWindowLongPtrCompat(IntPtr hWnd) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, GWL_EXSTYLE) : GetWindowLong32(hWnd, GWL_EXSTYLE);
}
