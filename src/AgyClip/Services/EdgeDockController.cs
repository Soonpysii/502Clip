using System.Windows;
using AgyClip.Models;
using AgyClip.Native;

namespace AgyClip.Services;

public static class EdgeDockController
{
    public const double DefaultSnapThreshold = 18.0;

    public static DockEdge DetectSnapEdge(Rect windowBounds, Rect workArea, double snapThreshold = DefaultSnapThreshold)
    {
        double overLeft = Math.Max(0, workArea.Left - windowBounds.Left);
        double overRight = Math.Max(0, windowBounds.Right - workArea.Right);
        double overTop = Math.Max(0, workArea.Top - windowBounds.Top);

        if (overLeft > 0 || overRight > 0)
        {
            if (overLeft >= overRight && overLeft > 0 && overLeft >= overTop)
                return DockEdge.Left;
            if (overRight > overLeft && overRight > 0 && overRight >= overTop)
                return DockEdge.Right;
            return DockEdge.Top;
        }

        double gapLeft = Math.Max(0, windowBounds.Left - workArea.Left);
        double gapRight = Math.Max(0, workArea.Right - windowBounds.Right);
        double gapTop = Math.Max(0, windowBounds.Top - workArea.Top);

        bool nearLeft = gapLeft <= snapThreshold;
        bool nearRight = gapRight <= snapThreshold;
        bool nearTop = gapTop <= snapThreshold;

        // Prefer Left/Right in top corners (even with slight upward overhang) so horizontal bars aren't hijacked to Top
        if (nearLeft && (!nearRight || gapLeft <= gapRight))
            return DockEdge.Left;
        if (nearRight)
            return DockEdge.Right;
        if (overTop > 0 || nearTop)
            return DockEdge.Top;

        return DockEdge.None;
    }

    /// <summary>
    /// Picks the closest screen edge (Left, Right, or Top) for one-click instant edge docking.
    /// Prefers Right edge when centered horizontally and only selects Top in the true top-center band.
    /// </summary>
    public static DockEdge DetectNearestEdge(Rect windowBounds, Rect workArea)
    {
        double distLeft = Math.Max(0, windowBounds.Left - workArea.Left);
        double distRight = Math.Max(0, workArea.Right - windowBounds.Right);
        double distTop = Math.Max(0, windowBounds.Top - workArea.Top);

        if (distTop <= 32 && distLeft > 120 && distRight > 120 && distTop < distLeft && distTop < distRight)
            return DockEdge.Top;
        if (distLeft < distRight)
            return DockEdge.Left;
        return DockEdge.Right;
    }

    public static System.Windows.Point ComputeTargetPosition(
        DockEdge edge,
        Rect workArea,
        System.Windows.Size windowSize,
        double currentLeft,
        double currentTop,
        double stripThickness,
        bool collapsed,
        double outerShadowMargin = 0)
    {
        double clampedTop = Clamp(currentTop, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - windowSize.Height));
        double clampedLeft = Clamp(currentLeft, workArea.Left, Math.Max(workArea.Left, workArea.Right - windowSize.Width));
        double safeStrip = Net48Compat.Clamp(stripThickness, 8, 28) + Math.Max(0, outerShadowMargin);

        return edge switch
        {
            DockEdge.Left => collapsed
                ? new System.Windows.Point(workArea.Left - windowSize.Width + safeStrip, clampedTop)
                : new System.Windows.Point(workArea.Left, clampedTop),

            DockEdge.Right => collapsed
                ? new System.Windows.Point(workArea.Right - safeStrip, clampedTop)
                : new System.Windows.Point(workArea.Right - windowSize.Width, clampedTop),

            DockEdge.Top => collapsed
                ? new System.Windows.Point(clampedLeft, workArea.Top - windowSize.Height + safeStrip)
                : new System.Windows.Point(clampedLeft, workArea.Top),

            _ => new System.Windows.Point(clampedLeft, clampedTop)
        };
    }

    /// <summary>
    /// Rebounds a floating strip/window cleanly inside the visible screen work area so it can
    /// never be dragged partially or completely out of sight.
    /// </summary>
    public static System.Windows.Point ClampInsideWorkArea(Rect windowBounds, Rect workArea)
    {
        double maxLeft = Math.Max(workArea.Left, workArea.Right - windowBounds.Width);
        double maxTop = Math.Max(workArea.Top, workArea.Bottom - windowBounds.Height);
        return new System.Windows.Point(
            Clamp(windowBounds.Left, workArea.Left, maxLeft),
            Clamp(windowBounds.Top, workArea.Top, maxTop));
    }

    /// <summary>
    /// Computes the edge-hugging single-pet capsule position for a collapsed compact strip.
    /// </summary>
    public static System.Windows.Point ComputePetCapsulePosition(
        DockEdge edge,
        Rect workArea,
        Rect expandedBounds,
        double capsuleSize = 44.0)
    {
        double clampedTop = Clamp(expandedBounds.Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - capsuleSize));
        double clampedLeft = Clamp(expandedBounds.Left, workArea.Left, Math.Max(workArea.Left, workArea.Right - capsuleSize));
        return edge switch
        {
            DockEdge.Left => new System.Windows.Point(workArea.Left, clampedTop),
            DockEdge.Right => new System.Windows.Point(workArea.Right - capsuleSize, clampedTop),
            DockEdge.Top => new System.Windows.Point(clampedLeft, workArea.Top),
            _ => new System.Windows.Point(clampedLeft, clampedTop)
        };
    }

    public static Rect GetWorkAreaDipForPoint(System.Windows.Point dipPoint, double dpiScaleX, double dpiScaleY)
    {
        int px = (int)Math.Round(dipPoint.X * dpiScaleX);
        int py = (int)Math.Round(dipPoint.Y * dpiScaleY);
        return GetWorkAreaDipForPhysicalPoint(px, py, dpiScaleX, dpiScaleY);
    }

    public static Rect GetWorkAreaDipForPhysicalPoint(int screenPxX, int screenPxY, double dpiScaleX, double dpiScaleY)
    {
        double sx = Math.Max(0.5, dpiScaleX);
        double sy = Math.Max(0.5, dpiScaleY);
        if (Win32WindowStyles.TryGetMonitorWorkAreaPx(screenPxX, screenPxY, out var rc))
        {
            return new Rect(
                rc.Left / sx,
                rc.Top / sy,
                (rc.Right - rc.Left) / sx,
                (rc.Bottom - rc.Top) / sy);
        }

        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(screenPxX, screenPxY));
        var wa = screen.WorkingArea;
        return new Rect(
            wa.Left / sx,
            wa.Top / sy,
            wa.Width / sx,
            wa.Height / sy);
    }

    private static double Clamp(double value, double min, double max)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return min;
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }
}
