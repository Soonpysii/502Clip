using System.Runtime.CompilerServices;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// High-speed unsafe fixed-point BT.709 color conversion (BGRA32 <-> NV12) and fast tile hashing/blitting.
/// Strictly isolated inside Native/RemoteDesktop to keep 60fps 2K/4K memory bandwidth minimal with zero GC churn.
/// </summary>
public static unsafe class PixelColorConverter
{
    public static int GetNv12BufferSize(int width, int height)
    {
        int evenW = Math.Max(2, width & ~1);
        int evenH = Math.Max(2, height & ~1);
        return evenW * evenH + (evenW * evenH) / 2;
    }

    /// <summary>
    /// Converts top-down BGRA32 pixels into planar NV12 (Y plane + interleaved UV plane) using BT.709 studio-range integer math.
    /// Processes 2x2 pixel blocks for clean chroma subsampling.
    /// </summary>
    public static void BgraToNv12(byte[] bgra, int width, int height, int bgraStride, byte[] nv12)
    {
        int evenW = width & ~1;
        int evenH = height & ~1;
        if (evenW <= 0 || evenH <= 0) return;

        int yPlaneSize = evenW * evenH;
        if (nv12.Length < yPlaneSize + yPlaneSize / 2)
            throw new ArgumentException("NV12 destination buffer too small.", nameof(nv12));

        fixed (byte* pSrcBase = bgra)
        fixed (byte* pDstBase = nv12)
        {
            byte* pYBase = pDstBase;
            byte* pUvBase = pDstBase + yPlaneSize;

            for (int y = 0; y < evenH; y += 2)
            {
                byte* row0 = pSrcBase + y * bgraStride;
                byte* row1 = row0 + bgraStride;
                byte* yRow0 = pYBase + y * evenW;
                byte* yRow1 = yRow0 + evenW;
                byte* uvRow = pUvBase + (y >> 1) * evenW;

                for (int x = 0; x < evenW; x += 2)
                {
                    int off0 = x << 2;
                    int off1 = off0 + 4;

                    int b00 = row0[off0], g00 = row0[off0 + 1], r00 = row0[off0 + 2];
                    int b01 = row0[off1], g01 = row0[off1 + 1], r01 = row0[off1 + 2];
                    int b10 = row1[off0], g10 = row1[off0 + 1], r10 = row1[off0 + 2];
                    int b11 = row1[off1], g11 = row1[off1 + 1], r11 = row1[off1 + 2];

                    yRow0[x]     = (byte)(((47 * r00 + 157 * g00 + 16 * b00 + 128) >> 8) + 16);
                    yRow0[x + 1] = (byte)(((47 * r01 + 157 * g01 + 16 * b01 + 128) >> 8) + 16);
                    yRow1[x]     = (byte)(((47 * r10 + 157 * g10 + 16 * b10 + 128) >> 8) + 16);
                    yRow1[x + 1] = (byte)(((47 * r11 + 157 * g11 + 16 * b11 + 128) >> 8) + 16);

                    int rAvg = (r00 + r01 + r10 + r11 + 2) >> 2;
                    int gAvg = (g00 + g01 + g10 + g11 + 2) >> 2;
                    int bAvg = (b00 + b01 + b10 + b11 + 2) >> 2;

                    int u = ((-26 * rAvg - 87 * gAvg + 112 * bAvg + 128) >> 8) + 128;
                    int v = ((112 * rAvg - 102 * gAvg - 10 * bAvg + 128) >> 8) + 128;

                    uvRow[x]     = ClampByte(u);
                    uvRow[x + 1] = ClampByte(v);
                }
            }
        }
    }

    /// <summary>
    /// Converts planar NV12 into top-down BGRA32 using BT.709 integer math.
    /// Supports decoded surfaces whose stride or plane height is padded to macroblock multiples (e.g. 16px).
    /// </summary>
    public static void Nv12ToBgra(
        byte[] nv12,
        int width,
        int height,
        int nv12Stride,
        int uvPlaneOffset,
        byte[] bgra,
        int bgraStride)
    {
        if (width <= 0 || height <= 0) return;

        fixed (byte* pSrcBase = nv12)
        fixed (byte* pDstBase = bgra)
        {
            Nv12PtrToBgraPtr(pSrcBase, width, height, nv12Stride, uvPlaneOffset, pDstBase, bgraStride);
        }
    }

