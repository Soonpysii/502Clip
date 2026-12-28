using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace AgyClip.Native.RemoteDesktop;

/// <summary>
/// High-speed unsafe fixed-point BT.709 color conversion (BGRA32 <-> NV12) and fast tile hashing/blitting.
/// Parallelized across horizontal row bands for 720p/1080p/2K/4K frames so color conversion stays under ~2ms
/// with zero per-frame heap allocations.
/// </summary>
public static unsafe class PixelColorConverter
{
    private const int ParallelHeightThreshold = 360;
    private const int RowsPerBand = 64;

    public static int GetNv12BufferSize(int width, int height)
    {
        int evenW = Math.Max(2, width & ~1);
        int evenH = Math.Max(2, height & ~1);
        return evenW * evenH + (evenW * evenH) / 2;
    }

    /// <summary>
    /// Converts top-down BGRA32 pixels into planar NV12 (Y plane + interleaved UV plane) using BT.709 studio-range integer math.
    /// Processes 2x2 pixel blocks across parallel CPU row bands for clean, low-latency chroma subsampling.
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
            IntPtr srcIntPtr = (IntPtr)pSrcBase;
            IntPtr yIntPtr = (IntPtr)pDstBase;
            IntPtr uvIntPtr = (IntPtr)(pDstBase + yPlaneSize);

