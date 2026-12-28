using AgyClip.Services;
using Xunit;

namespace AgyClip.Tests;

public sealed class ScreenshotToolbarPlacementTests
{
    private static readonly IReadOnlyList<SelectionBounds> StaggeredDualMonitors = new[]
    {
        new SelectionBounds(1536, 0, 2048, 1280),   // DISPLAY1 (Primary, 2048x1280)
        new SelectionBounds(0, 857, 1536, 864)      // DISPLAY2 (Left & lower, 1536x864)
    };

    private const double CanvasW = 3584;
    private const double CanvasH = 1721;

    [Fact]
    public void Toolbar_FullPrimaryMonitor_StaysStrictlyInsidePrimaryMonitor()
    {
        var sel = new SelectionBounds(1536, 0, 2048, 1280);
        var (left, top) = ScreenshotSelectionGeometry.ComputeToolbarPosition(
            sel, tbWidth: 640, tbHeight: 42, StaggeredDualMonitors, CanvasW, CanvasH);

        Assert.InRange(left, 1536 + 8, 1536 + 2048 - 640 - 8);
        Assert.InRange(top, 0 + 8, 1280 - 42 - 8);
    }

    [Fact]
    public void Toolbar_MaximizedWindowOnPrimary_WithExpandedSubBar_DoesNotFallIntoOffscreenVoid()
    {
        // Primary work area bottom = 1232; expanded toolbar with sub-options = 92px
        var sel = new SelectionBounds(1536, 0, 2048, 1232);
        var (left, top) = ScreenshotSelectionGeometry.ComputeToolbarPosition(
            sel, tbWidth: 640, tbHeight: 92, StaggeredDualMonitors, CanvasW, CanvasH);

        Assert.InRange(left, 1536 + 8, 1536 + 2048 - 640 - 8);
        Assert.InRange(top, 8, 1280 - 92 - 8);
        Assert.True(top + 92 <= 1280 - 8, $"Toolbar bottom {top + 92} exceeded primary monitor bottom 1280.");
    }

    [Fact]
    public void Toolbar_FullSecondaryMonitor_StaysStrictlyInsideSecondaryMonitor()
    {
        var sel = new SelectionBounds(0, 857, 1536, 864);
        var (left, top) = ScreenshotSelectionGeometry.ComputeToolbarPosition(
            sel, tbWidth: 640, tbHeight: 92, StaggeredDualMonitors, CanvasW, CanvasH);

        Assert.InRange(left, 0 + 8, 1536 - 640 - 8);
        Assert.InRange(top, 857 + 8, 1721 - 92 - 8);
    }

    [Fact]
    public void BadgeAndHud_StayInsideActivePhysicalMonitor()
    {
        var sel = new SelectionBounds(0, 857, 1536, 864);
        var (bx, by) = ScreenshotSelectionGeometry.ComputeBadgePosition(
            sel, badgeWidth: 200, badgeHeight: 24, StaggeredDualMonitors, CanvasW, CanvasH);

        Assert.InRange(bx, 4, 1536 - 200 - 4);
        Assert.InRange(by, 857 + 4, 1721 - 24 - 4);

        // Cursor near bottom-right corner of primary display must NOT place HUD into Y > 1280 void
        var (hx, hy) = ScreenshotSelectionGeometry.ComputeHudPosition(
            cursorX: 3560, cursorY: 1265, hudWidth: 142, hudHeight: 160, StaggeredDualMonitors, CanvasW, CanvasH);

        Assert.InRange(hx, 1536 + 6, 3584 - 142 - 6);
        Assert.InRange(hy, 6, 1280 - 160 - 6);
    }

    [Fact]
    public void Toolbar_FullVirtualDesktopSpan_ClampsInsideBottomRightMonitor()
    {
        var sel = new SelectionBounds(0, 0, CanvasW, CanvasH);
        var (left, top) = ScreenshotSelectionGeometry.ComputeToolbarPosition(
            sel, tbWidth: 640, tbHeight: 92, StaggeredDualMonitors, CanvasW, CanvasH);

        // Anchor point is near bottom-right (3583, 1720) -> outside both monitors; largest overlap = DISPLAY1 (2048x1280)
        Assert.InRange(left, 1536 + 8, 3584 - 640 - 8);
        Assert.InRange(top, 8, 1280 - 92 - 8);
    }
}
