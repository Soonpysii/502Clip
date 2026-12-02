using AgyClip.Models;
using AgyClip.Services;
using Xunit;

namespace AgyClip.Tests;

public sealed class WindowPinServiceTests
{
    private sealed class FakeTopmostPlatform : IWindowTopmostPlatform
    {
        public HashSet<nint> ValidWindows { get; } = [];
        public HashSet<nint> ShellWindows { get; } = [];
        public HashSet<nint> DeniedWindows { get; } = [];
        public Dictionary<nint, bool> TopmostState { get; } = new();
        public Dictionary<nint, string> Titles { get; } = new();
        public Dictionary<nint, string> Processes { get; } = new();
        public List<nint> RaisedHandles { get; } = [];

        public bool IsValidWindow(nint hwnd) => ValidWindows.Contains(hwnd);
        public bool IsIgnoredShellWindow(nint hwnd) => ShellWindows.Contains(hwnd);

        public bool SetTopmost(nint hwnd, bool topmost)
        {
            if (DeniedWindows.Contains(hwnd))
                return false;

            TopmostState[hwnd] = topmost;
            return true;
        }

        public void RaiseTopmost(nint hwnd) => RaisedHandles.Add(hwnd);
        public string GetWindowTitle(nint hwnd) => Titles.TryGetValue(hwnd, out var t) ? t : string.Empty;
        public string GetProcessName(nint hwnd) => Processes.TryGetValue(hwnd, out var p) ? p : "app";
    }

    [Fact]
    public void TogglePin_PinsWindow_RaisesOwnWindow_AndSecondToggleUnpins()
    {
        var platform = new FakeTopmostPlatform();
        nint ownHwnd = 100;
        nint targetHwnd = 200;
        platform.ValidWindows.Add(ownHwnd);
        platform.ValidWindows.Add(targetHwnd);
        platform.Titles[targetHwnd] = "WeChat";
        platform.Processes[targetHwnd] = "WeChat";

        var service = new WindowPinService(platform);
        int changes = 0;
        service.PinnedWindowsChanged += (_, _) => changes++;

        var (firstResult, firstInfo) = service.TogglePin(targetHwnd, ownHwnd);
        Assert.Equal(WindowPinResult.Pinned, firstResult);
        Assert.NotNull(firstInfo);
        Assert.Equal("WeChat", firstInfo!.Title);
        Assert.True(service.IsPinned(targetHwnd));
        Assert.True(platform.TopmostState[targetHwnd]);
        Assert.Contains(ownHwnd, platform.RaisedHandles);
        Assert.Equal(1, changes);

        var (secondResult, secondInfo) = service.TogglePin(targetHwnd, ownHwnd);
        Assert.Equal(WindowPinResult.Unpinned, secondResult);
        Assert.NotNull(secondInfo);
        Assert.False(service.IsPinned(targetHwnd));
        Assert.False(platform.TopmostState[targetHwnd]);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void TogglePin_RejectsOwnInvalidShellAndElevatedWindows()
    {
        var platform = new FakeTopmostPlatform();
        nint ownHwnd = 100;
        nint shellHwnd = 201;
        nint elevatedHwnd = 202;
        platform.ValidWindows.Add(ownHwnd);
        platform.ValidWindows.Add(shellHwnd);
        platform.ValidWindows.Add(elevatedHwnd);
        platform.ShellWindows.Add(shellHwnd);
        platform.DeniedWindows.Add(elevatedHwnd);

        var service = new WindowPinService(platform);

        Assert.Equal(WindowPinResult.InvalidTarget, service.TogglePin(0, ownHwnd).Result);
        Assert.Equal(WindowPinResult.InvalidTarget, service.TogglePin(ownHwnd, ownHwnd).Result);
        Assert.Equal(WindowPinResult.InvalidTarget, service.TogglePin(999, ownHwnd).Result);
        Assert.Equal(WindowPinResult.InvalidTarget, service.TogglePin(shellHwnd, ownHwnd).Result);
        Assert.Equal(WindowPinResult.AccessDenied, service.TogglePin(elevatedHwnd, ownHwnd).Result);
        Assert.Empty(service.GetPinnedWindows());
    }

    [Fact]
    public void PruneClosedWindows_And_UnpinAll_MaintainConsistentState()
    {
        var platform = new FakeTopmostPlatform();
        nint ownHwnd = 100;
        nint w1 = 301;
        nint w2 = 302;
        platform.ValidWindows.Add(w1);
        platform.ValidWindows.Add(w2);
        platform.Titles[w1] = "Calc";
        platform.Titles[w2] = "Notes";

        var service = new WindowPinService(platform);
        service.TogglePin(w1, ownHwnd);
        service.TogglePin(w2, ownHwnd);
        Assert.Equal(2, service.GetPinnedWindows().Count);

        // Simulate w1 closed externally
        platform.ValidWindows.Remove(w1);
        int pruned = service.PruneClosedWindows();
        Assert.Equal(1, pruned);
        Assert.False(service.IsPinned(w1));
        Assert.True(service.IsPinned(w2));

        // UnpinAll clears remaining live windows
        service.UnpinAll();
        Assert.Empty(service.GetPinnedWindows());
        Assert.False(platform.TopmostState[w2]);
    }

    [Fact]
    public void PlacementPlanner_PicksOptimalVisibleDirectionForEveryHostPosition()
    {
        var wa = new ScreenRect(0, 0, 1920, 1040);

        // 1. Horizontal strip near top -> pops BELOW
        var topStrip = new ScreenRect(600, 20, 1120, 66);
        var target = new ScreenRect(620, 30, 1320, 480); // 700x450
        var (l1, t1) = WindowPlacementPlanner.ComputeNonOverlappingPosition(topStrip, target, wa, gapPx: 10);
        Assert.Equal(76, t1);
        Assert.True(t1 + 450 <= wa.Bottom);

        // 2. Horizontal strip near bottom -> pops ABOVE (never off bottom!)
        var bottomStrip = new ScreenRect(600, 970, 1120, 1016);
        var (l2, t2) = WindowPlacementPlanner.ComputeNonOverlappingPosition(bottomStrip, target, wa, gapPx: 10);
        Assert.Equal(970 - 450 - 10, t2);
        Assert.True(t2 >= wa.Top);

        // 3. Tall Standard panel docked on RIGHT edge -> pops LEFT (never off bottom or right!)
        var rightPanel = new ScreenRect(1576, 200, 1920, 790);
        var (l3, t3) = WindowPlacementPlanner.ComputeNonOverlappingPosition(rightPanel, target, wa, gapPx: 10);
        Assert.Equal(1576 - 700 - 10, l3);
        Assert.True(l3 >= wa.Left && t3 >= wa.Top && t3 + 450 <= wa.Bottom);

        // 4. Vertical strip on LEFT edge -> pops RIGHT
        var leftStrip = new ScreenRect(0, 220, 100, 720);
        var (l4, t4) = WindowPlacementPlanner.ComputeNonOverlappingPosition(leftStrip, target, wa, gapPx: 10);
        Assert.Equal(110, l4);
        Assert.True(l4 + 700 <= wa.Right);
    }
}
