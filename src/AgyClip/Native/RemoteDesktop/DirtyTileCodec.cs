using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using AgyClip.Models;
using AgyClip.Services.RemoteDesktop;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// Hybrid 4:4:4 RGB dirty-tile codec serving two critical roles:
/// 1) Smart Hybrid 250ms idle settle patch: lossless BGR24 Deflate tiles restoring 100% razor-sharp text &amp; PLC ladder diagrams over H.264 4:2:0.
/// 2) Crisp RGB 4:4:4 mode &amp; Tier-3 bulletproof fallback: adaptive per-strip lossless BGR24 (UI/text/code) + fast JPEG q=88 (photo/video).
/// </summary>
public static unsafe class DirtyTileCodec
{
    public const int TileSize = 64;
    private const int MaxMergedStripTiles = 4; // up to 256x64 strips for optimal Deflate ratio

    private static readonly Lazy<ImageCodecInfo?> JpegCodec = new(() =>
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid));

    public static RemoteTileBatchMessage EncodeDirtyRects(
        uint frameSeq,
        byte[] bgra,
        int width,
        int height,
        int stride,
        byte monitorIndex,
        IReadOnlyList<Rectangle> dirtyRects,
        bool losslessOnly)
    {
        var batch = new RemoteTileBatchMessage
        {
            FrameSeq = frameSeq,
            FrameWidth = (ushort)Math.Min(ushort.MaxValue, width),
            FrameHeight = (ushort)Math.Min(ushort.MaxValue, height),
            MonitorIndex = monitorIndex
        };

        if (width <= 0 || height <= 0 || dirtyRects is null || dirtyRects.Count == 0)
            return batch;

        int cols = (width + TileSize - 1) / TileSize;
        int rows = (height + TileSize - 1) / TileSize;
        var grid = new bool[rows * cols];
        bool anyDirty = false;

        for (int i = 0; i < dirtyRects.Count; i++)
        {
            var r = dirtyRects[i];
            int x0 = Math.Max(0, r.Left);
            int y0 = Math.Max(0, r.Top);
            int x1 = Math.Min(width, r.Right);
            int y1 = Math.Min(height, r.Bottom);
            if (x1 <= x0 || y1 <= y0) continue;

            int c0 = x0 / TileSize;
            int c1 = (x1 - 1) / TileSize;
            int r0 = y0 / TileSize;
            int r1 = (y1 - 1) / TileSize;

            for (int ry = r0; ry <= r1; ry++)
            {
                int rowBase = ry * cols;
                for (int cx = c0; cx <= c1; cx++)
                {
                    grid[rowBase + cx] = true;
                    anyDirty = true;
                }
            }
        }

        if (!anyDirty)
            return batch;

        var strips = new List<(int X, int Y, int W, int H)>(rows * cols);
        for (int ry = 0; ry < rows; ry++)
        {
            int rowBase = ry * cols;
            int cx = 0;
            while (cx < cols)
            {
                if (!grid[rowBase + cx]) { cx++; continue; }

                int runStart = cx;
                int runCount = 0;
                while (cx < cols && grid[rowBase + cx] && runCount < MaxMergedStripTiles)
                {
                    cx++;
                    runCount++;
                }

                int px = runStart * TileSize;
                int py = ry * TileSize;
                int pw = Math.Min(runCount * TileSize, width - px);
                int ph = Math.Min(TileSize, height - py);
                if (pw <= 0 || ph <= 0) continue;

                strips.Add((px, py, pw, ph));
            }
        }

        if (strips.Count == 0)
            return batch;

        var encodedTiles = new RemoteEncodedTile[strips.Count];
        if (strips.Count >= 8 && Environment.ProcessorCount > 1)
        {
            Parallel.For(
                0,
                strips.Count,
                () => new byte[MaxMergedStripTiles * TileSize * TileSize * 3],
                (i, _, threadScratch) =>
                {
                    var s = strips[i];
                    encodedTiles[i] = EncodeStrip(bgra, stride, s.X, s.Y, s.W, s.H, threadScratch, losslessOnly);
                    return threadScratch;
                },
                _ => { });
        }
        else
        {
            var rawBgr = new byte[MaxMergedStripTiles * TileSize * TileSize * 3];
            for (int i = 0; i < strips.Count; i++)
            {
                var s = strips[i];
                encodedTiles[i] = EncodeStrip(bgra, stride, s.X, s.Y, s.W, s.H, rawBgr, losslessOnly);
            }
        }

        batch.Tiles.AddRange(encodedTiles);
        return batch;
    }

    private static RemoteEncodedTile EncodeStrip(
        byte[] bgra,
        int stride,
        int x,
        int y,
        int w,
        int h,
        byte[] scratchBgr,
        bool losslessOnly)
    {
        int rawLen = w * h * 3;
        int gradientTransitions = PackBgr24AndMeasureComplexity(bgra, stride, x, y, w, h, scratchBgr);

        // Lossless Deflate BGR24 first
        byte[] deflated = CompressDeflate(scratchBgr, rawLen);

        // For non-lossless mode (Crisp RGB / fallback), if block is high-entropy photo/video and Deflate didn't compress well, use fast JPEG q=88
        if (!losslessOnly &&
            JpegCodec.Value is not null &&
            gradientTransitions > (w * h) / 4 &&
            deflated.Length > rawLen / 3)
        {
            byte[]? jpeg = TryEncodeJpeg(bgra, stride, x, y, w, h, quality: 88);
            if (jpeg is not null && jpeg.Length < deflated.Length)
            {
                return new RemoteEncodedTile
                {
                    X = (ushort)x,
                    Y = (ushort)y,
                    Width = (ushort)w,
                    Height = (ushort)h,
                    Encoding = RemoteTileEncoding.Jpeg,
                    Data = jpeg
                };
            }
        }

        return new RemoteEncodedTile
        {
            X = (ushort)x,
            Y = (ushort)y,
            Width = (ushort)w,
            Height = (ushort)h,
            Encoding = RemoteTileEncoding.DeflateBgr24,
            Data = deflated
        };
    }

    public static void DecodeAndApplyBatch(
        RemoteTileBatchMessage batch,
        byte[] targetBgra,
        int targetWidth,
        int targetHeight,
        int targetStride,
        List<Rectangle>? dirtyRectsOut = null)
    {
        if (batch is null || batch.Tiles.Count == 0) return;
        byte[] scratchBgr = new byte[MaxMergedStripTiles * TileSize * TileSize * 3];

        for (int i = 0; i < batch.Tiles.Count; i++)
        {
            var tile = batch.Tiles[i];
            if (tile.Width == 0 || tile.Height == 0 || tile.Data.Length == 0) continue;
            if (tile.X >= targetWidth || tile.Y >= targetHeight) continue;

            int copyW = Math.Min((int)tile.Width, targetWidth - tile.X);
            int copyH = Math.Min((int)tile.Height, targetHeight - tile.Y);
            if (copyW <= 0 || copyH <= 0) continue;

            if (tile.Encoding == RemoteTileEncoding.DeflateBgr24)
            {
                int expected = tile.Width * tile.Height * 3;
                if (scratchBgr.Length < expected) scratchBgr = new byte[expected];
                int decoded = DecompressDeflate(tile.Data, scratchBgr, expected);
                if (decoded < expected) continue;

                UnpackBgr24ToBgra(scratchBgr, tile.Width, targetBgra, targetStride, tile.X, tile.Y, copyW, copyH);
                dirtyRectsOut?.Add(new Rectangle(tile.X, tile.Y, copyW, copyH));
            }
            else if (tile.Encoding == RemoteTileEncoding.Jpeg)
            {
                if (TryDecodeJpegToBgra(tile.Data, targetBgra, targetStride, tile.X, tile.Y, copyW, copyH))
                    dirtyRectsOut?.Add(new Rectangle(tile.X, tile.Y, copyW, copyH));
            }
        }
    }

    private static int PackBgr24AndMeasureComplexity(
        byte[] bgra, int stride, int x, int y, int w, int h, byte[] dstBgr)
    {
        int transitions = 0;
        fixed (byte* pSrcBase = bgra)
        fixed (byte* pDstBase = dstBgr)
        {
            byte* pDst = pDstBase;
            for (int row = 0; row < h; row++)
            {
                byte* pSrc = pSrcBase + (y + row) * stride + (x << 2);
                int prevB = pSrc[0], prevG = pSrc[1], prevR = pSrc[2];
                for (int col = 0; col < w; col++)
                {
                    int b = pSrc[0], g = pSrc[1], r = pSrc[2];
                    pDst[0] = (byte)b;
                    pDst[1] = (byte)g;
                    pDst[2] = (byte)r;

                    if (Math.Abs(b - prevB) + Math.Abs(g - prevG) + Math.Abs(r - prevR) > 12)
                        transitions++;
                    prevB = b; prevG = g; prevR = r;

                    pSrc += 4;
                    pDst += 3;
                }
            }
        }
        return transitions;
    }

    private static void UnpackBgr24ToBgra(
        byte[] srcBgr, int tileWidth,
        byte[] targetBgra, int targetStride,
        int x, int y, int copyW, int copyH)
    {
        int srcRowBytes = tileWidth * 3;
        fixed (byte* pSrcBase = srcBgr)
        fixed (byte* pDstBase = targetBgra)
        {
            for (int row = 0; row < copyH; row++)
            {
                byte* pSrc = pSrcBase + row * srcRowBytes;
                byte* pDst = pDstBase + (y + row) * targetStride + (x << 2);
                for (int col = 0; col < copyW; col++)
                {
                    pDst[0] = pSrc[0];
                    pDst[1] = pSrc[1];
                    pDst[2] = pSrc[2];
                    pDst[3] = 255;
                    pSrc += 3;
                    pDst += 4;
                }
            }
        }
    }

    private static byte[] CompressDeflate(byte[] src, int length)
    {
        using var ms = new MemoryStream(length / 2);
        using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            ds.Write(src, 0, length);
        return ms.ToArray();
    }

    private static int DecompressDeflate(byte[] compressed, byte[] dst, int expectedLength)
    {
        using var input = new MemoryStream(compressed, writable: false);
        using var ds = new DeflateStream(input, CompressionMode.Decompress);
        int total = 0;
        while (total < expectedLength)
        {
            int n = ds.Read(dst, total, expectedLength - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static byte[]? TryEncodeJpeg(byte[] bgra, int stride, int x, int y, int w, int h, long quality)
    {
        try
        {
            var codec = JpegCodec.Value;
            if (codec is null) return null;

            using var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                int rowBytes = w << 2;
                fixed (byte* pSrcBase = bgra)
                {
                    byte* pDstBase = (byte*)bd.Scan0;
                    for (int row = 0; row < h; row++)
                    {
                        Buffer.MemoryCopy(
                            pSrcBase + (y + row) * stride + (x << 2),
                            pDstBase + row * bd.Stride,
                            rowBytes,
                            rowBytes);
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(bd);
            }

            using var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(Encoder.Quality, quality);
            using var ms = new MemoryStream(w * h / 2);
            bmp.Save(ms, codec, ep);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static bool TryDecodeJpegToBgra(
        byte[] jpegData, byte[] targetBgra, int targetStride,
        int x, int y, int copyW, int copyH)
    {
        try
        {
            using var ms = new MemoryStream(jpegData, writable: false);
            using var bmp = new Bitmap(ms);
            int bw = Math.Min(copyW, bmp.Width);
            int bh = Math.Min(copyH, bmp.Height);
            var bd = bmp.LockBits(new Rectangle(0, 0, bw, bh), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = bw << 2;
                fixed (byte* pDstBase = targetBgra)
                {
                    byte* pSrcBase = (byte*)bd.Scan0;
                    for (int row = 0; row < bh; row++)
                    {
                        byte* pSrc = pSrcBase + row * bd.Stride;
                        byte* pDst = pDstBase + (y + row) * targetStride + (x << 2);
                        Buffer.MemoryCopy(pSrc, pDst, rowBytes, rowBytes);
                        // Ensure opaque alpha
                        for (int c = 3; c < rowBytes; c += 4)
                            pDst[c] = 255;
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(bd);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
