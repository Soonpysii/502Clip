using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// File-backed LRU screenshot cache storing raw un-annotated PNGs, thumbnails, and editable
/// vector annotations/frame metadata in a sibling screenshot_cache/ folder alongside 502clip.db.
/// </summary>
public sealed class ScreenshotCacheService : IScreenshotCacheService
{
    private const string IndexFileName = "index.json";

    public static string BuildSuggestedFileName(string? targetAppName, long? capturedAtUtcMs = null)
    {
        var local = capturedAtUtcMs.HasValue
            ? DateTimeOffset.FromUnixTimeMilliseconds(capturedAtUtcMs.Value).ToLocalTime()
            : DateTimeOffset.Now;
        var stamp = local.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

        var rawName = string.IsNullOrWhiteSpace(targetAppName) ? "502Clip" : targetAppName!.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(rawName.Length);
        foreach (char ch in rawName)
        {
            if (Array.IndexOf(invalid, ch) >= 0 || char.IsControl(ch))
                sb.Append('_');
            else
                sb.Append(ch);
        }

        var safeName = sb.ToString().Trim(' ', '.', '_');
        if (string.IsNullOrWhiteSpace(safeName))
            safeName = "502Clip";
        if (safeName.Length > 40)
            safeName = safeName.Substring(0, 40).TrimEnd(' ', '.', '_');

        return $"{safeName}_{stamp}.png";
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _sync = new();
    private readonly string _indexPath;
    private List<ScreenshotCacheEntry> _entries = new();

    public string CacheDirectory { get; }

    public event EventHandler? CacheChanged;

    public ScreenshotCacheService(string cacheDirectory)
    {
        CacheDirectory = cacheDirectory;
        _indexPath = Path.Combine(cacheDirectory, IndexFileName);
        LoadIndex();
    }

    public IReadOnlyList<ScreenshotCacheEntry> GetEntries(string? searchKeyword = null, bool favoritesOnly = false)
    {
        lock (_sync)
        {
            IEnumerable<ScreenshotCacheEntry> query = _entries;
            if (favoritesOnly)
                query = query.Where(e => e.IsFavorite);
            if (!string.IsNullOrWhiteSpace(searchKeyword))
            {
                var kw = searchKeyword!.Trim();
                query = query.Where(e =>
                    e.CustomTitle.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    e.TargetAppName.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    e.TargetAppKey.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    e.TargetWindowTitle.Contains(kw, StringComparison.OrdinalIgnoreCase));
            }

            return query
                .OrderByDescending(e => e.CapturedAtUtc)
                .Select(CloneEntry)
                .ToList();
        }
    }

    public ScreenshotCacheEntry? GetEntry(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_sync)
        {
            var found = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            return found is null ? null : CloneEntry(found);
        }
    }

    public ScreenshotCacheStats GetStats()
    {
        lock (_sync)
        {
            long total = 0;
            for (int i = 0; i < _entries.Count; i++)
                total += _entries[i].TotalBytes;
            return new ScreenshotCacheStats(_entries.Count, total, CacheDirectory);
        }
    }

