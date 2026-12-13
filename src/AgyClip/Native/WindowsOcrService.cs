using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using AgyClip.Models;
using AgyClip.Services;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace AgyClip.Native;

/// <summary>
/// Offline, zero-model-bloat OCR engine powered by Windows 10/11 built-in WinRT Windows.Media.Ocr.
/// Maximizes desktop UI recognition accuracy via:
/// 1) Overlapping tile recognition so large &amp; long screenshots ALWAYS receive crisp 2.0x-2.5x upscaling (never starved or clipped at MaxImageDimension);
/// 2) Per-tile ClearType-eliminating BT.709 luminance + automatic light/dark polarity normalization;
/// 3) Clean HighQualityBicubic upscaling with quiet-zone padding (proven empirically cleaner than over-sharpening on small CJK/UI text);
/// 4) Multi-column vertical-gutter reading-order partitioning so sidebars never interleave into main paragraphs.
/// </summary>
public static class WindowsOcrService
{
    private const int QuietZonePadPx = 32;
    private const int TileOverlapSrcPx = 128;

    public static async Task<OcrRecognitionResult> RecognizeBgraAsync(
        byte[] bgraPixels,
        int width,
        int height,
        int stride,
        double scaleX,
        double scaleY)
    {
        if (bgraPixels.Length == 0 || width < 4 || height < 4)
            return new OcrRecognitionResult(IsAvailable: true, ErrorKey: "Str_ShotOcrEmpty", Lines: Array.Empty<OcrLineBox>());

        // Prefer optional high-precision offline RapidOCR (PP-OCRv4) when installed; fallback transparently to WinRT OCR
        var rapidResult = await RapidOcrProcessService
            .TryRecognizeBgraAsync(bgraPixels, width, height, stride, scaleX, scaleY)
            .ConfigureAwait(false);
        if (rapidResult is not null)
            return rapidResult;

        double sx = scaleX > 0 ? scaleX : 1.0;
        double sy = scaleY > 0 ? scaleY : 1.0;

        try
        {
            var engine = ResolveEngine();
            if (engine is null)
            {
                return new OcrRecognitionResult(IsAvailable: false, ErrorKey: "Str_ShotOcrUnavailable", Lines: Array.Empty<OcrLineBox>());
            }

            int maxDim = (int)Math.Min(4096, Math.Max(1024, OcrEngine.MaxImageDimension));
            double desiredUpscale = Math.Min(width, height) <= 1000 ? 2.5 : 2.0;
            int maxTileSrc = Math.Max(360, (int)Math.Floor((maxDim - QuietZonePadPx * 2) / desiredUpscale));

            var tiles = BuildTilePlan(width, height, maxTileSrc, TileOverlapSrcPx);
            var rawWords = new List<TiledWord>(256);

            foreach (var tile in tiles)
            {
                var tileWords = await RecognizeTileAsync(engine, bgraPixels, width, height, stride, tile, desiredUpscale, maxDim, sx, sy)
                    .ConfigureAwait(false);
                rawWords.AddRange(tileWords);
            }

            if (rawWords.Count == 0)
            {
                return new OcrRecognitionResult(IsAvailable: true, ErrorKey: "Str_ShotOcrEmpty", Lines: Array.Empty<OcrLineBox>());
            }

            var dedupedWords = tiles.Count > 1 ? DeduplicateTiledWords(rawWords) : rawWords.Select(w => w.Word).ToList();
            var groupedLines = GroupWordsIntoLines(dedupedWords);
            var orderedLines = OrderLinesColumnAware(groupedLines);

            return orderedLines.Count > 0
                ? new OcrRecognitionResult(IsAvailable: true, ErrorKey: null, Lines: orderedLines)
                : new OcrRecognitionResult(IsAvailable: true, ErrorKey: "Str_ShotOcrEmpty", Lines: Array.Empty<OcrLineBox>());
        }
        catch
        {
            return new OcrRecognitionResult(IsAvailable: false, ErrorKey: "Str_ShotOcrUnavailable", Lines: Array.Empty<OcrLineBox>());
        }
    }

