using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// Canonical application facade over clipboard items, app profiles, and backup operations.
/// Presentation layer interacts exclusively through this service rather than touching SQLite directly.
/// </summary>
public sealed class ClipLibraryService : IClipLibraryService
{
    private readonly IClipRepository _repository;
    private readonly IAppSettingsStore _settingsStore;

    public string DatabasePath => _repository.DatabasePath;
    public event EventHandler? LibraryChanged;

    public ClipLibraryService(IClipRepository repository, IAppSettingsStore settingsStore)
    {
        _repository = repository;
        _settingsStore = settingsStore;
    }

    public List<AppProfile> GetAllApps() => _repository.GetAllApps();

    public void UpsertApp(AppProfile app) => _repository.UpsertApp(app);

    public List<ClipItem> QueryItems(
        ViewScopeMode mode,
        string? activeProfileKey,
        string? searchKeyword = null,
        ClipContentType? typeFilter = null,
        int limit = 250,
        bool favoritesOnly = false) =>
        _repository.QueryItems(mode, activeProfileKey, searchKeyword, typeFilter, limit, favoritesOnly);

    public ClipItem? GetItemById(long id) => _repository.GetItemById(id);

    public List<ClipFormatData> GetFormatsForItem(long itemId) => _repository.GetFormatsForItem(itemId);

    public long SaveCapturedItem(ClipItem item, IReadOnlyList<ClipFormatData> formats)
    {
        var settings = _settingsStore.Current;
        var id = _repository.SaveCapturedItem(item, formats, settings.MaxHistoryPerApp, settings.MaxGlobalHistory);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return id;
    }

    public long CreateManualSnippet(
        string text,
        string? title,
        string? note,
        string appKey,
        string profileKey,
        PinScope pinScope)
    {
        var id = _repository.CreateManualSnippet(text, title, note, appKey, profileKey, pinScope);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return id;
    }

    public void UpdateItem(
        long id,
        string? title,
        string? note,
        string? newPlainText = null,
        PinScope? newPinScope = null,
        string? newProfileKey = null)
    {
        _repository.UpdateItem(id, title, note, newPlainText, newPinScope, newProfileKey);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool ReplaceItemContent(long id, ClipItem newContent, IReadOnlyList<ClipFormatData> formats)
    {
        if (!_repository.ReplaceItemContent(id, newContent, formats))
            return false;

        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void SetPinScope(long id, PinScope scope)
    {
        _repository.SetPinScope(id, scope);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetFavorite(long id, bool isFavorite)
    {
        _repository.SetFavorite(id, isFavorite);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ReorderItems(IReadOnlyList<long> orderedItemIds)
    {
        _repository.ReorderItems(orderedItemIds);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public void MoveItemToTop(long id)
    {
        _repository.MoveItemToTop(id);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public void MoveItemToBottom(long id)
    {
        _repository.MoveItemToBottom(id);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public long DuplicateItemToProfile(long sourceItemId, string targetAppKey, string targetProfileKey, PinScope pinScope)
    {
        var id = _repository.DuplicateItemToProfile(sourceItemId, targetAppKey, targetProfileKey, pinScope);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return id;
    }

    public void IncrementUseCount(long id) => _repository.IncrementUseCount(id);

    public void DeleteItem(long id)
    {
        _repository.DeleteItem(id);
        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public int ClearUnpinnedHistory(string? profileKey = null)
    {
        var deleted = _repository.ClearUnpinnedHistory(profileKey);
        if (deleted > 0)
            LibraryChanged?.Invoke(this, EventArgs.Empty);
        return deleted;
    }

    public void ApplyAppGroupMappings(IReadOnlyDictionary<string, string> mappings)
    {
        foreach (var (appKey, profileKey) in mappings)
        {
            _repository.SetAppProfileMapping(appKey, profileKey);
        }

        _settingsStore.Update(s =>
        {
            s.AppGroupMappings.Clear();
            foreach (var (appKey, profileKey) in mappings)
            {
                var normalizedApp = appKey.Trim().ToLowerInvariant();
                var normalizedProfile = string.IsNullOrWhiteSpace(profileKey)
                    ? normalizedApp
                    : profileKey.Trim().ToLowerInvariant();

                if (!string.Equals(normalizedProfile, normalizedApp, StringComparison.OrdinalIgnoreCase))
                {
                    s.AppGroupMappings[normalizedApp] = normalizedProfile;
                }
            }
        });

        LibraryChanged?.Invoke(this, EventArgs.Empty);
    }

    public (long TotalItems, long PinnedItems, long DatabaseFileBytes) GetStats() => _repository.GetStats();

    public void ExportSingleFileBackup(string destinationPath) => _repository.ExportSingleFileBackup(destinationPath);

    public int ImportBackup(string sourcePath, bool merge)
    {
        int count = _repository.ImportBackup(sourcePath, merge);
        if (!merge)
        {
            _settingsStore.Reload();
        }
        LibraryChanged?.Invoke(this, EventArgs.Empty);
        return count;
    }
}
