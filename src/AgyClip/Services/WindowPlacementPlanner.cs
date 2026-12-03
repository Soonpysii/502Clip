namespace AgyClip.Services;

public readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
}

/// <summary>
/// Pure 4-direction smart placement planner that pops a dragged window cleanly away from 502Clip
/// (Below / Above / Left / Right) based on 502Clip's orientation, remaining monitor work area,
/// and target visibility — ensuring the window is never pushed off-screen.
/// </summary>
public static class WindowPlacementPlanner
{
    public static (int Left, int Top) ComputeNonOverlappingPosition(
        ScreenRect hostVis,
        ScreenRect targetVis,
        ScreenRect workArea,
        int gapPx = 10)
    {
        int w = Math.Max(1, targetVis.Width);
        int h = Math.Max(1, targetVis.Height);

        int clampedX = ClampAxis(targetVis.Left, w, workArea.Left, workArea.Right);
        int clampedY = ClampAxis(targetVis.Top, h, workArea.Top, workArea.Bottom);

        bool hostIsHorizontal = hostVis.Width >= hostVis.Height;

        var candidates = new (int Left, int Top, double OrientationBonus)[]
        {
            (clampedX, hostVis.Bottom + gapPx, hostIsHorizontal ? 0.20 : 0.04),               // Below
            (clampedX, hostVis.Top - h - gapPx, hostIsHorizontal ? 0.16 : 0.02),              // Above
            (hostVis.Left - w - gapPx, clampedY, hostIsHorizontal ? 0.04 : 0.20),             // Left
            (hostVis.Right + gapPx, clampedY, hostIsHorizontal ? 0.04 : 0.20)                 // Right
        };

        int bestLeft = clampedX;
        int bestTop = clampedY;
        double bestScore = double.NegativeInfinity;

        foreach (var (cx, cy, orientationBonus) in candidates)
        {
            var cand = new ScreenRect(cx, cy, cx + w, cy + h);
            double visibleRatio = ComputeVisibleRatio(cand, workArea);
            bool titleBarVisible =
                cy >= workArea.Top - 4 &&
                cy + Math.Min(h, 40) <= workArea.Bottom &&
                IntersectWidth(cand, workArea) >= Math.Min(w, 220);

            double distPenalty = 0.00004 * (Math.Abs(cx - targetVis.Left) + Math.Abs(cy - targetVis.Top));
            double score = (visibleRatio * 3.0) + (titleBarVisible ? 2.0 : 0.0) + orientationBonus - distPenalty;

            if (score > bestScore)
            {
                bestScore = score;
                bestLeft = cx;
                bestTop = cy;
            }
        }

        // Always clamp final position so title bar & leading edges are never pushed off-screen
        bestLeft = ClampAxis(bestLeft, w, workArea.Left, workArea.Right);
        bestTop = ClampAxis(bestTop, h, workArea.Top, workArea.Bottom);
        return (bestLeft, bestTop);
    }

    private static int ClampAxis(int pos, int size, int min, int max)
    {
        int available = max - min;
        if (size >= available)
            return min;
        return Net48Compat.Clamp(pos, min, max - size);
    }

    private static double ComputeVisibleRatio(ScreenRect rect, ScreenRect bounds)
    {
        int iw = IntersectWidth(rect, bounds);
        int ih = Math.Max(0, Math.Min(rect.Bottom, bounds.Bottom) - Math.Max(rect.Top, bounds.Top));
        double total = (double)rect.Width * rect.Height;
        return total > 0 ? (iw * (double)ih) / total : 0.0;
    }

    private static int IntersectWidth(ScreenRect a, ScreenRect b) =>
        Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left));
}
