using AgyClip.Models;
using AgyClip.Services;
using Xunit;

namespace AgyClip.Tests;

public sealed class OcrSpatialSelectionTests
{
    private static IReadOnlyList<BigBangToken> BuildSampleTokens()
    {
        var line0 = new OcrLineBox("Hello World", new OcrRect(20, 20, 120, 20),
        [
            new OcrWordBox("Hello", new OcrRect(20, 20, 50, 20)),
            new OcrWordBox("World", new OcrRect(80, 20, 60, 20))
        ]);
        var line1 = new OcrLineBox("502Clip 截图", new OcrRect(20, 52, 130, 20),
        [
            new OcrWordBox("502Clip", new OcrRect(20, 52, 70, 20)),
            new OcrWordBox("截", new OcrRect(96, 52, 18, 20)),
            new OcrWordBox("图", new OcrRect(116, 52, 18, 20))
        ]);
        return BigBangTokenizer.Tokenize([line0, line1], charMode: false);
    }

    [Fact]
    public void SelectTokensInMarquee_SelectsOnlyMeaningfullyOverlappingTokens()
    {
        var tokens = BuildSampleTokens();
        Assert.Equal(4, tokens.Count); // Hello, World, 502Clip, 截图

        // Box across second line only, barely grazing bottom 2px of line 0 (y=38..74)
        var hits = BigBangTokenizer.SelectTokensInMarquee(tokens, new OcrRect(15, 38, 140, 36));
        Assert.Equal(2, hits.Count);
        Assert.Contains(2, hits); // 502Clip
        Assert.Contains(3, hits); // 截图
        Assert.DoesNotContain(0, hits);
        Assert.DoesNotContain(1, hits);

        var selectedText = BigBangTokenizer.JoinSelectedTokens(hits.Select(i => tokens[i]).ToList());
        Assert.Equal("502Clip截图", selectedText);
    }

    [Fact]
    public void SelectTokensInMarquee_MultiLineSelectionJoinsInStrictReadingOrder()
    {
        var tokens = BuildSampleTokens();
        var hits = BigBangTokenizer.SelectTokensInMarquee(tokens, new OcrRect(75, 18, 80, 60));
        // Hits "World" on line 0 and "502Clip" (x=20..90 overlaps x=75..90 = 15px >= 14px) + "截图" on line 1
        Assert.Contains(1, hits);
        Assert.Contains(3, hits);

        var joined = BigBangTokenizer.JoinSelectedTokens(hits.Select(i => tokens[i]).ToList());
        Assert.Contains("World", joined);
        Assert.Contains("截图", joined);
        Assert.True(joined.IndexOf("World", StringComparison.Ordinal) < joined.IndexOf("截图", StringComparison.Ordinal));
    }

    [Fact]
    public void HitTestTokenIndex_FindsExactWordAndReturnsMinusOneOnEmptyArea()
    {
        var tokens = BuildSampleTokens();
        Assert.Equal(0, BigBangTokenizer.HitTestTokenIndex(tokens, 35, 30));
        Assert.Equal(1, BigBangTokenizer.HitTestTokenIndex(tokens, 100, 30));
        Assert.Equal(2, BigBangTokenizer.HitTestTokenIndex(tokens, 50, 60));
        Assert.Equal(-1, BigBangTokenizer.HitTestTokenIndex(tokens, 260, 260));
    }

    [Fact]
    public void FindNearestTokenIndex_SupportsContinuousIBeamFlowSelection()
    {
        var tokens = BuildSampleTokens();
        // Cursor near end of line 0 -> resolves to last token on line 0 ("World", index 1)
        Assert.Equal(1, BigBangTokenizer.FindNearestTokenIndex(tokens, 220, 30));
        // Cursor near start of line 1 -> resolves to first token on line 1 ("502Clip", index 2)
        Assert.Equal(2, BigBangTokenizer.FindNearestTokenIndex(tokens, 5, 62));
    }

