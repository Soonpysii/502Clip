namespace AgyClip.Models;

/// <summary>
/// Persistent non-destructive screenshot cache record storing raw image metadata, target object,
/// timestamp, editable vector annotations, and image frame options.
/// </summary>
public sealed class ScreenshotCacheEntry
{
    public string Id { get; set; } = string.Empty;
    public long CapturedAtUtc { get; set; }
    public long UpdatedAtUtc { get; set; }
    public string TargetAppKey { get; set; } = string.Empty;
    public string TargetAppName { get; set; } = string.Empty;
    public string TargetWindowTitle { get; set; } = string.Empty;
    public string CustomTitle { get; set; } = string.Empty;
    public int PixelWidth { get; set; }
    public int PixelHeight { get; set; }
    public double ScaleX { get; set; } = 1.0;
    public double ScaleY { get; set; } = 1.0;
    public long TotalBytes { get; set; }
    public bool IsFavorite { get; set; }
    public List<ScreenshotAnnotation> Annotations { get; set; } = new();
    public ScreenshotFrameOptions Frame { get; set; } = ScreenshotFrameOptions.None;
}

public readonly record struct ScreenshotCacheStats(
    int EntryCount,
    long TotalBytes,
    string CacheDirectory);

public sealed class ScreenshotTargetInfo
{
    public string AppKey { get; set; } = string.Empty;
    public string AppName { get; set; } = string.Empty;
    public string WindowTitle { get; set; } = string.Empty;
}

public interface IScreenshotCacheService
{
    event EventHandler? CacheChanged;

    string CacheDirectory { get; }

    IReadOnlyList<ScreenshotCacheEntry> GetEntries(string? searchKeyword = null, bool favoritesOnly = false);

    ScreenshotCacheEntry? GetEntry(string id);

    ScreenshotCacheStats GetStats();

    byte[]? ReadRawPngBytes(string id);

    byte[]? ReadThumbnailPngBytes(string id);

    ScreenshotCacheEntry SaveNew(
        byte[] rawPngBytes,
        byte[] thumbnailPngBytes,
        int pixelWidth,
        int pixelHeight,
        double scaleX,
        double scaleY,
        ScreenshotTargetInfo target,
        IReadOnlyList<ScreenshotAnnotation> annotations,
        ScreenshotFrameOptions frame,
        int maxCacheMb);

    ScreenshotCacheEntry? UpdateEdits(
        string id,
        byte[] thumbnailPngBytes,
        IReadOnlyList<ScreenshotAnnotation> annotations,
        ScreenshotFrameOptions frame,
        int maxCacheMb);

    bool SetFavorite(string id, bool isFavorite);

    bool Rename(string id, string? customTitle);

    bool Delete(string id);

    void ClearAll();

    void EnforceQuota(int maxCacheMb);
}
