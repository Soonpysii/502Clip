using System.Text;

namespace AgyClip.Services;

/// <summary>
/// Pure managed ISO/IEC 18004 Byte-mode QR Code encoder (Versions 1-10, Error Correction Level M,
/// up to 213 UTF-8 bytes) with zero WPF or third-party dependencies.
/// </summary>
public static class QrCodeEncoder
{
    private readonly struct VersionSpec
    {
        public readonly int Version;
        public readonly int MaxBytes;
        public readonly int TotalDataCodewords;
        public readonly int EcCodewordsPerBlock;
        public readonly int ShortBlocks;
        public readonly int ShortDataLen;
        public readonly int LongBlocks;
        public readonly int LongDataLen;
        public readonly int[] AlignmentCenters;

        public VersionSpec(
            int version,
            int maxBytes,
            int totalDataCodewords,
            int ecCodewordsPerBlock,
            int shortBlocks,
            int shortDataLen,
            int longBlocks,
            int longDataLen,
            int[] alignmentCenters)
        {
            Version = version;
            MaxBytes = maxBytes;
            TotalDataCodewords = totalDataCodewords;
            EcCodewordsPerBlock = ecCodewordsPerBlock;
            ShortBlocks = shortBlocks;
            ShortDataLen = shortDataLen;
            LongBlocks = longBlocks;
            LongDataLen = longDataLen;
            AlignmentCenters = alignmentCenters;
        }
    }

    // ISO/IEC 18004 Table 7 & Table 9 (Error Correction Level M, Byte mode)
    private static readonly VersionSpec[] Specs =
    {
        new(1,  14,  16, 10, 1, 16, 0,  0, Array.Empty<int>()),
        new(2,  26,  28, 16, 1, 28, 0,  0, new[] { 6, 18 }),
        new(3,  42,  44, 26, 1, 44, 0,  0, new[] { 6, 22 }),
        new(4,  62,  64, 18, 2, 32, 0,  0, new[] { 6, 26 }),
        new(5,  84,  86, 24, 2, 43, 0,  0, new[] { 6, 30 }),
        new(6, 106, 108, 16, 4, 27, 0,  0, new[] { 6, 34 }),
        new(7, 122, 124, 18, 4, 31, 0,  0, new[] { 6, 22, 38 }),
        new(8, 152, 154, 22, 2, 38, 2, 39, new[] { 6, 24, 42 }),
        new(9, 180, 182, 22, 3, 36, 2, 37, new[] { 6, 26, 46 }),
        new(10, 213, 216, 26, 4, 43, 1, 44, new[] { 6, 28, 50 })
    };

    public static bool[,] Encode(string text)
    {
        if (text is null) throw new ArgumentNullException(nameof(text));
        byte[] payload = Encoding.UTF8.GetBytes(text);

        VersionSpec? chosen = null;
        foreach (var s in Specs)
        {
            if (payload.Length <= s.MaxBytes)
            {
                chosen = s;
                break;
            }
        }
        if (chosen is null)
            throw new ArgumentException($"QR payload too long ({payload.Length} bytes, max 213).", nameof(text));

        var spec = chosen.Value;
        byte[] dataCodewords = BuildDataCodewords(payload, spec);
        byte[] allCodewords = AddEccAndInterleave(dataCodewords, spec);

        int size = 17 + 4 * spec.Version;
        bool[,] modules = new bool[size, size];
        bool[,] isFunction = new bool[size, size];

        DrawFunctionPatterns(modules, isFunction, spec, size);
        DrawCodewords(modules, isFunction, allCodewords, size);

        int bestMask = 0;
        int bestPenalty = int.MaxValue;
        bool[,] bestModules = new bool[size, size];

        for (int mask = 0; mask < 8; mask++)
        {
            bool[,] candidate = (bool[,])modules.Clone();
            ApplyMask(candidate, isFunction, size, mask);
            DrawFormatBits(candidate, isFunction, size, mask);
            int penalty = ComputePenalty(candidate, size);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                bestMask = mask;
                bestModules = candidate;
            }
        }

