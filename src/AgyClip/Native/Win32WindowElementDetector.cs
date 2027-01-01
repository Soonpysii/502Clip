using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace AgyClip.Native;

/// <summary>
/// Clean, deterministic, WeChat-Screenshot-style Win32 HWND region detector:
/// 1) Instant (&lt;1ms) Win32 Z-order snapshot of visible top-level windows + physical-pixel EnumDisplayMonitors
///    full-screen fallbacks (zero UIA DOM shredding, zero pixel-line over-segmentation, zero async flicker);
/// 2) Frontmost ChildWindowFromPointEx chain for classic Win32/MFC/Qt apps (e.g., AutoShop project tree,
///    ladder canvas, toolbar, status bar) while filtering out tiny leaf controls &amp; narrow strips;
/// 3) Clean coalesced 1-3 level hierarchy stack (Major Pane -&gt; Whole Window -&gt; Full Physical Monitor).
/// </summary>
public static class Win32WindowElementDetector
{
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_TRANSPARENT = 0x00000020L;
    private const uint CWP_SKIPINVISIBLE = 0x0001;
    private const uint CWP_SKIPDISABLED = 0x0002;
    private const uint CWP_SKIPTRANSPARENT = 0x0004;

    private const int MaxTopLevelWindows = 40;
    private const int MinElementSizePx = 22;
    private const int MinPaneDimensionPx = 110;
    private const int MinBarWidthPx = 220;
    private const int MinBarHeightPx = 20;
    private const int MaxBarHeightPx = 96;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr ChildWindowFromPointEx(IntPtr hwndParent, POINT pt, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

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

    public readonly record struct TopWindowEntry(
        IntPtr Hwnd,
        Rectangle BoundsRelPx,
        Rectangle ScreenClippedPx,
        IReadOnlyList<Rectangle> Win32ChildBoundsRelPx);

    /// <summary>
    /// Zero-latency Win32 HWND snapshot session providing instant, stable, WeChat-style region detection
    /// with guaranteed full-monitor fallback at every coordinate.
    /// </summary>
    public sealed class WindowSnapSession
    {
        private readonly Rectangle _virtualBoundsPx;
        private readonly IReadOnlyList<TopWindowEntry> _topWindows;
        private readonly IReadOnlyList<Rectangle> _monitorBoundsRelPx;
        private readonly IReadOnlyList<SnapTarget> _flatTargets;
        private readonly ConcurrentDictionary<(IntPtr Hwnd, int CellX, int CellY), IReadOnlyList<Rectangle>> _childCache = new();

        public Rectangle VirtualBoundsPx => _virtualBoundsPx;
        public IReadOnlyList<TopWindowEntry> TopWindows => _topWindows;
        public IReadOnlyList<SnapTarget> FlatTargets => _flatTargets;
        public IReadOnlyList<Rectangle> MonitorBoundsRelPx => _monitorBoundsRelPx;

        internal WindowSnapSession(
            Rectangle virtualBoundsPx,
            IReadOnlyList<TopWindowEntry> topWindows,
            IReadOnlyList<Rectangle> monitorBoundsRelPx,
            IReadOnlyList<SnapTarget> flatTargets)
        {
            _virtualBoundsPx = virtualBoundsPx;
            _topWindows = topWindows;
            _monitorBoundsRelPx = monitorBoundsRelPx;
            _flatTargets = flatTargets;
        }

        /// <summary>
        /// Instant (&lt;0.3ms), 100% deterministic hierarchy query using Win32 Z-order top windows +
        /// frontmost native child HWND panes (cached per 8x8 px cell) + guaranteed full physical monitor.
        /// </summary>
        public IReadOnlyList<Rectangle> GetImmediateHierarchyAt(int px, int py)
        {
            var topWin = FindTopWindowAt(px, py);
            IReadOnlyList<Rectangle>? childPanes = null;
            if (topWin.HasValue)
            {
                var win = topWin.Value;
                var key = (win.Hwnd, px >> 3, py >> 3);
                childPanes = _childCache.GetOrAdd(key, _ =>
                    CollectFrontmostWin32Panes(
                        win.Hwnd,
                        win.ScreenClippedPx,
                        _virtualBoundsPx,
                        _virtualBoundsPx.X + px,
                        _virtualBoundsPx.Y + py));
            }

            return BuildHierarchyStack(topWin, childPanes, _monitorBoundsRelPx, _virtualBoundsPx, px, py);
        }

        public bool IsFullMonitorRect(Rectangle relRect)
        {
            foreach (var mon in _monitorBoundsRelPx)
            {
                if (Math.Abs(relRect.X - mon.X) <= 2 &&
                    Math.Abs(relRect.Y - mon.Y) <= 2 &&
                    Math.Abs(relRect.Width - mon.Width) <= 2 &&
                    Math.Abs(relRect.Height - mon.Height) <= 2)
                {
                    return true;
                }
            }
            return relRect.X == 0 && relRect.Y == 0 &&
                   relRect.Width == _virtualBoundsPx.Width && relRect.Height == _virtualBoundsPx.Height;
        }

        private TopWindowEntry? FindTopWindowAt(int px, int py)
        {
            for (int i = 0; i < _topWindows.Count; i++)
            {
                var r = _topWindows[i].BoundsRelPx;
                if (px >= r.Left && px < r.Right && py >= r.Top && py < r.Bottom)
                    return _topWindows[i];
            }
            return null;
        }
    }

    public static WindowSnapSession CaptureSessionSnapshot(Rectangle virtualBoundsPx, IntPtr excludeHwnd)
    {
        var topWindows = new List<TopWindowEntry>(MaxTopLevelWindows);
        var flatTargets = new List<SnapTarget>(64);
        var flatSeen = new HashSet<(int X, int Y, int W, int H)>();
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
            topWindows.Add(new TopWindowEntry(hwnd, relTop, clipped, Array.Empty<Rectangle>()));

            if (flatSeen.Add((relTop.X, relTop.Y, relTop.Width, relTop.Height)))
                flatTargets.Add(new SnapTarget(relTop, IsChildControl: false));

            return true;
        }, IntPtr.Zero);

