using System.IO;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Storage;
using AgyClip.ViewModels;
using Xunit;

namespace AgyClip.Tests;

public sealed class ClipLibraryServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteClipRepository _repo;
    private readonly AppSettingsStore _settingsStore;
    private readonly ClipLibraryService _library;

    public ClipLibraryServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "AgyClipLibTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _repo = new SqliteClipRepository(Path.Combine(_tempDir, "agyclip.db"));
        _repo.Initialize();
        _settingsStore = new AppSettingsStore(_repo);
        _library = new ClipLibraryService(_repo, _settingsStore);
    }

    [Fact]
    public void UpdateTextItem_RebuildsCanonicalUnicodeFormatAndRaisesLibraryChanged()
    {
        int changeCount = 0;
        _library.LibraryChanged += (_, _) => changeCount++;

        var id = _library.CreateManualSnippet("initial text", "T1", null, "code.exe", "code.exe", PinScope.AppPinned);
        Assert.Equal(1, changeCount);

        var updatedCode = "public static int Add(int a, int b) { return a + b; }";
        _library.UpdateItem(id, "加法函数", "util", updatedCode, PinScope.GlobalPinned, AppProfile.GlobalKey);
        Assert.Equal(2, changeCount);

        var item = _library.GetItemById(id);
        Assert.NotNull(item);
        Assert.Equal("加法函数", item!.Title);
        Assert.Equal(ClipContentType.Code, item.ContentType);
        Assert.Equal(PinScope.GlobalPinned, item.PinScope);

        var formats = _library.GetFormatsForItem(id);
        Assert.Single(formats);
        Assert.Equal(ClipboardFormatIds.UnicodeText, formats[0].FormatId);
        Assert.Equal(updatedCode, ClipContentHelper.DecodeUnicodeClipboardBytes(formats[0].RawData));
    }

    [Fact]
    public void ApplyAppGroupMappings_UpdatesBothRepositoryAndSettingsStore()
    {
        _library.UpsertApp(new AppProfile { AppKey = "code.exe", DisplayName = "VS Code", ProfileKey = "code.exe" });
        _library.UpsertApp(new AppProfile { AppKey = "cursor.exe", DisplayName = "Cursor", ProfileKey = "cursor.exe" });
        _library.CreateManualSnippet("a", null, null, "code.exe", "code.exe", PinScope.None);
        _library.CreateManualSnippet("b", null, null, "cursor.exe", "cursor.exe", PinScope.None);

        _library.ApplyAppGroupMappings(new Dictionary<string, string>
        {
            ["code.exe"] = "ide",
            ["cursor.exe"] = "ide"
        });

        Assert.Equal("ide", _settingsStore.Current.ResolveProfileKey("code.exe"));
        Assert.Equal("ide", _settingsStore.Current.ResolveProfileKey("cursor.exe"));
        Assert.Equal(2, _library.QueryItems(ViewScopeMode.CurrentApp, "ide").Count);
    }

    [Fact]
    public void SetActiveApp_ForceSwitch_ReloadsItemsEvenWhenSameAppKey()
    {
        var app = new AppProfile
        {
            AppKey = "inoproshop.exe",
            DisplayName = "Inovance PLC Engineering Platform",
            ProfileKey = "inoproshop.exe"
        };
        _library.UpsertApp(app);

        using var vm = new MainViewModel(_library, _settingsStore);
        // First activation sets active keys when DB has no items yet
        vm.SetActiveApp(app, forceSwitch: false);
        Assert.Empty(vm.Items);

        // Insert item directly into library without firing ViewModel refresh
        _library.CreateManualSnippet("A04", "A04", null, "inoproshop.exe", "inoproshop.exe", PinScope.None);

        // Calling with forceSwitch: false keeps stale empty collection because app didn't change
        vm.SetActiveApp(app, forceSwitch: false);
        Assert.Empty(vm.Items);

        // Calling with forceSwitch: true must always reload Items even when app keys match
        vm.SetActiveApp(app, forceSwitch: true);
        Assert.Single(vm.Items);
        Assert.Equal("A04", vm.Items[0].Title);
    }

    public void Dispose()
    {
        _repo.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
