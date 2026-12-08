namespace AgyClip.Models;

public interface IClipRepository : IDisposable
{
    string DatabasePath { get; }

    void Initialize();
    void UpsertApp(AppProfile app);
    List<AppProfile> GetAllApps();
    AppProfile? GetApp(string appKey);
    void SetAppProfileMapping(string appKey, string newProfileKey);

    long SaveCapturedItem(
        ClipItem item,
        IReadOnlyList<ClipFormatData> formats,
        int maxHistoryPerApp = 150,
        int maxGlobalHistory = 1500);

    long CreateManualSnippet(
        string text,
        string? title,
        string? note,
        string appKey,
        string profileKey,
        PinScope pinScope);

    List<ClipItem> QueryItems(
        ViewScopeMode mode,
        string? activeProfileKey,
        string? searchKeyword = null,
        ClipContentType? typeFilter = null,
        int limit = 250,
        bool favoritesOnly = false);

    ClipItem? GetItemById(long id);
    List<ClipFormatData> GetFormatsForItem(long itemId);

    void UpdateItem(
        long id,
        string? title,
        string? note,
        string? newPlainText = null,
        PinScope? newPinScope = null,
        string? newProfileKey = null);

    bool ReplaceItemContent(long id, ClipItem newContent, IReadOnlyList<ClipFormatData> formats);

    long DuplicateItemToProfile(long sourceItemId, string targetAppKey, string targetProfileKey, PinScope pinScope);
    void SetPinScope(long id, PinScope scope);
    void SetFavorite(long id, bool isFavorite);
    void ReorderItems(IReadOnlyList<long> orderedItemIds);
    void MoveItemToTop(long id);
    void MoveItemToBottom(long id);
    void IncrementUseCount(long id);
    void DeleteItem(long id);
    int ClearUnpinnedHistory(string? profileKey = null);

    AppSettings LoadSettings();
    void SaveSettings(AppSettings settings);

    (long TotalItems, long PinnedItems, long DatabaseFileBytes) GetStats();
    void ExportSingleFileBackup(string destinationPath);
    int ImportBackup(string sourcePath, bool merge);
    void CheckpointToSingleFile();
}

public interface IAppSettingsStore
{
    AppSettings Current { get; }
    event EventHandler<AppSettings>? SettingsChanged;

    void Update(Action<AppSettings> mutator);
    void Reload();
}

public interface IClipLibraryService
{
    string DatabasePath { get; }
    event EventHandler? LibraryChanged;

    List<AppProfile> GetAllApps();
    void UpsertApp(AppProfile app);
    List<ClipItem> QueryItems(ViewScopeMode mode, string? activeProfileKey, string? searchKeyword = null, ClipContentType? typeFilter = null, int limit = 250, bool favoritesOnly = false);
    ClipItem? GetItemById(long id);
    List<ClipFormatData> GetFormatsForItem(long itemId);
    long SaveCapturedItem(ClipItem item, IReadOnlyList<ClipFormatData> formats);
    long CreateManualSnippet(string text, string? title, string? note, string appKey, string profileKey, PinScope pinScope);
    void UpdateItem(long id, string? title, string? note, string? newPlainText = null, PinScope? newPinScope = null, string? newProfileKey = null);
    bool ReplaceItemContent(long id, ClipItem newContent, IReadOnlyList<ClipFormatData> formats);
    void SetPinScope(long id, PinScope scope);
    void SetFavorite(long id, bool isFavorite);
    void ReorderItems(IReadOnlyList<long> orderedItemIds);
    void MoveItemToTop(long id);
    void MoveItemToBottom(long id);
    long DuplicateItemToProfile(long sourceItemId, string targetAppKey, string targetProfileKey, PinScope pinScope);
    void IncrementUseCount(long id);
    void DeleteItem(long id);
    int ClearUnpinnedHistory(string? profileKey = null);
    void ApplyAppGroupMappings(IReadOnlyDictionary<string, string> mappings);
    (long TotalItems, long PinnedItems, long DatabaseFileBytes) GetStats();
    void ExportSingleFileBackup(string destinationPath);
    int ImportBackup(string sourcePath, bool merge);
}