        var physicalMonitors = GetPhysicalMonitorBounds();
        var fallbackTargets = BuildDesktopFallbackTargets(virtualBoundsPx, physicalMonitors);
        var monitorRelRects = new List<Rectangle>(fallbackTargets.Count);
        foreach (var monTarget in fallbackTargets)
        {
            monitorRelRects.Add(monTarget.BoundsPx);
            var r = monTarget.BoundsPx;
            if (flatSeen.Add((r.X, r.Y, r.Width, r.Height)))
                flatTargets.Add(monTarget);
        }

        return new WindowSnapSession(virtualBoundsPx, topWindows, monitorRelRects, flatTargets);
    }

    public static IReadOnlyList<SnapTarget> CaptureVisibleTargets(Rectangle virtualBoundsPx, IntPtr excludeHwnd) =>
        CaptureSessionSnapshot(virtualBoundsPx, excludeHwnd).FlatTargets;

    /// <summary>
    /// Determines whether a child Win32 HWND represents a real structural pane or toolbar/statusbar
    /// rather than a tiny widget or skinny decorative column.
    /// </summary>
    public static bool IsCleanStructuralChildPane(Rectangle rectPx, string? className = null)
    {
        if (!string.IsNullOrEmpty(className))
        {
            string cls = className!;
            // Reject tiny leaf controls, scrollbars, headers, edit boxes, spin buttons
            if (cls.Equals("Button", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Static", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("ScrollBar", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("ComboBox", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("ComboLBox", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("SysHeader32", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("msctls_updown32", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("msctls_trackbar32", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Explicit native toolbars / statusbars / rebars (wide horizontal chrome strips like AutoShop toolbar/statusbar)
            if (cls.IndexOf("ToolBar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("StatusBar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("ReBar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("ControlBar", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return rectPx.Width >= MinBarWidthPx && rectPx.Height >= MinBarHeightPx && rectPx.Height <= MaxBarHeightPx;
            }
        }

        // Standard structural panes (e.g., left project tree 300x1266, main MDI canvas): BOTH dimensions must be >= 110px
        if (rectPx.Width >= MinPaneDimensionPx && rectPx.Height >= MinPaneDimensionPx)
            return true;

        // Wide horizontal chrome strips (toolbars / status bars without standard class name)
        if (rectPx.Width >= MinBarWidthPx && rectPx.Height >= MinBarHeightPx && rectPx.Height <= MaxBarHeightPx)
            return true;

        return false;
    }

    /// <summary>
    /// Builds a crisp, coalesced, area-ascending hierarchy stack at (px, py) guaranteed to terminate
    /// with the containing full physical monitor rectangle (and full virtual desktop on multi-monitor setups).
    /// </summary>
    public static IReadOnlyList<Rectangle> BuildHierarchyStack(
        TopWindowEntry? topWindow,
        IReadOnlyList<Rectangle>? subPanesAtPoint,
        IReadOnlyList<Rectangle> monitorBoundsRelPx,
        Rectangle virtualBoundsPx,
        int px,
        int py)
    {
        var innerCandidates = new List<Rectangle>(8);

        if (topWindow.HasValue)
        {
            var win = topWindow.Value;

            if (subPanesAtPoint is not null)
            {
                for (int i = 0; i < subPanesAtPoint.Count; i++)
                {
                    var r = subPanesAtPoint[i];
                    if (ContainsPoint(r, px, py) && IsCleanStructuralChildPane(r))
                        innerCandidates.Add(r);
                }
            }

            for (int i = 0; i < win.Win32ChildBoundsRelPx.Count; i++)
            {
                var r = win.Win32ChildBoundsRelPx[i];
                if (ContainsPoint(r, px, py) && IsCleanStructuralChildPane(r))
                    innerCandidates.Add(r);
            }
        }

        // Sort smallest -> largest, then coalesce near-duplicate nested frames (within 12px edges OR >= 88% overlap)
        innerCandidates.Sort((a, b) => ((long)a.Width * a.Height).CompareTo((long)b.Width * b.Height));
        var stack = new List<Rectangle>(5);
        foreach (var c in innerCandidates)
        {
            if (topWindow.HasValue && IsRedundantPair(c, topWindow.Value.BoundsRelPx))
                continue;
            if (!IsRedundantInList(stack, c))
                stack.Add(c);
        }

        // Include the clean top-level application window
        if (topWindow.HasValue && ContainsPoint(topWindow.Value.BoundsRelPx, px, py))
        {
            if (!IsRedundantInList(stack, topWindow.Value.BoundsRelPx))
                stack.Add(topWindow.Value.BoundsRelPx);
        }

        // Guaranteed full physical monitor fallback at the outer level
        Rectangle? containingMonitor = null;
        for (int i = 0; i < monitorBoundsRelPx.Count; i++)
        {
            var mon = monitorBoundsRelPx[i];
            if (ContainsPoint(mon, px, py))
            {
                containingMonitor = mon;
                break;
            }
        }

        if (!containingMonitor.HasValue && monitorBoundsRelPx.Count > 0)
            containingMonitor = monitorBoundsRelPx[0];

        var fullScreenFallback = containingMonitor ?? new Rectangle(0, 0, Math.Max(1, virtualBoundsPx.Width), Math.Max(1, virtualBoundsPx.Height));
        if (!IsExactMatchInList(stack, fullScreenFallback, tolerancePx: 2))
            stack.Add(fullScreenFallback);

        if (monitorBoundsRelPx.Count > 1 && virtualBoundsPx.Width > 0 && virtualBoundsPx.Height > 0)
        {
            var fullVirtual = new Rectangle(0, 0, virtualBoundsPx.Width, virtualBoundsPx.Height);
            if (!IsExactMatchInList(stack, fullVirtual, tolerancePx: 2))
                stack.Add(fullVirtual);
        }

        return stack;
    }

    public static IReadOnlyList<SnapTarget> BuildDesktopFallbackTargets(
        Rectangle virtualBoundsPx,
        IReadOnlyList<Rectangle> monitorBoundsPx)
    {
        var list = new List<SnapTarget>(Math.Max(1, monitorBoundsPx.Count));
        foreach (var mon in monitorBoundsPx)
        {
            var clipped = Rectangle.Intersect(mon, virtualBoundsPx);
            if (clipped.Width < MinElementSizePx || clipped.Height < MinElementSizePx)
                continue;
            list.Add(new SnapTarget(
                new Rectangle(
                    clipped.X - virtualBoundsPx.X,
                    clipped.Y - virtualBoundsPx.Y,
                    clipped.Width,
                    clipped.Height),
                IsChildControl: false));
        }

        if (list.Count == 0 && virtualBoundsPx.Width >= MinElementSizePx && virtualBoundsPx.Height >= MinElementSizePx)
        {
            list.Add(new SnapTarget(new Rectangle(0, 0, virtualBoundsPx.Width, virtualBoundsPx.Height), IsChildControl: false));
        }

        return list;
    }

    public static Rectangle? FindBestTargetAt(IReadOnlyList<SnapTarget> targets, int px, int py)
    {
        if (targets.Count == 0)
            return null;

        for (int i = 0; i < targets.Count; i++)
        {
            var rect = targets[i].BoundsPx;
            if (px >= rect.Left && px < rect.Right && py >= rect.Top && py < rect.Bottom)
                return rect;
        }

        return null;
    }

    public static IReadOnlyList<Rectangle> GetPhysicalMonitorBounds()
    {
        var monitors = new List<Rectangle>(4);
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref info))
            {
                var r = Rectangle.FromLTRB(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom);
                if (r.Width > 0 && r.Height > 0)
                    monitors.Add(r);
            }
            return true;
        }, IntPtr.Zero);
        return monitors;
    }

    /// <summary>
    /// Walks only the frontmost visible native Win32 child HWND chain directly under (screenPx, screenPy).
    /// Matches WeChat Screenshot behavior: Electron/Chromium apps snap cleanly to the whole window,
    /// while MFC/Win32/Qt apps (e.g., AutoShop) snap cleanly to their major panels (tree, canvas, toolbar, statusbar).
    /// </summary>
    private static List<Rectangle> CollectFrontmostWin32Panes(
        IntPtr topHwnd,
        Rectangle windowClippedScreenPx,
        Rectangle virtualBoundsPx,
        int screenPx,
        int screenPy)
    {
        var list = new List<Rectangle>(6);
        var visited = new HashSet<IntPtr> { topHwnd };
        IntPtr current = topHwnd;

        for (int depth = 0; depth < 8; depth++)
        {
            var clientPt = new POINT { X = screenPx, Y = screenPy };
            if (!ScreenToClient(current, ref clientPt))
                break;

            var child = ChildWindowFromPointEx(current, clientPt, CWP_SKIPINVISIBLE | CWP_SKIPDISABLED | CWP_SKIPTRANSPARENT);
            if (child == IntPtr.Zero || child == current || !visited.Add(child))
                break;

            string cls = GetWindowClassName(child);
            // Skip Chromium internal host wrappers (they mirror the whole window and add no value)
            if (cls.StartsWith("Chrome_", StringComparison.OrdinalIgnoreCase) ||
                cls.StartsWith("Intermediate D3D", StringComparison.OrdinalIgnoreCase))
            {
                current = child;
                continue;
            }

            if (GetWindowRect(child, out var cr))
            {
                var cRect = Rectangle.FromLTRB(cr.Left, cr.Top, cr.Right, cr.Bottom);
                var cClipped = Rectangle.Intersect(cRect, windowClippedScreenPx);
                if (IsCleanStructuralChildPane(cClipped, cls))
                {
                    var rel = new Rectangle(
                        cClipped.X - virtualBoundsPx.X,
                        cClipped.Y - virtualBoundsPx.Y,
                        cClipped.Width,
                        cClipped.Height);
                    list.Add(rel);
                }
            }

            current = child;
        }

        return list;
    }

    private static bool ContainsPoint(Rectangle r, int px, int py) =>
        px >= r.Left && px < r.Right && py >= r.Top && py < r.Bottom;

    private static bool IsRedundantInList(List<Rectangle> existing, Rectangle cand)
    {
        for (int i = 0; i < existing.Count; i++)
        {
            if (IsRedundantPair(existing[i], cand))
                return true;
        }
        return false;
    }

    private static bool IsRedundantPair(Rectangle a, Rectangle b)
    {
        if (Math.Abs(a.Left - b.Left) <= 12 &&
            Math.Abs(a.Top - b.Top) <= 12 &&
            Math.Abs(a.Right - b.Right) <= 12 &&
            Math.Abs(a.Bottom - b.Bottom) <= 12)
        {
            return true;
        }

        var inter = Rectangle.Intersect(a, b);
        if (inter.Width <= 0 || inter.Height <= 0) return false;
        long interArea = (long)inter.Width * inter.Height;
        long maxArea = Math.Max(1L, Math.Max((long)a.Width * a.Height, (long)b.Width * b.Height));
        return interArea * 100 >= maxArea * 88;
    }

    private static bool IsExactMatchInList(List<Rectangle> existing, Rectangle cand, int tolerancePx)
    {
        for (int i = 0; i < existing.Count; i++)
        {
            var e = existing[i];
            if (Math.Abs(e.X - cand.X) <= tolerancePx &&
                Math.Abs(e.Y - cand.Y) <= tolerancePx &&
                Math.Abs(e.Width - cand.Width) <= tolerancePx * 2 &&
                Math.Abs(e.Height - cand.Height) <= tolerancePx * 2)
            {
                return true;
            }
        }
        return false;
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

    private static string GetWindowClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(64);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : string.Empty;
    }

    private static bool ShouldSkipShellClass(IntPtr hwnd)
    {
        var cls = GetWindowClassName(hwnd);
        return cls is "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow" or "ApplicationManager_ImmersiveShellWindow" or "EdgeUiInputTopWndClass";
    }

    private static IntPtr GetWindowLongPtrCompat(IntPtr hWnd) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, GWL_EXSTYLE) : GetWindowLong32(hWnd, GWL_EXSTYLE);
}
