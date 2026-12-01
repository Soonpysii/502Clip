using System.Windows;
using AgyClip.Models;
using AgyClip.Services;
using Xunit;

namespace AgyClip.Tests;

public sealed class EdgeDockControllerTests
{
    [Fact]
    public void DetectSnapEdge_DetectsLeftRightTopAndFreeFloating()
    {
        var wa = new Rect(0, 0, 1920, 1040);

        // Near right edge
        Assert.Equal(DockEdge.Right, EdgeDockController.DetectSnapEdge(new Rect(1570, 200, 340, 580), wa));
        // Near left edge
        Assert.Equal(DockEdge.Left, EdgeDockController.DetectSnapEdge(new Rect(10, 200, 340, 580), wa));
        // Near top edge
        Assert.Equal(DockEdge.Top, EdgeDockController.DetectSnapEdge(new Rect(600, 12, 340, 580), wa));
        // Center free floating
        Assert.Equal(DockEdge.None, EdgeDockController.DetectSnapEdge(new Rect(600, 250, 340, 580), wa));
    }

    [Fact]
    public void ComputeTargetPosition_RightEdge_ExpandedAndCollapsed()
    {
        var wa = new Rect(0, 0, 1920, 1040);
        var size = new System.Windows.Size(340, 580);

        var expanded = EdgeDockController.ComputeTargetPosition(DockEdge.Right, wa, size, 1500, 200, stripThickness: 8, collapsed: false);
        Assert.Equal(1580, expanded.X);
        Assert.Equal(200, expanded.Y);

        var collapsed = EdgeDockController.ComputeTargetPosition(DockEdge.Right, wa, size, 1580, 200, stripThickness: 14, collapsed: true, outerShadowMargin: 6);
        Assert.Equal(1900, collapsed.X); // 1920 - (14 visible handle + 6 shadow margin)
        Assert.Equal(200, collapsed.Y);
    }

    [Fact]
    public void ComputeTargetPosition_LeftSecondaryMonitorNegativeCoordinates()
    {
        // Secondary monitor located to the left of primary monitor
        var wa = new Rect(-1920, 0, 1920, 1040);
        var size = new System.Windows.Size(340, 580);

        var expanded = EdgeDockController.ComputeTargetPosition(DockEdge.Left, wa, size, -1910, 150, stripThickness: 8, collapsed: false);
        Assert.Equal(-1920, expanded.X);
        Assert.Equal(150, expanded.Y);

        var collapsed = EdgeDockController.ComputeTargetPosition(DockEdge.Left, wa, size, -1920, 150, stripThickness: 8, collapsed: true);
        Assert.Equal(-1920 - 340 + 8, collapsed.X);
        Assert.Equal(150, collapsed.Y);
    }
}
