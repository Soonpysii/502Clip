using System.IO;
using System.Windows;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Storage;
using AgyClip.ViewModels;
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

    [Fact]
    public void ToggleLockExpand_DefaultsToRightEdgeWhenUnset_AndPreservesConfiguredEdge()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "502Clip_dock_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var repo = new SqliteClipRepository(Path.Combine(tempDir, "dock.db"));
            repo.Initialize();
            var store = new AppSettingsStore(repo);
            var lib = new ClipLibraryService(repo, store);

            // Free-floating (DockEdge.None) starts as locked-expanded (not auto-hiding)
            store.Update(s => { s.DefaultDockEdge = DockEdge.None; s.AutoHideWhenDocked = true; });
            using var vm = new MainViewModel(lib, store);
            Assert.True(vm.IsLockedExpanded);

            // Turning ON auto-collapse with no edge set defaults cleanly to Right edge
            bool locked = vm.ToggleLockExpand();
            Assert.False(locked);
            Assert.True(store.Current.AutoHideWhenDocked);
            Assert.Equal(DockEdge.Right, store.Current.DefaultDockEdge);

            // Turning OFF auto-collapse keeps edge preference intact
            Assert.True(vm.ToggleLockExpand());
            Assert.False(store.Current.AutoHideWhenDocked);

            // If user explicitly picked Left edge, turning ON auto-collapse preserves Left edge
            store.Update(s => s.DefaultDockEdge = DockEdge.Left);
            Assert.False(vm.ToggleLockExpand());
            Assert.True(store.Current.AutoHideWhenDocked);
            Assert.Equal(DockEdge.Left, store.Current.DefaultDockEdge);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ClampInsideWorkArea_ReboundsOffScreenStripsFullyInsideScreen()
    {
        var wa = new Rect(0, 0, 1920, 1040);

        // Dragged off left and top edge
        var leftOut = EdgeDockController.ClampInsideWorkArea(new Rect(-180, -30, 520, 46), wa);
        Assert.Equal(0, leftOut.X);
        Assert.Equal(0, leftOut.Y);

        // Dragged off right and bottom edge
        var rightOut = EdgeDockController.ClampInsideWorkArea(new Rect(1850, 1020, 520, 46), wa);
        Assert.Equal(1920 - 520, rightOut.X);
        Assert.Equal(1040 - 46, rightOut.Y);
    }

    [Fact]
    public void ComputePetCapsulePosition_HugsDockedEdgeCleanly()
    {
        var wa = new Rect(0, 0, 1920, 1040);
        var strip = new Rect(1400, 320, 520, 46);

        var rightPos = EdgeDockController.ComputePetCapsulePosition(DockEdge.Right, wa, strip, capsuleSize: 44);
        Assert.Equal(1920 - 44, rightPos.X);
        Assert.Equal(320, rightPos.Y);

        var leftPos = EdgeDockController.ComputePetCapsulePosition(DockEdge.Left, wa, new Rect(0, 320, 520, 46), capsuleSize: 44);
        Assert.Equal(0, leftPos.X);
        Assert.Equal(320, leftPos.Y);

        var topPos = EdgeDockController.ComputePetCapsulePosition(DockEdge.Top, wa, new Rect(600, 0, 520, 46), capsuleSize: 44);
        Assert.Equal(600, topPos.X);
        Assert.Equal(0, topPos.Y);
    }

    [Fact]
    public void DetectNearestEdge_PicksClosestEdgeForOneClickInstantDock()
    {
        var wa = new Rect(0, 0, 1920, 1040);

        Assert.Equal(DockEdge.Left, EdgeDockController.DetectNearestEdge(new Rect(200, 400, 100, 440), wa));
        Assert.Equal(DockEdge.Right, EdgeDockController.DetectNearestEdge(new Rect(1500, 400, 100, 440), wa));
        Assert.Equal(DockEdge.Top, EdgeDockController.DetectNearestEdge(new Rect(700, 20, 520, 46), wa));
    }
}