    private readonly record struct PreparedOcrBitmap(byte[] Pixels, int Width, int Height, double Upscale, int PadPx);
    private readonly record struct TiledWord(OcrWordBox Word, double SeamMarginPx, int TileIndex);

    public static List<Rectangle> BuildTilePlan(int width, int height, int maxTileSrc, int overlapPx)
    {
        var xs = BuildAxisSegments(width, maxTileSrc, overlapPx);
        var ys = BuildAxisSegments(height, maxTileSrc, overlapPx);
        var tiles = new List<Rectangle>(xs.Count * ys.Count);
        foreach (var (y, h) in ys)
        {
            foreach (var (x, w) in xs)
                tiles.Add(new Rectangle(x, y, w, h));
        }
        return tiles;
    }

    private static List<(int Start, int Length)> BuildAxisSegments(int total, int maxSeg, int overlap)
    {
        var list = new List<(int, int)>();
        if (total <= maxSeg)
        {
            list.Add((0, total));
            return list;
        }

        int step = Math.Max(120, maxSeg - overlap);
        int pos = 0;
        while (pos < total)
        {
            int len = Math.Min(maxSeg, total - pos);
            if (len < maxSeg && pos > 0)
            {
                pos = Math.Max(0, total - maxSeg);
                len = total - pos;
                list.Add((pos, len));
                break;
            }
            list.Add((pos, len));
            if (pos + len >= total) break;
            pos += step;
        }
        return list;
    }

    private static async Task<List<TiledWord>> RecognizeTileAsync(
        OcrEngine engine,
        byte[] fullBgra,
        int fullW,
        int fullH,
        int fullStride,
        Rectangle tile,
        double desiredUpscale,
        int maxDim,
        double sx,
        double sy)
    {
        var prepared = PreprocessTileForOcr(fullBgra, fullStride, tile, desiredUpscale, maxDim);
        var ibuffer = prepared.Pixels.AsBuffer();
        using var softBmp = SoftwareBitmap.CreateCopyFromBuffer(
            ibuffer,
            BitmapPixelFormat.Bgra8,
            prepared.Width,
            prepared.Height,
            BitmapAlphaMode.Premultiplied);

        var ocrResult = await engine.RecognizeAsync(softBmp).AsTask().ConfigureAwait(false);
        var words = new List<TiledWord>();
        if (ocrResult is null || ocrResult.Lines.Count == 0)
            return words;

        double invUp = 1.0 / prepared.Upscale;
        int pad = prepared.PadPx;
        int tileId = (tile.Y << 16) ^ tile.X;

        foreach (var line in ocrResult.Lines)
        {
            foreach (var w in line.Words)
            {
                if (string.IsNullOrWhiteSpace(w.Text)) continue;
                var r = w.BoundingRect;

                double srcX = tile.X + (r.X - pad) * invUp;
                double srcY = tile.Y + (r.Y - pad) * invUp;
                double srcW = Math.Max(2.0, r.Width * invUp);
                double srcH = Math.Max(4.0, r.Height * invUp);

                // Compute distance from any internal tile cut seam (exterior image borders have infinite margin)
                double margin = double.MaxValue;
                if (tile.Left > 0) margin = Math.Min(margin, srcX - tile.Left);
                if (tile.Top > 0) margin = Math.Min(margin, srcY - tile.Top);
                if (tile.Right < fullW) margin = Math.Min(margin, tile.Right - (srcX + srcW));
                if (tile.Bottom < fullH) margin = Math.Min(margin, tile.Bottom - (srcY + srcH));

                double dipX = Math.Max(0, srcX / sx);
                double dipY = Math.Max(0, srcY / sy);
                double dipW = Math.Max(3, srcW / sx);
                double dipH = Math.Max(7, srcH / sy);

                words.Add(new TiledWord(new OcrWordBox(w.Text, new OcrRect(dipX, dipY, dipW, dipH)), margin, tileId));
            }
        }

        return words;
    }

