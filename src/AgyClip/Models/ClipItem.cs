using System.Text.Json;

namespace AgyClip.Models;

public sealed class ClipItem
{
    public long Id { get; set; }
    public string AppKey { get; set; } = "__global__";
    public string ProfileKey { get; set; } = "__global__";
    public ClipContentType ContentType { get; set; } = ClipContentType.Text;
    public string? Title { get; set; }
    public string? Note { get; set; }
    public string PreviewText { get; set; } = string.Empty;
    public string? PlainText { get; set; }
    public byte[]? ThumbnailPng { get; set; }
    public string? MetaJson { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public PinScope PinScope { get; set; } = PinScope.None;
    public int PinOrder { get; set; }
    public long SortOrder { get; set; }
    public bool IsFavorite { get; set; }
    public long TotalBytes { get; set; }
    public long CreatedAtUtc { get; set; }
    public long UpdatedAtUtc { get; set; }
    public int UseCount { get; set; }

    public ClipMetadata ParseMetadata()
    {
        if (string.IsNullOrWhiteSpace(MetaJson))
            return new ClipMetadata();

        try
        {
            return JsonSerializer.Deserialize<ClipMetadata>(MetaJson) ?? new ClipMetadata();
        }
        catch
        {
            return new ClipMetadata();
        }
    }
}

public sealed class ClipMetadata
{
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public int FileCount { get; set; }
    public List<string> FilePaths { get; set; } = new();
    public List<string> FormatNames { get; set; } = new();
    public int LineCount { get; set; }
    public int CharCount { get; set; }
    public bool TruncatedOversizedFormats { get; set; }
}
