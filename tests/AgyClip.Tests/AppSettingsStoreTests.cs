using System.IO;
using AgyClip.Models;
using AgyClip.Services;
using AgyClip.Storage;
using Xunit;

namespace AgyClip.Tests;

public sealed class AppSettingsStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteClipRepository _repo;

    public AppSettingsStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "AgyClipSettingsTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _repo = new SqliteClipRepository(Path.Combine(_tempDir, "agyclip.db"));
        _repo.Initialize();
    }

    [Fact]
    public void Update_SanitizesNaNCoordinates_PersistsAtomically_AndRaisesSettingsChanged()
    {
        var store = new AppSettingsStore(_repo);
        int changeEvents = 0;
        store.SettingsChanged += (_, _) => changeEvents++;

        store.Update(s =>
        {
            s.DisplayMode = WindowDisplayMode.CompactVertical;
            s.Language = AppLocalization.EnUs;
            s.AutoPasteOnClick = true;
            s.ShowTopmostBorder = false;
            s.UnpinWindowsOnExit = false;
            s.CompactVerticalLeft = double.NaN;
            s.CompactVerticalTop = double.PositiveInfinity;
            s.CompactHorizontalLeft = 320.5;
            s.WindowOpacity = 2.5;
        });

        Assert.Equal(1, changeEvents);
        Assert.Equal(AppLocalization.EnUs, store.Current.Language);
        Assert.True(store.Current.AutoPasteOnClick);
        Assert.False(store.Current.ShowTopmostBorder);
        Assert.False(store.Current.UnpinWindowsOnExit);
        Assert.Null(store.Current.CompactVerticalLeft);
        Assert.Null(store.Current.CompactVerticalTop);
        Assert.Equal(320.5, store.Current.CompactHorizontalLeft);
        Assert.Equal(1.0, store.Current.WindowOpacity);

        // Reload in a brand new store to verify persistence
        var reloadedStore = new AppSettingsStore(_repo);
        Assert.Equal(WindowDisplayMode.CompactVertical, reloadedStore.Current.DisplayMode);
        Assert.Equal(AppLocalization.EnUs, reloadedStore.Current.Language);
        Assert.True(reloadedStore.Current.AutoPasteOnClick);
        Assert.False(reloadedStore.Current.ShowTopmostBorder);
        Assert.False(reloadedStore.Current.UnpinWindowsOnExit);
        Assert.Equal(320.5, reloadedStore.Current.CompactHorizontalLeft);
        Assert.Null(reloadedStore.Current.CompactVerticalLeft);
    }

    public void Dispose()
    {
        _repo.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
