using System.Windows;
using AgyClip.Models;

namespace AgyClip.Services;

public static class EdgeDockController
{
    public const double DefaultSnapThreshold = 18.0;

    public static DockEdge DetectSnapEdge(Rect windowBounds, Rect workArea, double snapThreshold = DefaultSnapThreshold)
    {
        double distLeft = Math.Abs(windowBounds.Left - workArea.Left);
        double distRight = Math.Abs(workArea.Right - windowBounds.Right);
        double distTop = Math.Abs(windowBounds.Top - workArea.Top);

        if (windowBounds.Left <= workArea.Left + snapThreshold && distLeft <= distRight && distLeft <= distTop)
            return DockEdge.Left;

        if (windowBounds.Right >= workArea.Right - snapThreshold && distRight <= distLeft && distRight <= distTop)
            return DockEdge.Right;

        if (windowBounds.Top <= workArea.Top + snapThreshold)
            return DockEdge.Top;

        return DockEdge.None;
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

    public static Rect GetWorkAreaDipForPoint(System.Windows.Point dipPoint, double dpiScaleX, double dpiScaleY)
    {
        int px = (int)Math.Round(dipPoint.X * dpiScaleX);
        int py = (int)Math.Round(dipPoint.Y * dpiScaleY);
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(px, py));
        var wa = screen.WorkingArea;
        return new Rect(
            wa.Left / dpiScaleX,
            wa.Top / dpiScaleY,
            wa.Width / dpiScaleX,
            wa.Height / dpiScaleY);
    }

    private static double Clamp(double value, double min, double max)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return min;
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }
}
