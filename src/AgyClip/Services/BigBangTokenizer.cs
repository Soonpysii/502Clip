using System.Text;
using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// Smartisan Big-Bang style text segmenter and smart joiner for OCR results.
/// Supports both Smart Phrase mode (natural short CJK phrases + intact Latin/number tokens)
/// and Character Split mode (individual CJK characters for surgical selection).
/// </summary>
public static class BigBangTokenizer
{
    private static readonly HashSet<char> CjkBreakParticles =
    [
        '的', '了', '在', '是', '和', '与', '或', '及', '把', '被', '让', '给', '对', '为', '于', '从', '向', '到', '以'
    ];

    public static IReadOnlyList<BigBangToken> Tokenize(IReadOnlyList<OcrLineBox> lines, bool charMode)
    {
        var result = new List<BigBangToken>();
        if (lines.Count == 0)
            return result;

        int tokenIndex = 0;

        for (int lineIdx = 0; lineIdx < lines.Count; lineIdx++)
        {
            var line = lines[lineIdx];
            if (line.Words.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(line.Text))
                {
                    var trimmed = line.Text.Trim();
                    result.Add(new BigBangToken(tokenIndex++, lineIdx, trimmed, ContainsCjk(trimmed), line.Bounds));
                }
                continue;
            }

            if (charMode)
            {
                EmitCharModeLine(line, lineIdx, ref tokenIndex, result);
            }
            else
            {
                EmitSmartPhraseLine(line, lineIdx, ref tokenIndex, result);
            }
        }

