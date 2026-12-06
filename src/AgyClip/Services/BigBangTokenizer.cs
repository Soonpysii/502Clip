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
}
