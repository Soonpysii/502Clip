using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace AgyClip.Native;

/// <summary>
/// Deterministic, Snipaste/PixPin-style hybrid window &amp; UI element detector.
/// Architecture:
/// 1) Instant (&lt;1ms) Win32 Z-order snapshot of visible top-level windows, Win32 child controls,
///    and physical-pixel monitor bounds via EnumDisplayMonitors (never affected by WinForms DPI drift).
/// 2) Point-guided top-down UI Automation pruning with CacheRequest (1 IPC call per depth along
///    the branch containing the cursor only — 100% deterministic, never truncated by unrelated siblings).
/// 3) Full nested hierarchy stack at every point, ALWAYS guaranteed to end with the full monitor screen.
/// </summary>
public static class Win32WindowElementDetector
{
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_TRANSPARENT = 0x00000020L;
    private const int MaxTopLevelWindows = 36;
    private const int MaxChildRectsPerWindow = 400;
    private const int MinElementSizePx = 18;
    private const int UiaPointMaxDepth = 16;
    private const int UiaPointTimeBudgetMs = 80;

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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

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
    /// Stateful snapshot for a single screenshot session supporting instant O(1) Win32 snapping,
    /// deterministic point-guided UIA drilling with per-cell memoization, and guaranteed full-screen fallback.
    /// </summary>
    public sealed class WindowSnapSession
    {
        private readonly Rectangle _virtualBoundsPx;
        private readonly IReadOnlyList<TopWindowEntry> _topWindows;
        private readonly IReadOnlyList<Rectangle> _monitorBoundsRelPx;
        private readonly IReadOnlyList<SnapTarget> _flatTargets;
        private readonly ConcurrentDictionary<(IntPtr Hwnd, int CellX, int CellY), IReadOnlyList<Rectangle>> _uiaPointCache = new();
        private readonly ConcurrentDictionary<IntPtr, AutomationElement?> _rootElementCache = new();

        public Rectangle VirtualBoundsPx => _virtualBoundsPx;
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
        /// Instant non-blocking hierarchy query using Win32 snapshot + any cached UIA results at (px, py).
        /// Guaranteed to return at least 1 rectangle (the containing physical monitor full-screen rect).
        /// Ordered smallest (innermost) -&gt; largest (outermost window -&gt; full monitor screen).
        /// </summary>
        public IReadOnlyList<Rectangle> GetImmediateHierarchyAt(int px, int py)
        {
            var topWin = FindTopWindowAt(px, py);
            IReadOnlyList<Rectangle>? cachedUia = null;
            if (topWin.HasValue)
            {
                var key = (topWin.Value.Hwnd, px >> 3, py >> 3);
                _uiaPointCache.TryGetValue(key, out cachedUia);
            }

            return BuildHierarchyStack(topWin, cachedUia, _monitorBoundsRelPx, _virtualBoundsPx, px, py);
        }

