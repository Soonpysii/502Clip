using System.IO;
using System.Text;
using System.Text.Json;
using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// Thread-safe persistent ring history keeping the latest 50 translations on disk (translation_history.json).
/// Deduplicates by (SourceText, Direction), promotes hits to top, and writes atomically via temp file replacement.
/// </summary>
public sealed class TranslationHistoryService
{
    public const int MaxEntries = 50;
    public const string FileName = "translation_history.json";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };
    private readonly string _filePath;
    private readonly object _lock = new();
    private readonly List<TranslationHistoryEntry> _entries = new();

    public TranslationHistoryService(string filePath)
    {
        _filePath = filePath;
        LoadFromDisk();
    }

    public IReadOnlyList<TranslationHistoryEntry> GetAll()
    {
        lock (_lock)
        {
            return _entries.Select(Clone).ToList();
        }
    }

    public TranslationHistoryEntry? Record(string sourceText, string translatedText, TranslationDirection direction)
    {
        string source = sourceText?.Trim() ?? string.Empty;
        string translated = translatedText?.Trim() ?? string.Empty;
        if (source.Length == 0 || translated.Length == 0)
            return null;

        var entry = new TranslationHistoryEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            SourceText = source,
            TranslatedText = translated,
            Direction = direction,
            CreatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        lock (_lock)
        {
            _entries.RemoveAll(e =>
                e.Direction == direction &&
                string.Equals(e.SourceText.Trim(), source, StringComparison.Ordinal));

            _entries.Insert(0, entry);
            if (_entries.Count > MaxEntries)
                _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);

            SaveToDiskLocked();
            return Clone(entry);
        }
    }

    public bool Remove(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        lock (_lock)
        {
            int removed = _entries.RemoveAll(e => string.Equals(e.Id, id, StringComparison.Ordinal));
            if (removed <= 0)
                return false;

            SaveToDiskLocked();
            return true;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            if (_entries.Count == 0)
                return;

            _entries.Clear();
            SaveToDiskLocked();
        }
    }

    private void LoadFromDisk()
    {
        lock (_lock)
        {
            _entries.Clear();
            try
            {
                if (!File.Exists(_filePath))
                    return;

                string json = File.ReadAllText(_filePath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<List<TranslationHistoryEntry>>(json);
                if (loaded is null)
                    return;

                foreach (var item in loaded)
                {
                    if (item is null || string.IsNullOrWhiteSpace(item.SourceText) || string.IsNullOrWhiteSpace(item.TranslatedText))
                        continue;

                    if (string.IsNullOrWhiteSpace(item.Id))
                        item.Id = Guid.NewGuid().ToString("N");

                    _entries.Add(item);
                    if (_entries.Count >= MaxEntries)
                        break;
                }
            }
            catch
            {
                // Corrupt history file degrades cleanly to empty list
                _entries.Clear();
            }
        }
    }

    private void SaveToDiskLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string tmpPath = _filePath + ".tmp";
            string json = JsonSerializer.Serialize(_entries, JsonOpts);
            File.WriteAllText(tmpPath, json, Encoding.UTF8);

            if (File.Exists(_filePath))
                File.Delete(_filePath);
            File.Move(tmpPath, _filePath);
        }
        catch
        {
            // Ignore transient disk write failures to keep translation UX responsive
        }
    }

    private static TranslationHistoryEntry Clone(TranslationHistoryEntry e) => new()
    {
        Id = e.Id,
        SourceText = e.SourceText,
        TranslatedText = e.TranslatedText,
        Direction = e.Direction,
        CreatedAtUnixMs = e.CreatedAtUnixMs
    };
}
