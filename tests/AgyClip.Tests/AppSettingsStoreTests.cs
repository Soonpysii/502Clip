using System.Drawing;
using System.IO;
using AgyClip.Models;
using AgyClip.Native;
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

    [Fact]
    public void FullscreenStripPlacements_PersistPerAppAndMode_AndSanitizeInvalidCoords()
    {
        var store = new AppSettingsStore(_repo);
        var hKey = AppSettings.BuildFullscreenPlacementKey("PLC.exe", WindowDisplayMode.CompactHorizontal)!;
        var vKey = AppSettings.BuildFullscreenPlacementKey("PLC.exe", WindowDisplayMode.CompactVertical)!;
        var badKey = AppSettings.BuildFullscreenPlacementKey("bad.exe", WindowDisplayMode.CompactHorizontal)!;

        Assert.NotEqual(hKey, vKey);
        Assert.Null(AppSettings.BuildFullscreenPlacementKey("plc.exe", WindowDisplayMode.Standard));
        Assert.Null(AppSettings.BuildFullscreenPlacementKey(AppProfile.GlobalKey, WindowDisplayMode.CompactHorizontal));
        Assert.Null(AppSettings.BuildFullscreenPlacementKey("explorer.exe", WindowDisplayMode.CompactHorizontal));
        Assert.Null(AppSettings.BuildFullscreenPlacementKey("explorer.exe", WindowDisplayMode.CompactVertical));
        Assert.Null(AppSettings.BuildFullscreenPlacementKey("SearchHost.exe", WindowDisplayMode.CompactHorizontal));

        // Explorer is ignored by default on fresh installs
        Assert.True(store.Current.IsProcessIgnored("explorer.exe"));

        store.Update(s =>
        {
            s.FullscreenStripPlacements[hKey] = new AppStripPlacement { Left = 640, Top = 10, Length = 520 };
            s.FullscreenStripPlacements[vKey] = new AppStripPlacement { Left = 1800, Top = 220, Length = 460 };
            s.FullscreenStripPlacements[badKey] = new AppStripPlacement { Left = double.NaN, Top = 20, Length = 300 };
            s.FullscreenStripPlacements["explorer.exe|1"] = new AppStripPlacement { Left = 100, Top = 20, Length = 400 };
            s.FullscreenPreferredStripModes["plc.exe"] = WindowDisplayMode.CompactHorizontal;
            s.FullscreenPreferredStripModes["code.exe"] = WindowDisplayMode.CompactVertical;
            s.FullscreenPreferredStripModes["badstd.exe"] = WindowDisplayMode.Standard;
            s.FullscreenPreferredStripModes["explorer.exe"] = WindowDisplayMode.CompactHorizontal;
        });

        Assert.True(store.Current.FullscreenStripPlacements.ContainsKey(hKey));
        Assert.True(store.Current.FullscreenStripPlacements.ContainsKey(vKey));
        Assert.False(store.Current.FullscreenStripPlacements.ContainsKey(badKey));
        Assert.False(store.Current.FullscreenStripPlacements.ContainsKey("explorer.exe|1"));
        Assert.Equal(WindowDisplayMode.CompactHorizontal, store.Current.FullscreenPreferredStripModes["plc.exe"]);
        Assert.Equal(WindowDisplayMode.CompactVertical, store.Current.FullscreenPreferredStripModes["code.exe"]);
        Assert.False(store.Current.FullscreenPreferredStripModes.ContainsKey("badstd.exe"));
        Assert.False(store.Current.FullscreenPreferredStripModes.ContainsKey("explorer.exe"));

        var reloaded = new AppSettingsStore(_repo);
        var rh = reloaded.Current.FullscreenStripPlacements[hKey];
        var rv = reloaded.Current.FullscreenStripPlacements[vKey];
        Assert.Equal(640, rh.Left);
        Assert.Equal(10, rh.Top);
        Assert.Equal(520, rh.Length);
        Assert.Equal(1800, rv.Left);
        Assert.Equal(220, rv.Top);
        Assert.Equal(460, rv.Length);
        Assert.Equal(WindowDisplayMode.CompactHorizontal, reloaded.Current.FullscreenPreferredStripModes["plc.exe"]);
        Assert.Equal(WindowDisplayMode.CompactVertical, reloaded.Current.FullscreenPreferredStripModes["code.exe"]);

        // Legacy settings without explorer.exe are auto-migrated once, while manual removal is respected afterward
        var legacy = new AppSettings
        {
            ExplorerDefaultIgnoreMigrated = false,
            IgnoredProcesses = new List<string> { "keepass.exe" }
        };
        _repo.SaveSettings(legacy);
        var migratedStore = new AppSettingsStore(_repo);
        Assert.True(migratedStore.Current.ExplorerDefaultIgnoreMigrated);
        Assert.True(migratedStore.Current.IsProcessIgnored("explorer.exe"));

        migratedStore.Update(s => s.IgnoredProcesses.RemoveAll(p => string.Equals(p, "explorer.exe", StringComparison.OrdinalIgnoreCase)));
        var afterUserRemoval = new AppSettingsStore(_repo);
        Assert.False(afterUserRemoval.Current.IsProcessIgnored("explorer.exe"));
    }

    [Fact]
    public void EvaluateFullScreenOrMaximized_DetectsMaximizedTrueFullscreenAndWindowedCorrectly()
    {
        var monitor = new Rectangle(0, 0, 1920, 1080);
        var work = new Rectangle(0, 0, 1920, 1040);

        // Maximized window -> true
        Assert.True(Win32WindowHook.EvaluateFullScreenOrMaximized(true, false, new Rectangle(100, 100, 800, 600), monitor, work));
        // Minimized window -> false even if zoomed flag set
        Assert.False(Win32WindowHook.EvaluateFullScreenOrMaximized(true, true, monitor, monitor, work));
        // True F11 / borderless fullscreen covering monitor -> true
        Assert.True(Win32WindowHook.EvaluateFullScreenOrMaximized(false, false, new Rectangle(0, 0, 1920, 1080), monitor, work));
        // Pseudo-maximized custom-chrome covering work area -> true
        Assert.True(Win32WindowHook.EvaluateFullScreenOrMaximized(false, false, new Rectangle(0, 0, 1920, 1040), monitor, work));
        // Normal smaller floating window -> false
        Assert.False(Win32WindowHook.EvaluateFullScreenOrMaximized(false, false, new Rectangle(200, 120, 1100, 720), monitor, work));
    }

    [Fact]
    public void WindowOpacity_SupportsFiveToHundredPercentRange_AndHotkeyFormatterWorks()
    {
        var store = new AppSettingsStore(_repo);

        store.Update(s => s.WindowOpacity = 0.05);
        Assert.Equal(0.05, store.Current.WindowOpacity, 4);

        var reloaded = new AppSettingsStore(_repo);
        Assert.Equal(0.05, reloaded.Current.WindowOpacity, 4);

        store.Update(s => s.WindowOpacity = 0.01);
        Assert.Equal(0.05, store.Current.WindowOpacity, 4);

        Assert.Equal("Alt+A", AgyClip.Views.Controllers.WindowHotkeyController.FormatHotkey(Win32WindowStyles.MOD_ALT, 0x41));
        Assert.Equal("Ctrl+Shift+F2", AgyClip.Views.Controllers.WindowHotkeyController.FormatHotkey(
            Win32WindowStyles.MOD_CONTROL | Win32WindowStyles.MOD_SHIFT, 0x71));
    }

    [Fact]
    public void TrayVisibilityAndCompactPetDockAnchor_PersistAndSanitize()
    {
        var store = new AppSettingsStore(_repo);
        Assert.False(store.Current.IsHiddenToTray);
        Assert.Null(store.Current.CompactPetDockEdge);
        Assert.Null(store.Current.CompactPetDockLeft);
        Assert.Null(store.Current.CompactPetDockTop);

        store.Update(s =>
        {
            s.IsHiddenToTray = true;
            s.CompactPetDockEdge = DockEdge.Left;
            s.CompactPetDockLeft = 0;
            s.CompactPetDockTop = 240.5;
        });

        var reloaded = new AppSettingsStore(_repo);
        Assert.True(reloaded.Current.IsHiddenToTray);
        Assert.Equal(DockEdge.Left, reloaded.Current.CompactPetDockEdge);
        Assert.Equal(0, reloaded.Current.CompactPetDockLeft);
        Assert.Equal(240.5, reloaded.Current.CompactPetDockTop);

        reloaded.Update(s =>
        {
            s.IsHiddenToTray = false;
            s.CompactPetDockEdge = DockEdge.None;
            s.CompactPetDockLeft = double.NaN;
            s.CompactPetDockTop = double.PositiveInfinity;
        });

        Assert.False(reloaded.Current.IsHiddenToTray);
        Assert.Null(reloaded.Current.CompactPetDockEdge);
        Assert.Null(reloaded.Current.CompactPetDockLeft);
        Assert.Null(reloaded.Current.CompactPetDockTop);

        var reloadedInvalid = new AppSettingsStore(_repo);
        Assert.False(reloadedInvalid.Current.IsHiddenToTray);
        Assert.Null(reloadedInvalid.Current.CompactPetDockEdge);
        Assert.Null(reloadedInvalid.Current.CompactPetDockLeft);
        Assert.Null(reloadedInvalid.Current.CompactPetDockTop);
    }

    [Fact]
    public void AirDropSettings_DefaultsSanitizationAndPersistence()
    {
        var store = new AppSettingsStore(_repo);
        Assert.True(store.Current.AirDropEnabled);
        Assert.False(string.IsNullOrWhiteSpace(store.Current.AirDropDeviceId));
        string initialDeviceId = store.Current.AirDropDeviceId!;

        store.Update(s =>
        {
            s.AirDropEnabled = false;
            s.AirDropDeviceName = "  Desk-PC  ";
            s.AirDropSaveDirectory = @"  D:\AirDrop  ";
            s.AirDropMaxStreams = 6; // invalid -> coerced to 0
            s.AirDropTrustedDeviceIds = new List<string> { " devA ", "DEVA", "", "devB" };
        });

        Assert.False(store.Current.AirDropEnabled);
        Assert.Equal("Desk-PC", store.Current.AirDropDeviceName);
        Assert.Equal(@"D:\AirDrop", store.Current.AirDropSaveDirectory);
        Assert.Equal(0, store.Current.AirDropMaxStreams);
        Assert.Equal(new[] { "devA", "devB" }, store.Current.AirDropTrustedDeviceIds);

        var reloaded = new AppSettingsStore(_repo);
        Assert.False(reloaded.Current.AirDropEnabled);
        Assert.Equal(initialDeviceId, reloaded.Current.AirDropDeviceId);
        Assert.Equal("Desk-PC", reloaded.Current.AirDropDeviceName);
        Assert.Equal(@"D:\AirDrop", reloaded.Current.AirDropSaveDirectory);
        Assert.Equal(0, reloaded.Current.AirDropMaxStreams);
        Assert.Equal(new[] { "devA", "devB" }, reloaded.Current.AirDropTrustedDeviceIds);
    }

    public void Dispose()
    {
        _repo.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
