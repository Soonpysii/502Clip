using System.Drawing;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AgyClip.Services;

public enum LongStitchStatus
{
    Stationary = 0,
    Appended = 1,
    MismatchOrTooFast = 2,
    ReachedMaxHeight = 3
}

public readonly record struct LongStitchStepResult(
    bool Appended,
    int AppendedRows,
    int TotalHeight,
    bool ReachedMaxHeight,
    LongStitchStatus Status = LongStitchStatus.Stationary);

/// <summary>
/// Industry-standard vertical rolling screenshot stitcher (zero external DLL bloat, OpenCV-equivalent CV pipeline):
/// 1. 16x16 grid block motion mask (absdiff) that isolates arbitrary static regions (sticky headers/footers,
///    fixed sidebars, nested non-scrolling panes, floating buttons) anywhere in the viewport;
/// 2. Multi-patch 2D pyramid ZNCC (TM_CCOEFF_NORMED) on high-texture dynamic blocks + RANSAC consensus voting
///    (eliminates false matches on white margins, repeating news cards, and lazy-load DOM shifts);
/// 3. Minimum-error / minimum-gradient blank-gap seam finding (never slices through text or icons);
/// 4. Keyframe anchor preservation so fast-scroll / DOM-jump frames are rejected and seamlessly recovered on rollback.
/// </summary>
public sealed class LongScreenshotStitcher
{
    public const int DefaultMaxHeightPx = 20_000;
    private const int GridSize = 16;

    private readonly int _width;
    private readonly int _stride;
    private readonly int _maxHeight;
    private readonly List<byte[]> _chunks = new();

    private byte[]? _anchorFrame;
    private byte[]? _anchorLuma;
    private byte[]? _anchorHalfLuma;
    private int _anchorHeight;
    private int _halfW;
    private int _halfH;

    // 16x16 block static-mask accumulator across frames
    private int _gridCols;
    private int _gridRows;
    private int[]? _blockStaticStreak;
    private int[]? _blockMotionCount;

    private int _stickyTop;
    private int _stickyBottom;
    private int _trailingFooterRows;
    private int _detectedActiveX0;
    private int _detectedActiveX1;
    private bool _hasActiveXRange;
    private int _staticLeftEnd;
    private int _staticRightStart;

    public int Width => _width;
    public int Stride => _stride;
    public int TotalHeight { get; private set; }
    public int FrameCount { get; private set; }
    public bool ReachedMaxHeight => TotalHeight >= _maxHeight;
    public int DetectedStickyTop => _stickyTop;
    public int DetectedStickyBottom => _stickyBottom;
    public int DetectedStaticLeftEnd => _staticLeftEnd;
    public int DetectedStaticRightStart => _staticRightStart;