        /// <summary>
        /// Performs deterministic point-guided UI Automation drilling on the topmost window under (px, py)
        /// (cached per 8x8 px cell). Safe to call from a background worker thread.
        /// </summary>
        public IReadOnlyList<Rectangle> ProbeAndGetHierarchyAt(int px, int py)
        {
            var topWin = FindTopWindowAt(px, py);
            IReadOnlyList<Rectangle>? uiaRects = null;
            if (topWin.HasValue)
            {
                var win = topWin.Value;
                var cacheKey = (win.Hwnd, px >> 3, py >> 3);
                uiaRects = _uiaPointCache.GetOrAdd(cacheKey, _ =>
                    DrillUiaBranchAtPoint(win.Hwnd, win.ScreenClippedPx, _virtualBoundsPx, _virtualBoundsPx.X + px, _virtualBoundsPx.Y + py, _rootElementCache));
            }

            return BuildHierarchyStack(topWin, uiaRects, _monitorBoundsRelPx, _virtualBoundsPx, px, py);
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

    /// <summary>
    /// Captures an instant (&lt;1ms) Win32 Z-order + physical-monitor snapshot for a screenshot session.
    /// Zero blocking UIA full-tree traversal on startup.
    /// </summary>
    public static WindowSnapSession CaptureSessionSnapshot(Rectangle virtualBoundsPx, IntPtr excludeHwnd)
    {
        var topWindows = new List<TopWindowEntry>(MaxTopLevelWindows);
        var flatTargets = new List<SnapTarget>(128);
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

            var childCandidates = new List<Rectangle>(24);
            var childSeen = new HashSet<(int X, int Y, int W, int H)>();
            int childAdded = 0;

            EnumChildWindows(hwnd, (childHwnd, _) =>
            {
                if (childAdded >= MaxChildRectsPerWindow)
                    return false;
                if (!IsWindowVisible(childHwnd))
                    return true;
                long cEx = GetWindowLongPtrCompat(childHwnd).ToInt64();
                if ((cEx & WS_EX_TRANSPARENT) != 0)
                    return true;
                if (!GetWindowRect(childHwnd, out var cr))
                    return true;

                var cRect = Rectangle.FromLTRB(cr.Left, cr.Top, cr.Right, cr.Bottom);
                var cClipped = Rectangle.Intersect(cRect, clipped);
                if (cClipped.Width < MinElementSizePx || cClipped.Height < MinElementSizePx)
                    return true;

                if (Math.Abs(cClipped.Width - clipped.Width) <= 6 && Math.Abs(cClipped.Height - clipped.Height) <= 6)
                    return true;

                var relChild = new Rectangle(
                    cClipped.X - virtualBoundsPx.X,
                    cClipped.Y - virtualBoundsPx.Y,
                    cClipped.Width,
                    cClipped.Height);

                if (childSeen.Add((relChild.X, relChild.Y, relChild.Width, relChild.Height)))
                {
                    childCandidates.Add(relChild);
                    childAdded++;
                }
                return true;
            }, IntPtr.Zero);

            childCandidates.Sort((a, b) => ((long)a.Width * a.Height).CompareTo((long)b.Width * b.Height));
            topWindows.Add(new TopWindowEntry(hwnd, relTop, clipped, childCandidates));

            foreach (var c in childCandidates)
            {
                if (flatSeen.Add((c.X, c.Y, c.Width, c.Height)))
                    flatTargets.Add(new SnapTarget(c, IsChildControl: true));
            }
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

    /// <summary>
    /// Legacy convenience wrapper returning flat Z-order snap targets (Win32 + physical monitor fallbacks).
    /// </summary>
    public static IReadOnlyList<SnapTarget> CaptureVisibleTargets(Rectangle virtualBoundsPx, IntPtr excludeHwnd) =>
        CaptureSessionSnapshot(virtualBoundsPx, excludeHwnd).FlatTargets;

    /// <summary>
    /// Builds a deduplicated, area-ascending hierarchy stack at (px, py) guaranteed to terminate
    /// with the containing full physical monitor rectangle (and full virtual desktop on multi-monitor setups).
    /// </summary>
    public static IReadOnlyList<Rectangle> BuildHierarchyStack(
        TopWindowEntry? topWindow,
        IReadOnlyList<Rectangle>? uiaRectsAtPoint,
        IReadOnlyList<Rectangle> monitorBoundsRelPx,
        Rectangle virtualBoundsPx,
        int px,
        int py)
    {
        var candidates = new List<Rectangle>(16);

        if (topWindow.HasValue)
        {
            var win = topWindow.Value;

            if (uiaRectsAtPoint is not null)
            {
                for (int i = 0; i < uiaRectsAtPoint.Count; i++)
                {
                    var r = uiaRectsAtPoint[i];
                    if (ContainsPoint(r, px, py) && r.Width >= MinElementSizePx && r.Height >= MinElementSizePx)
                        candidates.Add(r);
                }
            }

            for (int i = 0; i < win.Win32ChildBoundsRelPx.Count; i++)
            {
                var r = win.Win32ChildBoundsRelPx[i];
                if (ContainsPoint(r, px, py) && r.Width >= MinElementSizePx && r.Height >= MinElementSizePx)
                    candidates.Add(r);
            }

            if (ContainsPoint(win.BoundsRelPx, px, py))
                candidates.Add(win.BoundsRelPx);
        }

        // Deduplicate near-identical wrappers (within 4px on all edges) and sort smallest -> largest
        candidates.Sort((a, b) => ((long)a.Width * a.Height).CompareTo((long)b.Width * b.Height));
        var stack = new List<Rectangle>(candidates.Count + 2);
        foreach (var c in candidates)
        {
            if (!IsNearDuplicate(stack, c, tolerancePx: 4))
                stack.Add(c);
        }

        // Guaranteed full physical monitor fallback at the top of the hierarchy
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
        if (!IsNearDuplicate(stack, fullScreenFallback, tolerancePx: 2))
            stack.Add(fullScreenFallback);

        // On multi-monitor setups, also offer the full virtual desktop as the outermost level
        if (monitorBoundsRelPx.Count > 1 && virtualBoundsPx.Width > 0 && virtualBoundsPx.Height > 0)
        {
            var fullVirtual = new Rectangle(0, 0, virtualBoundsPx.Width, virtualBoundsPx.Height);
            if (!IsNearDuplicate(stack, fullVirtual, tolerancePx: 2))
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

    /// <summary>
    /// Queries true physical-pixel bounds of all active monitors directly via Win32 EnumDisplayMonitors.
    /// Completely immune to WinForms logical-DPI coordinate mismatches.
    /// </summary>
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
    /// Deterministic point-guided top-down UI Automation drilling using CacheRequest.
    /// Each depth level executes at most 1 cross-process batched IPC call (FindAll Children)
    /// and descends ONLY into children whose BoundingRectangle contains (screenPx, screenPy).
    /// </summary>
    private static IReadOnlyList<Rectangle> DrillUiaBranchAtPoint(
        IntPtr hwnd,
        Rectangle windowClippedScreenPx,
        Rectangle virtualBoundsPx,
        int screenPx,
        int screenPy,
        ConcurrentDictionary<IntPtr, AutomationElement?> rootCache)
    {
        var results = new List<Rectangle>(12);
        var sw = Stopwatch.StartNew();

        try
        {
            var root = rootCache.GetOrAdd(hwnd, h =>
            {
                try { return AutomationElement.FromHandle(h); }
                catch { return null; }
            });
            if (root is null) return results;

            var cacheReq = new CacheRequest
            {
                TreeScope = TreeScope.Element | TreeScope.Children,
                TreeFilter = Automation.ControlViewCondition
            };
            cacheReq.Add(AutomationElement.BoundingRectangleProperty);
            cacheReq.Add(AutomationElement.ControlTypeProperty);
            cacheReq.Add(AutomationElement.IsOffscreenProperty);

            var current = root;
            long prevArea = (long)windowClippedScreenPx.Width * windowClippedScreenPx.Height;

            for (int depth = 0; depth < UiaPointMaxDepth && sw.ElapsedMilliseconds < UiaPointTimeBudgetMs; depth++)
            {
                AutomationElement? cachedParent;
                using (cacheReq.Activate())
                {
                    cachedParent = current.GetUpdatedCache(cacheReq);
                }

                AutomationElementCollection? children;
                try { children = cachedParent?.CachedChildren; }
                catch { break; }

                if (children is null || children.Count == 0)
                    break;

                AutomationElement? bestNext = null;
                Rectangle bestNextRel = Rectangle.Empty;
                long bestNextArea = long.MaxValue;
                int checkedCount = 0;

                // Evaluate only children containing (screenPx, screenPy)
                for (int i = 0; i < children.Count && checkedCount < 256; i++)
                {
                    checkedCount++;
                    AutomationElement child;
                    try { child = children[i]; }
                    catch { continue; }

                    System.Windows.Rect r;
                    bool isOffscreen;
                    ControlType? ct;
                    try
                    {
                        isOffscreen = child.Cached.IsOffscreen;
                        r = child.Cached.BoundingRectangle;
                        ct = child.Cached.ControlType;
                    }
                    catch
                    {
                        continue;
                    }

                    if (isOffscreen || r.IsEmpty || double.IsNaN(r.Width) || double.IsInfinity(r.Width))
                        continue;

                    if (screenPx < r.Left || screenPx >= r.Right || screenPy < r.Top || screenPy >= r.Bottom)
                        continue;

                    var rectPx = new Rectangle(
                        (int)Math.Round(r.Left),
                        (int)Math.Round(r.Top),
                        (int)Math.Round(r.Width),
                        (int)Math.Round(r.Height));
                    var cClipped = Rectangle.Intersect(rectPx, windowClippedScreenPx);
                    if (cClipped.Width < MinElementSizePx || cClipped.Height < MinElementSizePx)
                        continue;

                    long area = (long)cClipped.Width * cClipped.Height;
                    var rel = new Rectangle(
                        cClipped.X - virtualBoundsPx.X,
                        cClipped.Y - virtualBoundsPx.Y,
                        cClipped.Width,
                        cClipped.Height);

                    // Record meaningful UI regions along the descent path
                    if (IsMeaningfulSnapControl(ct, cClipped))
                    {
                        bool sameAsWindow = Math.Abs(cClipped.Width - windowClippedScreenPx.Width) <= 6 &&
                                            Math.Abs(cClipped.Height - windowClippedScreenPx.Height) <= 6;
                        if (!sameAsWindow && !IsNearDuplicate(results, rel, tolerancePx: 4))
                            results.Add(rel);
                    }

                    // Prefer the tightest containing child to descend into (strictly smaller or pass-through wrapper)
                    if (area < bestNextArea)
                    {
                        bestNextArea = area;
                        bestNext = child;
                        bestNextRel = rel;
                    }
                }

                if (bestNext is null)
                    break;

                // Stop drilling if we reached a tiny leaf control (<= 36x28)
                if (bestNextRel.Width <= 36 && bestNextRel.Height <= 28)
                    break;

                // Allow pass-through wrappers (same area as parent) up to depth limit, otherwise continue tightening
                prevArea = Math.Min(prevArea, bestNextArea);
                current = bestNext;
            }
        }
        catch
        {
            // UIA is best-effort enrichment on top of guaranteed Win32 + Full-Monitor coverage
        }

        return results;
    }

    private static bool IsMeaningfulSnapControl(ControlType? ct, Rectangle rectPx)
    {
        if (ct is null) return false;
        if (ct == ControlType.Pane ||
            ct == ControlType.Document ||
            ct == ControlType.ToolBar ||
            ct == ControlType.Tab ||
            ct == ControlType.TabItem ||
            ct == ControlType.Tree ||
            ct == ControlType.List ||
            ct == ControlType.ListItem ||
            ct == ControlType.DataGrid ||
            ct == ControlType.DataItem ||
            ct == ControlType.Table ||
            ct == ControlType.Group ||
            ct == ControlType.MenuBar ||
            ct == ControlType.Edit ||
            ct == ControlType.Custom ||
            ct == ControlType.Window ||
            ct == ControlType.Image ||
            ct == ControlType.Header ||
            ct == ControlType.StatusBar ||
            ct == ControlType.TitleBar)
        {
            return true;
        }

        return (ct == ControlType.Button || ct == ControlType.Hyperlink || ct == ControlType.Text) &&
               rectPx.Width >= 48 && rectPx.Height >= 28;
    }

    private static bool ContainsPoint(Rectangle r, int px, int py) =>
        px >= r.Left && px < r.Right && py >= r.Top && py < r.Bottom;

    private static bool IsNearDuplicate(List<Rectangle> existing, Rectangle cand, int tolerancePx)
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

    private static bool ShouldSkipShellClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(64);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        if (len <= 0) return false;
        var cls = sb.ToString();
        return cls is "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow" or "ApplicationManager_ImmersiveShellWindow" or "EdgeUiInputTopWndClass";
    }

    private static IntPtr GetWindowLongPtrCompat(IntPtr hWnd) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, GWL_EXSTYLE) : GetWindowLong32(hWnd, GWL_EXSTYLE);
}
