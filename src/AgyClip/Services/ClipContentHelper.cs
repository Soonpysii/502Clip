using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgyClip.Models;

namespace AgyClip.Services;

public static class ClipContentHelper
{
    private static readonly Regex CodeKeywordPattern = new(
        @"\b(function|class|public|private|protected|import|export|const|let|var|return|async|await|def|SELECT|INSERT|UPDATE|DELETE|namespace|using|struct|interface|template|std::)\b",
        RegexOptions.Compiled);

    public readonly record struct TextPayloadResult(
        ClipContentType ContentType,
        string PreviewText,
        string ContentHash,
        long TotalBytes,
        string MetaJson,
        List<ClipFormatData> Formats);

    public static string ComputeTextHash(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return Net48Compat.ToHexString(Net48Compat.Sha256Hash(bytes));
    }

    public static string ComputeFormatsHash(IReadOnlyList<ClipFormatData> formats)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var fmt in formats.OrderBy(f => f.IsCustom ? $"C:{f.FormatName}" : $"S:{f.FormatId:D8}", StringComparer.Ordinal))
        {
            var header = Encoding.UTF8.GetBytes($"{(fmt.IsCustom ? "C" : "S")}|{fmt.FormatId}|{fmt.FormatName}|{fmt.RawData.Length}|");
            hasher.AppendData(header);
            hasher.AppendData(fmt.RawData);
        }

        return Net48Compat.ToHexString(hasher.GetHashAndReset());
    }

    public static bool LooksLikeCode(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        if (!text.Contains('\n') && text.Length < 24)
            return false;

        int score = 0;
        if (text.Contains("=>") || text.Contains("->") || text.Contains("::")) score += 2;
        if (text.Contains(";\n") || text.Contains(";\r\n") || text.TrimEnd().EndsWith(';')) score += 1;
        if (text.Contains('{') && text.Contains('}')) score += 2;
        if (CodeKeywordPattern.IsMatch(text)) score += 2;
        if (text.Contains("    ") || text.Contains('\t')) score += 1;
        return score >= 3;
    }

    public static string BuildTextPreview(string text, int maxLines = 4, int maxChars = 220)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var sb = new StringBuilder();
        int taken = 0;
        foreach (var line in lines)
        {
            if (taken >= maxLines)
            {
                sb.Append(" …");
                break;
            }
            if (taken > 0) sb.Append('\n');
            sb.Append(line.TrimEnd());
            taken++;
            if (sb.Length >= maxChars)
                break;
        }

        var result = sb.ToString();
        if (result.Length > maxChars)
            result = result[..maxChars] + "…";

        return result;
    }

    public static byte[] EncodeUnicodeClipboardBytes(string text)
    {
        // CF_UNICODETEXT requires UTF-16LE with trailing null terminator
        return Encoding.Unicode.GetBytes(text + "\0");
    }

    public static string DecodeUnicodeClipboardBytes(byte[] bytes)
    {
        if (bytes.Length == 0)
            return string.Empty;

        var raw = Encoding.Unicode.GetString(bytes);
        var nullIdx = raw.IndexOf('\0');
        return nullIdx >= 0 ? raw[..nullIdx] : raw;
    }

    /// <summary>
    /// Canonical builder for plain/code text payloads used by both snippet creation and text editing.
    /// </summary>
    public static TextPayloadResult BuildTextPayload(string text)
    {
        var unicodeBytes = EncodeUnicodeClipboardBytes(text);
        var formats = new List<ClipFormatData>
        {
            new()
            {
                FormatId = ClipboardFormatIds.UnicodeText,
                FormatName = ClipboardFormatIds.ResolveStandardName(ClipboardFormatIds.UnicodeText),
                IsCustom = false,
                RawData = unicodeBytes
            }
        };

        var lines = text.Replace("\r\n", "\n").Split('\n').Length;
        var meta = new ClipMetadata
        {
            CharCount = text.Length,
            LineCount = lines,
            FormatNames = new List<string> { formats[0].FormatName }
        };

        return new TextPayloadResult(
            ContentType: LooksLikeCode(text) ? ClipContentType.Code : ClipContentType.Text,
            PreviewText: BuildTextPreview(text),
            ContentHash: ComputeTextHash(text),
            TotalBytes: unicodeBytes.Length,
            MetaJson: JsonSerializer.Serialize(meta),
            Formats: formats);
    }

    public static ClipItem BuildManualTextItem(
        string text,
        string? title,
        string? note,
        string appKey,
        string profileKey,
        PinScope pinScope,
        out List<ClipFormatData> formats)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var payload = BuildTextPayload(text);
        formats = payload.Formats;

        return new ClipItem
        {
            AppKey = appKey,
            ProfileKey = profileKey,
            ContentType = payload.ContentType,
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            PreviewText = payload.PreviewText,
            PlainText = text,
            MetaJson = payload.MetaJson,
            ContentHash = payload.ContentHash,
            PinScope = pinScope,
            TotalBytes = payload.TotalBytes,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            UseCount = 0
        };
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}
