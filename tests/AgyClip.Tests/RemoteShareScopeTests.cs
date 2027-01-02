using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using AgyClip.Models;
using AgyClip.Native.RemoteDesktop;
using AgyClip.Services;
using AgyClip.Services.RemoteDesktop;
using AgyClip.Storage;
using Xunit;

namespace AgyClip.Tests;

public sealed class RemoteShareScopeTests
{
    [Fact]
    public void ResolveCropRectOnDisplay_ClampsAlignsEvenAndSelectsBestMonitor()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, DeviceName = "MON1", Left = 0, Top = 0, Width = 1920, Height = 1080, IsPrimary = true },
            new() { Index = 1, DeviceName = "MON2", Left = -1920, Top = 0, Width = 1920, Height = 1080, IsPrimary = false }
        };

        // Mostly on secondary monitor at negative X, with odd width/height
        var desired = new Rectangle(-1200, 100, 321, 243);
        Assert.True(RemoteShareScopeHelper.ResolveCropRectOnDisplay(desired, displays, out int idx, out var rel, out var screen));
        Assert.Equal(1, idx);
        Assert.Equal(720, rel.Left);
        Assert.Equal(100, rel.Top);
        Assert.Equal(320, rel.Width);
        Assert.Equal(242, rel.Height);
        Assert.Equal(new Rectangle(-1200, 100, 320, 242), screen);

        // Smaller than 64x64 and extending past right/bottom edge of primary monitor
        var edge = new Rectangle(1905, 1065, 25, 25);
        Assert.True(RemoteShareScopeHelper.ResolveCropRectOnDisplay(edge, displays, out int idx2, out var rel2, out var screen2));
        Assert.Equal(0, idx2);
        Assert.Equal(64, rel2.Width);
        Assert.Equal(64, rel2.Height);
        Assert.Equal(1920 - 64, rel2.Left);
        Assert.Equal(1080 - 64, rel2.Top);
        Assert.Equal(new Rectangle(1856, 1016, 64, 64), screen2);
    }

    [Fact]
    public void CropTopDownBgra_CopiesExactSubRectangle()
    {
        const int srcW = 100;
        const int srcH = 80;
        int srcStride = srcW * 4;
        var src = new byte[srcStride * srcH];

        // Fill outer with red (BGRA: 0,0,255,255) and inner crop (20,10,40,30) with green (0,255,0,255)
        for (int y = 0; y < srcH; y++)
        {
            for (int x = 0; x < srcW; x++)
            {
                int off = y * srcStride + x * 4;
                bool inside = x >= 20 && x < 60 && y >= 10 && y < 40;
                src[off + 0] = 0;
                src[off + 1] = inside ? (byte)255 : (byte)0;
                src[off + 2] = inside ? (byte)0 : (byte)255;
                src[off + 3] = 255;
            }
        }

        var crop = new Rectangle(20, 10, 40, 30);
        int dstStride = crop.Width * 4;
        var dst = new byte[dstStride * crop.Height];
        RemoteShareScopeHelper.CropTopDownBgra(src, srcStride, srcW, srcH, crop, dst, dstStride);

        for (int i = 0; i < dst.Length; i += 4)
        {
            Assert.Equal(0, dst[i + 0]);
            Assert.Equal(255, dst[i + 1]);
            Assert.Equal(0, dst[i + 2]);
            Assert.Equal(255, dst[i + 3]);
        }
    }

    [Fact]
    public void ApplyDarkMaskRects_MasksOverlappingForeignRectsWithoutCorruptingOutside()
    {
        const int w = 80;
        const int h = 64;
        int stride = w * 4;
        var buf = new byte[stride * h];
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i + 0] = 200;
            buf[i + 1] = 150;
            buf[i + 2] = 100;
            buf[i + 3] = 255;
        }

        var masks = new List<Rectangle> { new(10, 8, 24, 16), new(70, 50, 40, 40) };
        RemoteShareScopeHelper.ApplyDarkMaskRects(buf, w, h, stride, masks);

        // Inside first mask
        int inOff = 12 * stride + 15 * 4;
        Assert.Equal(0x1A, buf[inOff + 0]);
        Assert.Equal(0x16, buf[inOff + 1]);
        Assert.Equal(0x14, buf[inOff + 2]);
        Assert.Equal(0xFF, buf[inOff + 3]);

        // Inside clipped edge mask
        int edgeOff = 60 * stride + 75 * 4;
        Assert.Equal(0x1A, buf[edgeOff + 0]);
        Assert.Equal(0x16, buf[edgeOff + 1]);
        Assert.Equal(0x14, buf[edgeOff + 2]);

        // Outside masks remains intact
        int outOff = 2 * stride + 2 * 4;
        Assert.Equal(200, buf[outOff + 0]);
        Assert.Equal(150, buf[outOff + 1]);
        Assert.Equal(100, buf[outOff + 2]);
    }

    [Fact]
    public void IsBlockedEscapeKey_BlocksSystemEscapesAndAllowsAppKeys()
    {
        Assert.True(RemoteShareScopeHelper.IsBlockedEscapeKey(0x5B, false, false, false)); // LWIN
        Assert.True(RemoteShareScopeHelper.IsBlockedEscapeKey(0x5C, false, false, false)); // RWIN
        Assert.True(RemoteShareScopeHelper.IsBlockedEscapeKey(0x09, false, false, true));  // Alt+Tab
        Assert.True(RemoteShareScopeHelper.IsBlockedEscapeKey(0x1B, false, false, true));  // Alt+Esc
        Assert.True(RemoteShareScopeHelper.IsBlockedEscapeKey(0x1B, true, false, false));  // Ctrl+Esc
        Assert.True(RemoteShareScopeHelper.IsBlockedEscapeKey(0x1B, true, true, false));   // Ctrl+Shift+Esc

        Assert.False(RemoteShareScopeHelper.IsBlockedEscapeKey(0x43, true, false, false));  // Ctrl+C
        Assert.False(RemoteShareScopeHelper.IsBlockedEscapeKey(0x56, true, false, false));  // Ctrl+V
        Assert.False(RemoteShareScopeHelper.IsBlockedEscapeKey(0x0D, false, false, false)); // Enter
        Assert.False(RemoteShareScopeHelper.IsBlockedEscapeKey(0x09, false, false, false)); // Tab
        Assert.False(RemoteShareScopeHelper.IsBlockedEscapeKey(0x1B, false, false, false)); // Esc
    }

    [Fact]
    public void RenderPlaceholderBgra_ProducesNonEmptyEvenDimensionsFrame()
    {
        var bytes = RemoteShareScopeHelper.RenderPlaceholderBgra(321, 181, "目标窗口已最小化", "请恢复后继续");
        Assert.Equal(320 * 180 * 4, bytes.Length);
        Assert.Contains(bytes, b => b != 0x1A && b != 0x16 && b != 0x14 && b != 0xFF);
    }

    [Fact]
    public async Task HostSession_LockedFixedRegion_CropsVideo_ClampsMouse_BlocksSwitchDisplayAndPrivacy_AndUnlocksLive()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, DeviceName = "MON1", Left = 0, Top = 0, Width = 800, Height = 600, IsPrimary = true },
            new() { Index = 1, DeviceName = "MON2", Left = 800, Top = 0, Width = 800, Height = 600, IsPrimary = false }
        };
        var injector = new RecordingInjector();
        var capturer = new QuadrantTestCapturer(800, 600);
        var lockedScope = RemoteShareScope.ForFixedRegion(100, 80, 320, 240);

        using var pair = await CreateLoopbackPairAsync(
            displays,
            injector,
            capturer,
            initialScope: lockedScope);

        // Pre-locked topology on connect
        Assert.True(pair.Client.Topology.IsShareScopeLocked);
        Assert.Equal(RemoteShareScopeMode.FixedRegion, pair.Client.Topology.ShareScopeMode);
        Assert.Single(pair.Client.Topology.Displays);
        Assert.Equal(320, pair.Client.Topology.Displays[0].Width);
        Assert.Equal(240, pair.Client.Topology.Displays[0].Height);

        // Decoded Frame-0 must be cropped 320x240 and match inner green quadrant (NOT outer red)
        Assert.True(await WaitUntilAsync(() => pair.Client.TryCopyLatestFrameTopDownBgra(out _, out int fw, out int fh) && fw == 320 && fh == 240, 4000));
        Assert.True(pair.Client.TryCopyLatestFrameTopDownBgra(out var frameBytes, out int w, out int h));
        Assert.Equal(320, w);
        Assert.Equal(240, h);
        int centerOff = (h / 2) * (w * 4) + (w / 2) * 4;
        Assert.True(frameBytes[centerOff + 1] > 200, $"Expected green inside crop, got B={frameBytes[centerOff]} G={frameBytes[centerOff + 1]} R={frameBytes[centerOff + 2]}");
        Assert.True(frameBytes[centerOff + 2] < 40);

        // SwitchDisplay must stay locked
        pair.Client.SwitchDisplay(1);
        await Task.Delay(180);
        Assert.True(pair.Client.Topology.IsShareScopeLocked);
        Assert.Single(pair.Client.Topology.Displays);
        Assert.Equal(320, pair.Client.Topology.Displays[0].Width);

        // PrivacyScreenControl(true) must be rejected with ScopeLocked
        var privacyAck = new TaskCompletionSource<RemotePrivacyScreenStatePayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.Client.PrivacyScreenStateChanged += (_, st) => privacyAck.TrySetResult(st);
        pair.Client.SetPrivacyScreen(true);
        Assert.Same(privacyAck.Task, await Task.WhenAny(privacyAck.Task, Task.Delay(2000)));
        var pState = await privacyAck.Task;
        Assert.False(pState.IsActive);
        Assert.Equal("ScopeLocked", pState.ReasonCode);

        // SpecialShortcut(WinD) and VK_LWIN must be dropped; normal 'A' passes
        pair.Client.SendSpecialShortcut(RemoteSpecialShortcut.WinD);
        pair.Client.SendKeyEvent(0x5B, 0x5B, RemoteKeyFlags.Extended);
        pair.Client.SendKeyEvent(0x41, 0x1E, RemoteKeyFlags.None);
        pair.Client.EnqueueMouseMove(32768, 32768, 1);

        Assert.True(await WaitUntilAsync(() => injector.KeyDowns.Contains((ushort)0x41) && injector.MouseMoveDisplays.Count > 0, 2500));
        Assert.Equal(0, injector.SpecialShortcutCount);
        Assert.DoesNotContain((ushort)0x5B, injector.KeyDowns);
        var lastMoveDisp = injector.LastMouseDisplay!;
        Assert.Equal(100, lastMoveDisp.Left);
        Assert.Equal(80, lastMoveDisp.Top);
        Assert.Equal(320, lastMoveDisp.Width);
        Assert.Equal(240, lastMoveDisp.Height);

        // Unlock live on a static/idle desktop -> topology exposes full monitors and video expands to 800x600 without waiting for a new capture
        pair.Host.SetShareScope(RemoteShareScope.FullScreen);
        Assert.True(await WaitUntilAsync(() => !pair.Client.Topology.IsShareScopeLocked && pair.Client.Topology.Displays.Count == 2, 3000));
        Assert.True(await WaitUntilAsync(() => pair.Client.TryCopyLatestFrameTopDownBgra(out _, out int fw, out int fh) && fw == 800 && fh == 600, 4000));
    }

    [Fact]
    public async Task HostSession_LockedWindow_EnforcesPidFirewall_AndMinimizedPlaceholder()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, DeviceName = "MON1", Left = 0, Top = 0, Width = 800, Height = 600, IsPrimary = true }
        };
        var injector = new RecordingInjector();
        var capturer = new QuadrantTestCapturer(800, 600);
        int windowState = 0; // 0 = Available, 1 = Minimized
        bool allowPoint = false;
        bool allowForeground = false;

        var scope = RemoteShareScope.ForLockedWindow(0x12345, 7777, "TargetApp", "Target", 100, 80, 320, 240);

        using var pair = await CreateLoopbackPairAsync(
            displays,
            injector,
            capturer,
            initialScope: scope,
            windowBoundsResolver: _ => Volatile.Read(ref windowState) == 0
                ? new RemoteWindowBoundsSnapshot(RemoteLockedWindowState.Available, new Rectangle(100, 80, 320, 240))
                : new RemoteWindowBoundsSnapshot(RemoteLockedWindowState.Minimized, Rectangle.Empty),
            foreignOcclusionResolver: (_, _, _) => new List<Rectangle> { new(0, 0, 80, 80) },
            isPointInAllowedProcess: (_, _, pid) => pid == 7777 && Volatile.Read(ref allowPoint),
            isForegroundAllowedProcess: pid => pid == 7777 && Volatile.Read(ref allowForeground));

        // Frame-0 cropped to 320x240 with top-left foreign occlusion painted dark (#14161A)
        Assert.True(await WaitUntilAsync(() => pair.Client.TryCopyLatestFrameTopDownBgra(out _, out int fw, out int fh) && fw == 320 && fh == 240, 4000));
        Assert.True(pair.Client.TryCopyLatestFrameTopDownBgra(out var maskedFrame, out int mw, out _));
        int maskedOff = 20 * (mw * 4) + 20 * 4;
        Assert.True(maskedFrame[maskedOff + 1] < 40 && maskedFrame[maskedOff + 2] < 40, "Foreign overlap rect must be masked dark.");

        // Blocked PID: MouseDown/Wheel/KeyDown dropped, MouseUp/KeyUp ALWAYS allowed so inputs never stick
        pair.Client.SendMouseButton(10000, 10000, RemoteMouseButtonKind.Left, isDown: true, 0);
        pair.Client.SendMouseWheel(10000, 10000, -120, 0, 0);
        pair.Client.SendMouseButton(10000, 10000, RemoteMouseButtonKind.Left, isDown: false, 0);
        pair.Client.SendKeyEvent(0x42, 0x30, RemoteKeyFlags.None);
        pair.Client.SendKeyEvent(0x42, 0x30, RemoteKeyFlags.KeyUp);

        Assert.True(await WaitUntilAsync(() => injector.MouseUps > 0 && injector.KeyUps.Contains((ushort)0x42), 2500));
        Assert.Equal(0, injector.MouseDowns);
        Assert.Equal(0, injector.MouseWheels);
        Assert.DoesNotContain((ushort)0x42, injector.KeyDowns);

        // Allowed PID: MouseDown & KeyDown now pass
        Volatile.Write(ref allowPoint, true);
        Volatile.Write(ref allowForeground, true);
        pair.Client.SendMouseButton(10000, 10000, RemoteMouseButtonKind.Left, isDown: true, 0);
        pair.Client.SendKeyEvent(0x43, 0x2E, RemoteKeyFlags.None);
        Assert.True(await WaitUntilAsync(() => injector.MouseDowns > 0 && injector.KeyDowns.Contains((ushort)0x43), 2500));

        // Transition locked window to Minimized -> Host streams dark placeholder (no green window leak!) and blocks new clicks/keys
        int prevDowns = injector.MouseDowns;
        int prevKeyCount = injector.KeyDowns.Count;
        Volatile.Write(ref windowState, 1);
        Assert.True(await WaitUntilAsync(() =>
        {
            if (!pair.Client.TryCopyLatestFrameTopDownBgra(out var ph, out int pw, out int pht) || pw != 320 || pht != 240)
                return false;
            // Top-right corner is bright green (0,255,0) when visible and dark (#14161A) when minimized placeholder is shown
            int rightCornerOff = 4 * (pw * 4) + (pw - 8) * 4;
            return ph[rightCornerOff + 1] < 45 && ph[rightCornerOff + 2] < 45;
        }, 4000));

        pair.Client.SendMouseButton(10000, 10000, RemoteMouseButtonKind.Left, isDown: true, 0);
        pair.Client.SendKeyEvent(0x44, 0x20, RemoteKeyFlags.None);
        await Task.Delay(200);
        Assert.Equal(prevDowns, injector.MouseDowns);
        Assert.Equal(prevKeyCount, injector.KeyDowns.Count);
    }

    [Fact]
    public async Task HostSession_LockedFixedRegion_BlocksProtectedHostUiClicksAndKeys_AndMasksSelfWindows()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, DeviceName = "MON1", Left = 0, Top = 0, Width = 800, Height = 600, IsPrimary = true }
        };
        var injector = new RecordingInjector();
        var capturer = new QuadrantTestCapturer(800, 600);
        bool protectedPoint = true;
        bool protectedForeground = true;

        using var pair = await CreateLoopbackPairAsync(
            displays,
            injector,
            capturer,
            initialScope: RemoteShareScope.ForFixedRegion(100, 80, 320, 240),
            isProtectedHostUiAtPoint: (_, _, _) => Volatile.Read(ref protectedPoint),
            isForegroundProtectedProcess: _ => Volatile.Read(ref protectedForeground),
            selfWindowOcclusionResolver: (_, _) => new List<Rectangle> { new(0, 0, 64, 64) });

        Assert.True(await WaitUntilAsync(() => pair.Client.TryCopyLatestFrameTopDownBgra(out _, out int fw, out int fh) && fw == 320 && fh == 240, 4000));
        Assert.True(pair.Client.TryCopyLatestFrameTopDownBgra(out var frame, out int w, out _));
        int selfMaskOff = 16 * (w * 4) + 16 * 4;
        Assert.True(frame[selfMaskOff + 1] < 40 && frame[selfMaskOff + 2] < 40, "Unexcluded self window inside FixedRegion must be masked dark.");

        // Blocked protected Host UI: MouseDown/Wheel/KeyDown dropped, MouseUp/KeyUp pass
        pair.Client.SendMouseButton(10000, 10000, RemoteMouseButtonKind.Left, isDown: true, 0);
        pair.Client.SendMouseWheel(10000, 10000, -120, 0, 0);
        pair.Client.SendMouseButton(10000, 10000, RemoteMouseButtonKind.Left, isDown: false, 0);
        pair.Client.SendKeyEvent(0x45, 0x12, RemoteKeyFlags.None);
        pair.Client.SendKeyEvent(0x45, 0x12, RemoteKeyFlags.KeyUp);
        Assert.True(await WaitUntilAsync(() => injector.MouseUps > 0 && injector.KeyUps.Contains((ushort)0x45), 2500));
        Assert.Equal(0, injector.MouseDowns);
        Assert.Equal(0, injector.MouseWheels);
        Assert.DoesNotContain((ushort)0x45, injector.KeyDowns);

        // Once not targeting protected Host UI, normal clicks & keys succeed
        Volatile.Write(ref protectedPoint, false);
        Volatile.Write(ref protectedForeground, false);
        pair.Client.SendMouseButton(10000, 10000, RemoteMouseButtonKind.Left, isDown: true, 0);
        pair.Client.SendKeyEvent(0x46, 0x21, RemoteKeyFlags.None);
        Assert.True(await WaitUntilAsync(() => injector.MouseDowns > 0 && injector.KeyDowns.Contains((ushort)0x46), 2500));
    }

    [Fact]
    public async Task HostSession_LockedWindow_HoldsStableFrameDuringActiveMoveSize_AndUpdatesAfterSettle()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, DeviceName = "MON1", Left = 0, Top = 0, Width = 800, Height = 600, IsPrimary = true }
        };
        var injector = new RecordingInjector();
        var capturer = new QuadrantTestCapturer(800, 600);
        int inMoveSize = 0;
        var winRect = new Rectangle(100, 80, 320, 240);
        var rectLock = new object();

        var scope = RemoteShareScope.ForLockedWindow(0x22222, 8888, "DragApp", "Drag", 100, 80, 320, 240);
        using var pair = await CreateLoopbackPairAsync(
            displays,
            injector,
            capturer,
            initialScope: scope,
            windowBoundsResolver: _ =>
            {
                lock (rectLock) return new RemoteWindowBoundsSnapshot(RemoteLockedWindowState.Available, winRect);
            },
            isWindowInMoveSize: _ => Volatile.Read(ref inMoveSize) != 0,
            isPointInAllowedProcess: (_, _, _) => true,
            isForegroundAllowedProcess: _ => true);

        Assert.True(await WaitUntilAsync(() => pair.Client.TryCopyLatestFrameTopDownBgra(out _, out int fw, out int fh) && fw == 320 && fh == 240, 4000));
        Assert.Equal(100, pair.Client.Topology.Displays[0].Left);

        // Start dragging window to a new location (260, 140)
        Volatile.Write(ref inMoveSize, 1);
        lock (rectLock) winRect = new Rectangle(260, 140, 320, 240);
        await Task.Delay(180);

        // During active drag, topology must remain pinned to old clean rect (zero offset jitter / edge leak)
        Assert.Equal(100, pair.Client.Topology.Displays[0].Left);
        Assert.Equal(80, pair.Client.Topology.Displays[0].Top);

        // Release drag -> after settle window (~110ms), topology & frame cleanly update to (260, 140)
        Volatile.Write(ref inMoveSize, 0);
        Assert.True(await WaitUntilAsync(() =>
            pair.Client.Topology.Displays[0].Left == 260 &&
            pair.Client.Topology.Displays[0].Top == 140, 2000));
    }

    [Fact]
    public void ApplyZOrderAllowedMask_ExpandedPopup_MasksGapsAndForeignOverlap_WhileKeepingPopupAboveForeignVisible()
    {
        const int w = 400;
        const int h = 300;
        int stride = w * 4;
        var crop = new Rectangle(100, 80, w, h);
        var buf = new byte[stride * h];
        // Fill entire union with bright green (0,255,0,255) so masked areas are unmistakable
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i + 0] = 0;
            buf[i + 1] = 255;
            buf[i + 2] = 0;
            buf[i + 3] = 255;
        }

        // Top-down Z-order:
        // 0: Allowed modal popup (220,120,180,180) relative to crop -> screen (320,200,180,180)
        // 1: Foreign window (180,40,200,180) relative to crop -> screen (280,120,200,180)
        // 2: Allowed main window (0,0,260,220) relative to crop -> screen (100,80,260,220)
        var zOrder = new List<RemoteZOrderWindowRect>
        {
            new(new Rectangle(crop.Left + 220, crop.Top + 120, 180, 180), IsAllowed: true),
            new(new Rectangle(crop.Left + 180, crop.Top + 40, 200, 180), IsAllowed: false),
            new(new Rectangle(crop.Left + 0, crop.Top + 0, 260, 220), IsAllowed: true)
        };

        byte[]? scratch = null;
        RemoteShareScopeHelper.ApplyZOrderAllowedMask(buf, w, h, stride, crop, zOrder, ref scratch);

        static bool IsDark(byte[] b, int s, int x, int y)
        {
            int o = y * s + x * 4;
            return b[o] == 0x1A && b[o + 1] == 0x16 && b[o + 2] == 0x14;
        }

        Assert.True(IsDark(buf, stride, 320, 20));   // Uncovered L-shaped desktop gap
        Assert.True(IsDark(buf, stride, 200, 80));   // Foreign window over main window
        Assert.False(IsDark(buf, stride, 240, 150)); // Popup above foreign window stays visible
        Assert.False(IsDark(buf, stride, 320, 250)); // Popup extending outside main stays visible
        Assert.False(IsDark(buf, stride, 40, 40));   // Uncovered main window stays visible
    }

    [Fact]
    public async Task HostSession_LockedWindow_PopupExtendingOutsideMain_ExpandsViewportImmediately_MasksGaps_AndShrinksOnClose()
    {
        var displays = new List<RemoteDisplayInfo>
        {
            new() { Index = 0, DeviceName = "MON1", Left = 0, Top = 0, Width = 800, Height = 600, IsPrimary = true }
        };
        var injector = new RecordingInjector();
        var capturer = new QuadrantTestCapturer(800, 600);
        int popupOpen = 0;

        var mainRect = new Rectangle(100, 80, 320, 240);
        var popupRect = new Rectangle(380, 260, 160, 120);
        var unionRect = Rectangle.Union(mainRect, popupRect); // (100, 80, 440, 300)

        var scope = RemoteShareScope.ForLockedWindow(0x33333, 9999, "PopupApp", "Main", 100, 80, 320, 240);
        using var pair = await CreateLoopbackPairAsync(
            displays,
            injector,
            capturer,
            initialScope: scope,
            lockedWindowVisualSetResolver: (_, _, _, _) =>
            {
                if (Volatile.Read(ref popupOpen) == 0)
                {
                    return new RemoteLockedWindowVisualSet(
                        RemoteLockedWindowState.Available,
                        mainRect,
                        mainRect,
                        false,
                        new List<RemoteZOrderWindowRect> { new(mainRect, IsAllowed: true) });
                }

                return new RemoteLockedWindowVisualSet(
                    RemoteLockedWindowState.Available,
                    mainRect,
                    unionRect,
                    true,
                    new List<RemoteZOrderWindowRect>
                    {
                        new(popupRect, IsAllowed: true),
                        new(mainRect, IsAllowed: true)
                    });
            });

        Assert.True(await WaitUntilAsync(() => pair.Client.TryCopyLatestFrameTopDownBgra(out _, out int fw, out int fh) && fw == 320 && fh == 240, 4000));

        // Open popup extending outside main window -> viewport & frame expand immediately!
        Volatile.Write(ref popupOpen, 1);
        Assert.True(await WaitUntilAsync(() =>
            pair.Client.Topology.Displays[0].Width == 440 &&
            pair.Client.Topology.Displays[0].Height == 300 &&
            pair.Client.TryCopyLatestFrameTopDownBgra(out _, out int fw, out int fh) && fw == 440 && fh == 300, 3000));

        Assert.True(pair.Client.TryCopyLatestFrameTopDownBgra(out var expFrame, out int ew, out _));
        // L-shaped empty gap at screen (460, 100) -> crop-rel (360, 20) MUST be masked dark #14161A (no outer red desktop leak!)
        int gapOff = 20 * (ew * 4) + 360 * 4;
        Assert.True(expFrame[gapOff + 1] < 40 && expFrame[gapOff + 2] < 40, $"Gap must be dark masked, got B={expFrame[gapOff]} G={expFrame[gapOff + 1]} R={expFrame[gapOff + 2]}");

        // Close popup -> viewport shrinks cleanly back to 320x240
        Volatile.Write(ref popupOpen, 0);
        Assert.True(await WaitUntilAsync(() =>
            pair.Client.Topology.Displays[0].Width == 320 &&
            pair.Client.Topology.Displays[0].Height == 240, 3000));
    }

    [Fact]
    public void ClassifyLockedWindowCandidate_AllowsCrossPidOwnedSystemDialog_LikeEdgeFileOpenDialog()
    {
        var result = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            isMain: false,
            pid: 22222,
            lockedPid: 11111,
            selfPid: 99999,
            isExcludedSibling: false,
            isProtectedShell: false,
            ownerLink: LockedWindowOwnerLink.OwnedByTarget,
            isSystemDialog: true,
            isDescendantOfLocked: false,
            mainModalBlocked: true,
            isAboveMainInZOrder: true,
            allowImeOverlay: false,
            isImeCandidate: false,
            rectWidth: 960,
            rectHeight: 540);

        Assert.True(result.IsAllowed);
        Assert.True(result.ExpandsUnion);
        Assert.True(result.IsCrossProcessDialog);
    }

    [Fact]
    public void ClassifyLockedWindowCandidate_EnforcesModalDescendantSystemDialogs_AndBlocksForeignSelfShellAndExcluded()
    {
        const uint lockedPid = 11111;
        const uint selfPid = 99999;

        // Unowned/self-owned system dialog above main while modal-blocked -> allowed
        var modalSystem = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, 30001, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.UnownedOrSelfOwned, isSystemDialog: true, isDescendantOfLocked: false,
            mainModalBlocked: true, isAboveMainInZOrder: true, allowImeOverlay: false, isImeCandidate: false, 640, 480);
        Assert.Equal((true, true, true), modalSystem);

        // Descendant child-process system dialog (e.g. Edge UtilWin #32770) even when !mainModalBlocked -> allowed
        var descendantSystem = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, 30002, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.UnownedOrSelfOwned, isSystemDialog: true, isDescendantOfLocked: true,
            mainModalBlocked: false, isAboveMainInZOrder: true, allowImeOverlay: false, isImeCandidate: false, 640, 480);
        Assert.Equal((true, true, true), descendantSystem);

        // Foreign-owned #32770 (e.g. Notepad's File Open dialog above modal-blocked Edge) -> rejected
        var foreignOwnedDialog = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, 30003, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.OwnedByForeign, isSystemDialog: true, isDescendantOfLocked: false,
            mainModalBlocked: true, isAboveMainInZOrder: true, allowImeOverlay: false, isImeCandidate: false, 640, 480);
        Assert.Equal((false, false, false), foreignOwnedDialog);

        // Excluded-sibling-owned popup -> rejected
        var excludedOwned = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, lockedPid, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.OwnedByExcludedSibling, isSystemDialog: false, isDescendantOfLocked: false,
            mainModalBlocked: true, isAboveMainInZOrder: true, allowImeOverlay: false, isImeCandidate: false, 400, 300);
        Assert.Equal((false, false, false), excludedOwned);

        // 502Clip selfPid window (even if owned by target) -> rejected
        var selfOwned = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, selfPid, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.OwnedByTarget, isSystemDialog: true, isDescendantOfLocked: true,
            mainModalBlocked: true, isAboveMainInZOrder: true, allowImeOverlay: false, isImeCandidate: false, 400, 300);
        Assert.Equal((false, false, false), selfOwned);

        // Protected shell (Shell_TrayWnd) -> rejected
        var shell = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, 4000, lockedPid, selfPid, false, isProtectedShell: true,
            LockedWindowOwnerLink.OwnedByTarget, isSystemDialog: true, isDescendantOfLocked: true,
            mainModalBlocked: true, isAboveMainInZOrder: true, allowImeOverlay: false, isImeCandidate: false, 1920, 40);
        Assert.Equal((false, false, false), shell);

        // Descendant non-system app (e.g. Notepad launched from locked terminal) -> rejected
        var descendantNonSystem = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, 30004, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.UnownedOrSelfOwned, isSystemDialog: false, isDescendantOfLocked: true,
            mainModalBlocked: true, isAboveMainInZOrder: true, allowImeOverlay: false, isImeCandidate: false, 640, 480);
        Assert.Equal((false, false, false), descendantNonSystem);

        // Unrelated foreign window (e.g. WeChat) -> rejected
        var foreignApp = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, 50000, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.UnownedOrSelfOwned, isSystemDialog: false, isDescendantOfLocked: false,
            mainModalBlocked: true, isAboveMainInZOrder: true, allowImeOverlay: false, isImeCandidate: false, 800, 600);
        Assert.Equal((false, false, false), foreignApp);

        // IME candidate overlay -> allowed without expanding union
        var ime = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, 60000, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.UnownedOrSelfOwned, isSystemDialog: false, isDescendantOfLocked: false,
            mainModalBlocked: false, isAboveMainInZOrder: true, allowImeOverlay: true, isImeCandidate: true, 200, 32);
        Assert.Equal((true, false, false), ime);
    }

    [Fact]
    public void IsImeCandidateWindowInfo_AndDescendantTransientPopup_HandleThirdPartyImesAndPopups()
    {
        Assert.True(RemoteShareScopeHelper.IsImeCandidateWindowInfo("wetype_renderer", null));
        Assert.True(RemoteShareScopeHelper.IsImeCandidateWindowInfo("wetype_server", ""));
        Assert.True(RemoteShareScopeHelper.IsImeCandidateWindowInfo("SogouCloud", null));
        Assert.True(RemoteShareScopeHelper.IsImeCandidateWindowInfo("TextInputHost", null));
        Assert.True(RemoteShareScopeHelper.IsImeCandidateWindowInfo("WeaselServer", null));
        Assert.True(RemoteShareScopeHelper.IsImeCandidateWindowInfo("iFlyIME", null));
        Assert.True(RemoteShareScopeHelper.IsImeCandidateWindowInfo("BaiduPinyin", null));
        Assert.True(RemoteShareScopeHelper.IsImeCandidateWindowInfo(null, "Sogou_Candidate_Window"));
        Assert.True(RemoteShareScopeHelper.IsImeCandidateWindowInfo(null, "Microsoft.IME.UIManager.CandidateWindow.Host"));

        Assert.False(RemoteShareScopeHelper.IsImeCandidateWindowInfo("msedge", "Chrome_WidgetWin_1"));
        Assert.False(RemoteShareScopeHelper.IsImeCandidateWindowInfo("explorer", "CabinetWClass"));
        Assert.False(RemoteShareScopeHelper.IsImeCandidateWindowInfo("notepad", "Notepad"));

        const uint lockedPid = 11111;
        const uint selfPid = 99999;

        // Descendant transient popup (e.g. embedded webview2 context menu / dropdown) above main -> allowed
        var descendantPopup = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, 30010, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.UnownedOrSelfOwned, isSystemDialog: false, isDescendantOfLocked: true,
            mainModalBlocked: false, isAboveMainInZOrder: true, allowImeOverlay: false, isImeCandidate: false,
            rectWidth: 220, rectHeight: 160, isTransientPopup: true);
        Assert.Equal((true, true, true), descendantPopup);

        // Descendant transient popup owned by foreign / excluded sibling, or below main -> rejected
        var foreignOwnedPopup = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, 30011, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.OwnedByForeign, isSystemDialog: false, isDescendantOfLocked: true,
            mainModalBlocked: false, isAboveMainInZOrder: true, allowImeOverlay: false, isImeCandidate: false,
            rectWidth: 220, rectHeight: 160, isTransientPopup: true);
        Assert.Equal((false, false, false), foreignOwnedPopup);

        var excludedOwnedPopup = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, 30012, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.OwnedByExcludedSibling, isSystemDialog: false, isDescendantOfLocked: true,
            mainModalBlocked: false, isAboveMainInZOrder: true, allowImeOverlay: false, isImeCandidate: false,
            rectWidth: 220, rectHeight: 160, isTransientPopup: true);
        Assert.Equal((false, false, false), excludedOwnedPopup);

        var behindMainPopup = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, 30013, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.UnownedOrSelfOwned, isSystemDialog: false, isDescendantOfLocked: true,
            mainModalBlocked: false, isAboveMainInZOrder: false, allowImeOverlay: false, isImeCandidate: false,
            rectWidth: 220, rectHeight: 160, isTransientPopup: true);
        Assert.Equal((false, false, false), behindMainPopup);

        // Even if an IME candidate window is owned by the locked window, it must NEVER expand unionRect (prevents viewport wobble)
        var ownedIme = RemoteShareScopeHelper.ClassifyLockedWindowCandidate(
            false, 30014, lockedPid, selfPid, false, false,
            LockedWindowOwnerLink.OwnedByTarget, isSystemDialog: false, isDescendantOfLocked: false,
            mainModalBlocked: false, isAboveMainInZOrder: true, allowImeOverlay: true, isImeCandidate: true,
            rectWidth: 320, rectHeight: 48, isTransientPopup: true);
        Assert.Equal((true, false, false), ownedIme);
    }

    [Fact]
    public async Task RemoteDesktopService_HostSessionEnded_AutoClearsLockedShareScope_AndRejectsSelfLock()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "AgyClipScopeSvcTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var hostRepo = new SqliteClipRepository(Path.Combine(tempDir, "host.db"));
            using var viewerRepo = new SqliteClipRepository(Path.Combine(tempDir, "viewer.db"));
            hostRepo.Initialize();
            viewerRepo.Initialize();

            var hostSettings = new AppSettingsStore(hostRepo);
            var viewerSettings = new AppSettingsStore(viewerRepo);
            hostSettings.Update(s =>
            {
                s.AirDropEnabled = true;
                s.AirDropDeviceName = "Host-PC";
                s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb;
            });
            viewerSettings.Update(s =>
            {
                s.AirDropEnabled = true;
                s.AirDropDeviceName = "Viewer-PC";
                s.RemoteDesktopQualityPreset = RemoteQualityPreset.CrispRgb;
            });

            var disp = new RemoteDisplayInfo { Index = 0, DeviceName = "MON1", Left = 0, Top = 0, Width = 800, Height = 600, IsPrimary = true };
            using var hostAirDrop = new AirDropService(hostSettings);
            using var viewerAirDrop = new AirDropService(viewerSettings);
            using var hostRemote = new RemoteDesktopService(
                hostSettings,
                hostAirDrop,
                injectorFactory: () => new RecordingInjector(),
                displayEnumerator: () => new List<RemoteDisplayInfo> { disp },
                capturerFactory: d => new QuadrantTestCapturer(d.Width, d.Height));
            using var viewerRemote = new RemoteDesktopService(viewerSettings, viewerAirDrop);

            // Reject locking 502Clip's own PID
            uint selfPid = (uint)Process.GetCurrentProcess().Id;
            hostRemote.SetHostShareScope(RemoteShareScope.ForLockedWindow(0x9999, selfPid, "502Clip", "502Clip", 0, 0, 320, 240));
            Assert.False(hostRemote.CurrentHostShareScope.IsLocked);

            // Pre-arm valid FixedRegion before viewer connects
            hostRemote.SetHostShareScope(RemoteShareScope.ForFixedRegion(100, 80, 320, 240));
            Assert.True(hostRemote.CurrentHostShareScope.IsLocked);
            Assert.False(hostRemote.LastScopeChangeWasAutoCleared);

            hostAirDrop.Activate();
            viewerAirDrop.Activate();
            hostRemote.IncomingAuthPromptRequired += (_, e) => e.Complete(RemoteAuthDecision.Grant(RemoteAccessPermission.Control));

            var hostPeer = new AirDropPeerNode
            {
                InstanceId = "host-inst",
                DeviceId = hostAirDrop.DeviceId,
                DeviceName = "Host-PC",
                BestIp = "127.0.0.1",
                TcpPort = hostAirDrop.ListeningPort
            };

            var res = await viewerRemote.ConnectToPeerAsync(hostPeer, RemoteAccessPermission.Control, CancellationToken.None);
            Assert.True(res.Success, res.ErrorCode + " " + res.ErrorMessage);
            Assert.True(res.Session!.Topology.IsShareScopeLocked);

            res.Session.Disconnect("TestDone");
            Assert.True(await WaitUntilAsync(() => !hostRemote.CurrentHostShareScope.IsLocked, 3000));
            Assert.True(hostRemote.LastScopeChangeWasAutoCleared);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private sealed class LoopbackPair : IDisposable
    {
        public RemoteDesktopHostSession Host { get; }
        public RemoteDesktopClientSession Client { get; }
        private readonly CancellationTokenSource _cts;
        private readonly Task _hostTask;

        public LoopbackPair(RemoteDesktopHostSession host, RemoteDesktopClientSession client, CancellationTokenSource cts, Task hostTask)
        {
            Host = host;
            Client = client;
            _cts = cts;
            _hostTask = hostTask;
        }

        public void Dispose()
        {
            try { Client.Dispose(); } catch { }
            try { Host.Stop("TestDone"); } catch { }
            try { _cts.Cancel(); } catch { }
            try { _hostTask.Wait(1500); } catch { }
            try { Host.Dispose(); } catch { }
            try { _cts.Dispose(); } catch { }
        }
    }

    private static async Task<LoopbackPair> CreateLoopbackPairAsync(
        List<RemoteDisplayInfo> displays,
        IRemoteInputInjector injector,
        IRemoteScreenCapturer capturer,
        RemoteShareScope initialScope,
        Func<IntPtr, RemoteWindowBoundsSnapshot>? windowBoundsResolver = null,
        Func<IntPtr, uint, Rectangle, List<Rectangle>>? foreignOcclusionResolver = null,
        Func<int, int, uint, bool>? isPointInAllowedProcess = null,
        Func<uint, bool>? isForegroundAllowedProcess = null,
        Func<IntPtr, bool>? isWindowInMoveSize = null,
        Func<int, int, uint, bool>? isProtectedHostUiAtPoint = null,
        Func<uint, bool>? isForegroundProtectedProcess = null,
        Func<uint, Rectangle, List<Rectangle>>? selfWindowOcclusionResolver = null,
        Func<IntPtr, uint, IReadOnlyCollection<long>?, IReadOnlyList<RemoteDisplayInfo>, RemoteLockedWindowVisualSet>? lockedWindowVisualSetResolver = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var ctrlClient = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        var mediaClient = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

        var acceptCtrlTask = listener.AcceptSocketAsync();
        await ctrlClient.ConnectAsync(IPAddress.Loopback, port);
        var ctrlHost = await acceptCtrlTask;
        ctrlHost.NoDelay = true;

        var acceptMediaTask = listener.AcceptSocketAsync();
        await mediaClient.ConnectAsync(IPAddress.Loopback, port);
        var mediaHost = await acceptMediaTask;
        mediaHost.NoDelay = true;
        listener.Stop();

        using var hostEcdh = new RemoteEcdhKeyPair();
        using var clientEcdh = new RemoteEcdhKeyPair();
        byte[] shared = hostEcdh.DeriveSharedSecret(clientEcdh.PublicKeyBase64);
        byte[] cNonce = RemoteEcdhKeyPair.CreateRandomNonce(16);
        byte[] sNonce = RemoteEcdhKeyPair.CreateRandomNonce(16);
        var ctrlKeys = RemoteSessionKeys.Derive(shared, cNonce, sNonce, "ctrl");
        var mediaKeys = RemoteSessionKeys.Derive(shared, cNonce, sNonce, "media");

        var hostCtrlChan = new RemoteCryptoChannel(new NetworkStream(ctrlHost, ownsSocket: false), ctrlKeys, isHost: true);
        var hostMediaChan = new RemoteCryptoChannel(new NetworkStream(mediaHost, ownsSocket: false), mediaKeys, isHost: true);
        var clientCtrlChan = new RemoteCryptoChannel(new NetworkStream(ctrlClient, ownsSocket: false), ctrlKeys, isHost: false);
        var clientMediaChan = new RemoteCryptoChannel(new NetworkStream(mediaClient, ownsSocket: false), mediaKeys, isHost: false);

        var host = new RemoteDesktopHostSession(
            "sess-1",
            "tok-1",
            "viewer-1",
            "ViewerPC",
            "127.0.0.1",
            RemoteAccessPermission.Control,
            RemoteQualityPreset.CrispRgb,
            0,
            ctrlHost,
            hostCtrlChan,
            mediaKeys,
            injector,
            displays,
            () => displays,
            _ => capturer,
            helperFrameCapturer: (_, _) => false,
            initialShareScope: initialScope,
            windowBoundsResolver: windowBoundsResolver,
            foreignOcclusionResolver: foreignOcclusionResolver,
            isPointInAllowedProcess: isPointInAllowedProcess,
            isForegroundAllowedProcess: isForegroundAllowedProcess,
            isWindowInMoveSize: isWindowInMoveSize,
            isProtectedHostUiAtPoint: isProtectedHostUiAtPoint ?? ((_, _, _) => false),
            isForegroundProtectedProcess: isForegroundProtectedProcess ?? (_ => false),
            selfWindowOcclusionResolver: selfWindowOcclusionResolver ?? ((_, _) => new List<Rectangle>()),
            lockedWindowVisualSetResolver: lockedWindowVisualSetResolver);

        host.AttachMediaChannel(mediaHost, hostMediaChan);

        var accept = new RemoteControlAcceptPayload
        {
            ProtocolVersion = 2,
            SessionId = "sess-1",
            MediaToken = "tok-1",
            HostDeviceId = "host-1",
            HostName = "HostPC",
            GrantedPermission = RemoteAccessPermission.Control,
            InitialCodec = RemoteVideoCodecKind.DirtyTilesRgb,
            Topology = host.BuildTopologyPayload()
        };

        var peer = new AirDropPeerNode
        {
            InstanceId = "host-inst",
            DeviceId = "host-1",
            DeviceName = "HostPC",
            BestIp = "127.0.0.1",
            TcpPort = port
        };

        var client = new RemoteDesktopClientSession("sess-1", peer, accept, ctrlClient, clientCtrlChan, mediaClient, clientMediaChan);
        var cts = new CancellationTokenSource();
        var hostTask = Task.Run(() => host.RunAsync(cts.Token));
        client.Start();
        return new LoopbackPair(host, client, cts, hostTask);
    }

    private sealed class QuadrantTestCapturer : IRemoteScreenCapturer
    {
        private int _dirty = 1;
        public int Width { get; }
        public int Height { get; }
        public int Stride => Width * 4;
        public bool IsHardwareAccelerated => false;
        public bool SupportsSeparateCursor => false;

        public QuadrantTestCapturer(int width, int height)
        {
            Width = width;
            Height = height;
        }

        public void TriggerRefresh() => Interlocked.Exchange(ref _dirty, 1);

        public CaptureFrameStatus TryCaptureFrame(int timeoutMs, byte[] destinationBgra, List<Rectangle> dirtyRectsOut, out RemoteCapturedCursor? cursorUpdate)
        {
            dirtyRectsOut.Clear();
            cursorUpdate = null;
            if (Interlocked.Exchange(ref _dirty, 0) == 0)
                return CaptureFrameStatus.NoChange;

            // Paint outer desktop bright red, and [100..420, 80..320] bright green.
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    int off = y * Stride + x * 4;
                    bool inner = x >= 100 && x < 420 && y >= 80 && y < 320;
                    destinationBgra[off + 0] = 0;
                    destinationBgra[off + 1] = inner ? (byte)255 : (byte)0;
                    destinationBgra[off + 2] = inner ? (byte)0 : (byte)255;
                    destinationBgra[off + 3] = 255;
                }
            }
            dirtyRectsOut.Add(new Rectangle(0, 0, Width, Height));
            return CaptureFrameStatus.Updated;
        }

        public void Dispose() { }
    }

    private sealed class RecordingInjector : IRemoteInputInjector
    {
        private readonly object _lock = new();
        public List<RemoteDisplayInfo> MouseMoveDisplays { get; } = new();
        public RemoteDisplayInfo? LastMouseDisplay { get { lock (_lock) return MouseMoveDisplays.LastOrDefault(); } }
        public List<ushort> KeyDowns { get; } = new();
        public List<ushort> KeyUps { get; } = new();
        public int MouseDowns;
        public int MouseUps;
        public int MouseWheels;
        public int SpecialShortcutCount;

        public void InjectMouseMove(RemoteDisplayInfo display, ushort normX, ushort normY)
        {
            lock (_lock) MouseMoveDisplays.Add(display);
        }

        public void InjectMouseButton(RemoteDisplayInfo display, ushort normX, ushort normY, RemoteMouseButtonKind button, bool isDown)
        {
            if (isDown) Interlocked.Increment(ref MouseDowns);
            else Interlocked.Increment(ref MouseUps);
        }

        public void InjectMouseWheel(RemoteDisplayInfo display, ushort normX, ushort normY, short deltaY, short deltaX) =>
            Interlocked.Increment(ref MouseWheels);

        public void InjectAbsolutePixelMove(int screenX, int screenY) { }
        public void InjectRelativeMouseMove(int dx, int dy) { }
        public bool TryGetCursorPosition(out int screenX, out int screenY) { screenX = 0; screenY = 0; return false; }
        public void InjectCurrentMouseButton(RemoteMouseButtonKind button, bool isDown) { }
        public void InjectCurrentMouseWheel(short deltaY, short deltaX) { }
        public void WakeCursorVisibility() { }

        public void InjectKey(ushort virtualKey, ushort scanCode, RemoteKeyFlags flags)
        {
            lock (_lock)
            {
                if ((flags & RemoteKeyFlags.KeyUp) != 0) KeyUps.Add(virtualKey);
                else KeyDowns.Add(virtualKey);
            }
        }

        public void InjectSpecialShortcut(RemoteSpecialShortcut shortcut) => Interlocked.Increment(ref SpecialShortcutCount);
        public void ReleaseAllInputs() { }
        public bool IsForegroundWindowElevated() => false;
        public bool IsCurrentProcessElevated() => false;
        public bool IsSecureDesktopActive() => false;
        public bool IsSystemElevationActive() => false;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return true;
            await Task.Delay(25);
        }
        return predicate();
    }
}