    private static PreparedOcrBitmap PreprocessTileForOcr(
        byte[] fullBgra,
        int fullStride,
        Rectangle tile,
        double desiredUpscale,
        int maxDim)
    {
        int srcW = tile.Width;
        int srcH = tile.Height;
        int maxSrcSide = Math.Max(srcW, srcH);

        int pad = QuietZonePadPx;
        double maxAllowedUpscale = Math.Max(1.0, (maxDim - pad * 2) / (double)maxSrcSide);
        double upscale = Math.Min(desiredUpscale, maxAllowedUpscale);

        int scaledW = Math.Max(4, (int)Math.Round(srcW * upscale));
        int scaledH = Math.Max(4, (int)Math.Round(srcH * upscale));
        int outW = Math.Min(maxDim, scaledW + pad * 2);
        int outH = Math.Min(maxDim, scaledH + pad * 2);

        byte[] cleanMono = BuildCleanNormalizedMonochromeBgra(fullBgra, fullStride, tile, out byte bgGray);

        int outStride = outW * 4;
        var outPixels = new byte[outStride * outH];

        using (var srcBmp = new Bitmap(srcW, srcH, PixelFormat.Format32bppArgb))
        {
            var srcData = srcBmp.LockBits(new Rectangle(0, 0, srcW, srcH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                Marshal.Copy(cleanMono, 0, srcData.Scan0, cleanMono.Length);
            }
            finally
            {
                srcBmp.UnlockBits(srcData);
            }

            using var dstBmp = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(dstBmp))
            {
                g.Clear(Color.FromArgb(255, bgGray, bgGray, bgGray));
                g.CompositingMode = CompositingMode.SourceCopy;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                using var attrs = new ImageAttributes();
                attrs.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(
                    srcBmp,
                    new Rectangle(pad, pad, scaledW, scaledH),
                    0, 0, srcW, srcH,
                    GraphicsUnit.Pixel,
                    attrs);
            }

            var dstData = dstBmp.LockBits(new Rectangle(0, 0, outW, outH), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                if (dstData.Stride == outStride)
                {
                    Marshal.Copy(dstData.Scan0, outPixels, 0, outPixels.Length);
                }
                else
                {
                    for (int row = 0; row < outH; row++)
                        Marshal.Copy(IntPtr.Add(dstData.Scan0, row * dstData.Stride), outPixels, row * outStride, outStride);
                }
            }
            finally
            {
                dstBmp.UnlockBits(dstData);
            }
        }

        for (int i = 3; i < outPixels.Length; i += 4)
            outPixels[i] = 255;

        return new PreparedOcrBitmap(outPixels, outW, outH, upscale, pad);
    }