    public byte[]? ReadRawPngBytes(string id)
    {
        var path = GetRawPath(id);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    public byte[]? ReadThumbnailPngBytes(string id)
    {
        var path = GetThumbPath(id);
        if (File.Exists(path))
            return File.ReadAllBytes(path);

        var raw = GetRawPath(id);
        return File.Exists(raw) ? File.ReadAllBytes(raw) : null;
    }

    public ScreenshotCacheEntry SaveNew(
        byte[] rawPngBytes,
        byte[] thumbnailPngBytes,
        int pixelWidth,
        int pixelHeight,
        double scaleX,
        double scaleY,
        ScreenshotTargetInfo target,
        IReadOnlyList<ScreenshotAnnotation> annotations,
        ScreenshotFrameOptions frame,
        int maxCacheMb)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var id = $"{now}_{Guid.NewGuid():N}"[..26];
        Directory.CreateDirectory(CacheDirectory);

        var rawPath = GetRawPath(id);
        var thumbPath = GetThumbPath(id);
        File.WriteAllBytes(rawPath, rawPngBytes);
        File.WriteAllBytes(thumbPath, thumbnailPngBytes);

        var entry = new ScreenshotCacheEntry
        {
            Id = id,
            CapturedAtUtc = now,
            UpdatedAtUtc = now,
            TargetAppKey = target.AppKey ?? string.Empty,
            TargetAppName = string.IsNullOrWhiteSpace(target.AppName) ? (target.AppKey ?? string.Empty) : target.AppName,
            TargetWindowTitle = target.WindowTitle ?? string.Empty,
            PixelWidth = pixelWidth,
            PixelHeight = pixelHeight,
            ScaleX = scaleX > 0 ? scaleX : 1.0,
            ScaleY = scaleY > 0 ? scaleY : 1.0,
            TotalBytes = rawPngBytes.LongLength + thumbnailPngBytes.LongLength,
            Annotations = annotations.ToList(),
            Frame = frame ?? ScreenshotFrameOptions.None
        };

        ScreenshotCacheEntry snapshot;
        lock (_sync)
        {
            _entries.Insert(0, entry);
            PruneLocked(maxCacheMb);
            SaveIndexLocked();
            snapshot = CloneEntry(entry);
        }

        CacheChanged?.Invoke(this, EventArgs.Empty);
        return snapshot;
    }

    public ScreenshotCacheEntry? UpdateEdits(
        string id,
        byte[] thumbnailPngBytes,
        IReadOnlyList<ScreenshotAnnotation> annotations,
        ScreenshotFrameOptions frame,
        int maxCacheMb)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;

        ScreenshotCacheEntry? snapshot = null;
        lock (_sync)
        {
            var existing = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            if (existing is null) return null;

            Directory.CreateDirectory(CacheDirectory);
            var thumbPath = GetThumbPath(id);
            File.WriteAllBytes(thumbPath, thumbnailPngBytes);

            long rawLen = 0;
            var rawPath = GetRawPath(id);
            if (File.Exists(rawPath))
                rawLen = new FileInfo(rawPath).Length;

            existing.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            existing.Annotations = annotations.ToList();
            existing.Frame = frame ?? ScreenshotFrameOptions.None;
            existing.TotalBytes = rawLen + thumbnailPngBytes.LongLength;

            PruneLocked(maxCacheMb);
            SaveIndexLocked();
            snapshot = CloneEntry(existing);
        }

