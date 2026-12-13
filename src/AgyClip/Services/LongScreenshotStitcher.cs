using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AgyClip.Services;

public readonly record struct LongStitchStepResult(
    bool Appended,
    int AppendedRows,
    int TotalHeight,
    bool ReachedMaxHeight);

/// <summary>
/// Production-grade, zero-dependency pure-C# vertical rolling screenshot stitcher.
/// Features:
/// 1. Automatic sticky top-header &amp; sticky bottom-footer detection (prevents duplicated navbars/footers);
/// 2. Ultra-fast 1D multi-feature row-projection candidate discovery across the entire dynamic viewport;
/// 3. Full-overlap 2D RGB verification + textured-row validation + anti-ambiguity ratio check so large
///    white margins or repeated card borders NEVER produce garbled/disordered stitching.
/// </summary>
public sealed class LongScreenshotStitcher
{
    public const int DefaultMaxHeightPx = 20_000;

    private readonly int _width;
    private readonly int _stride;
    private readonly int _maxHeight;
    private readonly List<byte[]> _chunks = new();

    private byte[]? _lastFrame;
    private int _lastFrameHeight;
    private int _stickyTop;
    private int _stickyBottom;
    private int _trailingFooterRows;

    public int Width => _width;
    public int Stride => _stride;
    public int TotalHeight { get; private set; }
    public int FrameCount { get; private set; }
    public bool ReachedMaxHeight => TotalHeight >= _maxHeight;
    public int DetectedStickyTop => _stickyTop;
    public int DetectedStickyBottom => _stickyBottom;