    public LongScreenshotStitcher(int width, int maxHeight = DefaultMaxHeightPx)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        _width = width;
        _stride = width * 4;
        _maxHeight = Math.Max(100, maxHeight);
        _detectedActiveX0 = 0;
        _detectedActiveX1 = width;
        _staticRightStart = width;
    }

    public LongStitchStepResult AppendFrame(byte[] bgraPixels, int frameHeight)
    {
        if (frameHeight <= 0 || bgraPixels.Length < frameHeight * _stride)
            return new LongStitchStepResult(false, 0, TotalHeight, ReachedMaxHeight, LongStitchStatus.Stationary);

        if (_anchorFrame is null)
        {
            InitializeFirstFrame(bgraPixels, frameHeight);
            return new LongStitchStepResult(true, Math.Min(frameHeight, _maxHeight), TotalHeight, ReachedMaxHeight, LongStitchStatus.Appended);
        }

        if (ReachedMaxHeight)
            return new LongStitchStepResult(false, 0, TotalHeight, true, LongStitchStatus.ReachedMaxHeight);

        if (frameHeight != _anchorHeight)
            return new LongStitchStepResult(false, 0, TotalHeight, ReachedMaxHeight, LongStitchStatus.MismatchOrTooFast);

        // Build luma & 2x pyramid for current frame
        var currLuma = BuildLuma(bgraPixels, _width, frameHeight, _stride);

        // Quick whole-frame stationary check
        if (ComputeGlobalLumaDiff(_anchorLuma!, currLuma, _width, frameHeight) < 0.55)
            return new LongStitchStepResult(false, 0, TotalHeight, ReachedMaxHeight, LongStitchStatus.Stationary);

        // 1. 16x16 grid motion analysis -> detect arbitrary static regions & active scroll ROI
        var frameStaticBlocks = AnalyzeGridMotion(
            _anchorLuma!, currLuma, frameHeight,
            out int activeX0, out int activeX1,
            out int staticLeftEnd, out int staticRightStart);

        // 2. Refine pixel-exact sticky top navbar & sticky bottom footer inside active scrolling columns.
        // Do NOT monotonically latch sticky heights forever (a transient white margin must never permanently shrink the viewport!).
        DetectStickyBands(_anchorFrame, bgraPixels, frameHeight, activeX0, activeX1, out int detTop, out int detBottom);
        int effTop = detTop;
        int effBottom = detBottom;
        if (effTop + effBottom > frameHeight / 2)
        {
            effTop = Math.Min(effTop, frameHeight / 4);
            effBottom = Math.Min(effBottom, frameHeight / 4);
        }

        int dynTop = effTop;
        int dynBottom = frameHeight - effBottom;
        int dynH = dynBottom - dynTop;
        if (dynH < 64)
            return new LongStitchStepResult(false, 0, TotalHeight, ReachedMaxHeight, LongStitchStatus.MismatchOrTooFast);

        var currHalfLuma = Downsample2x(currLuma, _width, frameHeight, _halfW, _halfH);

        // 3. Multi-patch 2D pyramid ZNCC (TM_CCOEFF_NORMED) + RANSAC consensus voting (strictly excluding static blocks)
        if (!TryFindVerifiedScrollDeltaZncc(
            _anchorFrame, bgraPixels,
            _anchorLuma!, currLuma,
            _anchorHalfLuma!, currHalfLuma,
            frameStaticBlocks,
            dynTop, dynBottom, activeX0, activeX1,
            out int bestDy))
        {
            // CRITICAL: Keep _anchorFrame untouched so a fast scroll or lazy-load glitch never poisons the stitch!
            return new LongStitchStepResult(false, 0, TotalHeight, ReachedMaxHeight, LongStitchStatus.MismatchOrTooFast);
        }

        // Match verified! Commit sticky bands & active scroll ROI metadata
        CommitBlockMotionStats(frameStaticBlocks);
        _stickyTop = effTop;
        _stickyBottom = effBottom;
        UpdateActiveScrollRange(activeX0, activeX1, staticLeftEnd, staticRightStart);

        // 4. Find optimal minimum-error / minimum-gradient blank-gap seam inside the overlap band
        int newTail = SelectOptimalSeamTail(
            _anchorFrame, bgraPixels, _anchorLuma!, currLuma,
            frameHeight, dynTop, dynBottom, activeX0, activeX1, bestDy);

        // 5. Exact seam-invariant splicing (zero pixel drift)
        int oldTail;
        if (_trailingFooterRows > 0 && TotalHeight > _trailingFooterRows)
        {
            oldTail = _trailingFooterRows;
            TrimTailRows(oldTail);
            _trailingFooterRows = 0;
        }
        else if (FrameCount == 1 && newTail > 0 && TotalHeight > newTail)
        {
            oldTail = newTail;
            TrimTailRows(oldTail);
        }
        else
        {
            oldTail = 0;
        }

        int prevCutY = frameHeight - oldTail;
        int newCutY = frameHeight - newTail;
        int currMatchedY = prevCutY - bestDy;

        int bridgeRows = 0;
        int currStartY = currMatchedY;
        if (currStartY < dynTop)
        {
            bridgeRows = dynTop - currStartY;
            currStartY = dynTop;
        }

        int currDynRows = Math.Max(0, newCutY - currStartY);
        int totalNewPermanent = bridgeRows + currDynRows;
        int remainingCapacity = _maxHeight - TotalHeight;
        if (remainingCapacity <= 0)
            return new LongStitchStepResult(false, 0, TotalHeight, true, LongStitchStatus.ReachedMaxHeight);

        int allowedPermanent = Math.Min(totalNewPermanent, remainingCapacity);
        if (allowedPermanent > 0)
        {
            var dynSlice = new byte[allowedPermanent * _stride];
            int writeRow = 0;

            if (bridgeRows > 0)
            {
                int copyBridge = Math.Min(bridgeRows, allowedPermanent);
                int bridgeSrc = Math.Max(0, Math.Min(frameHeight - copyBridge, prevCutY));
                Buffer.BlockCopy(_anchorFrame, bridgeSrc * _stride, dynSlice, 0, copyBridge * _stride);
                writeRow += copyBridge;
            }

            int copyCurr = allowedPermanent - writeRow;
            if (copyCurr > 0)
            {
                int srcRow = Math.Max(0, Math.Min(frameHeight - copyCurr, currStartY));
                Buffer.BlockCopy(bgraPixels, srcRow * _stride, dynSlice, writeRow * _stride, copyCurr * _stride);
            }

            // Clean static sidebars & internal floating static blocks so they never stamp down the middle
            CleanStaticSidebarColumns(dynSlice, allowedPermanent, bgraPixels, dynTop, dynBottom, _staticLeftEnd, _staticRightStart);

            _chunks.Add(dynSlice);
            TotalHeight += allowedPermanent;
        }

        if (newTail > 0 && TotalHeight < _maxHeight)
        {
            int tailRows = Math.Min(newTail, _maxHeight - TotalHeight);
            int tailSrcRow = Math.Max(0, frameHeight - tailRows);
            var tailSlice = new byte[tailRows * _stride];
            Buffer.BlockCopy(bgraPixels, tailSrcRow * _stride, tailSlice, 0, tailSlice.Length);
            _chunks.Add(tailSlice);
            TotalHeight += tailRows;
            _trailingFooterRows = tailRows;
        }

        FrameCount++;
        Buffer.BlockCopy(bgraPixels, 0, _anchorFrame, 0, _anchorFrame.Length);
        _anchorLuma = currLuma;
        _anchorHalfLuma = currHalfLuma;

        return new LongStitchStepResult(
            true,
            bestDy,
            TotalHeight,
            ReachedMaxHeight,
            ReachedMaxHeight ? LongStitchStatus.ReachedMaxHeight : LongStitchStatus.Appended);
    }

    public (byte[] BgraPixels, int Width, int Height, int Stride) BuildFinalBgra(bool cropToScrollingColumns = false)
    {
        if (TotalHeight <= 0)
            return (Array.Empty<byte>(), 0, 0, 0);

        int cropX0 = 0;
        int cropX1 = _width;
        if (cropToScrollingColumns && _hasActiveXRange)
        {
            int left = _staticLeftEnd >= 32 ? _staticLeftEnd : 0;
            int right = _staticRightStart <= _width - 32 ? _staticRightStart : _width;
            if (right - left >= Math.Max(120, _width / 4))
            {
                cropX0 = left;
                cropX1 = right;
            }
        }

        int outW = cropX1 - cropX0;
        int outStride = outW * 4;
        var result = new byte[TotalHeight * outStride];

        if (cropX0 == 0 && outW == _width)
        {
            int offset = 0;
            foreach (var chunk in _chunks)
            {
                Buffer.BlockCopy(chunk, 0, result, offset, chunk.Length);
                offset += chunk.Length;
            }
        }
        else
        {
            int dstRow = 0;
            int srcByteX = cropX0 * 4;
            foreach (var chunk in _chunks)
            {
                int rows = chunk.Length / _stride;
                for (int r = 0; r < rows; r++)
                {
                    Buffer.BlockCopy(chunk, r * _stride + srcByteX, result, dstRow * outStride, outStride);
                    dstRow++;
                }
            }
        }

        return (result, outW, TotalHeight, outStride);
    }

    public BitmapSource? BuildLivePreviewBitmap(int maxPreviewHeightPx = 900)
    {
        if (TotalHeight <= 0) return null;

        int showH = Math.Min(TotalHeight, maxPreviewHeightPx);
        int startRow = TotalHeight - showH;
        var tail = new byte[showH * _stride];

        int currentRow = 0;
        int dstOffset = 0;
        foreach (var chunk in _chunks)
        {
            int chunkRows = chunk.Length / _stride;
            int chunkEnd = currentRow + chunkRows;
            if (chunkEnd > startRow)
            {
                int localStart = Math.Max(0, startRow - currentRow);
                int copyRows = Math.Min(chunkRows - localStart, (tail.Length - dstOffset) / _stride);
                if (copyRows > 0)
                {
                    Buffer.BlockCopy(chunk, localStart * _stride, tail, dstOffset, copyRows * _stride);
                    dstOffset += copyRows * _stride;
                }
            }
            currentRow = chunkEnd;
            if (dstOffset >= tail.Length) break;
        }

        var bmp = BitmapSource.Create(_width, showH, 96, 96, PixelFormats.Bgr32, null, tail, _stride);
        bmp.Freeze();
        return bmp;
    }

    private void InitializeFirstFrame(byte[] bgraPixels, int frameHeight)
    {
        int copyH = Math.Min(frameHeight, _maxHeight);
        var copy = new byte[copyH * _stride];
        Buffer.BlockCopy(bgraPixels, 0, copy, 0, copy.Length);
        _chunks.Add(copy);
        TotalHeight = copyH;
        FrameCount = 1;

        _anchorFrame = new byte[frameHeight * _stride];
        Buffer.BlockCopy(bgraPixels, 0, _anchorFrame, 0, _anchorFrame.Length);
        _anchorHeight = frameHeight;
        _halfW = Math.Max(1, _width / 2);
        _halfH = Math.Max(1, frameHeight / 2);
        _anchorLuma = BuildLuma(bgraPixels, _width, frameHeight, _stride);
        _anchorHalfLuma = Downsample2x(_anchorLuma, _width, frameHeight, _halfW, _halfH);

        _gridCols = Math.Max(1, (_width + GridSize - 1) / GridSize);
        _gridRows = Math.Max(1, (frameHeight + GridSize - 1) / GridSize);
        _blockStaticStreak = new int[_gridCols * _gridRows];
        _blockMotionCount = new int[_gridCols * _gridRows];
    }

    /// <summary>
    /// Classifies every 16x16 grid cell into moving vs textured-static (like cv2.absdiff + mask)
    /// and identifies the widest contiguous actively-scrolling horizontal column band.
    /// </summary>
    private bool[] AnalyzeGridMotion(
        byte[] prevLuma,
        byte[] currLuma,
        int frameH,
        out int activeX0,
        out int activeX1,
        out int staticLeftEnd,
        out int staticRightStart)
    {
        staticLeftEnd = 0;
        staticRightStart = _width;

        var blockIsTexturedStatic = new bool[_gridCols * _gridRows];
        var colDiffSum = new double[_gridCols];
        var colActiveCount = new int[_gridCols];

        int innerRowStart = Math.Max(0, _gridRows / 7);
        int innerRowEnd = Math.Min(_gridRows, _gridRows - innerRowStart);

        for (int gr = 0; gr < _gridRows; gr++)
        {
            int y0 = gr * GridSize;
            int y1 = Math.Min(frameH, y0 + GridSize);
            bool inVerticalBody = gr >= innerRowStart && gr < innerRowEnd;

            for (int gc = 0; gc < _gridCols; gc++)
            {
                int x0 = gc * GridSize;
                int x1 = Math.Min(_width, x0 + GridSize);

                long diffSum = 0;
                long lumaSum = 0;
                long lumaSqSum = 0;
                int cnt = 0;

                for (int y = y0; y < y1; y += 2)
                {
                    int row = y * _width;
                    for (int x = x0; x < x1; x += 2)
                    {
                        int p = prevLuma[row + x];
                        int c = currLuma[row + x];
                        diffSum += Math.Abs(p - c);
                        lumaSum += p;
                        lumaSqSum += p * p;
                        cnt++;
                    }
                }

                if (cnt <= 0) continue;
                double avgDiff = (double)diffSum / cnt;
                double mean = (double)lumaSum / cnt;
                double variance = Math.Max(0, (double)lumaSqSum / cnt - mean * mean);

                int idx = gr * _gridCols + gc;
                // A textured block (variance >= 14) whose pixels didn't move at all (avgDiff < 1.3) is a static UI element
                // (sidebar item, floating pill, sticky navbar, fixed widget) — mask it out!
                bool texturedStatic = avgDiff < 1.3 && variance >= 14.0;
                if (texturedStatic || (_blockStaticStreak is not null && _blockStaticStreak[idx] >= 2 && avgDiff < 1.8))
                    blockIsTexturedStatic[idx] = true;

                if (inVerticalBody)
                {
                    colDiffSum[gc] += avgDiff;
                    if (avgDiff >= 1.6)
                        colActiveCount[gc]++;
                }
            }
        }

        // Determine active scrolling X range from per-column motion profile
        int bodyRows = Math.Max(1, innerRowEnd - innerRowStart);
        double maxColAvg = 0;
        var colAvg = new double[_gridCols];
        for (int gc = 0; gc < _gridCols; gc++)
        {
            colAvg[gc] = colDiffSum[gc] / bodyRows;
            if (colAvg[gc] > maxColAvg) maxColAvg = colAvg[gc];
        }

        int fallbackX0 = Math.Min(_width - 24, (int)(_width * 0.05));
        int fallbackX1 = Math.Max(fallbackX0 + 24, (int)(_width * 0.92));

        if (maxColAvg < 0.8)
        {
            activeX0 = fallbackX0;
            activeX1 = fallbackX1;
            return blockIsTexturedStatic;
        }

        double thresh = Math.Max(0.75, maxColAvg * 0.14);
        int bestStart = -1, bestLen = 0, curStart = -1;
        for (int gc = 0; gc < _gridCols; gc++)
        {
            bool moving = colAvg[gc] >= thresh || colActiveCount[gc] >= Math.Max(2, bodyRows / 5);
            if (moving)
            {
                if (curStart < 0) curStart = gc;
            }
            else if (curStart >= 0)
            {
                int len = gc - curStart;
                if (len > bestLen) { bestStart = curStart; bestLen = len; }
                curStart = -1;
            }
        }
        if (curStart >= 0 && _gridCols - curStart > bestLen)
        {
            bestStart = curStart;
            bestLen = _gridCols - curStart;
        }

        if (bestStart >= 0 && bestLen >= Math.Max(3, _gridCols / 8))
        {
            int runEnd = bestStart + bestLen;
            int yStartPx = frameH / 6;
            int yEndPx = frameH - yStartPx;
            int stepY = Math.Max(3, (yEndPx - yStartPx) / 36);

            if (bestStart >= 2)
            {
                bool allLeftStatic = true;
                for (int gc = 0; gc < bestStart; gc++)
                {
                    if (colAvg[gc] >= 0.45) { allLeftStatic = false; break; }
                }
                int candLeft = allLeftStatic
                    ? RefineStaticLeftBoundary(prevLuma, currLuma, yStartPx, yEndPx, stepY, bestStart * GridSize, Math.Min(_width, (bestStart + 1) * GridSize))
                    : 0;
                // Only treat as a fixed sidebar to erase if it ACTUALLY contains static UI text/items (NEVER erase blank white document space!)
                if (candLeft >= 48 && HasSignificantStaticContent(prevLuma, yStartPx, yEndPx, 4, candLeft - 4))
                    staticLeftEnd = candLeft;
            }

            if (_gridCols - runEnd >= 2)
            {
                bool allRightStatic = true;
                for (int gc = runEnd; gc < _gridCols; gc++)
                {
                    if (colAvg[gc] >= 0.45) { allRightStatic = false; break; }
                }
                int candRight = allRightStatic
                    ? RefineStaticRightBoundary(prevLuma, currLuma, yStartPx, yEndPx, stepY, Math.Max(0, (runEnd - 1) * GridSize), Math.Min(_width, runEnd * GridSize))
                    : _width;
                // Never paint over empty white right-side document margin (e.g., short AutoShop ladder rungs)!
                if (candRight <= _width - 48 && HasSignificantStaticContent(prevLuma, yStartPx, yEndPx, candRight + 4, _width - 4))
                    staticRightStart = candRight;
            }

            activeX0 = Math.Min(_width - 24, Math.Max(staticLeftEnd, bestStart * GridSize) + 4);
            activeX1 = Math.Max(activeX0 + 24, Math.Min(staticRightStart, runEnd * GridSize) - 4);
            return blockIsTexturedStatic;
        }

        activeX0 = fallbackX0;
        activeX1 = fallbackX1;
        return blockIsTexturedStatic;
    }

    private void CommitBlockMotionStats(bool[] frameStaticBlocks)
    {
        if (_blockStaticStreak is null || _blockMotionCount is null) return;
        for (int i = 0; i < frameStaticBlocks.Length; i++)
        {
            if (frameStaticBlocks[i])
                _blockStaticStreak[i] = Math.Min(10, _blockStaticStreak[i] + 1);
            else
            {
                _blockStaticStreak[i] = 0;
                _blockMotionCount[i]++;
            }
        }
    }

    private void UpdateActiveScrollRange(int activeX0, int activeX1, int staticLeftEnd, int staticRightStart)
    {
        if (!_hasActiveXRange)
        {
            _detectedActiveX0 = activeX0;
            _detectedActiveX1 = activeX1;
            _hasActiveXRange = true;
        }
        else
        {
            _detectedActiveX0 = Math.Min(_detectedActiveX0, activeX0);
            _detectedActiveX1 = Math.Max(_detectedActiveX1, activeX1);
        }

        // Only keep sidebar bounds that remain genuinely static & textured on the current frame
        _staticLeftEnd = staticLeftEnd >= 48 ? staticLeftEnd : 0;
        _staticRightStart = staticRightStart <= _width - 48 ? staticRightStart : _width;
    }

    /// <summary>
    /// Verifies that a stationary left/right band actually contains static UI items/text/icons
    /// (requiring horizontal edge transitions inside the band, NOT just uniform white document margin
    /// or full-width solid horizontal banner stripes like AutoShop rung headers).
    /// </summary>
    private bool HasSignificantStaticContent(byte[] luma, int yStart, int yEnd, int x0, int x1)
    {
        if (x1 - x0 < 28 || yEnd - yStart < 32)
            return false;

        int stepY = Math.Max(2, (yEnd - yStart) / 64);
        int stepX = Math.Max(2, (x1 - x0) / 36);
        int texturedRows = 0;
        int totalRows = 0;

        for (int y = yStart; y < yEnd; y += stepY)
        {
            int row = y * _width;
            int prev = luma[row + x0];
            int rowTransitions = 0;
            for (int x = x0 + stepX; x < x1; x += stepX)
            {
                int v = luma[row + x];
                if (Math.Abs(v - prev) >= 16)
                    rowTransitions++;
                prev = v;
            }
            if (rowTransitions >= 2)
                texturedRows++;
            totalRows++;
        }

        // At least 2 textured horizontal rows (e.g., sidebar items / icons / pills) inside the band
        return totalRows > 0 && texturedRows >= 2;
    }

    private readonly record struct TemplatePatch(int X, int Y, int W, int H, double Score);

    /// <summary>
    /// OpenCV-equivalent multi-patch 2D pyramid ZNCC (TM_CCOEFF_NORMED) + RANSAC consensus voting.
    /// Completely immune to blank white bands, repeating card layouts, and localized static overlays.
    /// </summary>
    private bool TryFindVerifiedScrollDeltaZncc(
        byte[] prevBgra,
        byte[] currBgra,
        byte[] prevLuma,
        byte[] currLuma,
        byte[] prevHalf,
        byte[] currHalf,
        bool[] staticBlocks,
        int dynTop,
        int dynBottom,
        int xStart,
        int xEnd,
        out int bestDy)
    {
        bestDy = 0;
        int dynH = dynBottom - dynTop;
        int minOverlap = Math.Max(40, Math.Min(110, dynH / 5));
        int maxDy = dynH - minOverlap;
        if (maxDy < 5) return false;

        // 1. Select up to 6 spatially-diverse, high-texture 2D template patches from currFrame (avoiding static blocks)
        var patches = SelectHighTexturePatches(currLuma, staticBlocks, dynTop, dynBottom, xStart, xEnd, maxDy);
        if (patches.Count == 0)
            return false;

        // 2. Each patch independently searches prevFrame via 2x pyramid coarse -> 1px fine ZNCC
        var votes = new List<(int Dy, double Zncc, double SecondPeak)>(patches.Count);
        foreach (var patch in patches)
        {
            // Since curr[patch.Y] matches prev[patch.Y + dy], valid dy is [4 .. min(maxDy, dynBottom - patch.H - patch.Y)]
            int patchMaxDy = Math.Min(maxDy, dynBottom - patch.H - patch.Y);
            if (patchMaxDy < 4) continue;

            if (SearchPatchZncc(prevLuma, currLuma, prevHalf, currHalf, patch, 4, patchMaxDy, out int pDy, out double pBest, out double pSecond))
            {
                if (pBest >= 0.86)
                    votes.Add((pDy, pBest, pSecond));
            }
        }

        if (votes.Count == 0)
            return false;

        // 3. RANSAC consensus voting: find dy cluster with highest weighted agreement (within +-1px tolerance)
        int consensusDy = 0;
        int bestInliers = 0;
        double bestVoteWeight = 0;
        double bestDistinctWeight = 0;

        for (int i = 0; i < votes.Count; i++)
        {
            int candDy = votes[i].Dy;
            int inliers = 0;
            double weight = 0;
            double dyWeightedSum = 0;

            for (int j = 0; j < votes.Count; j++)
            {
                if (Math.Abs(votes[j].Dy - candDy) <= 1)
                {
                    inliers++;
                    double w = votes[j].Zncc;
                    weight += w;
                    dyWeightedSum += votes[j].Dy * w;
                }
            }

            if (weight > bestVoteWeight)
            {
                if (consensusDy > 0 && Math.Abs(candDy - consensusDy) > 4 && bestVoteWeight > bestDistinctWeight)
                    bestDistinctWeight = bestVoteWeight;
                bestVoteWeight = weight;
                bestInliers = inliers;
                consensusDy = (int)Math.Round(dyWeightedSum / weight);
            }
            else if (Math.Abs(candDy - consensusDy) > 4 && weight > bestDistinctWeight)
            {
                bestDistinctWeight = weight;
            }
        }

        // Require strong consensus across patches (prevents lazy-load split frames or repeating card misalignment!)
        if (votes.Count >= 3)
        {
            if (bestInliers < 2 || bestInliers * 2 < votes.Count)
                return false;
            if (bestDistinctWeight > 0 && bestVoteWeight < bestDistinctWeight * 1.30)
                return false;
        }
        else if (votes.Count == 2)
        {
            if (bestInliers < 2)
                return false;
        }
        else
        {
            // Single patch case (e.g., sparse PLC ladder / table / document page):
            // demand crisp ZNCC & clear peak separation (verified again in full-overlap masked check below)
            if (votes[0].Zncc < 0.92 || (votes[0].SecondPeak > 0.88 && votes[0].Zncc - votes[0].SecondPeak < 0.03))
                return false;
        }

        // 4. Full-overlap 2D RGB + ZNCC refinement around consensusDy (+-2px) strictly masking out StaticBlocks
        int refineLo = Math.Max(4, consensusDy - 2);
        int refineHi = Math.Min(maxDy, consensusDy + 2);
        int winnerDy = consensusDy;
        double bestFullSad = double.MaxValue;
        double bestFullZncc = -1.0;

        for (int dy = refineLo; dy <= refineHi; dy++)
        {
            EvaluateFullOverlapMasked(
                prevBgra, currBgra, prevLuma, currLuma, staticBlocks,
                dynTop, dynH, dy, xStart, xEnd,
                out double rgbSad, out double zncc, out int activeSamples);

            if (activeSamples < 48) continue;

            if (zncc > bestFullZncc + 0.002 || (Math.Abs(zncc - bestFullZncc) <= 0.002 && rgbSad < bestFullSad))
            {
                bestFullZncc = zncc;
                bestFullSad = rgbSad;
                winnerDy = dy;
            }
        }

        // Strict quality gate: reject any frame that doesn't align cleanly in both RGB & structural ZNCC
        if (bestFullZncc < 0.90 || bestFullSad > 9.5)
            return false;

        bestDy = winnerDy;
        return true;
    }

    private List<TemplatePatch> SelectHighTexturePatches(
        byte[] currLuma,
        bool[] staticBlocks,
        int dynTop,
        int dynBottom,
        int xStart,
        int xEnd,
        int maxDy)
    {
        int dynW = xEnd - xStart;
        int dynH = dynBottom - dynTop;
        int patchH = Math.Max(24, Math.Min(36, dynH / 6));
        int patchW = Math.Max(48, Math.Min(160, dynW / 2));

        // Patches must sit in the upper part of currFrame so they overlap prevFrame across large scroll deltas
        int maxPatchTop = Math.Min(dynBottom - patchH - 8, dynTop + Math.Max(patchH, dynH - Math.Min(maxDy, dynH / 2)));
        int yRange = Math.Max(1, maxPatchTop - dynTop);
        int ySteps = Math.Min(10, Math.Max(4, yRange / Math.Max(16, patchH / 2)));
        int xSteps = dynW >= patchW * 2 ? 3 : (dynW >= (int)(patchW * 1.35) ? 2 : 1);

        var candidates = new List<TemplatePatch>(ySteps * xSteps);

        for (int yi = 0; yi < ySteps; yi++)
        {
            int py = dynTop + (ySteps > 1 ? (int)((long)yi * (maxPatchTop - dynTop) / (ySteps - 1)) : 0);
            if (py + patchH > dynBottom - 4) continue;

            for (int xi = 0; xi < xSteps; xi++)
            {
                int px = xSteps > 1
                    ? xStart + (int)((long)xi * (dynW - patchW) / (xSteps - 1))
                    : xStart + (dynW - patchW) / 2;
                if (px < xStart || px + patchW > xEnd) continue;

                // Skip any patch overlapping static UI blocks (floating buttons / fixed headers / sidebars)
                if (PatchOverlapsStaticMask(staticBlocks, px, py, patchW, patchH))
                    continue;

                double texScore = ComputePatchTextureScore(currLuma, px, py, patchW, patchH);
                // Strictly reject blank white / flat solid patches (variance floor)
                if (texScore >= 9.0)
                    candidates.Add(new TemplatePatch(px, py, patchW, patchH, texScore));
            }
        }

        // Sort highest texture first and pick up to 6 spatially well-separated patches
        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        var selected = new List<TemplatePatch>(6);
        foreach (var cand in candidates)
        {
            bool tooClose = false;
            foreach (var s in selected)
            {
                if (Math.Abs(cand.Y - s.Y) < patchH * 0.7 && Math.Abs(cand.X - s.X) < patchW * 0.6)
                {
                    tooClose = true;
                    break;
                }
            }
            if (!tooClose)
            {
                selected.Add(cand);
                if (selected.Count >= 6) break;
            }
        }

        // Sparse-page fallback (e.g., AutoShop PLC ladder diagrams / spreadsheets / sparse white code pages):
        // when local patches are scarce (<3), add full-width horizontal strips spanning line numbers + symbols
        if (selected.Count < 3 && dynW >= 64)
        {
            int stripH = Math.Max(24, Math.Min(34, dynH / 6));
            int stripSteps = Math.Min(8, Math.Max(3, yRange / Math.Max(18, stripH)));
            var stripCands = new List<TemplatePatch>(stripSteps);
            for (int yi = 0; yi < stripSteps; yi++)
            {
                int py = dynTop + (stripSteps > 1 ? (int)((long)yi * (maxPatchTop - dynTop) / (stripSteps - 1)) : 0);
                if (py + stripH > dynBottom - 4) continue;
                if (PatchOverlapsStaticMask(staticBlocks, xStart, py, dynW, stripH)) continue;

                double tex = ComputePatchTextureScore(currLuma, xStart, py, dynW, stripH, sparseMode: true);
                if (tex >= 4.0)
                    stripCands.Add(new TemplatePatch(xStart, py, dynW, stripH, tex));
            }
            stripCands.Sort((a, b) => b.Score.CompareTo(a.Score));
            foreach (var sc in stripCands)
            {
                bool closeY = selected.Any(s => Math.Abs(s.Y - sc.Y) < stripH * 0.7);
                if (!closeY)
                {
                    selected.Add(sc);
                    if (selected.Count >= 5) break;
                }
            }
        }

        return selected;
    }

    private bool PatchOverlapsStaticMask(bool[] staticBlocks, int px, int py, int pw, int ph)
    {
        int c0 = Math.Max(0, px / GridSize);
        int c1 = Math.Min(_gridCols - 1, (px + pw - 1) / GridSize);
        int r0 = Math.Max(0, py / GridSize);
        int r1 = Math.Min(_gridRows - 1, (py + ph - 1) / GridSize);

        int staticCnt = 0;
        int totalCnt = 0;
        for (int r = r0; r <= r1; r++)
        {
            int rowOff = r * _gridCols;
            for (int c = c0; c <= c1; c++)
            {
                totalCnt++;
                if (staticBlocks[rowOff + c]) staticCnt++;
            }
        }
        return totalCnt > 0 && staticCnt * 5 > totalCnt; // > 20% static blocks => skip patch
    }

    private double ComputePatchTextureScore(byte[] luma, int px, int py, int pw, int ph, bool sparseMode = false)
    {
        long sum = 0;
        long sqSum = 0;
        long gradSum = 0;
        int cnt = 0;

        for (int y = py; y < py + ph; y += 2)
        {
            int row = y * _width;
            int prev = luma[row + px];
            for (int x = px; x < px + pw; x += 2)
            {
                int v = luma[row + x];
                sum += v;
                sqSum += v * v;
                gradSum += Math.Abs(v - prev);
                prev = v;
                cnt++;
            }
        }

        if (cnt < 16) return 0;
        double mean = (double)sum / cnt;
        double stdDev = Math.Sqrt(Math.Max(0, (double)sqSum / cnt - mean * mean));
        double avgGrad = (double)gradSum / cnt;
        double minStd = sparseMode ? 4.0 : 8.5;
        double minGrad = sparseMode ? 0.9 : 2.0;
        // Require BOTH contrast (stdDev) and real high-frequency detail (avgGrad)
        return stdDev < minStd || avgGrad < minGrad ? 0 : stdDev + avgGrad * 1.5;
    }

    private bool SearchPatchZncc(
        byte[] prevLuma,
        byte[] currLuma,
        byte[] prevHalf,
        byte[] currHalf,
        TemplatePatch patch,
        int minDy,
        int maxDy,
        out int bestDy,
        out double bestZncc,
        out double secondPeakZncc)
    {
        bestDy = 0;
        bestZncc = -1.0;
        secondPeakZncc = -1.0;

        // Stage A: Coarse search on 2x downsampled pyramid
        int hx = patch.X >> 1;
        int hy = patch.Y >> 1;
        int hw = Math.Max(8, patch.W >> 1);
        int hh = Math.Max(6, patch.H >> 1);
        if (hx + hw > _halfW) hw = _halfW - hx;
        if (hy + hh > _halfH) hh = _halfH - hy;
        if (hw < 6 || hh < 4) return false;

        int minHDy = Math.Max(2, minDy >> 1);
        int maxHDy = Math.Min((maxDy + 1) >> 1, _halfH - hy - hh);
        if (maxHDy < minHDy) return false;

        // Precompute template stats on half-res
        if (!ComputeTemplateStats(currHalf, _halfW, hx, hy, hw, hh, stepX: 1, stepY: 1, out double hMean, out double hDenom))
            return false;

        var coarseScores = new double[maxHDy + 1];
        for (int i = 0; i < coarseScores.Length; i++) coarseScores[i] = -1.0;

        for (int hdy = minHDy; hdy <= maxHDy; hdy++)
        {
            coarseScores[hdy] = ComputeZnccAt(prevHalf, currHalf, _halfW, hx, hy, hw, hh, hdy, stepX: 1, stepY: 1, hMean, hDenom);
        }

        // Collect top 4 distinct local maxima in coarse pyramid
        var coarsePeaks = new List<(int HDy, double Score)>(8);
        for (int hdy = minHDy; hdy <= maxHDy; hdy++)
        {
            double s = coarseScores[hdy];
            if (s < 0.55) continue;
            if (hdy > minHDy && coarseScores[hdy - 1] > s) continue;
            if (hdy < maxHDy && coarseScores[hdy + 1] >= s) continue;
            coarsePeaks.Add((hdy, s));
        }

        if (coarsePeaks.Count == 0) return false;
        coarsePeaks.Sort((a, b) => b.Score.CompareTo(a.Score));

        // Stage B: Exact 1px refinement on full-resolution luma around top 4 coarse peaks
        int stepX = patch.W > 96 ? 2 : 1;
        int stepY = patch.H > 32 ? 2 : 1;
        if (!ComputeTemplateStats(currLuma, _width, patch.X, patch.Y, patch.W, patch.H, stepX, stepY, out double fMean, out double fDenom))
            return false;

        int verifyPeaks = Math.Min(4, coarsePeaks.Count);
        var checkedDys = new HashSet<int>();

        for (int p = 0; p < verifyPeaks; p++)
        {
            int centerDy = coarsePeaks[p].HDy * 2;
            int lo = Math.Max(minDy, centerDy - 3);
            int hi = Math.Min(maxDy, centerDy + 3);

            for (int dy = lo; dy <= hi; dy++)
            {
                if (!checkedDys.Add(dy)) continue;
                double z = ComputeZnccAt(prevLuma, currLuma, _width, patch.X, patch.Y, patch.W, patch.H, dy, stepX, stepY, fMean, fDenom);
                if (z > bestZncc)
                {
                    if (bestDy > 0 && Math.Abs(dy - bestDy) > 8 && bestZncc > secondPeakZncc)
                        secondPeakZncc = bestZncc;
                    bestZncc = z;
                    bestDy = dy;
                }
                else if (Math.Abs(dy - bestDy) > 8 && z > secondPeakZncc)
                {
                    secondPeakZncc = z;
                }
            }
        }

        return bestDy > 0 && bestZncc > 0;
    }

    private static bool ComputeTemplateStats(
        byte[] img, int imgW, int px, int py, int pw, int ph, int stepX, int stepY,
        out double mean, out double sumSqDev)
    {
        long sum = 0;
        long sqSum = 0;
        int cnt = 0;
        for (int y = py; y < py + ph; y += stepY)
        {
            int row = y * imgW;
            for (int x = px; x < px + pw; x += stepX)
            {
                int v = img[row + x];
                sum += v;
                sqSum += v * v;
                cnt++;
            }
        }
        if (cnt < 8)
        {
            mean = 0;
            sumSqDev = 0;
            return false;
        }
        mean = (double)sum / cnt;
        sumSqDev = sqSum - (double)sum * sum / cnt;
        return sumSqDev > 200.0; // non-flat variance floor
    }

    private static double ComputeZnccAt(
        byte[] prevImg, byte[] currImg, int imgW,
        int px, int py, int pw, int ph, int dy, int stepX, int stepY,
        double currMean, double currSumSqDev)
    {
        long sumP = 0;
        long sumPSq = 0;
        long sumPC = 0;
        int cnt = 0;

        for (int y = 0; y < ph; y += stepY)
        {
            int cRow = (py + y) * imgW;
            int pRow = (py + y + dy) * imgW;
            for (int x = px; x < px + pw; x += stepX)
            {
                int p = prevImg[pRow + x];
                int c = currImg[cRow + x];
                sumP += p;
                sumPSq += p * p;
                sumPC += p * c;
                cnt++;
            }
        }

        if (cnt < 8) return -1.0;
        double prevSumSqDev = sumPSq - (double)sumP * sumP / cnt;
        if (prevSumSqDev <= 200.0) return -1.0;

        double cov = sumPC - sumP * currMean;
        double denom = Math.Sqrt(prevSumSqDev * currSumSqDev);
        return denom > 1e-6 ? cov / denom : -1.0;
    }

    private void EvaluateFullOverlapMasked(
        byte[] prevBgra,
        byte[] currBgra,
        byte[] prevLuma,
        byte[] currLuma,
        bool[] staticBlocks,
        int dynTop,
        int dynH,
        int dy,
        int xStart,
        int xEnd,
        out double rgbSad,
        out double zncc,
        out int samples)
    {
        int overlap = dynH - dy;
        int rowStep = Math.Max(1, overlap / 64);
        int colStep = Math.Max(2, (xEnd - xStart) / 72);

        long rgbDiffSum = 0;
        long sumP = 0, sumC = 0, sumPSq = 0, sumCSq = 0, sumPC = 0;
        samples = 0;

        for (int r = 0; r < overlap; r += rowStep)
        {
            int cy = dynTop + r;
            int py = cy + dy;
            int cGridRow = (cy / GridSize) * _gridCols;
            int pGridRow = (py / GridSize) * _gridCols;

            int cRowBgra = cy * _stride;
            int pRowBgra = py * _stride;
            int cRowLuma = cy * _width;
            int pRowLuma = py * _width;

            for (int x = xStart; x < xEnd; x += colStep)
            {
                int gc = x / GridSize;
                // Exclude any pixel landing inside a static/floating UI element in either frame
                if (staticBlocks[cGridRow + gc] || staticBlocks[pGridRow + gc])
                    continue;

                int o = x << 2;
                rgbDiffSum += Math.Abs(prevBgra[pRowBgra + o] - currBgra[cRowBgra + o]) +
                              Math.Abs(prevBgra[pRowBgra + o + 1] - currBgra[cRowBgra + o + 1]) +
                              Math.Abs(prevBgra[pRowBgra + o + 2] - currBgra[cRowBgra + o + 2]);

                int p = prevLuma[pRowLuma + x];
                int c = currLuma[cRowLuma + x];
                sumP += p;
                sumC += c;
                sumPSq += p * p;
                sumCSq += c * c;
                sumPC += p * c;
                samples++;
            }
        }

        if (samples < 32)
        {
            rgbSad = double.MaxValue;
            zncc = -1.0;
            return;
        }

        rgbSad = (double)rgbDiffSum / (samples * 3);
        double varP = sumPSq - (double)sumP * sumP / samples;
        double varC = sumCSq - (double)sumC * sumC / samples;
        if (varP <= 100.0 || varC <= 100.0)
        {
            // Flat overlapping area: rely on tight RGB match
            zncc = rgbSad <= 2.5 ? 0.96 : 0.0;
            return;
        }

        double cov = sumPC - (double)sumP * sumC / samples;
        zncc = cov / Math.Sqrt(varP * varC);
    }

    /// <summary>
    /// Finds the cleanest horizontal cut seam inside the overlapping safe zone:
    /// prefers rows where both frames match pixel-identically AND row edge energy is lowest
    /// (blank spacing between text lines / cards) so text and icons are NEVER sliced in half.
    /// </summary>
    private int SelectOptimalSeamTail(
        byte[] prevBgra,
        byte[] currBgra,
        byte[] prevLuma,
        byte[] currLuma,
        int frameH,
        int dynTop,
        int dynBottom,
        int xStart,
        int xEnd,
        int bestDy)
    {
        int dynH = dynBottom - dynTop;
        int defaultMargin = Math.Min(210, Math.Max(20, dynH / 3));
        int maxAllowedTail = Math.Max(_stickyBottom, frameH - dynTop - 40);

        // Candidate seam band in currFrame coordinates: well above sticky bottom & floating pills, inside verified overlap
        int overlapBottomCurr = dynBottom - bestDy;
        int preferredCurrY = dynBottom - defaultMargin;
        int searchLo = Math.Max(dynTop + 16, Math.Min(preferredCurrY - 48, overlapBottomCurr - 16));
        int searchHi = Math.Min(dynBottom - 20, Math.Min(overlapBottomCurr - 4, preferredCurrY + 48));

        if (searchHi <= searchLo + 4)
        {
            int fallbackTail = _stickyBottom + defaultMargin;
            return Math.Min(fallbackTail, maxAllowedTail);
        }

        int stepX = Math.Max(2, (xEnd - xStart) / 96);
        int bestSeamCurrY = Math.Max(searchLo, Math.Min(searchHi, preferredCurrY));
        double bestCost = double.MaxValue;

        for (int cy = searchLo; cy <= searchHi; cy++)
        {
            int py = cy + bestDy;
            if (py < 0 || py >= frameH) continue;

            int cRow = cy * _width;
            int pRow = py * _width;
            int cBgra = cy * _stride;
            int pBgra = py * _stride;

            long frameDiff = 0;
            long rowEdge = 0;
            int cnt = 0;
            int prevL = -1;

            for (int x = xStart; x < xEnd; x += stepX)
            {
                int o = x << 2;
                frameDiff += Math.Abs(prevBgra[pBgra + o] - currBgra[cBgra + o]) +
                             Math.Abs(prevBgra[pBgra + o + 1] - currBgra[cBgra + o + 1]) +
                             Math.Abs(prevBgra[pBgra + o + 2] - currBgra[cBgra + o + 2]);

                int l = currLuma[cRow + x];
                if (prevL >= 0) rowEdge += Math.Abs(l - prevL);
                prevL = l;
                cnt++;
            }

            if (cnt <= 1) continue;
            double avgDiff = (double)frameDiff / (cnt * 3);
            double avgEdge = (double)rowEdge / (cnt - 1);

            // Also penalize cutting immediately adjacent to high-contrast glyph strokes (1px above/below)
            double verticalStroke = 0;
            if (cy > 0 && cy + 1 < frameH)
            {
                long vSum = 0;
                int upRow = (cy - 1) * _width;
                int dnRow = (cy + 1) * _width;
                for (int x = xStart; x < xEnd; x += stepX * 2)
                    vSum += Math.Abs(currLuma[upRow + x] - currLuma[dnRow + x]);
                verticalStroke = (double)vSum / Math.Max(1, cnt / 2);
            }

            // Small bias toward keeping seam high enough to discard bottom floating bars (Paseo pills / chevrons)
            double posBias = Math.Abs(cy - preferredCurrY) * 0.012;
            double cost = avgDiff * 3.0 + avgEdge * 1.8 + verticalStroke * 0.9 + posBias;

            if (cost < bestCost)
            {
                bestCost = cost;
                bestSeamCurrY = cy;
            }
        }

        int tail = frameH - bestSeamCurrY;
        return Math.Max(_stickyBottom, Math.Min(tail, maxAllowedTail));
    }

    private int RefineStaticLeftBoundary(byte[] prevLuma, byte[] currLuma, int yStart, int yEnd, int stepY, int searchStartX, int searchEndX)
    {
        for (int x = Math.Max(0, searchStartX - 8); x < Math.Min(_width, searchEndX); x += 2)
        {
            long diff = 0;
            int cnt = 0;
            for (int y = yStart; y < yEnd; y += stepY)
            {
                int idx = y * _width + x;
                diff += Math.Abs(prevLuma[idx] - currLuma[idx]);
                cnt++;
            }
            if (cnt > 0 && (double)diff / cnt >= 0.9)
                return Math.Max(0, x - 1);
        }
        return searchStartX;
    }

    private int RefineStaticRightBoundary(byte[] prevLuma, byte[] currLuma, int yStart, int yEnd, int stepY, int searchStartX, int searchEndX)
    {
        for (int x = Math.Min(_width - 1, searchEndX + 8); x >= Math.Max(0, searchStartX); x -= 2)
        {
            long diff = 0;
            int cnt = 0;
            for (int y = yStart; y < yEnd; y += stepY)
            {
                int idx = y * _width + x;
                diff += Math.Abs(prevLuma[idx] - currLuma[idx]);
                cnt++;
            }
            if (cnt > 0 && (double)diff / cnt >= 0.9)
                return Math.Min(_width, x + 2);
        }
        return searchEndX;
    }

    private void CleanStaticSidebarColumns(
        byte[] dynSlice,
        int sliceRows,
        byte[] framePixels,
        int dynTop,
        int dynBottom,
        int staticLeftEnd,
        int staticRightStart)
    {
        if (sliceRows <= 0) return;

        if (staticLeftEnd >= 48 && staticLeftEnd < _width / 2)
        {
            int bgRow = FindCleanestBackgroundRow(framePixels, dynTop, dynBottom, 4, staticLeftEnd - 4);
            int byteLen = staticLeftEnd * 4;
            int srcOff = bgRow * _stride;
            for (int r = 0; r < sliceRows; r++)
                Buffer.BlockCopy(framePixels, srcOff, dynSlice, r * _stride, byteLen);
        }

        if (staticRightStart <= _width - 48 && staticRightStart > _width / 2)
        {
            int bgRow = FindCleanestBackgroundRow(framePixels, dynTop, dynBottom, staticRightStart + 4, _width - 4);
            int byteStart = staticRightStart * 4;
            int byteLen = (_width - staticRightStart) * 4;
            int srcOff = bgRow * _stride + byteStart;
            for (int r = 0; r < sliceRows; r++)
                Buffer.BlockCopy(framePixels, srcOff, dynSlice, r * _stride + byteStart, byteLen);
        }
    }

    private int FindCleanestBackgroundRow(byte[] pixels, int yStart, int yEnd, int x0, int x1)
    {
        int bestY = Math.Max(0, (yStart + yEnd) / 2);
        double bestEnergy = double.MaxValue;
        int stepX = Math.Max(2, (x1 - x0) / 32);

        for (int y = Math.Max(0, yStart); y < yEnd; y += 2)
        {
            int rowOff = y * _stride;
            long edge = 0;
            int cnt = 0;
            int prevLuma = -1;
            for (int x = x0; x < x1; x += stepX)
            {
                int o = rowOff + (x << 2);
                int luma = (pixels[o + 2] * 77 + pixels[o + 1] * 150 + pixels[o] * 29) >> 8;
                if (prevLuma >= 0) edge += Math.Abs(luma - prevLuma);
                prevLuma = luma;
                cnt++;
            }
            double avg = cnt > 1 ? (double)edge / (cnt - 1) : double.MaxValue;
            if (avg < bestEnergy)
            {
                bestEnergy = avg;
                bestY = y;
                if (avg < 0.15) break;
            }
        }

        return bestY;
    }

    private void DetectStickyBands(
        byte[] prev,
        byte[] curr,
        int frameH,
        int xStart,
        int xEnd,
        out int stickyTop,
        out int stickyBottom)
    {
        stickyTop = 0;
        stickyBottom = 0;

        int maxTop = Math.Min(frameH / 3, 260);
        int texturedStaticTop = 0;
        int staticRun = 0;
        for (int y = 0; y < maxTop; y++)
        {
            double diff = ComputeSingleRowDiff(prev, curr, y, xStart, xEnd, out double edgeEnergy);
            if (diff <= 1.2)
            {
                staticRun++;
                if (edgeEnergy >= 2.2)
                    texturedStaticTop = y + 1;
            }
            else break;
        }
        if (texturedStaticTop >= 12 && staticRun >= texturedStaticTop)
            stickyTop = Math.Min(maxTop, Math.Max(texturedStaticTop, staticRun >= 24 ? staticRun : texturedStaticTop) + 4);
        else if (staticRun >= 28 && HasFlatChromeBoundary(curr, staticRun, isTopBand: true, frameH, xStart, xEnd))
            stickyTop = Math.Min(maxTop, staticRun + 2);

        int maxBottom = Math.Min(frameH / 3, 280);
        int texturedStaticBottom = 0;
        int bottomStaticRun = 0;
        for (int offset = 0; offset < maxBottom; offset++)
        {
            int y = frameH - 1 - offset;
            double diff = ComputeSingleRowDiff(prev, curr, y, xStart, xEnd, out double edgeEnergy);
            if (diff <= 1.2)
            {
                bottomStaticRun++;
                if (edgeEnergy >= 2.2)
                    texturedStaticBottom = offset + 1;
            }
            else break;
        }
        if (texturedStaticBottom >= 12 && bottomStaticRun >= texturedStaticBottom)
            stickyBottom = Math.Min(maxBottom, Math.Max(texturedStaticBottom, bottomStaticRun >= 24 ? bottomStaticRun : texturedStaticBottom) + 4);
        else if (bottomStaticRun >= 28 && HasFlatChromeBoundary(curr, bottomStaticRun, isTopBand: false, frameH, xStart, xEnd))
            stickyBottom = Math.Min(maxBottom, bottomStaticRun + 2);
    }

    /// <summary>
    /// Distinguishes a genuine flat solid-color sticky bar (e.g., gray composer bar with a crisp boundary against content)
    /// from an ordinary pure-white document margin (which has NO boundary seam and must NEVER be cut as a sticky band).
    /// </summary>
    private bool HasFlatChromeBoundary(byte[] frame, int bandThickness, bool isTopBand, int frameH, int xStart, int xEnd)
    {
        if (bandThickness < 24 || bandThickness >= frameH - 12)
            return false;

        int insideY = isTopBand ? Math.Max(0, bandThickness - 6) : Math.Min(frameH - 1, frameH - bandThickness + 6);
        int outsideY = isTopBand ? Math.Min(frameH - 1, bandThickness + 4) : Math.Max(0, frameH - bandThickness - 4);
        int step = Math.Max(3, (xEnd - xStart) / 64);

        long insideLumaSum = 0;
        long boundaryDiffSum = 0;
        int cnt = 0;
        int inRow = insideY * _stride;
        int outRow = outsideY * _stride;

        for (int x = xStart; x < xEnd; x += step)
        {
            int o = x << 2;
            int inL = (frame[inRow + o + 2] * 77 + frame[inRow + o + 1] * 150 + frame[inRow + o] * 29) >> 8;
            insideLumaSum += inL;
            boundaryDiffSum += Math.Abs(frame[inRow + o] - frame[outRow + o]) +
                               Math.Abs(frame[inRow + o + 1] - frame[outRow + o + 1]) +
                               Math.Abs(frame[inRow + o + 2] - frame[outRow + o + 2]);
            cnt++;
        }

        if (cnt <= 0) return false;
        double avgInsideLuma = (double)insideLumaSum / cnt;
        double avgBoundaryDiff = (double)boundaryDiffSum / (cnt * 3);

        // Pure-white blank margins (luma >= 246) with no strong divider step are NEVER sticky chrome
        if (avgInsideLuma >= 246.0 && avgBoundaryDiff < 14.0)
            return false;

        return avgBoundaryDiff >= 7.5;
    }

    private double ComputeSingleRowDiff(byte[] a, byte[] b, int y, int xStart, int xEnd, out double edgeEnergy)
    {
        int rowOff = y * _stride;
        int step = Math.Max(3, (xEnd - xStart) / 80);
        long diffSum = 0;
        long edgeSum = 0;
        int count = 0;
        int prevLuma = -1;

        for (int x = xStart; x < xEnd; x += step)
        {
            int o = rowOff + (x << 2);
            diffSum += Math.Abs(a[o] - b[o]) + Math.Abs(a[o + 1] - b[o + 1]) + Math.Abs(a[o + 2] - b[o + 2]);
            int luma = (a[o + 2] * 77 + a[o + 1] * 150 + a[o] * 29) >> 8;
            if (prevLuma >= 0) edgeSum += Math.Abs(luma - prevLuma);
            prevLuma = luma;
            count++;
        }

        edgeEnergy = count > 1 ? (double)edgeSum / (count - 1) : 0;
        return count > 0 ? (double)diffSum / (count * 3) : 0;
    }

    private static byte[] BuildLuma(byte[] bgra, int width, int height, int stride)
    {
        var luma = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            int srcRow = y * stride;
            int dstRow = y * width;
            for (int x = 0; x < width; x++)
            {
                int o = srcRow + (x << 2);
                luma[dstRow + x] = (byte)((bgra[o + 2] * 77 + bgra[o + 1] * 150 + bgra[o] * 29) >> 8);
            }
        }
        return luma;
    }

    private static byte[] Downsample2x(byte[] luma, int width, int height, int halfW, int halfH)
    {
        var half = new byte[halfW * halfH];
        for (int y = 0; y < halfH; y++)
        {
            int sy0 = y << 1;
            int sy1 = Math.Min(height - 1, sy0 + 1);
            int r0 = sy0 * width;
            int r1 = sy1 * width;
            int dst = y * halfW;
            for (int x = 0; x < halfW; x++)
            {
                int sx0 = x << 1;
                int sx1 = Math.Min(width - 1, sx0 + 1);
                half[dst + x] = (byte)((luma[r0 + sx0] + luma[r0 + sx1] + luma[r1 + sx0] + luma[r1 + sx1] + 2) >> 2);
            }
        }
        return half;
    }

    private static double ComputeGlobalLumaDiff(byte[] a, byte[] b, int width, int height)
    {
        int yStart = height / 10;
        int yEnd = height - yStart;
        int stepY = Math.Max(4, (yEnd - yStart) / 28);
        int stepX = Math.Max(4, width / 36);
        long sum = 0;
        int cnt = 0;

        for (int y = yStart; y < yEnd; y += stepY)
        {
            int row = y * width;
            for (int x = 0; x < width; x += stepX)
            {
                sum += Math.Abs(a[row + x] - b[row + x]);
                cnt++;
            }
        }
        return cnt > 0 ? (double)sum / cnt : 0;
    }

    private void TrimTailRows(int rowsToTrim)
    {
        int remaining = Math.Min(rowsToTrim, TotalHeight);
        while (remaining > 0 && _chunks.Count > 0)
        {
            var last = _chunks[_chunks.Count - 1];
            int chunkRows = last.Length / _stride;
            if (chunkRows <= remaining)
            {
                _chunks.RemoveAt(_chunks.Count - 1);
                TotalHeight -= chunkRows;
                remaining -= chunkRows;
            }
            else
            {
                int keepRows = chunkRows - remaining;
                var trimmed = new byte[keepRows * _stride];
                Buffer.BlockCopy(last, 0, trimmed, 0, trimmed.Length);
                _chunks[_chunks.Count - 1] = trimmed;
                TotalHeight -= remaining;
                remaining = 0;
            }
        }
    }
}
