using System.IO;
using System.Text;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Storage;
using Xunit;

namespace AgyClip.Tests;

public sealed class SqliteClipRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly SqliteClipRepository _repo;

    public SqliteClipRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "AgyClipTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "agyclip.db");
        _repo = new SqliteClipRepository(_dbPath);
        _repo.Initialize();
    }

    [Fact]
    public void SaveAndRetrieve_PerAppIsolation_AndCustomBinaryFormats_LosslessRoundTrip()
    {
        _repo.UpsertApp(new AppProfile { AppKey = "code.exe", DisplayName = "VS Code", ProfileKey = "code.exe" });
        _repo.UpsertApp(new AppProfile { AppKey = "wechat.exe", DisplayName = "微信", ProfileKey = "wechat.exe" });

        // Arbitrary binary custom format payload (e.g. CAD / Figma / Office binary)
        var rawBinary = new byte[256];
        for (int i = 0; i < rawBinary.Length; i++) rawBinary[i] = (byte)(255 - i);

        var customFormats = new List<ClipFormatData>
        {
            new()
            {
                FormatId = 0xC123,
                FormatName = "AutoCAD.r24.CustomBlock",
                IsCustom = true,
                RawData = rawBinary
            },
            new()
            {
                FormatId = 0xC124,
                FormatName = "Vendor.ExtraMeta",
                IsCustom = true,
                RawData = Encoding.UTF8.GetBytes("{\"layer\":\"main\"}")
            }
        };

        var codeItem = ClipboardCaptureProcessor.BuildClipItem(customFormats, "code.exe", "code.exe", false)!;
        var codeId = _repo.SaveCapturedItem(codeItem, customFormats);

        var wxId = _repo.CreateManualSnippet("收到，马上处理！", "快捷回复", null, "wechat.exe", "wechat.exe", PinScope.None);

        // CurrentApp query for code.exe only returns code.exe items
        var codeResults = _repo.QueryItems(ViewScopeMode.CurrentApp, "code.exe");
        Assert.Single(codeResults);
        Assert.Equal(codeId, codeResults[0].Id);
        Assert.Equal(ClipContentType.Custom, codeResults[0].ContentType);

        // Verify raw binary formats round-trip losslessly
        var restoredFormats = _repo.GetFormatsForItem(codeId);
        Assert.Equal(2, restoredFormats.Count);
        Assert.Equal("AutoCAD.r24.CustomBlock", restoredFormats[0].FormatName);
        Assert.True(restoredFormats[0].IsCustom);
        Assert.Equal(rawBinary, restoredFormats[0].RawData);

        // CurrentApp query for wechat.exe only returns wechat.exe items
        var wxResults = _repo.QueryItems(ViewScopeMode.CurrentApp, "wechat.exe");
        Assert.Single(wxResults);
        Assert.Equal(wxId, wxResults[0].Id);

        // AllHistory query returns both
        var allResults = _repo.QueryItems(ViewScopeMode.AllHistory, null);
        Assert.Equal(2, allResults.Count);
    }

    [Fact]
    public void Deduplication_SameHashWithinSameProfile_UpdatesTimestampInsteadOfDuplicating()
    {
        var text = "public async Task RunAsync() { await Task.Yield(); }";
        var item1 = ClipContentHelper.BuildManualTextItem(text, null, null, "code.exe", "code.exe", PinScope.None, out var f1);
        item1.UpdatedAtUtc = 1000;
        var id1 = _repo.SaveCapturedItem(item1, f1);

        var item2 = ClipContentHelper.BuildManualTextItem(text, null, null, "code.exe", "code.exe", PinScope.None, out var f2);
        item2.UpdatedAtUtc = 5000;
        var id2 = _repo.SaveCapturedItem(item2, f2);

        Assert.Equal(id1, id2);
        var items = _repo.QueryItems(ViewScopeMode.CurrentApp, "code.exe");
        Assert.Single(items);
        Assert.Equal(5000, items[0].UpdatedAtUtc);
    }

    [Fact]
    public void HistoryEviction_PreservesPinnedSnippets_AndEvictsOldestUnpinned()
    {
        // Create 1 pinned snippet
        var pinnedId = _repo.CreateManualSnippet("pinned template", "模板", null, "code.exe", "code.exe", PinScope.AppPinned);

        // Create 5 unpinned items with maxHistoryPerApp = 2
        var createdIds = new List<long>();
        for (int i = 1; i <= 5; i++)
        {
            var item = ClipContentHelper.BuildManualTextItem($"history-{i}", null, null, "code.exe", "code.exe", PinScope.None, out var fmts);
            item.UpdatedAtUtc = 1000 + i * 100;
            createdIds.Add(_repo.SaveCapturedItem(item, fmts, maxHistoryPerApp: 2, maxGlobalHistory: 100));
        }

        var remaining = _repo.QueryItems(ViewScopeMode.CurrentApp, "code.exe");
        Assert.Equal(3, remaining.Count); // 1 pinned + 2 newest history
        Assert.Contains(remaining, x => x.Id == pinnedId);
        Assert.Contains(remaining, x => x.Id == createdIds[4]);
        Assert.Contains(remaining, x => x.Id == createdIds[3]);
        Assert.DoesNotContain(remaining, x => x.Id == createdIds[0]);
    }

    [Fact]
    public void AppGroupMapping_MergesTwoAppsIntoSharedClipboardSpace()
    {
        _repo.UpsertApp(new AppProfile { AppKey = "code.exe", DisplayName = "VS Code", ProfileKey = "code.exe" });
        _repo.UpsertApp(new AppProfile { AppKey = "cursor.exe", DisplayName = "Cursor", ProfileKey = "cursor.exe" });

        _repo.CreateManualSnippet("from vscode", null, null, "code.exe", "code.exe", PinScope.None);
        _repo.CreateManualSnippet("from cursor", null, null, "cursor.exe", "cursor.exe", PinScope.None);

        Assert.Single(_repo.QueryItems(ViewScopeMode.CurrentApp, "code.exe"));

        // Merge both into "ide" profile
        _repo.SetAppProfileMapping("code.exe", "ide");
        _repo.SetAppProfileMapping("cursor.exe", "ide");

        var shared = _repo.QueryItems(ViewScopeMode.CurrentApp, "ide");
        Assert.Equal(2, shared.Count);
    }

    [Fact]
    public void ExportSingleFileBackup_AndMergeImport_WorksCleanly()
    {
        _repo.CreateManualSnippet("global snippet 1", "G1", "tag1", AppProfile.GlobalKey, AppProfile.GlobalKey, PinScope.GlobalPinned);
        _repo.CreateManualSnippet("code snippet 1", "C1", null, "code.exe", "code.exe", PinScope.AppPinned);

        var backupPath = Path.Combine(_tempDir, "backup_single.db");
        _repo.ExportSingleFileBackup(backupPath);
        Assert.True(File.Exists(backupPath));

        // Open a brand new repository and merge-import backup
        var secondDbPath = Path.Combine(_tempDir, "second.db");
        using var secondRepo = new SqliteClipRepository(secondDbPath);
        secondRepo.Initialize();
        secondRepo.CreateManualSnippet("already exists locally", "Local", null, "notepad.exe", "notepad.exe", PinScope.None);

        int mergedCount = secondRepo.ImportBackup(backupPath, merge: true);
        Assert.Equal(2, mergedCount);

        // Re-importing same backup merges 0 duplicates
        int mergedAgain = secondRepo.ImportBackup(backupPath, merge: true);
        Assert.Equal(0, mergedAgain);

        var all = secondRepo.QueryItems(ViewScopeMode.AllHistory, null);
        Assert.Equal(3, all.Count);

        // Verify checkpoint leaves single file cleanly
        secondRepo.CheckpointToSingleFile();
        Assert.True(File.Exists(secondDbPath));
    }

    [Fact]
    public void SaveAndLoadSettings_WithDefaultFreshSettings_DoesNotThrowOnJsonSerialization()
    {
        var fresh = new AppSettings();
        _repo.SaveSettings(fresh);
        var loaded = _repo.LoadSettings();

        Assert.Null(loaded.LastLeft);
        Assert.Null(loaded.CompactHorizontalLeft);
        Assert.Null(loaded.CompactVerticalLeft);
        Assert.Equal(WindowDisplayMode.CompactVertical, loaded.DisplayMode);
        Assert.True(loaded.CompactStripAutoHideAsPet);
        Assert.False(loaded.AutoCaptureClipboard);
    }

    [Fact]
    public void ReplaceItemContent_UpdatesPayloadLosslessly_WhilePreservingTagMetadata()
    {
        var oldBytes = Encoding.UTF8.GetBytes("LD-V3-OLD-BLOCK-001");
        var oldFormats = new List<ClipFormatData>
        {
            new() { FormatId = 0xC201, FormatName = "LD Clip Format V3", IsCustom = true, RawData = oldBytes }
        };
        var initial = ClipboardCaptureProcessor.BuildClipItem(oldFormats, "plc.exe", "plc.exe", false)!;
        initial.Title = "AXIS";
        initial.Note = "Servo axis template";
        initial.PinScope = PinScope.AppPinned;
        long id = _repo.SaveCapturedItem(initial, oldFormats);
        _repo.SetFavorite(id, true);
        _repo.IncrementUseCount(id);

        var settingsStore = new AppSettingsStore(_repo);
        var library = new ClipLibraryService(_repo, settingsStore);
        bool libraryChangedFired = false;
        library.LibraryChanged += (_, _) => libraryChangedFired = true;

        var newBytes = new byte[128];
        for (int i = 0; i < newBytes.Length; i++) newBytes[i] = (byte)(i ^ 0x5A);
        var newFormats = new List<ClipFormatData>
        {
            new() { FormatId = 0xC201, FormatName = "LD Clip Format V3", IsCustom = true, RawData = newBytes }
        };
        var replacement = ClipboardCaptureProcessor.BuildClipItem(newFormats, "plc.exe", "plc.exe", false)!;

        Assert.True(library.ReplaceItemContent(id, replacement, newFormats));
        Assert.True(libraryChangedFired);
        Assert.False(library.ReplaceItemContent(999_999, replacement, newFormats));

        var updated = library.GetItemById(id)!;
        Assert.Equal(id, updated.Id);
        Assert.Equal("AXIS", updated.Title);
        Assert.Equal("Servo axis template", updated.Note);
        Assert.True(updated.IsFavorite);
        Assert.Equal(PinScope.AppPinned, updated.PinScope);
        Assert.Equal("plc.exe", updated.AppKey);
        Assert.Equal("plc.exe", updated.ProfileKey);
        Assert.Equal(1, updated.UseCount);
        Assert.Equal(ClipContentType.Custom, updated.ContentType);
        Assert.Equal(newBytes.Length, updated.TotalBytes);
        Assert.Equal(replacement.ContentHash, updated.ContentHash);

        var storedFormats = library.GetFormatsForItem(id);
        Assert.Single(storedFormats);
        Assert.Equal("LD Clip Format V3", storedFormats[0].FormatName);
        Assert.Equal(newBytes, storedFormats[0].RawData);
    }

    [Fact]
    public void Ordering_NewItemsAppendToEnd_AndSupportDragReorderMoveTopAndMoveBottom()
    {
        var settingsStore = new AppSettingsStore(_repo);
        var library = new ClipLibraryService(_repo, settingsStore);

        long otherId = library.CreateManualSnippet("other-app", "Other", null, "notepad.exe", "notepad.exe", PinScope.None);
        long id1 = library.CreateManualSnippet("first", "A", null, "code.exe", "code.exe", PinScope.None);
        long id2 = library.CreateManualSnippet("second", "B", null, "code.exe", "code.exe", PinScope.None);
        long id3 = library.CreateManualSnippet("third", "C", null, "code.exe", "code.exe", PinScope.None);

        // 1. Newly saved clips appear at the end in insertion order
        var initial = library.QueryItems(ViewScopeMode.CurrentApp, "code.exe").Select(x => x.Id).ToList();
        Assert.Equal([id1, id2, id3], initial);

        // 2. Drag reorder persists cleanly without disturbing other apps
        library.ReorderItems([id3, id1, id2]);
        Assert.Equal([id3, id1, id2], library.QueryItems(ViewScopeMode.CurrentApp, "code.exe").Select(x => x.Id).ToList());
        Assert.Single(library.QueryItems(ViewScopeMode.CurrentApp, "notepad.exe"), x => x.Id == otherId);

        // 3. Move to Top places item at index 0
        library.MoveItemToTop(id2);
        Assert.Equal([id2, id3, id1], library.QueryItems(ViewScopeMode.CurrentApp, "code.exe").Select(x => x.Id).ToList());

        // 4. Move to Bottom places item at the very end
        library.MoveItemToBottom(id2);
        Assert.Equal([id3, id1, id2], library.QueryItems(ViewScopeMode.CurrentApp, "code.exe").Select(x => x.Id).ToList());

        // 5. Another newly saved item still appends after the reordered list
        long id4 = library.CreateManualSnippet("fourth", "D", null, "code.exe", "code.exe", PinScope.None);
        Assert.Equal([id3, id1, id2, id4], library.QueryItems(ViewScopeMode.CurrentApp, "code.exe").Select(x => x.Id).ToList());
    }

    public void Dispose()
    {
        _repo.Dispose();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup race
        }
    }
}