        CacheChanged?.Invoke(this, EventArgs.Empty);
        return snapshot;
    }

    public bool SetFavorite(string id, bool isFavorite)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        bool changed = false;
        lock (_sync)
        {
            var existing = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            if (existing is null) return false;
            if (existing.IsFavorite != isFavorite)
            {
                existing.IsFavorite = isFavorite;
                existing.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                SaveIndexLocked();
                changed = true;
            }
        }

        if (changed)
            CacheChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool Rename(string id, string? customTitle)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var normalized = string.IsNullOrWhiteSpace(customTitle) ? string.Empty : customTitle!.Trim();
        if (normalized.Length > 80)
            normalized = normalized.Substring(0, 80);

        bool changed = false;
        lock (_sync)
        {
            var existing = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            if (existing is null) return false;
            if (!string.Equals(existing.CustomTitle, normalized, StringComparison.Ordinal))
            {
                existing.CustomTitle = normalized;
                existing.UpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                SaveIndexLocked();
                changed = true;
            }
        }

        if (changed)
            CacheChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        bool removed;
        lock (_sync)
        {
            int idx = _entries.FindIndex(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return false;

            _entries.RemoveAt(idx);
            DeleteFilesQuietly(id);
            SaveIndexLocked();
            removed = true;
        }

        if (removed)
            CacheChanged?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    public void ClearAll()
    {
        bool hadItems;
        lock (_sync)
        {
            hadItems = _entries.Count > 0;
            foreach (var entry in _entries)
                DeleteFilesQuietly(entry.Id);
            _entries.Clear();
            SaveIndexLocked();
        }

        if (hadItems)
            CacheChanged?.Invoke(this, EventArgs.Empty);
    }

    public void EnforceQuota(int maxCacheMb)
    {
        bool changed;
        lock (_sync)
        {
            int before = _entries.Count;
            PruneLocked(maxCacheMb);
            changed = _entries.Count != before;
            if (changed)
                SaveIndexLocked();
        }

        if (changed)
            CacheChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PruneLocked(int maxCacheMb)
    {
        long maxBytes = Math.Max(1L, maxCacheMb) * 1024L * 1024L;
        _entries = _entries.OrderByDescending(e => e.CapturedAtUtc).ToList();

        long total = 0;
        for (int i = 0; i < _entries.Count; i++)
            total += _entries[i].TotalBytes;

        // Evict oldest non-favorite LRU entries first, preserving favorites and at least the single newest capture
        while (total > maxBytes && _entries.Count > 1)
        {
            int victimIdx = -1;
            for (int i = _entries.Count - 1; i >= 1; i--)
            {
                if (!_entries[i].IsFavorite)
                {
                    victimIdx = i;
                    break;
                }
            }
            if (victimIdx < 0)
                victimIdx = _entries.Count - 1;

            var oldest = _entries[victimIdx];
            _entries.RemoveAt(victimIdx);
            total -= oldest.TotalBytes;
            DeleteFilesQuietly(oldest.Id);
        }
    }

    private void LoadIndex()
    {
        lock (_sync)
        {
            _entries = new List<ScreenshotCacheEntry>();
            if (!File.Exists(_indexPath))
                return;

            try
            {
                var json = File.ReadAllText(_indexPath);
                var loaded = JsonSerializer.Deserialize<List<ScreenshotCacheEntry>>(json, JsonOpts);
                if (loaded is null) return;

                foreach (var entry in loaded)
                {
                    if (string.IsNullOrWhiteSpace(entry.Id)) continue;
                    var rawPath = GetRawPath(entry.Id);
                    if (!File.Exists(rawPath)) continue;

                    long rawLen = new FileInfo(rawPath).Length;
                    var thumbPath = GetThumbPath(entry.Id);
                    long thumbLen = File.Exists(thumbPath) ? new FileInfo(thumbPath).Length : 0;
                    entry.TotalBytes = rawLen + thumbLen;
                    entry.CustomTitle ??= string.Empty;
                    entry.Annotations ??= new List<ScreenshotAnnotation>();
                    entry.Frame ??= ScreenshotFrameOptions.None;
                    _entries.Add(entry);
                }

                _entries = _entries.OrderByDescending(e => e.CapturedAtUtc).ToList();
            }
            catch
            {
                _entries = new List<ScreenshotCacheEntry>();
            }
        }
    }

    private void SaveIndexLocked()
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            var tmp = _indexPath + ".tmp";
            var json = JsonSerializer.Serialize(_entries, JsonOpts);
            File.WriteAllText(tmp, json);
            if (File.Exists(_indexPath))
                File.Delete(_indexPath);
            File.Move(tmp, _indexPath);
        }
        catch
        {
            // Best-effort persistence
        }
    }

    private string GetRawPath(string id) => Path.Combine(CacheDirectory, $"{id}.raw.png");
    private string GetThumbPath(string id) => Path.Combine(CacheDirectory, $"{id}.thumb.png");

    private void DeleteFilesQuietly(string id)
    {
        try
        {
            var raw = GetRawPath(id);
            if (File.Exists(raw)) File.Delete(raw);
        }
        catch { }

        try
        {
            var thumb = GetThumbPath(id);
            if (File.Exists(thumb)) File.Delete(thumb);
        }
        catch { }
    }

    private static ScreenshotCacheEntry CloneEntry(ScreenshotCacheEntry e) => new()
    {
        Id = e.Id,
        CapturedAtUtc = e.CapturedAtUtc,
        UpdatedAtUtc = e.UpdatedAtUtc,
        TargetAppKey = e.TargetAppKey,
        TargetAppName = e.TargetAppName,
        TargetWindowTitle = e.TargetWindowTitle,
        CustomTitle = e.CustomTitle ?? string.Empty,
        PixelWidth = e.PixelWidth,
        PixelHeight = e.PixelHeight,
        ScaleX = e.ScaleX,
        ScaleY = e.ScaleY,
        TotalBytes = e.TotalBytes,
        IsFavorite = e.IsFavorite,
        Annotations = e.Annotations.ToList(),
        Frame = e.Frame ?? ScreenshotFrameOptions.None
    };
}
