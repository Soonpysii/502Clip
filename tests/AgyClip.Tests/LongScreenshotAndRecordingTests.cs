using System.IO;
using System.Text;
using AgyClip.Native;
using AgyClip.Services;
using Xunit;

namespace AgyClip.Tests;

public sealed class LongScreenshotAndRecordingTests : IDisposable
{
    private readonly string _tempDir;

    public LongScreenshotAndRecordingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "502ClipStage3_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static byte[] CreateSyntheticDocument(int width, int height)
    {
        int stride = width * 4;
        var buf = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            bool textStripe = (y % 24) >= 6 && (y % 24) <= 15;
            for (int x = 0; x < width; x++)
            {
                int o = row + (x << 2);
                // Rich deterministic texture per row & column (mimics lines of text/UI cards)
                byte baseVal = textStripe && ((x + y * 3) % 11 < 5)
                    ? (byte)((30 + (y * 7 + x * 5) % 140))
                    : (byte)(240 - (y % 13));
                buf[o] = baseVal;
                buf[o + 1] = (byte)((baseVal + y) & 0xFF);
                buf[o + 2] = (byte)((baseVal + (x >> 1)) & 0xFF);
                buf[o + 3] = 255;
            }
        }
        return buf;
    }

    private static byte[] SliceViewport(byte[] doc, int width, int startY, int viewHeight)
    {
        int stride = width * 4;
        var frame = new byte[stride * viewHeight];
        Buffer.BlockCopy(doc, startY * stride, frame, 0, frame.Length);
        return frame;
    }

    [Fact]
    public void LongScreenshotStitcher_StitchesOverlappingFramesSeamlessly_AndSkipsDuplicates()
    {
        const int w = 240;
        const int viewH = 220;
        var doc = CreateSyntheticDocument(w, 600);

        var stitcher = new LongScreenshotStitcher(w, maxHeight: 5000);

        var r0 = stitcher.AppendFrame(SliceViewport(doc, w, 0, viewH), viewH);
        Assert.True(r0.Appended);
        Assert.Equal(220, r0.TotalHeight);

        // Identical frame must be skipped
        var rDup = stitcher.AppendFrame(SliceViewport(doc, w, 0, viewH), viewH);
        Assert.False(rDup.Appended);
        Assert.Equal(220, rDup.TotalHeight);

        // Scroll down by 90px
        var r1 = stitcher.AppendFrame(SliceViewport(doc, w, 90, viewH), viewH);
        Assert.True(r1.Appended);
        Assert.Equal(90, r1.AppendedRows);
        Assert.Equal(310, r1.TotalHeight);

        // Scroll down by another 115px (total startY = 205 -> bottom = 425)
        var r2 = stitcher.AppendFrame(SliceViewport(doc, w, 205, viewH), viewH);
        Assert.True(r2.Appended);
        Assert.Equal(115, r2.AppendedRows);
        Assert.Equal(425, r2.TotalHeight);

        var final = stitcher.BuildFinalBgra();
        Assert.Equal(w, final.Width);
        Assert.Equal(425, final.Height);

        // Verify stitched pixels match ground-truth document pixel-for-pixel!
        int sampleOffset = 350 * final.Stride + 80 * 4;
        Assert.Equal(doc[sampleOffset], final.BgraPixels[sampleOffset]);
        Assert.Equal(doc[sampleOffset + 1], final.BgraPixels[sampleOffset + 1]);
        Assert.Equal(doc[sampleOffset + 2], final.BgraPixels[sampleOffset + 2]);
    }

    [Fact]
    public void LongScreenshotStitcher_StripsStickyTopNavbarWithoutDuplicatingIt()
    {
        const int w = 260;
        const int viewH = 260;
        const int navbarH = 44;
        var doc = CreateSyntheticDocument(w, 700);
        var navbar = CreateSyntheticDocument(w, navbarH);

        byte[] ComposeWithStickyNavbar(int scrollY)
        {
            var frame = SliceViewport(doc, w, scrollY, viewH);
            // Stamp identical fixed sticky top navbar over top 44 rows of every frame (like modern websites)
            Buffer.BlockCopy(navbar, 0, frame, 0, navbarH * w * 4);
            return frame;
        }

        var stitcher = new LongScreenshotStitcher(w, maxHeight: 5000);
        Assert.True(stitcher.AppendFrame(ComposeWithStickyNavbar(0), viewH).Appended);
        var step1 = stitcher.AppendFrame(ComposeWithStickyNavbar(95), viewH);
        Assert.True(step1.Appended);
        Assert.Equal(95, step1.AppendedRows);
        Assert.True(stitcher.DetectedStickyTop >= navbarH);

        var step2 = stitcher.AppendFrame(ComposeWithStickyNavbar(200), viewH);
        Assert.True(step2.Appended);
        Assert.Equal(105, step2.AppendedRows);
        Assert.Equal(viewH + 95 + 105, stitcher.TotalHeight);
    }

    [Fact]
    public void LongScreenshotStitcher_StitchesCenterFeedWithStaticLeftAndRightSidebars()
    {
        // Simulates X.com / Discord / WeChat 3-column layout: fixed left & right sidebars, scrolling center column
        const int w = 480;
        const int viewH = 260;
        var doc = CreateSyntheticDocument(w, 700);
        var staticOverlay = CreateSyntheticDocument(w, viewH);

        byte[] ComposeWithStaticSidebars(int scrollY)
        {
            var frame = SliceViewport(doc, w, scrollY, viewH);
            int stride = w * 4;
            int leftW = 120 * 4;
            int rightStart = 360 * 4;
            int rightW = 120 * 4;
            for (int y = 0; y < viewH; y++)
            {
                Buffer.BlockCopy(staticOverlay, y * stride, frame, y * stride, leftW);
                Buffer.BlockCopy(staticOverlay, y * stride + rightStart, frame, y * stride + rightStart, rightW);
            }
            return frame;
        }

        var stitcher = new LongScreenshotStitcher(w, maxHeight: 5000);
        Assert.True(stitcher.AppendFrame(ComposeWithStaticSidebars(0), viewH).Appended);
        var step1 = stitcher.AppendFrame(ComposeWithStaticSidebars(88), viewH);
        Assert.True(step1.Appended);
        Assert.Equal(88, step1.AppendedRows);

        var step2 = stitcher.AppendFrame(ComposeWithStaticSidebars(180), viewH);
        Assert.True(step2.Appended);
        Assert.Equal(92, step2.AppendedRows);
        Assert.Equal(viewH + 88 + 92, stitcher.TotalHeight);
    }

    [Fact]
    public void LongScreenshotStitcher_EliminatesFloatingBottomOverlayPillsAndRepeatedLeftSidebar()
    {
        // Reproduces Paseo-style app: static left sidebar (0..120), sticky bottom composer (bottom 70px),
        // AND floating status pill + circular scroll-down button hovering at 75..140px above the bottom!
        const int w = 520;
        const int viewH = 560;
        var doc = CreateSyntheticDocument(w, 1300);

        byte[] ComposePaseoFrame(int scrollY)
        {
            var frame = SliceViewport(doc, w, scrollY, viewH);
            int stride = w * 4;

            // 1. Static left sidebar (x=0..120): pale gray background + bold orange marker band at y=220..240
            for (int y = 0; y < viewH; y++)
            {
                int row = y * stride;
                bool sidebarItemBand = y >= 220 && y < 240;
                for (int x = 0; x < 120; x++)
                {
                    int o = row + (x << 2);
                    if (sidebarItemBand && x >= 16 && x < 96)
                    {
                        frame[o] = 0; frame[o + 1] = 107; frame[o + 2] = 255; frame[o + 3] = 255; // distinct orange item
                    }
                    else
                    {
                        frame[o] = 247; frame[o + 1] = 247; frame[o + 2] = 248; frame[o + 3] = 255;
                    }
                }
            }

            // 2. Sticky bottom composer (bottom 70px, x=120..520)
            for (int y = viewH - 70; y < viewH; y++)
            {
                int row = y * stride;
                for (int x = 120; x < w; x++)
                {
                    int o = row + (x << 2);
                    frame[o] = 232; frame[o + 1] = 232; frame[o + 2] = 236; frame[o + 3] = 255;
                }
            }

            // 3. Floating red pill ("+7.9k -763" / chevron) hovering at y = viewH - 130 .. viewH - 105, x = 220..300
            for (int y = viewH - 130; y < viewH - 105; y++)
            {
                int row = y * stride;
                for (int x = 220; x < 300; x++)
                {
                    int o = row + (x << 2);
                    frame[o] = 20; frame[o + 1] = 20; frame[o + 2] = 245; frame[o + 3] = 255; // bright red pill
                }
            }

            return frame;
        }

        var stitcher = new LongScreenshotStitcher(w, maxHeight: 5000);
        Assert.True(stitcher.AppendFrame(ComposePaseoFrame(0), viewH).Appended);
        var s1 = stitcher.AppendFrame(ComposePaseoFrame(140), viewH);
        Assert.True(s1.Appended);
        Assert.Equal(140, s1.AppendedRows);

        var s2 = stitcher.AppendFrame(ComposePaseoFrame(285), viewH);
        Assert.True(s2.Appended);
        Assert.Equal(145, s2.AppendedRows);
        Assert.Equal(viewH + 140 + 145, stitcher.TotalHeight);

        var final = stitcher.BuildFinalBgra();

        // Check middle stitched region (y=360..final.Height-220):
        // 1) Floating red pill (B=20,G=20,R=245) must NEVER appear in the middle (only once at final tail!)
        int redPillHitsInMiddle = 0;
        for (int y = 360; y < final.Height - 200; y++)
        {
            int o = y * final.Stride + 250 * 4;
            if (final.BgraPixels[o] == 20 && final.BgraPixels[o + 1] == 20 && final.BgraPixels[o + 2] == 245)
                redPillHitsInMiddle++;
        }
        Assert.Equal(0, redPillHitsInMiddle);

        // 2) Static sidebar orange item (B=0,G=107,R=255) must NOT repeat in the spliced middle (y=380..final.Height-200)
        int repeatedSidebarHits = 0;
        for (int y = 380; y < final.Height - 200; y++)
        {
            int o = y * final.Stride + 50 * 4;
            if (final.BgraPixels[o] == 0 && final.BgraPixels[o + 1] == 107 && final.BgraPixels[o + 2] == 255)
                repeatedSidebarHits++;
        }
        Assert.Equal(0, repeatedSidebarHits);
    }

    [Fact]
    public void BuildDesktopFallbackTargets_SnapsFullMonitorWhenHoveringEmptyDesktop()
    {
        var virtualBounds = new System.Drawing.Rectangle(0, 0, 3840, 1080);
        var monitors = new[]
        {
            new System.Drawing.Rectangle(0, 0, 1920, 1080),
            new System.Drawing.Rectangle(1920, 0, 1920, 1080)
        };

        var targets = new List<Win32WindowElementDetector.SnapTarget>
        {
            new(new System.Drawing.Rectangle(100, 100, 400, 300), IsChildControl: false)
        };
        targets.AddRange(Win32WindowElementDetector.BuildDesktopFallbackTargets(virtualBounds, monitors));

        // Inside app window -> snaps to app window
        Assert.Equal(new System.Drawing.Rectangle(100, 100, 400, 300), Win32WindowElementDetector.FindBestTargetAt(targets, 250, 200));
        // Empty primary desktop -> snaps to full primary monitor
        Assert.Equal(new System.Drawing.Rectangle(0, 0, 1920, 1080), Win32WindowElementDetector.FindBestTargetAt(targets, 1600, 900));
        // Empty secondary desktop -> snaps to full secondary monitor
        Assert.Equal(new System.Drawing.Rectangle(1920, 0, 1920, 1080), Win32WindowElementDetector.FindBestTargetAt(targets, 2400, 500));
    }

    [Fact]
    public void BuildHierarchyStack_AlwaysIncludesFullMonitorFallbackAtOuterLevel()
    {
        var virtualBounds = new System.Drawing.Rectangle(0, 0, 1920, 1080);
        var monitors = new[] { new System.Drawing.Rectangle(0, 0, 1920, 1080) };
        var topWin = new Win32WindowElementDetector.TopWindowEntry(
            IntPtr.Zero,
            new System.Drawing.Rectangle(100, 80, 1200, 800),
            new System.Drawing.Rectangle(100, 80, 1200, 800),
            new[] { new System.Drawing.Rectangle(120, 120, 320, 600) });
        var uiaExtras = new[] { new System.Drawing.Rectangle(140, 150, 260, 90) };

        // Inside nested UIA control -> innermost UIA -> Win32 child -> TopWindow -> Full Screen
        var stack = Win32WindowElementDetector.BuildHierarchyStack(topWin, uiaExtras, monitors, virtualBounds, 200, 180);
        Assert.True(stack.Count >= 4);
        Assert.Equal(new System.Drawing.Rectangle(140, 150, 260, 90), stack[0]);
        Assert.Equal(new System.Drawing.Rectangle(0, 0, 1920, 1080), stack[stack.Count - 1]);

        // Even with NO top window (empty desktop), hierarchy still guarantees full-screen fallback
        var desktopOnly = Win32WindowElementDetector.BuildHierarchyStack(null, null, monitors, virtualBounds, 1850, 950);
        Assert.Single(desktopOnly);
        Assert.Equal(new System.Drawing.Rectangle(0, 0, 1920, 1080), desktopOnly[0]);
    }

    [Fact]
    public void LongScreenshotStitcher_RejectsDomJumpMismatchFrame_AndRecoversOnCleanScroll()
    {
        // Simulates lazy-load DOM jump (e.g., comments suddenly shifting lower half): stitcher MUST reject corrupt frame
        // instead of producing doubled icons or sliced text, then seamlessly continue when clean scroll arrives.
        const int w = 360;
        const int viewH = 320;
        var doc = CreateSyntheticDocument(w, 900);
        var stitcher = new LongScreenshotStitcher(w, maxHeight: 5000);

        Assert.True(stitcher.AppendFrame(SliceViewport(doc, w, 0, viewH), viewH).Appended);

        // Corrupt frame: top half scrolled by 60px, bottom half jumped by 180px (split DOM shift!)
        var corrupt = SliceViewport(doc, w, 60, viewH);
        var lowerShifted = SliceViewport(doc, w, 180, viewH);
        int halfBytes = (viewH / 2) * w * 4;
        Buffer.BlockCopy(lowerShifted, halfBytes, corrupt, halfBytes, corrupt.Length - halfBytes);

        var badResult = stitcher.AppendFrame(corrupt, viewH);
        Assert.False(badResult.Appended);
        Assert.Equal(LongStitchStatus.MismatchOrTooFast, badResult.Status);
        Assert.Equal(viewH, stitcher.TotalHeight);

        // Clean frame scrolled by 110px relative to anchor -> recovers seamlessly!
        var recovered = stitcher.AppendFrame(SliceViewport(doc, w, 110, viewH), viewH);
        Assert.True(recovered.Appended);
        Assert.Equal(110, recovered.AppendedRows);
        Assert.Equal(viewH + 110, stitcher.TotalHeight);
    }

    [Fact]
    public void LongScreenshotStitcher_CropToScrollingColumns_RemovesStaticLeftSidebar()
    {
        const int w = 480;
        const int viewH = 260;
        var doc = CreateSyntheticDocument(w, 700);
        var staticOverlay = CreateSyntheticDocument(w, viewH);

        byte[] ComposeWithLeftSidebar(int scrollY)
        {
            var frame = SliceViewport(doc, w, scrollY, viewH);
            int stride = w * 4;
            int leftW = 128 * 4;
            for (int y = 0; y < viewH; y++)
                Buffer.BlockCopy(staticOverlay, y * stride, frame, y * stride, leftW);
            return frame;
        }

        var stitcher = new LongScreenshotStitcher(w, maxHeight: 5000);
        Assert.True(stitcher.AppendFrame(ComposeWithLeftSidebar(0), viewH).Appended);
        Assert.True(stitcher.AppendFrame(ComposeWithLeftSidebar(92), viewH).Appended);
        Assert.True(stitcher.DetectedStaticLeftEnd >= 110);

        var cropped = stitcher.BuildFinalBgra(cropToScrollingColumns: true);
        Assert.True(cropped.Width < w - 90, $"Expected static left sidebar cropped, got width {cropped.Width}");
        Assert.Equal(viewH + 92, cropped.Height);
    }

    [Fact]
    public void RapidOcrProcessService_ParsesJsonPayloadWithPercentDigitsAndComplexHanzi()
    {
        const string sampleJson =
            "{\"code\":100,\"data\":[" +
            "{\"box\":[[10,20],[250,20],[250,44],[10,44]],\"score\":0.994,\"text\":\"\\u900f\\u660e\\u5ea6 5%-100% \\u56ca\\u62ec\\u5168\\u90e8\"}" +
            "]}";

        var lines = RapidOcrProcessService.ParseRapidOcrJsonToLines(sampleJson, offsetX: 0, offsetY: 0, upscale: 1.0, scaleX: 1.0, scaleY: 1.0);
        Assert.Single(lines);
        Assert.Equal("透明度 5%-100% 囊括全部", lines[0].Text);
        Assert.Contains(lines[0].Words, w => w.Text == "5%-100%");
        Assert.Contains(lines[0].Words, w => w.Text == "囊");

        // Verify word bounds are strictly monotonic left-to-right inside line rect
        for (int i = 1; i < lines[0].Words.Count; i++)
            Assert.True(lines[0].Words[i].Bounds.X >= lines[0].Words[i - 1].Bounds.X);
    }

    [Fact]
    public void ScreenRecordingCacheManager_PurgesPreviousRecordingOnNextStart()
    {
        var firstPath = ScreenRecordingCacheManager.PrepareFreshRecordingPath(_tempDir);
        File.WriteAllText(firstPath, "old-unsaved-video", Encoding.UTF8);
        var strayPath = Path.Combine(Path.GetDirectoryName(firstPath)!, "stale.tmp");
        File.WriteAllText(strayPath, "stale", Encoding.UTF8);
        Assert.True(File.Exists(firstPath));
        Assert.True(File.Exists(strayPath));

        // Preparing next recording must permanently delete previous temp files first
        var nextPath = ScreenRecordingCacheManager.PrepareFreshRecordingPath(_tempDir);
        Assert.Equal(firstPath, nextPath);
        Assert.False(File.Exists(firstPath));
        Assert.False(File.Exists(strayPath));
    }

    [Fact]
    public void MediaFoundationMp4Writer_EncodesValidH264Mp4WithZeroExternalDependencies()
    {
        var mp4Path = Path.Combine(_tempDir, "mf_smoke_test.mp4");
        const int w = 160;
        const int h = 120;
        var frame = new byte[w * h * 4];

        using (var writer = new MediaFoundationMp4Writer(mp4Path, w, h, fps: 24, enableAudio: false))
        {
            long dur = 10_000_000L / 24;
            for (int f = 0; f < 6; f++)
            {
                byte fill = (byte)(40 + f * 30);
                for (int i = 0; i < frame.Length; i += 4)
                {
                    frame[i] = fill;
                    frame[i + 1] = 107;
                    frame[i + 2] = 255;
                    frame[i + 3] = 255;
                }
                writer.WriteVideoFrame(frame, f * dur, dur);
            }
            writer.FinalizeFile();
        }

        Assert.True(File.Exists(mp4Path));
        var bytes = File.ReadAllBytes(mp4Path);
        Assert.True(bytes.Length > 512, $"Expected non-empty MP4, got {bytes.Length} bytes.");
        // ISO BMFF MP4 container starts with size (4 bytes) + "ftyp"
        Assert.Equal("ftyp", Encoding.ASCII.GetString(bytes, 4, 4));
    }
}