    public LongScreenshotStitcher(int width, int maxHeight = DefaultMaxHeightPx)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        _width = width;
        _stride = width * 4;
        _maxHeight = Math.Max(100, maxHeight);
    }

    public LongStitchStepResult AppendFrame(byte[] bgraPixels, int frameHeight)
    {
        if (frameHeight <= 0 || bgraPixels.Length < frameHeight * _stride)
            return new LongStitchStepResult(false, 0, TotalHeight, ReachedMaxHeight);

        if (_lastFrame is null)
        {
            int copyH = Math.Min(frameHeight, _maxHeight);
            var copy = new byte[copyH * _stride];
            Buffer.BlockCopy(bgraPixels, 0, copy, 0, copy.Length);
            _chunks.Add(copy);
            TotalHeight = copyH;
            FrameCount = 1;
            _lastFrame = new byte[frameHeight * _stride];
            Buffer.BlockCopy(bgraPixels, 0, _lastFrame, 0, _lastFrame.Length);
            _lastFrameHeight = frameHeight;
            return new LongStitchStepResult(true, copyH, TotalHeight, ReachedMaxHeight);
        }

        if (ReachedMaxHeight || frameHeight != _lastFrameHeight)
            return new LongStitchStepResult(false, 0, TotalHeight, ReachedMaxHeight);

        int defaultXStart = (int)(_width * 0.06);
        int defaultXEnd = Math.Max(defaultXStart + 24, (int)(_width * 0.90));

        // Skip stationary frames (user has not scrolled yet)
        if (ComputeRegionDiff(_lastFrame, bgraPixels, frameHeight, defaultXStart, defaultXEnd) < 0.65)
            return new LongStitchStepResult(false, 0, TotalHeight, ReachedMaxHeight);

        // 0. Auto-detect which horizontal columns actually scrolled (ignores static left/right sidebars like Paseo/X.com/WeChat/Discord!)
        DetectActiveScrollXRange(
            _lastFrame, bgraPixels, frameHeight, defaultXStart, defaultXEnd,
            out int xStart, out int xEnd, out int staticLeftEnd, out int staticRightStart);

        // 1. Detect sticky top navbar & sticky bottom footer inside the active scrolling columns
        DetectStickyBands(_lastFrame, bgraPixels, frameHeight, xStart, xEnd, out int detTop, out int detBottom);
        int effTop = Math.Max(_stickyTop, detTop);
        int effBottom = Math.Max(_stickyBottom, detBottom);
        if (effTop + effBottom > frameHeight / 2)
        {
            effTop = Math.Min(effTop, frameHeight / 4);
            effBottom = Math.Min(effBottom, frameHeight / 4);
        }

        int dynTop = effTop;
        int dynBottom = frameHeight - effBottom;
        int dynH = dynBottom - dynTop;
        if (dynH < 60)
            return new LongStitchStepResult(false, 0, TotalHeight, ReachedMaxHeight);

        // 2. Find pixel-exact scroll delta dy using 1D projection + Full-Overlap 2D RGB verification
        if (!TryFindVerifiedScrollDelta(_lastFrame, bgraPixels, dynTop, dynBottom, xStart, xEnd, out int bestDy))
            return new LongStitchStepResult(false, 0, TotalHeight, ReachedMaxHeight);

        // Commit sticky bands once a verified scroll match succeeds
        _stickyTop = effTop;
        _stickyBottom = effBottom;

        // Place the permanent stitch seam HIGH above the bottom edge (up to ~1/3 of dynamic viewport, capped at 210px)
        // so floating bottom pills, scroll-to-bottom chevrons, status bars, and shadows are discarded from every
        // intermediate frame and replaced by clean scrolled-up pixels from the next frame!
        int seamMargin = Math.Min(210, Math.Max(20, dynH / 3));
        int newTail = _stickyBottom + seamMargin;
        int maxAllowedTail = Math.Max(_stickyBottom, frameHeight - dynTop - 40);
        if (newTail > maxAllowedTail) newTail = maxAllowedTail;

        // 3. Exact seam-invariant splicing (zero pixel drift even when stickyBottom/newTail changes between frames!)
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

        // If user scrolled faster than (prevCutY - dynTop) in a single tick, bridge the tiny gap from _lastFrame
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
            return new LongStitchStepResult(false, 0, TotalHeight, true);

        int allowedPermanent = Math.Min(totalNewPermanent, remainingCapacity);
        if (allowedPermanent > 0)
        {
            var dynSlice = new byte[allowedPermanent * _stride];
            int writeRow = 0;

            if (bridgeRows > 0)
            {
                int copyBridge = Math.Min(bridgeRows, allowedPermanent);
                int bridgeSrc = Math.Max(0, Math.Min(frameHeight - copyBridge, prevCutY));
                Buffer.BlockCopy(_lastFrame, bridgeSrc * _stride, dynSlice, 0, copyBridge * _stride);
                writeRow += copyBridge;
            }

            int copyCurr = allowedPermanent - writeRow;
            if (copyCurr > 0)
            {
                int srcRow = Math.Max(0, Math.Min(frameHeight - copyCurr, currStartY));
                Buffer.BlockCopy(bgraPixels, srcRow * _stride, dynSlice, writeRow * _stride, copyCurr * _stride);
            }

            // Prevent static left/right sidebars from repeating their items in the middle of the long screenshot
            CleanStaticSidebarColumns(dynSlice, allowedPermanent, bgraPixels, dynTop, dynBottom, staticLeftEnd, staticRightStart);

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
        Buffer.BlockCopy(bgraPixels, 0, _lastFrame, 0, _lastFrame.Length);
        return new LongStitchStepResult(true, bestDy, TotalHeight, ReachedMaxHeight);
    }

    public (byte[] BgraPixels, int Width, int Height, int Stride) BuildFinalBgra()
    {
        var result = new byte[TotalHeight * _stride];
        int offset = 0;
        foreach (var chunk in _chunks)
        {
            Buffer.BlockCopy(chunk, 0, result, offset, chunk.Length);
            offset += chunk.Length;
        }
        return (result, _width, TotalHeight, _stride);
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

    private void DetectActiveScrollXRange(
        byte[] prev,
        byte[] curr,
        int frameH,
        int fallbackStart,
        int fallbackEnd,
        out int activeStart,
        out int activeEnd,
        out int staticLeftEnd,
        out int staticRightStart)
    {
        staticLeftEnd = 0;
        staticRightStart = _width;

        const int bins = 24;
        int binW = Math.Max(4, _width / bins);
        int yStart = frameH / 6;
        int yEnd = frameH - yStart;
        int stepY = Math.Max(3, (yEnd - yStart) / 36);

        var binDiff = new double[bins];
        double maxDiff = 0;

        for (int b = 0; b < bins; b++)
        {
            int bx0 = b * binW;
            int bx1 = b == bins - 1 ? _width : Math.Min(_width, bx0 + binW);
            int stepX = Math.Max(2, (bx1 - bx0) / 4);
            long sum = 0;
            int cnt = 0;

            for (int y = yStart; y < yEnd; y += stepY)
            {
                int row = y * _stride;
                for (int x = bx0; x < bx1; x += stepX)
                {
                    int o = row + (x << 2);
                    sum += Math.Abs(prev[o] - curr[o]) + Math.Abs(prev[o + 1] - curr[o + 1]) + Math.Abs(prev[o + 2] - curr[o + 2]);
                    cnt += 3;
                }
            }

            double avg = cnt > 0 ? (double)sum / cnt : 0;
            binDiff[b] = avg;
            if (avg > maxDiff) maxDiff = avg;
        }

        if (maxDiff < 1.0)
        {
            activeStart = fallbackStart;
            activeEnd = fallbackEnd;
            return;
        }

        // Find the widest contiguous horizontal run of bins that actually scrolled (excludes fixed sidebars & scrollbars)
        double thresh = Math.Max(0.9, maxDiff * 0.16);
        int bestRunStart = -1, bestRunLen = 0;
        int curStart = -1;

        for (int b = 0; b < bins; b++)
        {
            if (binDiff[b] >= thresh)
            {
                if (curStart < 0) curStart = b;
            }
            else if (curStart >= 0)
            {
                int len = b - curStart;
                if (len > bestRunLen) { bestRunStart = curStart; bestRunLen = len; }
                curStart = -1;
            }
        }
        if (curStart >= 0 && bins - curStart > bestRunLen)
        {
            bestRunStart = curStart;
            bestRunLen = bins - curStart;
        }

        if (bestRunStart >= 0 && bestRunLen >= 3)
        {
            // Detect genuinely static left/right sidebars (all bins outside active run have < 0.45 diff)
            if (bestRunStart >= 2)
            {
                bool allLeftStatic = true;
                for (int b = 0; b < bestRunStart; b++)
                {
                    if (binDiff[b] >= 0.45) { allLeftStatic = false; break; }
                }
                if (allLeftStatic)
                {
                    // Refine exact X boundary where pixels start differing so sidebar border stays crisp
                    staticLeftEnd = RefineStaticLeftBoundary(prev, curr, yStart, yEnd, stepY, bestRunStart * binW, Math.Min(_width, (bestRunStart + 1) * binW));
                }
            }

            int runEndBin = bestRunStart + bestRunLen;
            if (bins - runEndBin >= 2)
            {
                bool allRightStatic = true;
                for (int b = runEndBin; b < bins; b++)
                {
                    if (binDiff[b] >= 0.45) { allRightStatic = false; break; }
                }
                if (allRightStatic)
                {
                    staticRightStart = RefineStaticRightBoundary(prev, curr, yStart, yEnd, stepY, Math.Max(0, (runEndBin - 1) * binW), runEndBin * binW);
                }
            }

            // Inset slightly from edges of active scrolling column to avoid borders/scrollbars
            activeStart = Math.Min(_width - 24, bestRunStart * binW + 4);
            activeEnd = Math.Max(activeStart + 24, Math.Min(_width - 8, runEndBin * binW - 4));
            return;
        }

        activeStart = fallbackStart;
        activeEnd = fallbackEnd;
    }

    private int RefineStaticLeftBoundary(byte[] prev, byte[] curr, int yStart, int yEnd, int stepY, int searchStartX, int searchEndX)
    {
        for (int x = Math.Max(0, searchStartX - 8); x < Math.Min(_width, searchEndX); x += 2)
        {
            long diff = 0;
            int cnt = 0;
            for (int y = yStart; y < yEnd; y += stepY)
            {
                int o = y * _stride + (x << 2);
                diff += Math.Abs(prev[o] - curr[o]) + Math.Abs(prev[o + 1] - curr[o + 1]) + Math.Abs(prev[o + 2] - curr[o + 2]);
                cnt += 3;
            }
            if (cnt > 0 && (double)diff / cnt >= 0.8)
                return Math.Max(0, x - 1);
        }
        return searchStartX;
    }

    private int RefineStaticRightBoundary(byte[] prev, byte[] curr, int yStart, int yEnd, int stepY, int searchStartX, int searchEndX)
    {
        for (int x = Math.Min(_width - 1, searchEndX + 8); x >= Math.Max(0, searchStartX); x -= 2)
        {
            long diff = 0;
            int cnt = 0;
            for (int y = yStart; y < yEnd; y += stepY)
            {
                int o = y * _stride + (x << 2);
                diff += Math.Abs(prev[o] - curr[o]) + Math.Abs(prev[o + 1] - curr[o + 1]) + Math.Abs(prev[o + 2] - curr[o + 2]);
                cnt += 3;
            }
            if (cnt > 0 && (double)diff / cnt >= 0.8)
                return Math.Min(_width, x + 2);
        }
        return searchEndX;
    }

    /// <summary>
    /// Replaces static left/right sidebar bands inside newly spliced middle chunks with a clean
    /// background continuation row so stationary sidebar items never stamp repeatedly down the long screenshot.
    /// </summary>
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
            else
            {
                break;
            }
        }
        // Treat top band as sticky navbar if textured OR a deep (>= 24px) completely stationary top chrome band
        if (texturedStaticTop >= 12 && staticRun >= texturedStaticTop)
            stickyTop = Math.Min(maxTop, Math.Max(texturedStaticTop, staticRun >= 24 ? staticRun : texturedStaticTop) + 4);
        else if (staticRun >= 28)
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
            else
            {
                break;
            }
        }
        if (texturedStaticBottom >= 12 && bottomStaticRun >= texturedStaticBottom)
            stickyBottom = Math.Min(maxBottom, Math.Max(texturedStaticBottom, bottomStaticRun >= 24 ? bottomStaticRun : texturedStaticBottom) + 4);
        else if (bottomStaticRun >= 28)
            stickyBottom = Math.Min(maxBottom, bottomStaticRun + 2);
    }

    private bool TryFindVerifiedScrollDelta(
        byte[] prev,
        byte[] curr,
        int dynTop,
        int dynBottom,
        int xStart,
        int xEnd,
        out int bestDy)
    {
        bestDy = 0;
        int dynH = dynBottom - dynTop;
        int minOverlap = Math.Max(40, Math.Min(120, dynH / 5));
        int maxDy = dynH - minOverlap;
        if (maxDy < 5) return false;

        // Build compact 1D row descriptors for the dynamic region of both frames
        var prevMean = new float[dynH];
        var prevEdge = new float[dynH];
        var prevSkew = new float[dynH];
        var currMean = new float[dynH];
        var currEdge = new float[dynH];
        var currSkew = new float[dynH];

        BuildRowDescriptors(prev, dynTop, dynH, xStart, xEnd, prevMean, prevEdge, prevSkew);
        BuildRowDescriptors(curr, dynTop, dynH, xStart, xEnd, currMean, currEdge, currSkew);

        // Stage 1: Score every dy using 1D multi-feature row projections across the ENTIRE overlap
        var scores = new float[maxDy + 1];
        for (int i = 0; i < scores.Length; i++) scores[i] = float.MaxValue;

        for (int dy = 4; dy <= maxDy; dy++)
        {
            int overlap = dynH - dy;
            int step = overlap > 240 ? 3 : (overlap > 100 ? 2 : 1);
            float err = 0f;
            int count = 0;
            int texturedCount = 0;

            for (int r = 0; r < overlap; r += step)
            {
                int pr = r + dy;
                float dm = Math.Abs(prevMean[pr] - currMean[r]);
                float de = Math.Abs(prevEdge[pr] - currEdge[r]);
                float ds = Math.Abs(prevSkew[pr] - currSkew[r]);
                // Huber-clipped row loss prevents localized floating buttons/pills from poisoning the true scroll delta
                err += Math.Min(32f, dm + de * 2.2f + ds * 1.4f);
                count++;
                if (prevEdge[pr] >= 1.8f || currEdge[r] >= 1.8f)
                    texturedCount++;
            }

            // Require at least some textured content in the overlapping region
            if (count > 0 && texturedCount >= Math.Max(2, count / 25))
                scores[dy] = err / count;
        }

        // Collect top 8 distinct local-minimum dy candidates
        var candidates = new List<(int Dy, float Score)>(8);
        for (int dy = 4; dy <= maxDy; dy++)
        {
            float s = scores[dy];
            if (s >= 28f) continue;

            // Keep local minimum within +-2 rows
            if (dy > 4 && scores[dy - 1] < s) continue;
            if (dy < maxDy && scores[dy + 1] <= s) continue;

            candidates.Add((dy, s));
        }

        candidates.Sort((a, b) => a.Score.CompareTo(b.Score));
        int verifyCount = Math.Min(8, candidates.Count);
        if (verifyCount == 0) return false;

        // Stage 2: Full-Overlap 2D RGB Pixel Verification on top candidates (plus +-1px fine check)
        double bestFullSad = double.MaxValue;
        double bestTexturedSad = double.MaxValue;
        double secondDistinctSad = double.MaxValue;
        int winnerDy = 0;

        var checkedDys = new HashSet<int>();
        for (int c = 0; c < verifyCount; c++)
        {
            int baseDy = candidates[c].Dy;
            for (int delta = -1; delta <= 1; delta++)
            {
                int dy = baseDy + delta;
                if (dy < 4 || dy > maxDy || !checkedDys.Add(dy)) continue;

                ComputeFullOverlap2DSad(
                    prev, curr, dynTop, dynH, dy, xStart, xEnd, prevEdge, currEdge,
                    out double fullSad, out double texturedSad, out int texturedSamples);

                if (texturedSamples < 4) continue;

                if (fullSad < bestFullSad)
                {
                    if (winnerDy > 0 && Math.Abs(dy - winnerDy) > 6 && bestFullSad < secondDistinctSad)
                        secondDistinctSad = bestFullSad;
                    bestFullSad = fullSad;
                    bestTexturedSad = texturedSad;
                    winnerDy = dy;
                }
                else if (Math.Abs(dy - winnerDy) > 6 && fullSad < secondDistinctSad)
                {
                    secondDistinctSad = fullSad;
                }
            }
        }

        // Stage 3: Pixel-exact 1px refinement around winner (+-4px) with dense row sampling so text is NEVER sliced at seams!
        if (winnerDy > 0)
        {
            int refineLo = Math.Max(4, winnerDy - 4);
            int refineHi = Math.Min(maxDy, winnerDy + 4);
            for (int dy = refineLo; dy <= refineHi; dy++)
            {
                ComputeFullOverlap2DSad(
                    prev, curr, dynTop, dynH, dy, xStart, xEnd, prevEdge, currEdge,
                    out double fullSad, out double texturedSad, out int texturedSamples, dense: true);
                if (texturedSamples >= 4 && fullSad < bestFullSad)
                {
                    bestFullSad = fullSad;
                    bestTexturedSad = texturedSad;
                    winnerDy = dy;
                }
            }
        }

        if (winnerDy <= 0) return false;

        // Strict yet hover-tolerant quality gate
        if (bestFullSad > 8.5 || bestTexturedSad > 13.5)
            return false;

        // Anti-ambiguity check: reject if another distant shift matches nearly as closely (unless near-exact match)
        if (bestFullSad > 2.2 && secondDistinctSad < bestFullSad * 1.25)
            return false;

        bestDy = winnerDy;
        return true;
    }

    private void BuildRowDescriptors(
        byte[] pixels,
        int dynTop,
        int dynH,
        int xStart,
        int xEnd,
        float[] meanOut,
        float[] edgeOut,
        float[] skewOut)
    {
        int midX = (xStart + xEnd) >> 1;
        int stepX = Math.Max(3, (xEnd - xStart) / 96);

        for (int r = 0; r < dynH; r++)
        {
            int rowOff = (dynTop + r) * _stride;
            long sumAll = 0;
            long sumLeft = 0;
            long sumRight = 0;
            long edgeSum = 0;
            int cntAll = 0, cntLeft = 0, cntRight = 0;
            int prevLuma = -1;

            for (int x = xStart; x < xEnd; x += stepX)
            {
                int o = rowOff + (x << 2);
                int luma = (pixels[o + 2] * 77 + pixels[o + 1] * 150 + pixels[o] * 29) >> 8;
                sumAll += luma;
                cntAll++;
                if (x < midX) { sumLeft += luma; cntLeft++; }
                else { sumRight += luma; cntRight++; }

                if (prevLuma >= 0)
                    edgeSum += Math.Abs(luma - prevLuma);
                prevLuma = luma;
            }

            meanOut[r] = cntAll > 0 ? (float)sumAll / cntAll : 0f;
            edgeOut[r] = cntAll > 1 ? (float)edgeSum / (cntAll - 1) : 0f;
            float leftAvg = cntLeft > 0 ? (float)sumLeft / cntLeft : 0f;
            float rightAvg = cntRight > 0 ? (float)sumRight / cntRight : 0f;
            skewOut[r] = leftAvg - rightAvg;
        }
    }

    private void ComputeFullOverlap2DSad(
        byte[] prev,
        byte[] curr,
        int dynTop,
        int dynH,
        int dy,
        int xStart,
        int xEnd,
        float[] prevEdge,
        float[] currEdge,
        out double fullSad,
        out double texturedSad,
        out int texturedRowsChecked,
        bool dense = false)
    {
        int overlap = dynH - dy;
        int rowStep = Math.Max(1, overlap / (dense ? 96 : 48));
        int colStep = Math.Max(2, (xEnd - xStart) / (dense ? 80 : 64));

        var rowErrors = new List<double>(50);
        var texErrors = new List<double>(50);
        texturedRowsChecked = 0;

        for (int r = 0; r < overlap; r += rowStep)
        {
            int pRow = (dynTop + dy + r) * _stride;
            int cRow = (dynTop + r) * _stride;
            bool isTextured = prevEdge[r + dy] >= 2.0f || currEdge[r] >= 2.0f;
            long rowSum = 0;
            int rowCnt = 0;

            for (int x = xStart; x < xEnd; x += colStep)
            {
                int o = x << 2;
                int d = Math.Abs(prev[pRow + o] - curr[cRow + o]) +
                        Math.Abs(prev[pRow + o + 1] - curr[cRow + o + 1]) +
                        Math.Abs(prev[pRow + o + 2] - curr[cRow + o + 2]);
                rowSum += d;
                rowCnt += 3;
            }

            if (rowCnt > 0)
            {
                double rowAvg = (double)rowSum / rowCnt;
                rowErrors.Add(rowAvg);
                if (isTextured)
                {
                    texErrors.Add(rowAvg);
                    texturedRowsChecked++;
                }
            }
        }

        // Trimmed 75% mean ignores localized floating buttons / scroll-to-bottom chevrons / cursor hovers
        fullSad = TrimmedMean(rowErrors, keepFraction: 0.75);
        texturedSad = texErrors.Count > 0 ? TrimmedMean(texErrors, keepFraction: 0.75) : fullSad;
    }

    private static double TrimmedMean(List<double> values, double keepFraction)
    {
        if (values.Count == 0) return double.MaxValue;
        values.Sort();
        int keep = Math.Max(1, (int)Math.Ceiling(values.Count * keepFraction));
        double sum = 0;
        for (int i = 0; i < keep; i++) sum += values[i];
        return sum / keep;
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

    private double ComputeRegionDiff(byte[] a, byte[] b, int frameH, int xStart, int xEnd)
    {
        long sum = 0;
        int samples = 0;
        int yStart = frameH / 8;
        int yEnd = frameH - yStart;
        int stepY = Math.Max(4, (yEnd - yStart) / 24);
        int stepX = Math.Max(4, (xEnd - xStart) / 32);

        for (int y = yStart; y < yEnd; y += stepY)
        {
            int row = y * _stride;
            for (int x = xStart; x < xEnd; x += stepX)
            {
                int o = row + (x << 2);
                sum += Math.Abs(a[o] - b[o]) + Math.Abs(a[o + 1] - b[o + 1]) + Math.Abs(a[o + 2] - b[o + 2]);
                samples += 3;
            }
        }

        return samples > 0 ? (double)sum / samples : 0;
    }
}
