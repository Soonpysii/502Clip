using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Forms;

namespace AgyClip.Native;

/// <summary>
/// Fast, single-pass Z-order Win32 + bounded UI Automation window/pane detector used by
/// ScreenshotOverlayWindow to snap accurately to windows, nested IDE/browser panes, taskbar,
/// and full monitor desktops with zero per-frame P/Invoke cost during hover.
/// </summary>
public static class Win32WindowElementDetector
{
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_TRANSPARENT = 0x00000020L;
    private const int MaxTopLevelWindows = 24;
    private const int MaxChildRectsPerWindow = 500;
    private const int MinElementSizePx = 22;
    private const int UiaTimeBudgetMs = 95;
    private const int UiaMaxEffectiveDepth = 6;
    private const int UiaMaxRawDepth = 16;
    private const int UiaMaxNodes = 360;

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
    /// Captures visible windows, nested child/UIA panes, taskbar, and full-monitor desktop fallbacks
    /// in front-to-back Z-order, converted to coordinates relative to virtualBoundsPx.
    /// </summary>
    public static IReadOnlyList<SnapTarget> CaptureVisibleTargets(Rectangle virtualBoundsPx, IntPtr excludeHwnd)
    {
        var targets = new List<SnapTarget>(128);
        var seen = new HashSet<(int X, int Y, int W, int H)>();
        var uiaStopwatch = Stopwatch.StartNew();
        int topCount = 0;
        int uiaWindowsScanned = 0;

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

            // 1. Fast Win32 child HWND scan (covers MFC/Qt/WinForms IDEs, docked panels, toolbars, trees)
            int childAdded = 0;
            var childCandidates = new List<Rectangle>(32);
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

                if (seen.Add((relChild.X, relChild.Y, relChild.Width, relChild.Height)))
                {
                    childCandidates.Add(relChild);
                    childAdded++;
                }
                return true;
            }, IntPtr.Zero);

            // 2. Bounded UI Automation shallow pane scan for top 2 visible windows (covers Chrome/Edge/Electron/WPF/WebView2)
            if (uiaWindowsScanned < 2 && uiaStopwatch.ElapsedMilliseconds < UiaTimeBudgetMs)
            {
                uiaWindowsScanned++;
                CollectUiaPanesBounded(hwnd, clipped, virtualBoundsPx, childCandidates, seen, uiaStopwatch);
            }

            // Sort child controls smallest-area-first so tight inner panes win over outer wrappers
            childCandidates.Sort((a, b) => ((long)a.Width * a.Height).CompareTo((long)b.Width * b.Height));
            foreach (var c in childCandidates)
                targets.Add(new SnapTarget(c, IsChildControl: true));

            if (seen.Add((relTop.X, relTop.Y, relTop.Width, relTop.Height)))
                targets.Add(new SnapTarget(relTop, IsChildControl: false));

            return true;
        }, IntPtr.Zero);

        // 3. Full-monitor desktop fallback targets (allows hovering empty desktop to snap entire screen!)
        var monitorRects = Screen.AllScreens.Select(s => s.Bounds).ToList();
        foreach (var monTarget in BuildDesktopFallbackTargets(virtualBoundsPx, monitorRects))
        {
            var r = monTarget.BoundsPx;
            if (seen.Add((r.X, r.Y, r.Width, r.Height)))
                targets.Add(monTarget);
        }

        return targets;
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

    /// <summary>
    /// Finds the topmost visible window (or its innermost child pane, or full monitor desktop fallback)
    /// containing the virtual-desktop pixel point.
    /// </summary>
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

    private static void CollectUiaPanesBounded(
        IntPtr hwnd,
        Rectangle windowClippedPx,
        Rectangle virtualBoundsPx,
        List<Rectangle> output,
        HashSet<(int X, int Y, int W, int H)> seen,
        Stopwatch budgetWatch)
    {
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null) return;

            var walker = TreeWalker.ControlViewWalker;
            var queue = new Queue<(AutomationElement Element, int EffDepth, int RawDepth)>();
            queue.Enqueue((root, 0, 0));
            int visited = 0;

            while (queue.Count > 0 && visited < UiaMaxNodes && budgetWatch.ElapsedMilliseconds < UiaTimeBudgetMs)
            {
                var (curr, effDepth, rawDepth) = queue.Dequeue();
                if (effDepth >= UiaMaxEffectiveDepth || rawDepth >= UiaMaxRawDepth) continue;

                AutomationElement? child;
                try { child = walker.GetFirstChild(curr); }
                catch { continue; }

                var validChildren = new List<(AutomationElement Elem, Rectangle RelRect, bool SameAsParent)>(12);
                int siblingGuard = 0;
                while (child is not null && visited < UiaMaxNodes && siblingGuard < 48 && budgetWatch.ElapsedMilliseconds < UiaTimeBudgetMs)
                {
                    visited++;
                    siblingGuard++;
                    try
                    {
                        if (!child.Current.IsOffscreen)
                        {
                            var ct = child.Current.ControlType;
                            var r = child.Current.BoundingRectangle;
                            if (!r.IsEmpty && !double.IsNaN(r.Width) && !double.IsInfinity(r.Width) &&
                                r.Width >= MinElementSizePx && r.Height >= MinElementSizePx)
                            {
                                bool isRichRegion =
                                    ct == ControlType.Pane ||
                                    ct == ControlType.Document ||
                                    ct == ControlType.ToolBar ||
                                    ct == ControlType.Tab ||
                                    ct == ControlType.Tree ||
                                    ct == ControlType.List ||
                                    ct == ControlType.ListItem ||
                                    ct == ControlType.DataItem ||
                                    ct == ControlType.Group ||
                                    ct == ControlType.MenuBar ||
                                    ct == ControlType.Edit ||
                                    ct == ControlType.Custom ||
                                    ct == ControlType.Window ||
                                    ct == ControlType.Image ||
                                    ct == ControlType.Header ||
                                    ct == ControlType.StatusBar ||
                                    (ct == ControlType.Hyperlink && r.Width >= 72 && r.Height >= 48);

                                if (isRichRegion)
                                {
                                    var rectPx = new Rectangle((int)Math.Round(r.Left), (int)Math.Round(r.Top), (int)Math.Round(r.Width), (int)Math.Round(r.Height));
                                    var cClipped = Rectangle.Intersect(rectPx, windowClippedPx);
                                    if (cClipped.Width >= MinElementSizePx && cClipped.Height >= MinElementSizePx)
                                    {
                                        bool sameAsWindow = Math.Abs(cClipped.Width - windowClippedPx.Width) <= 6 &&
                                                            Math.Abs(cClipped.Height - windowClippedPx.Height) <= 6;
                                        var rel = new Rectangle(
                                            cClipped.X - virtualBoundsPx.X,
                                            cClipped.Y - virtualBoundsPx.Y,
                                            cClipped.Width,
                                            cClipped.Height);
                                        validChildren.Add((child, rel, sameAsWindow));
                                    }
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Ignore cross-process transient UIA errors
                    }

                    try { child = walker.GetNextSibling(child); }
                    catch { break; }
                }

                // Collapse single-child pass-through wrapper chains (critical for Chromium/Edge/Electron/WebView2)
                bool isPassThroughChain = validChildren.Count == 1;
                int nextEffDepth = isPassThroughChain ? effDepth : effDepth + 1;

                foreach (var (elem, rel, sameAsWindow) in validChildren)
                {
                    if (!sameAsWindow && seen.Add((rel.X, rel.Y, rel.Width, rel.Height)))
                        output.Add(rel);

                    if (nextEffDepth < UiaMaxEffectiveDepth && rawDepth + 1 < UiaMaxRawDepth)
                        queue.Enqueue((elem, nextEffDepth, rawDepth + 1));
                }
            }
        }
        catch
        {
            // UIA is purely best-effort enrichment; Win32 targets already provide full coverage
        }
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