        return result;
    }

    public static string JoinSelectedTokens(IReadOnlyList<BigBangToken> selected)
    {
        if (selected.Count == 0)
            return string.Empty;

        var ordered = selected
            .OrderBy(t => t.LineIndex)
            .ThenBy(t => t.Index)
            .ToList();

        var sb = new StringBuilder();
        BigBangToken? prev = null;

        foreach (var token in ordered)
        {
            if (prev is not null)
            {
                if (token.LineIndex != prev.LineIndex)
                {
                    sb.AppendLine();
                }
                else if (NeedsSpaceBetween(prev.Text, token.Text))
                {
                    sb.Append(' ');
                }
            }

            sb.Append(token.Text);
            prev = token;
        }

        return sb.ToString();
    }

    public static string JoinAllLines(IReadOnlyList<OcrLineBox> lines)
    {
        if (lines.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0) sb.AppendLine();
            var line = lines[i];
            if (line.Words.Count == 0)
            {
                sb.Append(line.Text.Trim());
                continue;
            }

            string? prev = null;
            foreach (var w in line.Words)
            {
                var txt = w.Text.Trim();
                if (txt.Length == 0) continue;
                if (prev is not null && NeedsSpaceBetween(prev, txt))
                    sb.Append(' ');
                sb.Append(txt);
                prev = txt;
            }
        }

        return sb.ToString();
    }

    private static void EmitCharModeLine(
        OcrLineBox line,
        int lineIdx,
        ref int tokenIndex,
        List<BigBangToken> output)
    {
        foreach (var word in line.Words)
        {
            var text = word.Text.Trim();
            if (text.Length == 0) continue;

            if (!ContainsCjk(text) || text.Length == 1)
            {
                output.Add(new BigBangToken(tokenIndex++, lineIdx, text, IsCjkChar(text[0]), word.Bounds));
                continue;
            }

            // Split multi-char CJK word into individual characters with proportional horizontal bounds
            double charW = word.Bounds.Width / text.Length;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (char.IsWhiteSpace(ch)) continue;
                var rect = new OcrRect(
                    word.Bounds.X + i * charW,
                    word.Bounds.Y,
                    Math.Max(8, charW),
                    word.Bounds.Height);
                output.Add(new BigBangToken(tokenIndex++, lineIdx, ch.ToString(), IsCjkChar(ch), rect));
            }
        }
    }

    private static void EmitSmartPhraseLine(
        OcrLineBox line,
        int lineIdx,
        ref int tokenIndex,
        List<BigBangToken> output)
    {
        int nextIdx = tokenIndex;
        var cjkBuf = new StringBuilder();
        OcrRect? cjkRect = null;

        void FlushCjkBuffer()
        {
            if (cjkBuf.Length == 0 || cjkRect is null) return;
            output.Add(new BigBangToken(nextIdx++, lineIdx, cjkBuf.ToString(), IsCjk: true, cjkRect.Value));
            cjkBuf.Clear();
            cjkRect = null;
        }

        for (int i = 0; i < line.Words.Count; i++)
        {
            var word = line.Words[i];
            var text = word.Text.Trim();
            if (text.Length == 0) continue;

            bool singleCjk = text.Length == 1 && IsCjkChar(text[0]);
            if (singleCjk)
            {
                char ch = text[0];

                // Break cleanly on spatial gap (e.g., separate columns or buttons on same horizontal line)
                if (cjkRect is not null)
                {
                    double gap = word.Bounds.X - (cjkRect.Value.X + cjkRect.Value.Width);
                    double gapThreshold = Math.Max(10.0, word.Bounds.Height * 0.75);
                    if (gap > gapThreshold)
                        FlushCjkBuffer();
                }

                // Standalone high-frequency Chinese particles become clean break points like Smartisan Big Bang
                if (CjkBreakParticles.Contains(ch))
                {
                    FlushCjkBuffer();
                    output.Add(new BigBangToken(nextIdx++, lineIdx, text, IsCjk: true, word.Bounds));
                    continue;
                }

                cjkBuf.Append(ch);
                cjkRect = cjkRect is null ? word.Bounds : UnionRect(cjkRect.Value, word.Bounds);

                // Keep Chinese phrase chips ergonomic (2-3 chars) when running across long unpunctuated sentences
                if (cjkBuf.Length >= 3)
                {
                    // Peek ahead: if only 1 CJK char remains before non-CJK/end, absorb it as a 4-char idiom!
                    bool nextIsSingleCjk = i + 1 < line.Words.Count && IsNonParticleSingleCjk(line.Words[i + 1].Text);
                    bool afterNextIsSingleCjk = i + 2 < line.Words.Count && IsNonParticleSingleCjk(line.Words[i + 2].Text);
                    if (!(nextIsSingleCjk && !afterNextIsSingleCjk))
                    {
                        FlushCjkBuffer();
                    }
                }
            }
            else
            {
                FlushCjkBuffer();
                output.Add(new BigBangToken(nextIdx++, lineIdx, text, ContainsCjk(text), word.Bounds));
            }
        }

        FlushCjkBuffer();
        tokenIndex = nextIdx;
    }

    private static bool IsNonParticleSingleCjk(string raw)
    {
        var t = raw.Trim();
        return t.Length == 1 && IsCjkChar(t[0]) && !CjkBreakParticles.Contains(t[0]);
    }

    private static OcrRect UnionRect(OcrRect a, OcrRect b)
    {
        double x1 = Math.Min(a.X, b.X);
        double y1 = Math.Min(a.Y, b.Y);
        double x2 = Math.Max(a.X + a.Width, b.X + b.Width);
        double y2 = Math.Max(a.Y + a.Height, b.Y + b.Height);
        return new OcrRect(x1, y1, Math.Max(1, x2 - x1), Math.Max(1, y2 - y1));
    }

    private static bool NeedsSpaceBetween(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0) return false;
        char a = left[left.Length - 1];
        char b = right[0];
        if (IsCjkChar(a) || IsCjkChar(b)) return false;
        if (IsClosingPunctuation(b) || IsOpeningPunctuation(a)) return false;
        return char.IsLetterOrDigit(a) && char.IsLetterOrDigit(b);
    }

    private static bool IsClosingPunctuation(char c) =>
        c is ',' or '.' or '!' or '?' or ';' or ':' or ')' or ']' or '}' or '，' or '。' or '！' or '？' or '；' or '：' or '）' or '】' or '》' or '、';

    private static bool IsOpeningPunctuation(char c) =>
        c is '(' or '[' or '{' or '（' or '【' or '《';

    public static bool ContainsCjk(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (IsCjkChar(s[i])) return true;
        }
        return false;
    }

    public static bool IsCjkChar(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3400' && c <= '\u4DBF') ||
        (c >= '\uF900' && c <= '\uFAFF');

    /// <summary>
    /// Returns the indices of tokens meaningfully intersecting a rubber-band marquee rectangle
    /// (requires a small vertical/horizontal overlap so brushing an adjacent line does not falsely select it).
    /// </summary>
    public static HashSet<int> SelectTokensInMarquee(IReadOnlyList<BigBangToken> tokens, OcrRect marquee)
    {
        var hits = new HashSet<int>();
        if (tokens.Count == 0 || marquee.Width <= 0.5 || marquee.Height <= 0.5)
            return hits;

        double mLeft = marquee.X;
        double mTop = marquee.Y;
        double mRight = marquee.X + marquee.Width;
        double mBottom = marquee.Y + marquee.Height;

        for (int i = 0; i < tokens.Count; i++)
        {
            var b = tokens[i].Bounds;
            double overlapX = Math.Min(mRight, b.X + b.Width) - Math.Max(mLeft, b.X);
            if (overlapX <= 0) continue;

            double overlapY = Math.Min(mBottom, b.Y + b.Height) - Math.Max(mTop, b.Y);
            if (overlapY <= 0) continue;

            double minReqX = Math.Min(b.Width * 0.20, Math.Max(2.0, marquee.Width * 0.5));
            double minReqY = Math.Min(b.Height * 0.25, Math.Max(2.0, marquee.Height * 0.5));
            if (overlapX >= minReqX && overlapY >= minReqY)
                hits.Add(i);
        }

        return hits;
    }

    /// <summary>
    /// Finds the index of the token directly under (x, y) with a small ergonomic hit margin.
    /// </summary>
    public static int HitTestTokenIndex(IReadOnlyList<BigBangToken> tokens, double x, double y, double slop = 2.5)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            var b = tokens[i].Bounds;
            if (x >= b.X - slop && x <= b.X + b.Width + slop &&
                y >= b.Y - slop && y <= b.Y + b.Height + slop)
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// Finds the closest token in reading order to cursor point (x, y) for continuous I-Beam
    /// text-flow selection across single or multiple lines (WeChat / PDF style).
    /// </summary>
    public static int FindNearestTokenIndex(IReadOnlyList<BigBangToken> tokens, double x, double y)
    {
        if (tokens.Count == 0) return -1;

        int direct = HitTestTokenIndex(tokens, x, y, slop: 4.0);
        if (direct >= 0) return direct;

        int bestIdx = 0;
        double bestScore = double.MaxValue;
        for (int i = 0; i < tokens.Count; i++)
        {
            var b = tokens[i].Bounds;
            double cx = b.X + b.Width * 0.5;
            double cy = b.Y + b.Height * 0.5;
            // Weight vertical distance stronger than horizontal so cursor tracks the current line naturally
            double dy = y < b.Y ? (b.Y - y) : (y > b.Y + b.Height ? (y - (b.Y + b.Height)) : 0);
            double dx = x < b.X ? (b.X - x) : (x > b.X + b.Width ? (x - (b.X + b.Width)) : 0);
            double score = dy * dy * 9.0 + dx * dx + Math.Abs(y - cy) * 0.5 + Math.Abs(x - cx) * 0.05;
            if (score < bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    /// <summary>
    /// Column-aware text-flow drag selection: prevents dragging vertically down a left column
    /// from accidentally selecting text in an adjacent right column that sits at the same Y height.
    /// </summary>
    public static HashSet<int> SelectTokensForColumnAwareDrag(
        IReadOnlyList<BigBangToken> tokens,
        int anchorIdx,
        double endX,
        double endY)
    {
        var selected = new HashSet<int>();
        if (tokens.Count == 0 || anchorIdx < 0 || anchorIdx >= tokens.Count)
            return selected;

        int endIdx = FindNearestTokenIndex(tokens, endX, endY);
        if (endIdx < 0) return selected;

        var anchorTok = tokens[anchorIdx];
        var endTok = tokens[endIdx];

        // Single-line selection: simple linear span within that line
        if (anchorTok.LineIndex == endTok.LineIndex)
        {
            int lo = Math.Min(anchorIdx, endIdx);
            int hi = Math.Max(anchorIdx, endIdx);
            for (int i = lo; i <= hi; i++)
            {
                if (tokens[i].LineIndex == anchorTok.LineIndex)
                    selected.Add(i);
            }
            return selected;
        }

        // Compute horizontal bounds of each line present in tokens
        var lineMinX = new Dictionary<int, double>();
        var lineMaxX = new Dictionary<int, double>();
        var lineMidY = new Dictionary<int, double>();
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            double x1 = t.Bounds.X;
            double x2 = t.Bounds.X + t.Bounds.Width;
            double my = t.Bounds.Y + t.Bounds.Height * 0.5;
            if (!lineMinX.TryGetValue(t.LineIndex, out double curMin) || x1 < curMin) lineMinX[t.LineIndex] = x1;
            if (!lineMaxX.TryGetValue(t.LineIndex, out double curMax) || x2 > curMax) lineMaxX[t.LineIndex] = x2;
            if (!lineMidY.ContainsKey(t.LineIndex)) lineMidY[t.LineIndex] = my;
        }

        // Determine top-to-bottom start and end tokens
        int startIdx = anchorIdx;
        int finishIdx = endIdx;
        double anchorY = lineMidY[anchorTok.LineIndex];
        double endLineY = lineMidY[endTok.LineIndex];
        if (endLineY < anchorY - 2.0 || (Math.Abs(endLineY - anchorY) <= 2.0 && endIdx < anchorIdx))
        {
            startIdx = endIdx;
            finishIdx = anchorIdx;
        }

        var startTok = tokens[startIdx];
        var finishTok = tokens[finishIdx];
        double yTop = lineMidY[startTok.LineIndex] - 2.0;
        double yBot = lineMidY[finishTok.LineIndex] + 2.0;

        // Active column horizontal envelope: covers anchor line + drag end line + horizontal drag span
        double colLeft = Math.Min(Math.Min(lineMinX[startTok.LineIndex], lineMinX[finishTok.LineIndex]), Math.Min(anchorTok.Bounds.X, endX));
        double colRight = Math.Max(Math.Max(lineMaxX[startTok.LineIndex], lineMaxX[finishTok.LineIndex]), Math.Max(anchorTok.Bounds.X + anchorTok.Bounds.Width, endX));
        double colPad = 14.0;

        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            double my = lineMidY[t.LineIndex];
            if (my < yTop || my > yBot) continue;

            // Reject lines belonging to a disjoint neighboring column outside [colLeft..colRight]
            double lx1 = lineMinX[t.LineIndex];
            double lx2 = lineMaxX[t.LineIndex];
            if (lx2 < colLeft - colPad || lx1 > colRight + colPad)
                continue;

            if (t.LineIndex == startTok.LineIndex)
            {
                if (i >= startIdx) selected.Add(i);
            }
            else if (t.LineIndex == finishTok.LineIndex)
            {
                if (i <= finishIdx) selected.Add(i);
            }
            else
            {
                // Middle line inside the active column
                if (t.Bounds.X + t.Bounds.Width >= colLeft - colPad && t.Bounds.X <= colRight + colPad)
                    selected.Add(i);
            }
        }

        return selected;
    }

    public static bool NeedsSpace(string left, string right) => NeedsSpaceBetween(left, right);
}
