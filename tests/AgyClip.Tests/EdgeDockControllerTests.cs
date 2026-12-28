using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Storage;
using AgyClip.ViewModels;
using AgyClip.Views.Controllers;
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

    [Fact]
    public void DetectSnapEdge_AndNearestEdge_PreferLeftRightWhenOvershootingOrInTopCorners()
    {
        var wa = new Rect(0, 0, 1536, 832);

        // Wide 520x46 bar dragged past Right edge near top -> MUST snap Right, never Top
        Assert.Equal(DockEdge.Right, EdgeDockController.DetectSnapEdge(new Rect(1400, 10, 520, 46), wa));
        // Dragged past Left edge near top -> MUST snap Left, never Top
        Assert.Equal(DockEdge.Left, EdgeDockController.DetectSnapEdge(new Rect(-80, 5, 520, 46), wa));
        // Top-Right & Top-Left corners (including slight upward overhang) -> prefer Left/Right
        Assert.Equal(DockEdge.Right, EdgeDockController.DetectSnapEdge(new Rect(1010, 0, 520, 46), wa));
        Assert.Equal(DockEdge.Left, EdgeDockController.DetectSnapEdge(new Rect(10, 0, 520, 46), wa));
        Assert.Equal(DockEdge.Right, EdgeDockController.DetectSnapEdge(new Rect(1010, -3, 520, 46), wa));
        Assert.Equal(DockEdge.Left, EdgeDockController.DetectSnapEdge(new Rect(5, -3, 520, 46), wa));
        // True Top-Center (both inside and overhanging) -> Top
        Assert.Equal(DockEdge.Top, EdgeDockController.DetectSnapEdge(new Rect(500, 8, 520, 46), wa));
        Assert.Equal(DockEdge.Top, EdgeDockController.DetectSnapEdge(new Rect(500, -15, 520, 46), wa));
        // Standard 320x566 dragged past Right edge at mid-screen -> Right (never None)
        Assert.Equal(DockEdge.Right, EdgeDockController.DetectSnapEdge(new Rect(1450, 180, 320, 566), wa));
        // Nearest edge near Top-Right -> Right, never Top
        Assert.Equal(DockEdge.Right, EdgeDockController.DetectNearestEdge(new Rect(950, 35, 520, 46), wa));

        // Live Win32 MonitorFromPoint work area must be non-empty
        var liveWa = EdgeDockController.GetWorkAreaDipForPoint(new System.Windows.Point(100, 100), 1.0, 1.0);
        Assert.True(liveWa.Width > 0 && liveWa.Height > 0);
    }

    [Fact]
    public void CompactHorizontal_DefaultPlacementAndModeSwitch_DockToRightNotTop()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "502Clip_sta_h_dock_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            Window? window = null;
            EdgeDockBehavior? edgeDock = null;
            WindowLayoutController? layout = null;
            SqliteClipRepository? repo = null;

            try
            {
                repo = new SqliteClipRepository(Path.Combine(tempDir, "hdock.db"));
                repo.Initialize();
                var store = new AppSettingsStore(repo);
                store.Update(s =>
                {
                    s.DisplayMode = WindowDisplayMode.CompactHorizontal;
                    s.CompactStripAutoHideAsPet = true;
                    s.DefaultDockEdge = DockEdge.Right;
                    s.CompactHorizontalLeft = null;
                    s.CompactHorizontalTop = null;
                    s.CompactPetDockEdge = null;
                    s.CompactPetDockLeft = null;
                    s.CompactPetDockTop = null;
                });

                window = new Window
                {
                    Width = 520,
                    Height = WindowLayoutController.CompactHorizontalHeight,
                    Opacity = 0,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    AllowsTransparency = true,
                    Background = System.Windows.Media.Brushes.Transparent
                };

                layout = new WindowLayoutController(window, store);
                edgeDock = new EdgeDockBehavior(
                    window,
                    store,
                    canDockAndAutoHide: () => false,
                    isInteractionBusy: () => false,
                    isCompactStripMode: () => true);

                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
                window.Loaded += (_, _) =>
                {
                    try
                    {
                        var dpi = VisualTreeHelper.GetDpi(window);
                        var wa = EdgeDockController.GetWorkAreaDipForPoint(new System.Windows.Point(100, 100), dpi.DpiScaleX, dpi.DpiScaleY);

                        // 1) Fresh CompactHorizontal with no saved coordinates MUST dock to Right, never Top
                        layout.ApplyDimensions(WindowDisplayMode.CompactHorizontal);
                        layout.PositionForMode(WindowDisplayMode.CompactHorizontal, DockEdge.Right);
                        edgeDock.SyncPolling(animateSnap: false, usePersistedPetAnchor: true);
                        Assert.Equal(DockEdge.Right, store.Current.CompactPetDockEdge);

                        edgeDock.Collapse(animate: false);
                        Assert.True(edgeDock.IsPetCapsuleCollapsed);
                        Assert.True(Math.Abs((window.Left + window.Width) - wa.Right) <= 1.5,
                            $"Expected fresh horizontal pet flush on Right edge, got Left={window.Left}, Width={window.Width}, wa.Right={wa.Right}.");
                        Assert.True(window.Top > wa.Top + 10,
                            $"Expected fresh horizontal pet below top edge, got Top={window.Top}, wa.Top={wa.Top}.");

                        // 2) Switching from CompactVertical (persisted Left edge) to CompactHorizontal MUST preserve Left edge
                        edgeDock.ExitCollapsedStateForModeSwitch();
                        store.Update(s =>
                        {
                            s.CompactPetDockEdge = DockEdge.Left;
                            s.CompactPetDockLeft = wa.Left;
                            s.CompactPetDockTop = wa.Top + 200;
                        });
                        layout.ApplyDimensions(WindowDisplayMode.CompactHorizontal);
                        layout.PositionForMode(WindowDisplayMode.CompactHorizontal, DockEdge.Right);
                        edgeDock.SyncPolling(animateSnap: false, usePersistedPetAnchor: true);
                        Assert.Equal(DockEdge.Left, store.Current.CompactPetDockEdge);

                        edgeDock.Collapse(animate: false);
                        Assert.True(Math.Abs(window.Left - wa.Left) <= 1.5,
                            $"Expected switched horizontal pet flush on Left edge, got Left={window.Left}, wa.Left={wa.Left}.");
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    timer.Start();
                };

                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    window.Close();
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                };

                window.Show();
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                edgeDock?.Dispose();
                layout?.Dispose();
                if (window is not null && window.IsLoaded)
                    window.Close();
                repo?.Dispose();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA CompactHorizontal dock test timed out.");
        if (failure is not null)
            throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    [Fact]
    public void EdgeDockBehavior_StartupPetCollapse_StaysFlushAgainstEdgeWithoutStaleAnimationDrift()
    {
        RunPetCollapseStaScenario(useStartupInit: true);
        RunPetCollapseStaScenario(useStartupInit: false);
    }

    private static void RunPetCollapseStaScenario(bool useStartupInit)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "502Clip_sta_dock_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            Window? window = null;
            EdgeDockBehavior? edgeDock = null;
            SqliteClipRepository? repo = null;

            try
            {
                repo = new SqliteClipRepository(Path.Combine(tempDir, "dock.db"));
                repo.Initialize();
                var store = new AppSettingsStore(repo);
                store.Update(s =>
                {
                    s.DisplayMode = WindowDisplayMode.CompactHorizontal;
                    s.CompactStripAutoHideAsPet = true;
                    s.DefaultDockEdge = DockEdge.Right;
                });

                window = new Window
                {
                    Width = 614.4,
                    Height = 46,
                    Opacity = 0,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    AllowsTransparency = true,
                    Background = System.Windows.Media.Brushes.Transparent
                };

                var dpi = VisualTreeHelper.GetDpi(window);
                var wa = EdgeDockController.GetWorkAreaDipForPoint(new System.Windows.Point(100, 100), dpi.DpiScaleX, dpi.DpiScaleY);
                window.Left = wa.Right - 614.4 - 32.8;
                window.Top = wa.Top + 60;

                edgeDock = new EdgeDockBehavior(
                    window,
                    store,
                    canDockAndAutoHide: () => false,
                    isInteractionBusy: () => false,
                    isCompactStripMode: () => true);

                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
                window.Loaded += (_, _) =>
                {
                    if (useStartupInit)
                    {
                        edgeDock.InitializeOnStartup(collapseImmediately: true);
                    }
                    else
                    {
                        edgeDock.SyncPolling(animateSnap: true);
                        edgeDock.Collapse(animate: false);
                    }
                    timer.Start();
                };

                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    try
                    {
                        var liveDpi = VisualTreeHelper.GetDpi(window);
                        var liveWa = EdgeDockController.GetWorkAreaDipForPoint(
                            new System.Windows.Point(window.Left + window.Width / 2, window.Top + window.Height / 2),
                            liveDpi.DpiScaleX, liveDpi.DpiScaleY);

                        Assert.True(edgeDock.IsCollapsed, $"Expected IsCollapsed=true (useStartupInit={useStartupInit})");
                        Assert.True(edgeDock.IsPetCapsuleCollapsed, $"Expected IsPetCapsuleCollapsed=true (useStartupInit={useStartupInit})");
                        Assert.Equal(44, window.Width, 1);
                        Assert.Equal(44, window.Height, 1);
                        Assert.True(
                            Math.Abs((window.Left + window.Width) - liveWa.Right) <= 1.5,
                            $"Pet drifted from right edge (useStartupInit={useStartupInit}): Left={window.Left}, Width={window.Width}, RightEdge={liveWa.Right}");
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        window.Close();
                        Dispatcher.CurrentDispatcher.InvokeShutdown();
                    }
                };

                window.Show();
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                edgeDock?.Dispose();
                if (window is not null && window.IsLoaded)
                    window.Close();
                repo?.Dispose();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA EdgeDockBehavior test timed out.");
        if (failure is not null)
            throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}