    [Fact]
    public void SelectTokensForColumnAwareDrag_DoesNotLeakIntoAdjacentRightColumn()
    {
        // Two-column layout (like X.com / 2-column doc): Left col at x=20..120, Right col at x=300..420
        var leftLine0 = new OcrLineBox("LeftOne", new OcrRect(20, 20, 90, 20), [new OcrWordBox("LeftOne", new OcrRect(20, 20, 90, 20))]);
        var rightLine0 = new OcrLineBox("RightOne", new OcrRect(300, 20, 100, 20), [new OcrWordBox("RightOne", new OcrRect(300, 20, 100, 20))]);
        var leftLine1 = new OcrLineBox("LeftTwo", new OcrRect(20, 52, 90, 20), [new OcrWordBox("LeftTwo", new OcrRect(20, 52, 90, 20))]);
        var rightLine1 = new OcrLineBox("RightTwo", new OcrRect(300, 52, 100, 20), [new OcrWordBox("RightTwo", new OcrRect(300, 52, 100, 20))]);

        var tokens = BigBangTokenizer.Tokenize([leftLine0, rightLine0, leftLine1, rightLine1], charMode: false);
        Assert.Equal(4, tokens.Count);

        // Drag vertically down the LEFT column from LeftOne (index 0) to LeftTwo (x=80, y=60)
        var selected = BigBangTokenizer.SelectTokensForColumnAwareDrag(tokens, anchorIdx: 0, endX: 80, endY: 60);
        Assert.Contains(0, selected); // LeftOne
        Assert.Contains(2, selected); // LeftTwo
        Assert.DoesNotContain(1, selected); // RightOne must NOT be selected!
        Assert.DoesNotContain(3, selected); // RightTwo must NOT be selected!
    }

    [Fact]
    public void WindowsOcrService_BuildTilePlan_CoversLargeAndLongScreenshotsWithOverlap()
    {
        var single = AgyClip.Native.WindowsOcrService.BuildTilePlan(800, 600, maxTileSrc: 1000, overlapPx: 128);
        Assert.Single(single);
        Assert.Equal(new System.Drawing.Rectangle(0, 0, 800, 600), single[0]);

        var tiled = AgyClip.Native.WindowsOcrService.BuildTilePlan(1800, 2600, maxTileSrc: 1000, overlapPx: 128);
        Assert.True(tiled.Count >= 6);
        Assert.Equal(0, tiled.Min(t => t.Left));
        Assert.Equal(0, tiled.Min(t => t.Top));
        Assert.Equal(1800, tiled.Max(t => t.Right));
        Assert.Equal(2600, tiled.Max(t => t.Bottom));
    }

    [Fact]
    public void WindowsOcrService_OrderLinesColumnAware_ReadsSidebarThenMainPaneWithoutInterleaving()
    {
        var lines = new List<OcrLineBox>
        {
            new("Workspaces", new OcrRect(20, 120, 120, 20), [new OcrWordBox("Workspaces", new OcrRect(20, 120, 120, 20))]),
            new("Paragraph line 1", new OcrRect(320, 100, 260, 20), [new OcrWordBox("Paragraph", new OcrRect(320, 100, 260, 20))]),
            new("Paragraph line 2", new OcrRect(320, 130, 260, 20), [new OcrWordBox("Paragraph2", new OcrRect(320, 130, 260, 20))]),
            new("Sidebar item 2", new OcrRect(20, 155, 130, 20), [new OcrWordBox("Sidebar2", new OcrRect(20, 155, 130, 20))]),
            new("Paragraph line 3", new OcrRect(320, 160, 260, 20), [new OcrWordBox("Paragraph3", new OcrRect(320, 160, 260, 20))])
        };

        var ordered = AgyClip.Native.WindowsOcrService.OrderLinesColumnAware(lines);
        Assert.Equal(5, ordered.Count);
        // Entire left sidebar reads first, then entire right main paragraph without interleaving
        Assert.Equal("Workspaces", ordered[0].Text);
        Assert.Equal("Sidebar item 2", ordered[1].Text);
        Assert.Equal("Paragraph line 1", ordered[2].Text);
        Assert.Equal("Paragraph line 2", ordered[3].Text);
        Assert.Equal("Paragraph line 3", ordered[4].Text);
    }
}