        _ = bestMask;
        return bestModules;
    }

    private static byte[] BuildDataCodewords(byte[] payload, VersionSpec spec)
    {
        int capacityBits = spec.TotalDataCodewords * 8;
        var bits = new List<bool>(capacityBits);

        // Mode indicator for Byte mode: 0100
        AppendBits(bits, 0b0100, 4);
        // Character count indicator: 8 bits for versions 1-9, 16 bits for version 10
        int countBits = spec.Version <= 9 ? 8 : 16;
        AppendBits(bits, payload.Length, countBits);

        foreach (byte b in payload)
            AppendBits(bits, b, 8);

        // Terminator (up to 4 zero bits)
        int terminator = Math.Min(4, capacityBits - bits.Count);
        AppendBits(bits, 0, terminator);

        // Pad to byte boundary
        int rem = bits.Count % 8;
        if (rem != 0)
            AppendBits(bits, 0, 8 - rem);

        byte[] result = new byte[spec.TotalDataCodewords];
        int byteCount = bits.Count / 8;
        for (int i = 0; i < byteCount; i++)
        {
            int val = 0;
            for (int j = 0; j < 8; j++)
                val = (val << 1) | (bits[i * 8 + j] ? 1 : 0);
            result[i] = (byte)val;
        }

        // Pad codewords alternating 0xEC, 0x11
        for (int i = byteCount; i < result.Length; i++)
            result[i] = ((i - byteCount) & 1) == 0 ? (byte)0xEC : (byte)0x11;

        return result;
    }

    private static void AppendBits(List<bool> bits, int value, int length)
    {
        for (int i = length - 1; i >= 0; i--)
            bits.Add(((value >> i) & 1) != 0);
    }

    private static byte[] AddEccAndInterleave(byte[] data, VersionSpec spec)
    {
        int numBlocks = spec.ShortBlocks + spec.LongBlocks;
        byte[] divisor = RsComputeDivisor(spec.EcCodewordsPerBlock);
        var dataBlocks = new byte[numBlocks][];
        var eccBlocks = new byte[numBlocks][];

        int offset = 0;
        for (int i = 0; i < numBlocks; i++)
        {
            int len = i < spec.ShortBlocks ? spec.ShortDataLen : spec.LongDataLen;
            var block = new byte[len];
            Buffer.BlockCopy(data, offset, block, 0, len);
            offset += len;
            dataBlocks[i] = block;
            eccBlocks[i] = RsComputeRemainder(block, divisor);
        }

        int totalCodewords = spec.TotalDataCodewords + numBlocks * spec.EcCodewordsPerBlock;
        var result = new byte[totalCodewords];
        int outIdx = 0;
        int maxDataLen = spec.LongBlocks > 0 ? spec.LongDataLen : spec.ShortDataLen;

        for (int i = 0; i < maxDataLen; i++)
        {
            for (int b = 0; b < numBlocks; b++)
            {
                if (i < dataBlocks[b].Length)
                    result[outIdx++] = dataBlocks[b][i];
            }
        }

        for (int i = 0; i < spec.EcCodewordsPerBlock; i++)
        {
            for (int b = 0; b < numBlocks; b++)
                result[outIdx++] = eccBlocks[b][i];
        }

        return result;
    }

    private static byte[] RsComputeDivisor(int degree)
    {
        byte[] result = new byte[degree];
        result[degree - 1] = 1;

        int root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                result[j] = RsMultiply(result[j], root);
                if (j + 1 < degree)
                    result[j] ^= result[j + 1];
            }
            root = RsMultiply(root, 0x02);
        }
        return result;
    }

    private static byte[] RsComputeRemainder(byte[] data, byte[] divisor)
    {
        byte[] result = new byte[divisor.Length];
        foreach (byte b in data)
        {
            int factor = b ^ result[0];
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[result.Length - 1] = 0;
            for (int i = 0; i < result.Length; i++)
                result[i] ^= RsMultiply(divisor[i], factor);
        }
        return result;
    }

    private static byte RsMultiply(int x, int y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    private static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, VersionSpec spec, int size)
    {
        // Timing patterns
        for (int i = 0; i < size; i++)
        {
            SetFunc(modules, isFunction, 6, i, (i & 1) == 0);
            SetFunc(modules, isFunction, i, 6, (i & 1) == 0);
        }

        // Three finder patterns with 1-module separator
        DrawFinderPattern(modules, isFunction, size, 3, 3);
        DrawFinderPattern(modules, isFunction, size, size - 4, 3);
        DrawFinderPattern(modules, isFunction, size, 3, size - 4);

        // Alignment patterns
        var centers = spec.AlignmentCenters;
        int n = centers.Length;
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == n - 1) || (i == n - 1 && j == 0))
                    continue;
                DrawAlignmentPattern(modules, isFunction, centers[i], centers[j]);
            }
        }

        // Placeholder format info + dark module
        DrawFormatBits(modules, isFunction, size, 0);

        // Version information (versions 7+)
        if (spec.Version >= 7)
            DrawVersionBits(modules, isFunction, size, spec.Version);
    }

    private static void DrawFinderPattern(bool[,] modules, bool[,] isFunction, int size, int cr, int cc)
    {
        for (int dr = -4; dr <= 4; dr++)
        {
            for (int dc = -4; dc <= 4; dc++)
            {
                int r = cr + dr;
                int c = cc + dc;
                if (r < 0 || r >= size || c < 0 || c >= size) continue;
                int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                SetFunc(modules, isFunction, r, c, dist != 2 && dist != 4);
            }
        }
    }

    private static void DrawAlignmentPattern(bool[,] modules, bool[,] isFunction, int cr, int cc)
    {
        for (int dr = -2; dr <= 2; dr++)
        {
            for (int dc = -2; dc <= 2; dc++)
            {
                int dist = Math.Max(Math.Abs(dr), Math.Abs(dc));
                SetFunc(modules, isFunction, cr + dr, cc + dc, dist != 1);
            }
        }
    }

    private static void DrawFormatBits(bool[,] modules, bool[,] isFunction, int size, int mask)
    {
        // Level M = 00
        int data = mask & 0b111;
        int rem = data;
        for (int i = 0; i < 10; i++)
            rem = (rem << 1) ^ (((rem >> 9) & 1) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        // First copy around top-left finder (bit 0 LSB at (0,8), bit 14 MSB at (8,0))
        for (int i = 0; i <= 5; i++)
            SetFunc(modules, isFunction, i, 8, ((bits >> i) & 1) != 0);
        SetFunc(modules, isFunction, 7, 8, ((bits >> 6) & 1) != 0);
        SetFunc(modules, isFunction, 8, 8, ((bits >> 7) & 1) != 0);
        SetFunc(modules, isFunction, 8, 7, ((bits >> 8) & 1) != 0);
        for (int i = 9; i < 15; i++)
            SetFunc(modules, isFunction, 8, 14 - i, ((bits >> i) & 1) != 0);

        // Second copy along top-right and bottom-left edges
        for (int i = 0; i < 8; i++)
            SetFunc(modules, isFunction, 8, size - 1 - i, ((bits >> i) & 1) != 0);
        for (int i = 8; i < 15; i++)
            SetFunc(modules, isFunction, size - 15 + i, 8, ((bits >> i) & 1) != 0);

        // Always-dark module
        SetFunc(modules, isFunction, size - 8, 8, true);
    }

    private static void DrawVersionBits(bool[,] modules, bool[,] isFunction, int size, int version)
    {
        int rem = version;
        for (int i = 0; i < 12; i++)
            rem = (rem << 1) ^ (((rem >> 11) & 1) * 0x1F25);
        int bits = (version << 12) | rem;

        for (int i = 0; i < 18; i++)
        {
            bool dark = ((bits >> i) & 1) != 0;
            int a = size - 11 + i % 3;
            int b = i / 3;
            SetFunc(modules, isFunction, a, b, dark);
            SetFunc(modules, isFunction, b, a, dark);
        }
    }

    private static void SetFunc(bool[,] modules, bool[,] isFunction, int r, int c, bool dark)
    {
        modules[r, c] = dark;
        isFunction[r, c] = true;
    }

    private static void DrawCodewords(bool[,] modules, bool[,] isFunction, byte[] data, int size)
    {
        int bitIdx = 0;
        int totalBits = data.Length * 8;

        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            bool upward = ((right + 1) & 2) == 0;
            for (int vert = 0; vert < size; vert++)
            {
                int r = upward ? size - 1 - vert : vert;
                for (int j = 0; j < 2; j++)
                {
                    int c = right - j;
                    if (!isFunction[r, c] && bitIdx < totalBits)
                    {
                        bool dark = ((data[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                        modules[r, c] = dark;
                        bitIdx++;
                    }
                }
            }
        }
    }

    private static void ApplyMask(bool[,] modules, bool[,] isFunction, int size, int mask)
    {
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                if (isFunction[r, c]) continue;
                bool invert = mask switch
                {
                    0 => (r + c) % 2 == 0,
                    1 => r % 2 == 0,
                    2 => c % 3 == 0,
                    3 => (r + c) % 3 == 0,
                    4 => ((r / 2) + (c / 3)) % 2 == 0,
                    5 => (r * c) % 2 + (r * c) % 3 == 0,
                    6 => ((r * c) % 2 + (r * c) % 3) % 2 == 0,
                    7 => ((r + c) % 2 + (r * c) % 3) % 2 == 0,
                    _ => false
                };
                if (invert) modules[r, c] = !modules[r, c];
            }
        }
    }

    private static int ComputePenalty(bool[,] m, int size)
    {
        int penalty = 0;

        // Rule 1: runs of 5+ same-color modules in rows and columns
        for (int r = 0; r < size; r++)
        {
            int run = 1;
            for (int c = 1; c < size; c++)
            {
                if (m[r, c] == m[r, c - 1]) run++;
                else
                {
                    if (run >= 5) penalty += 3 + (run - 5);
                    run = 1;
                }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }

        for (int c = 0; c < size; c++)
        {
            int run = 1;
            for (int r = 1; r < size; r++)
            {
                if (m[r, c] == m[r - 1, c]) run++;
                else
                {
                    if (run >= 5) penalty += 3 + (run - 5);
                    run = 1;
                }
            }
            if (run >= 5) penalty += 3 + (run - 5);
        }

        // Rule 2: 2x2 blocks of the same color
        for (int r = 0; r < size - 1; r++)
        {
            for (int c = 0; c < size - 1; c++)
            {
                bool v = m[r, c];
                if (v == m[r, c + 1] && v == m[r + 1, c] && v == m[r + 1, c + 1])
                    penalty += 3;
            }
        }

        // Rule 3: finder-like 1:1:3:1:1 patterns with 4 light modules on either side
        bool[] pat1 = { true, false, true, true, true, false, true, false, false, false, false };
        bool[] pat2 = { false, false, false, false, true, false, true, true, true, false, true };
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c <= size - 11; c++)
            {
                if (MatchesRow(m, r, c, pat1) || MatchesRow(m, r, c, pat2))
                    penalty += 40;
            }
        }
        for (int c = 0; c < size; c++)
        {
            for (int r = 0; r <= size - 11; r++)
            {
                if (MatchesCol(m, r, c, pat1) || MatchesCol(m, r, c, pat2))
                    penalty += 40;
            }
        }

        // Rule 4: balance of dark vs light modules
        int dark = 0;
        int total = size * size;
        for (int r = 0; r < size; r++)
            for (int c = 0; c < size; c++)
                if (m[r, c]) dark++;

        int k = Math.Abs(dark * 20 - total * 10) / total;
        penalty += k * 10;
        return penalty;
    }

    private static bool MatchesRow(bool[,] m, int r, int c, bool[] pat)
    {
        for (int i = 0; i < 11; i++)
            if (m[r, c + i] != pat[i]) return false;
        return true;
    }

    private static bool MatchesCol(bool[,] m, int r, int c, bool[] pat)
    {
        for (int i = 0; i < 11; i++)
            if (m[r + i, c] != pat[i]) return false;
        return true;
    }
}
