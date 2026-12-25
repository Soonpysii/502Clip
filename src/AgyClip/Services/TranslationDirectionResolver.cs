using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// Deterministic Chinese/English direction resolver:
/// any CJK Han ideograph anywhere in the text selects ZhToEn; otherwise EnToZh.
/// </summary>
public static class TranslationDirectionResolver
{
    public static bool ContainsChinese(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        for (int i = 0; i < text!.Length; i++)
        {
            char c = text[i];

            // CJK Unified Ideographs, Extension A, Compatibility Ideographs
            if ((c >= '\u4E00' && c <= '\u9FFF') ||
                (c >= '\u3400' && c <= '\u4DBF') ||
                (c >= '\uF900' && c <= '\uFAFF'))
            {
                return true;
            }

            // CJK Unified Ideographs Extensions B-F & Compatibility Supplement (surrogate pairs)
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                int codePoint = char.ConvertToUtf32(c, text[i + 1]);
                i++;
                if (codePoint >= 0x20000 && codePoint <= 0x2FA1F)
                    return true;
            }
        }

        return false;
    }

    public static TranslationDirection ResolveAutoDirection(string? text) =>
        ContainsChinese(text) ? TranslationDirection.ZhToEn : TranslationDirection.EnToZh;

    public static TranslationDirection Flip(TranslationDirection direction) =>
        direction == TranslationDirection.ZhToEn ? TranslationDirection.EnToZh : TranslationDirection.ZhToEn;
}