    private static byte[] BuildCleanNormalizedMonochromeBgra(
        byte[] fullBgra,
        int fullStride,
        Rectangle tile,
        out byte borderGray)
    {
        int width = tile.Width;
        int height = tile.Height;
        int pixelCount = width * height;
        var luma = new byte[pixelCount];
        var hist = new int[256];

        int dst = 0;
        for (int y = 0; y < height; y++)
        {
            int rowOff = (tile.Y + y) * fullStride + (tile.X << 2);
            for (int x = 0; x < width; x++)
            {
                int off = rowOff + (x << 2);
                int b = fullBgra[off];
                int g = fullBgra[off + 1];
                int r = fullBgra[off + 2];
                // Perceptual BT.709 luminance collapses ClearType RGB subpixel fringes into crisp neutral gray
                byte v = (byte)((r * 54 + g * 183 + b * 19) >> 8);
                luma[dst++] = v;
                hist[v]++;
            }
        }

        // Use median luminance (robust against small contrasting side panels) to determine light vs dark UI polarity
        int medianTarget = pixelCount / 2;
        int acc = 0, median = 255;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc >= medianTarget) { median = i; break; }
        }
        bool isDarkTheme = median < 126;

        // Gentle 0.5%..99.5% contrast bounds so faint gray code pills & muted text keep full dynamic range
        int loTarget = Math.Max(1, pixelCount / 200);
        int hiTarget = Math.Max(1, pixelCount - loTarget);
        int lo = 0, hi = 255;
        acc = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc >= loTarget) { lo = i; break; }
        }
        acc = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc >= hiTarget) { hi = i; break; }
        }

        double range = Math.Max(28.0, hi - lo);
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            double norm = (i - lo) / range;
            if (norm < 0) norm = 0;
            else if (norm > 1) norm = 1;
            if (isDarkTheme) norm = 1.0 - norm;
            lut[i] = (byte)Math.Round(norm * 255.0);
        }

        long borderSum = 0;
        int borderCount = 0;
        int stepX = Math.Max(1, width / 24);
        int stepY = Math.Max(1, height / 24);
        for (int x = 0; x < width; x += stepX)
        {
            borderSum += lut[luma[x]];
            borderSum += lut[luma[(height - 1) * width + x]];
            borderCount += 2;
        }
        for (int y = 0; y < height; y += stepY)
        {
            borderSum += lut[luma[y * width]];
            borderSum += lut[luma[y * width + (width - 1)]];
            borderCount += 2;
        }
        borderGray = borderCount > 0 ? (byte)(borderSum / borderCount) : (byte)255;

        var monoBgra = new byte[pixelCount * 4];
        for (int i = 0; i < pixelCount; i++)
        {
            byte v = lut[luma[i]];
            int o = i << 2;
            monoBgra[o] = v;
            monoBgra[o + 1] = v;
            monoBgra[o + 2] = v;
            monoBgra[o + 3] = 255;
        }

        return monoBgra;
    }

    private static List<OcrWordBox> DeduplicateTiledWords(List<TiledWord> words)
    {
        // Prefer words further inside their own tile (higher SeamMarginPx) so words split by a seam lose to intact ones
        words.Sort((a, b) => b.SeamMarginPx.CompareTo(a.SeamMarginPx));

        var kept = new List<TiledWord>(words.Count);
        foreach (var cand in words)
        {
            var cb = cand.Word.Bounds;
            double cCx = cb.X + cb.Width * 0.5;
            double cCy = cb.Y + cb.Height * 0.5;
            bool duplicate = false;

            for (int i = 0; i < kept.Count; i++)
            {
                var existing = kept[i];
                if (existing.TileIndex == cand.TileIndex) continue;

                var eb = existing.Word.Bounds;
                double interL = Math.Max(cb.X, eb.X);
                double interT = Math.Max(cb.Y, eb.Y);
                double interR = Math.Min(cb.Right, eb.Right);
                double interB = Math.Min(cb.Bottom, eb.Bottom);
                if (interR <= interL || interB <= interT) continue;

                double interArea = (interR - interL) * (interB - interT);
                double cArea = Math.Max(1.0, cb.Width * cb.Height);
                double eArea = Math.Max(1.0, eb.Width * eb.Height);
                double iou = interArea / (cArea + eArea - interArea);
                double contain = interArea / Math.Min(cArea, eArea);
                bool centerInside = cCx >= eb.X && cCx <= eb.Right && cCy >= eb.Y && cCy <= eb.Bottom;

                if (iou >= 0.30 || contain >= 0.55 || (centerInside && interArea / cArea >= 0.40))
                {
                    duplicate = true;
                    break;
                }
            }

            if (!duplicate)
                kept.Add(cand);
        }

        return kept.Select(k => k.Word).ToList();
    }

    private static List<OcrLineBox> GroupWordsIntoLines(List<OcrWordBox> words)
    {
        if (words.Count == 0) return new List<OcrLineBox>();

        // Sort words roughly top-to-bottom, then left-to-right
        words.Sort((a, b) =>
        {
            double midAY = a.Bounds.Y + a.Bounds.Height * 0.5;
            double midBY = b.Bounds.Y + b.Bounds.Height * 0.5;
            double tol = Math.Max(4.0, Math.Min(a.Bounds.Height, b.Bounds.Height) * 0.45);
            if (Math.Abs(midAY - midBY) <= tol)
                return a.Bounds.X.CompareTo(b.Bounds.X);
            return midAY.CompareTo(midBY);
        });

        var clusters = new List<List<OcrWordBox>>();
        foreach (var word in words)
        {
            double wMidY = word.Bounds.Y + word.Bounds.Height * 0.5;
            int bestIdx = -1;
            double bestGap = double.MaxValue;

            for (int i = clusters.Count - 1; i >= 0; i--)
            {
                var last = clusters[i][clusters[i].Count - 1];
                double lastMidY = last.Bounds.Y + last.Bounds.Height * 0.5;
                if (wMidY - lastMidY > Math.Max(word.Bounds.Height, last.Bounds.Height) * 1.8)
                    break;

                double minH = Math.Min(word.Bounds.Height, last.Bounds.Height);
                double tol = Math.Max(4.5, minH * 0.48);
                if (Math.Abs(wMidY - lastMidY) > tol) continue;

                double gap = word.Bounds.X - last.Bounds.Right;
                double maxMergeGap = Math.Max(22.0, minH * 1.9);
                if (gap >= -minH * 0.4 && gap <= maxMergeGap && gap < bestGap)
                {
                    bestGap = gap;
                    bestIdx = i;
                }
            }

            if (bestIdx >= 0)
            {
                clusters[bestIdx].Add(word);
            }
            else
            {
                clusters.Add(new List<OcrWordBox> { word });
            }
        }

        var lines = new List<OcrLineBox>(clusters.Count);
        foreach (var cluster in clusters)
        {
            cluster.Sort((a, b) => a.Bounds.X.CompareTo(b.Bounds.X));
            lines.Add(BuildLineBox(cluster));
        }

        return lines;
    }

    /// <summary>
    /// Recursively partitions multi-column layouts (e.g., sidebar + main pane, 2-column articles)
    /// along clean vertical whitespace gutters so left-column text never interleaves into right-column paragraphs.
    /// </summary>
    public static List<OcrLineBox> OrderLinesColumnAware(List<OcrLineBox> lines, int depth = 0)
    {
        if (lines.Count <= 2)
        {
            SortLinesTopToBottom(lines);
            return lines;
        }

        if (depth < 3 && TryFindVerticalColumnGutter(lines, out double splitX))
        {
            var left = new List<OcrLineBox>();
            var right = new List<OcrLineBox>();
            var spanning = new List<OcrLineBox>();

            foreach (var line in lines)
            {
                if (line.Bounds.Right <= splitX + 2)
                    left.Add(line);
                else if (line.Bounds.X >= splitX - 2)
                    right.Add(line);
                else
                    spanning.Add(line);
            }

            if (left.Count >= 2 && right.Count >= 2)
            {
                double colTop = Math.Min(left.Min(l => l.Bounds.Y), right.Min(l => l.Bounds.Y));
                double colBottom = Math.Max(left.Max(l => l.Bounds.Bottom), right.Max(l => l.Bounds.Bottom));

                var above = new List<OcrLineBox>();
                var below = new List<OcrLineBox>();
                foreach (var sp in spanning)
                {
                    double spMid = sp.Bounds.Y + sp.Bounds.Height * 0.5;
                    if (spMid <= colTop + 6)
                        above.Add(sp);
                    else if (spMid >= colBottom - 6)
                        below.Add(sp);
                    else if (sp.Bounds.X < splitX)
                        left.Add(sp);
                    else
                        right.Add(sp);
                }

                var result = new List<OcrLineBox>(lines.Count);
                if (above.Count > 0) result.AddRange(OrderLinesColumnAware(above, depth + 1));
                result.AddRange(OrderLinesColumnAware(left, depth + 1));
                result.AddRange(OrderLinesColumnAware(right, depth + 1));
                if (below.Count > 0) result.AddRange(OrderLinesColumnAware(below, depth + 1));
                return result;
            }
        }

        SortLinesTopToBottom(lines);
        return lines;
    }

    private static bool TryFindVerticalColumnGutter(List<OcrLineBox> lines, out double splitX)
    {
        splitX = 0;
        if (lines.Count < 4) return false;

        double minX = lines.Min(l => l.Bounds.X);
        double maxX = lines.Max(l => l.Bounds.Right);
        double span = maxX - minX;
        if (span < 220.0) return false;

        const double binWidth = 4.0;
        int bins = (int)Math.Ceiling(span / binWidth);
        if (bins < 20) return false;

        var coverage = new int[bins];
        foreach (var line in lines)
        {
            int b0 = Math.Max(0, (int)Math.Floor((line.Bounds.X - minX) / binWidth));
            int b1 = Math.Min(bins - 1, (int)Math.Floor((line.Bounds.Right - minX) / binWidth));
            for (int b = b0; b <= b1; b++)
                coverage[b]++;
        }

        // Ignore outer 10% margins; search for a clean vertical gutter (<= 1 crossing header line, >= 24 DIPs wide)
        int searchStart = Math.Max(2, (int)(bins * 0.12));
        int searchEnd = Math.Min(bins - 3, (int)(bins * 0.88));
        int maxCrossingAllowed = Math.Max(1, lines.Count / 10);

        int bestWidth = 0;
        int bestCenterBin = -1;
        int runStart = -1;

        for (int b = searchStart; b <= searchEnd; b++)
        {
            if (coverage[b] <= maxCrossingAllowed)
            {
                if (runStart < 0) runStart = b;
            }
            else if (runStart >= 0)
            {
                int runLen = b - runStart;
                if (runLen > bestWidth)
                {
                    bestWidth = runLen;
                    bestCenterBin = runStart + runLen / 2;
                }
                runStart = -1;
            }
        }
        if (runStart >= 0)
        {
            int runLen = searchEnd - runStart + 1;
            if (runLen > bestWidth)
            {
                bestWidth = runLen;
                bestCenterBin = runStart + runLen / 2;
            }
        }

        if (bestCenterBin < 0 || bestWidth * binWidth < 24.0)
            return false;

        double candidateX = minX + (bestCenterBin + 0.5) * binWidth;
        int leftCount = 0, rightCount = 0;
        double leftMinY = double.MaxValue, leftMaxY = double.MinValue;
        double rightMinY = double.MaxValue, rightMaxY = double.MinValue;

        foreach (var l in lines)
        {
            if (l.Bounds.Right <= candidateX + 2)
            {
                leftCount++;
                if (l.Bounds.Y < leftMinY) leftMinY = l.Bounds.Y;
                if (l.Bounds.Bottom > leftMaxY) leftMaxY = l.Bounds.Bottom;
            }
            else if (l.Bounds.X >= candidateX - 2)
            {
                rightCount++;
                if (l.Bounds.Y < rightMinY) rightMinY = l.Bounds.Y;
                if (l.Bounds.Bottom > rightMaxY) rightMaxY = l.Bounds.Bottom;
            }
        }

        // Columns must have real vertical Y overlap (not two vertically stacked blocks)
        double yOverlap = Math.Min(leftMaxY, rightMaxY) - Math.Max(leftMinY, rightMinY);
        if (leftCount < 2 || rightCount < 2 || yOverlap < 24.0)
            return false;

        splitX = candidateX;
        return true;
    }

    private static void SortLinesTopToBottom(List<OcrLineBox> lines)
    {
        lines.Sort((a, b) =>
        {
            double midAY = a.Bounds.Y + a.Bounds.Height * 0.5;
            double midBY = b.Bounds.Y + b.Bounds.Height * 0.5;
            double bandTol = Math.Max(4.5, Math.Min(a.Bounds.Height, b.Bounds.Height) * 0.45);
            if (Math.Abs(midAY - midBY) <= bandTol)
                return a.Bounds.X.CompareTo(b.Bounds.X);
            return midAY.CompareTo(midBY);
        });
    }

    private static OcrLineBox BuildLineBox(List<OcrWordBox> words)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        var sb = new System.Text.StringBuilder(words.Count * 6);

        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (w.Bounds.X < minX) minX = w.Bounds.X;
            if (w.Bounds.Y < minY) minY = w.Bounds.Y;
            if (w.Bounds.Right > maxX) maxX = w.Bounds.Right;
            if (w.Bounds.Bottom > maxY) maxY = w.Bounds.Bottom;

            if (i > 0 && BigBangTokenizer.NeedsSpace(words[i - 1].Text, w.Text))
                sb.Append(' ');
            sb.Append(w.Text);
        }

        var bounds = new OcrRect(minX, minY, Math.Max(8, maxX - minX), Math.Max(12, maxY - minY));
        return new OcrLineBox(sb.ToString(), bounds, words);
    }

    private static OcrEngine? ResolveEngine()
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is not null)
            return engine;

        var langs = OcrEngine.AvailableRecognizerLanguages;
        if (langs.Count > 0)
            return OcrEngine.TryCreateFromLanguage(langs[0]);

        return null;
    }
}