            if (evenH >= ParallelHeightThreshold && Environment.ProcessorCount > 1)
            {
                int bandCount = (evenH + RowsPerBand - 1) / RowsPerBand;
                Parallel.For(0, bandCount, band =>
                {
                    int yStart = band * RowsPerBand;
                    int yEnd = Math.Min(evenH, yStart + RowsPerBand);
                    ConvertBgraToNv12Band((byte*)srcIntPtr, (byte*)yIntPtr, (byte*)uvIntPtr, evenW, bgraStride, yStart, yEnd);
                });
            }
            else
            {
                ConvertBgraToNv12Band(pSrcBase, pDstBase, pDstBase + yPlaneSize, evenW, bgraStride, 0, evenH);
            }
        }
    }

    private static void ConvertBgraToNv12Band(
        byte* pSrcBase,
        byte* pYBase,
        byte* pUvBase,
        int evenW,
        int bgraStride,
        int yStart,
        int yEnd)
    {
        for (int y = yStart; y < yEnd; y += 2)
        {
            byte* row0 = pSrcBase + y * bgraStride;
            byte* row1 = row0 + bgraStride;
            byte* yRow0 = pYBase + y * evenW;
            byte* yRow1 = yRow0 + evenW;
            byte* uvRow = pUvBase + (y >> 1) * evenW;

            byte* s0 = row0;
            byte* s1 = row1;
            for (int x = 0; x < evenW; x += 2)
            {
                int b00 = s0[0], g00 = s0[1], r00 = s0[2];
                int b01 = s0[4], g01 = s0[5], r01 = s0[6];
                int b10 = s1[0], g10 = s1[1], r10 = s1[2];
                int b11 = s1[4], g11 = s1[5], r11 = s1[6];
                s0 += 8;
                s1 += 8;

                yRow0[x]     = (byte)(((47 * r00 + 157 * g00 + 16 * b00 + 128) >> 8) + 16);
                yRow0[x + 1] = (byte)(((47 * r01 + 157 * g01 + 16 * b01 + 128) >> 8) + 16);
                yRow1[x]     = (byte)(((47 * r10 + 157 * g10 + 16 * b10 + 128) >> 8) + 16);
                yRow1[x + 1] = (byte)(((47 * r11 + 157 * g11 + 16 * b11 + 128) >> 8) + 16);

                int rAvg = (r00 + r01 + r10 + r11 + 2) >> 2;
                int gAvg = (g00 + g01 + g10 + g11 + 2) >> 2;
                int bAvg = (b00 + b01 + b10 + b11 + 2) >> 2;

                int u = ((-26 * rAvg - 87 * gAvg + 112 * bAvg + 128) >> 8) + 128;
                int v = ((112 * rAvg - 102 * gAvg - 10 * bAvg + 128) >> 8) + 128;

                ComputeClearTypeSafeRowUv(row0, x, evenW, out float u0, out float v0);
                ComputeClearTypeSafeRowUv(row1, x, evenW, out float u1, out float v1);
                if (u0 != float.MinValue && u1 != float.MinValue)
                {
                    u = (int)Math.Round(0.5f * (u0 + u1) + 128f);
                    v = (int)Math.Round(0.5f * (v0 + v1) + 128f);
                }

                uvRow[x]     = ClampByte(u);
                uvRow[x + 1] = ClampByte(v);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeClearTypeSafeRowUv(byte* row, int bx, int width, out float outU, out float outV)
    {
        int maxX = width - 1;
        float maxCool = 0f;
        float maxWarm = 0f;
        float wideSumU = 0f;
        float wideSumV = 0f;
        float baseU = 0f;
        float baseV = 0f;

        for (int k = -2; k <= 3; k++)
        {
            int sx = bx + k;
            if (sx < 0) sx = 0;
            else if (sx > maxX) sx = maxX;

            byte* p = row + (sx << 2);
            int b = p[0], g = p[1], r = p[2];
            float dU = (-26 * r - 87 * g + 112 * b) * (1f / 256f);
            float dV = (112 * r - 102 * g - 10 * b) * (1f / 256f);
            wideSumU += dU;
            wideSumV += dV;
            if (k == 0 || k == 1)
            {
                baseU += dU;
                baseV += dV;
            }

            if (dU > 2.55f && dV < 5.1f)
            {
                float cool = (dU - dV) * 0.5f;
                if (cool > maxCool) maxCool = cool;
            }
            if (dU < -2.55f && dV > -5.1f)
            {
                float warm = (dV - dU) * 0.5f;
                if (warm > maxWarm) maxWarm = warm;
            }
        }

        float dipole = Math.Min(maxCool, maxWarm);
        if (dipole <= 5.1f)
        {
            outU = float.MinValue;
            outV = float.MinValue;
            return;
        }

        float t = dipole >= 17.85f ? 1f : (dipole - 5.1f) / (17.85f - 5.1f);
        t = t * t * (3f - 2f * t);
        baseU *= 0.5f;
        baseV *= 0.5f;
        float wideU = wideSumU * (1f / 6f);
        float wideV = wideSumV * (1f / 6f);
        outU = baseU + (wideU - baseU) * t;
        outV = baseV + (wideV - baseV) * t;
    }

    /// <summary>
    /// Converts planar NV12 into top-down BGRA32 using BT.709 integer math.
    /// Supports decoded surfaces whose stride or plane height is padded to macroblock multiples (e.g. 1080 -> 1088).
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
        if (width <= 0 || height <= 0) return;
        int evenW = width & ~1;

        if (height >= ParallelHeightThreshold && Environment.ProcessorCount > 1)
        {
            IntPtr nv12Ptr = (IntPtr)pNv12;
            IntPtr uvPtr = (IntPtr)(pNv12 + uvPlaneOffset);
            IntPtr bgraPtr = (IntPtr)pBgra;
            int bandCount = (height + RowsPerBand - 1) / RowsPerBand;

            Parallel.For(0, bandCount, band =>
            {
                int yStart = band * RowsPerBand;
                int yEnd = Math.Min(height, yStart + RowsPerBand);
                ConvertNv12ToBgraBand((byte*)nv12Ptr, (byte*)uvPtr, (byte*)bgraPtr, width, evenW, nv12Stride, bgraStride, yStart, yEnd);
            });
        }
        else
        {
            ConvertNv12ToBgraBand(pNv12, pNv12 + uvPlaneOffset, pBgra, width, evenW, nv12Stride, bgraStride, 0, height);
        }
    }

    private static void ConvertNv12ToBgraBand(
        byte* pYBase,
        byte* pUvBase,
        byte* pBgraBase,
        int width,
        int evenW,
        int nv12Stride,
        int bgraStride,
        int yStart,
        int yEnd)
    {
        bool oddWidth = (width & 1) != 0;
        for (int y = yStart; y < yEnd; y++)
        {
            byte* yRow = pYBase + y * nv12Stride;
            byte* uvRow = pUvBase + (y >> 1) * nv12Stride;
            uint* dst32 = (uint*)(pBgraBase + y * bgraStride);

            for (int x = 0; x < evenW; x += 2)
            {
                int d = uvRow[x] - 128;
                int e = uvRow[x + 1] - 128;

                int rAdd = 459 * e + 128;
                int gAdd = -55 * d - 136 * e + 128;
                int bAdd = 541 * d + 128;

                int c0 = 298 * (yRow[x] - 16);
                uint b0 = ClampByte((c0 + bAdd) >> 8);
                uint g0 = ClampByte((c0 + gAdd) >> 8);
                uint r0 = ClampByte((c0 + rAdd) >> 8);
                dst32[x] = 0xFF000000U | (r0 << 16) | (g0 << 8) | b0;

                int c1 = 298 * (yRow[x + 1] - 16);
                uint b1 = ClampByte((c1 + bAdd) >> 8);
                uint g1 = ClampByte((c1 + gAdd) >> 8);
                uint r1 = ClampByte((c1 + rAdd) >> 8);
                dst32[x + 1] = 0xFF000000U | (r1 << 16) | (g1 << 8) | b1;
            }

            if (oddWidth)
            {
                int x = evenW;
                int d = uvRow[Math.Max(0, x - 2)] - 128;
                int e = uvRow[Math.Max(1, x - 1)] - 128;
                int c = 298 * (yRow[x] - 16);
                uint b = ClampByte((c + 541 * d + 128) >> 8);
                uint g = ClampByte((c - 55 * d - 136 * e + 128) >> 8);
                uint r = ClampByte((c + 459 * e + 128) >> 8);
                dst32[x] = 0xFF000000U | (r << 16) | (g << 8) | b;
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
    private static byte ClampByte(int value)
    {
        if ((uint)value <= 255U) return (byte)value;
        return value < 0 ? (byte)0 : (byte)255;
    }
}