    public static void Nv12PtrToBgraPtr(
        byte* pNv12,
        int width,
        int height,
        int nv12Stride,
        int uvPlaneOffset,
        byte* pBgra,
        int bgraStride)
    {
        byte* pUvBase = pNv12 + uvPlaneOffset;
        int evenW = width & ~1;

        for (int y = 0; y < height; y++)
        {
            byte* yRow = pNv12 + y * nv12Stride;
            byte* uvRow = pUvBase + (y >> 1) * nv12Stride;
            byte* dst = pBgra + y * bgraStride;

            for (int x = 0; x < evenW; x += 2)
            {
                int d = uvRow[x] - 128;
                int e = uvRow[x + 1] - 128;

                int rAdd = 459 * e + 128;
                int gAdd = -55 * d - 136 * e + 128;
                int bAdd = 541 * d + 128;

                int c0 = 298 * (yRow[x] - 16);
                int off0 = x << 2;
                dst[off0]     = ClampByte((c0 + bAdd) >> 8);
                dst[off0 + 1] = ClampByte((c0 + gAdd) >> 8);
                dst[off0 + 2] = ClampByte((c0 + rAdd) >> 8);
                dst[off0 + 3] = 255;

                int c1 = 298 * (yRow[x + 1] - 16);
                int off1 = off0 + 4;
                dst[off1]     = ClampByte((c1 + bAdd) >> 8);
                dst[off1 + 1] = ClampByte((c1 + gAdd) >> 8);
                dst[off1 + 2] = ClampByte((c1 + rAdd) >> 8);
                dst[off1 + 3] = 255;
            }

            if ((width & 1) != 0)
            {
                int x = evenW;
                int d = uvRow[Math.Max(0, x - 2)] - 128;
                int e = uvRow[Math.Max(1, x - 1)] - 128;
                int c = 298 * (yRow[x] - 16);
                int off = x << 2;
                dst[off]     = ClampByte((c + 541 * d + 128) >> 8);
                dst[off + 1] = ClampByte((c - 55 * d - 136 * e + 128) >> 8);
                dst[off + 2] = ClampByte((c + 459 * e + 128) >> 8);
                dst[off + 3] = 255;
            }
        }
    }

    /// <summary>
    /// Fast 64-bit FNV/WyHash-style tile checksum for 64x64 dirty-block detection (ignores alpha byte).
    /// </summary>
    public static ulong HashTileBgra(byte[] bgra, int stride, int x, int y, int w, int h)
    {
        ulong hash = 14695981039346656037UL;
        fixed (byte* pBase = bgra)
        {
            for (int row = 0; row < h; row++)
            {
                byte* p = pBase + (y + row) * stride + (x << 2);
                int pairs = w >> 1;
                ulong* p64 = (ulong*)p;
                for (int i = 0; i < pairs; i++)
                {
                    // Mask out alpha channels (bytes 3 and 7) so uninitialized alpha never causes false dirty tiles
                    ulong v = p64[i] & 0x00FFFFFF00FFFFFFUL;
                    hash ^= v;
                    hash *= 1099511628211UL;
                }
                if ((w & 1) != 0)
                {
                    uint v32 = *(uint*)(p + (pairs << 3)) & 0x00FFFFFFU;
                    hash ^= v32;
                    hash *= 1099511628211UL;
                }
            }
        }
        return hash;
    }

    public static void CopyBgraToUnmanaged(byte[] srcBgra, int srcStride, IntPtr dstPtr, int dstStride, int width, int height)
    {
        int rowBytes = width << 2;
        fixed (byte* pSrcBase = srcBgra)
        {
            byte* pDstBase = (byte*)dstPtr;
            if (srcStride == dstStride && srcStride == rowBytes)
            {
                Buffer.MemoryCopy(pSrcBase, pDstBase, (long)height * rowBytes, (long)height * rowBytes);
                return;
            }
            for (int y = 0; y < height; y++)
            {
                Buffer.MemoryCopy(pSrcBase + y * srcStride, pDstBase + y * dstStride, rowBytes, rowBytes);
            }
        }
    }

    public static void CopyRectBgraToUnmanaged(
        byte[] srcBgra, int srcStride,
        IntPtr dstPtr, int dstStride,
        int x, int y, int w, int h)
    {
        int rowBytes = w << 2;
        fixed (byte* pSrcBase = srcBgra)
        {
            byte* pDstBase = (byte*)dstPtr;
            for (int row = 0; row < h; row++)
            {
                int offSrc = (y + row) * srcStride + (x << 2);
                int offDst = (y + row) * dstStride + (x << 2);
                Buffer.MemoryCopy(pSrcBase + offSrc, pDstBase + offDst, rowBytes, rowBytes);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(int value) =>
        value <= 0 ? (byte)0 : (value >= 255 ? (byte)255 : (byte)value);
}
