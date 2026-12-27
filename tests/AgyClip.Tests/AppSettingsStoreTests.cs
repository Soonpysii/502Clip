using System.Drawing;
using System.IO;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Storage;
using AgyClip.Views.Controllers;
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

    [Fact]
    public void ExplicitAppStripPlacement_RemembersOnlyHorizontalAndVertical_AndClearsCleanly()
    {
        var store = new AppSettingsStore(_repo);

        // Standard mode must NEVER be remembered
        Assert.False(WindowLayoutController.TryRememberAppStripPlacement(store, "inoproshop.exe", WindowDisplayMode.Standard, 100, 200, 400));
        Assert.False(WindowLayoutController.TryRememberAppStripPlacementIfUnremembered(store, "inoproshop.exe", WindowDisplayMode.Standard, 100, 200, 400));
        Assert.False(WindowLayoutController.HasRememberedAppStripPlacement(store.Current, "inoproshop.exe"));

        // Excluded shell process must not be remembered
        Assert.False(WindowLayoutController.TryRememberAppStripPlacement(store, "explorer.exe", WindowDisplayMode.CompactHorizontal, 100, 200, 500));

        // First move/mode-change on unremembered app records once
        Assert.True(WindowLayoutController.TryRememberAppStripPlacementIfUnremembered(store, "inoproshop.exe", WindowDisplayMode.CompactHorizontal, 120.5, 42.0, 610.0));
        Assert.True(WindowLayoutController.HasRememberedAppStripPlacement(store.Current, "inoproshop.exe"));
        Assert.Equal(WindowDisplayMode.CompactHorizontal, store.Current.FullscreenPreferredStripModes["inoproshop.exe"]);
        Assert.Equal(120.5, store.Current.FullscreenStripPlacements["inoproshop.exe|1"].Left);
        Assert.Equal(42.0, store.Current.FullscreenStripPlacements["inoproshop.exe|1"].Top);
        Assert.Equal(610.0, store.Current.FullscreenStripPlacements["inoproshop.exe|1"].Length);

        // Subsequent automatic attempts on already-remembered app must NOT overwrite
        Assert.False(WindowLayoutController.TryRememberAppStripPlacementIfUnremembered(store, "inoproshop.exe", WindowDisplayMode.CompactVertical, 880.0, 240.0, 460.0));
        Assert.Equal(WindowDisplayMode.CompactHorizontal, store.Current.FullscreenPreferredStripModes["inoproshop.exe"]);
        Assert.Equal(120.5, store.Current.FullscreenStripPlacements["inoproshop.exe|1"].Left);
        Assert.Equal(42.0, store.Current.FullscreenStripPlacements["inoproshop.exe|1"].Top);
        Assert.Equal(610.0, store.Current.FullscreenStripPlacements["inoproshop.exe|1"].Length);

        // Explicit click update overwrites saved mode + placement
        Assert.True(WindowLayoutController.TryRememberAppStripPlacement(store, "inoproshop.exe", WindowDisplayMode.CompactVertical, 910.0, 180.0, 500.0));
        Assert.Equal(WindowDisplayMode.CompactVertical, store.Current.FullscreenPreferredStripModes["inoproshop.exe"]);
        Assert.Equal(910.0, store.Current.FullscreenStripPlacements["inoproshop.exe|2"].Left);
        Assert.Equal(180.0, store.Current.FullscreenStripPlacements["inoproshop.exe|2"].Top);
        Assert.Equal(500.0, store.Current.FullscreenStripPlacements["inoproshop.exe|2"].Length);

        // Keep another app untouched when clearing inoproshop.exe, and clearing allows first-time auto-record again
        Assert.True(WindowLayoutController.TryRememberAppStripPlacement(store, "autoshop.exe", WindowDisplayMode.CompactVertical, 900.0, 120.0, 420.0));
        Assert.True(WindowLayoutController.TryClearAppStripPlacement(store, "inoproshop.exe"));
        Assert.False(WindowLayoutController.HasRememberedAppStripPlacement(store.Current, "inoproshop.exe"));
        Assert.True(WindowLayoutController.HasRememberedAppStripPlacement(store.Current, "autoshop.exe"));
        Assert.Equal(WindowDisplayMode.CompactVertical, store.Current.FullscreenPreferredStripModes["autoshop.exe"]);

        Assert.True(WindowLayoutController.TryRememberAppStripPlacementIfUnremembered(store, "inoproshop.exe", WindowDisplayMode.CompactHorizontal, 300.0, 50.0, 580.0));
        Assert.Equal(WindowDisplayMode.CompactHorizontal, store.Current.FullscreenPreferredStripModes["inoproshop.exe"]);
        Assert.Equal(300.0, store.Current.FullscreenStripPlacements["inoproshop.exe|1"].Left);
    }

    [Fact]
    public void WindowLayoutController_AutoApplyStripPlacement_RequiresMaximizedOrFullscreen()
    {
        var dbPath = Path.Combine(_tempDir, "fs_only_gate.db");
        using var repo = new SqliteClipRepository(dbPath);
        repo.Initialize();
        var store = new AppSettingsStore(repo);
        store.Update(s => s.CompactStripAutoHideAsPet = false);

        Assert.True(WindowLayoutController.TryRememberAppStripPlacement(store, "inoproshop.exe", WindowDisplayMode.CompactHorizontal, 100.0, 20.0, 520.0));

        // Windowed (non-maximized) focus MUST NOT trigger shape/position switch
        Assert.False(WindowLayoutController.ShouldAutoApplyAppStripPlacement(store.Current, "inoproshop.exe", isWindowFullScreenOrMaximized: false));

        // Maximized/fullscreen focus on remembered app MUST trigger
        Assert.True(WindowLayoutController.ShouldAutoApplyAppStripPlacement(store.Current, "inoproshop.exe", isWindowFullScreenOrMaximized: true));

        // Unremembered or excluded apps MUST NOT trigger even when maximized
        Assert.False(WindowLayoutController.ShouldAutoApplyAppStripPlacement(store.Current, "notepad.exe", isWindowFullScreenOrMaximized: true));
        Assert.False(WindowLayoutController.ShouldAutoApplyAppStripPlacement(store.Current, "explorer.exe", isWindowFullScreenOrMaximized: true));

        // Compact pet auto-hide mode always takes priority over strip memory
        store.Update(s => s.CompactStripAutoHideAsPet = true);
        Assert.False(WindowLayoutController.ShouldAutoApplyAppStripPlacement(store.Current, "inoproshop.exe", isWindowFullScreenOrMaximized: true));
    }

    [Fact]
    public void ThemeCatalog_IncludesAll12NaturalThemes_AndBuildsCompleteResourceDictionaries()
    {
        var all = AppThemeService.AllThemes;
        Assert.Equal(16, all.Count);
        Assert.Equal(12, all.Count(t => t.IsNatural));
        Assert.Equal(6, all.Count(t => t.IsNatural && !t.IsDark));
        Assert.Equal(6, all.Count(t => t.IsNatural && t.IsDark));

        string[] requiredKeys =
        {
            "BgPrimaryBrush", "BgSecondaryBrush", "BgCardBrush", "BgElevatedBrush", "BgInputBrush",
            "BorderSubtleBrush", "BorderStrongBrush", "AccentBrush", "BrandOrangeBrush", "BrandOrangeSoftBrush",
            "TextPrimaryBrush", "TextSecondaryBrush", "TextMutedBrush",
            "ShellSurfaceBrush", "PrimaryButtonGradientBrush", "BrandOrangeGradientBrush",
            "PrimaryButtonForegroundBrush", "BrandAccentInkBrush"
        };

        foreach (var desc in all)
        {
            Assert.Equal(desc.Id, AppThemeService.NormalizeTheme(desc.Id.ToUpperInvariant()));
            Assert.Contains(desc.LocalizationKey, AppLocalization.AllKeys);

            var dict = AgyClip.Infrastructure.ThemeBridge.BuildThemeDictionary(desc.Id);
            foreach (var key in requiredKeys)
                Assert.True(dict.Contains(key), $"Theme '{desc.Id}' is missing resource key '{key}'.");
        }

        // Verify exact reference hex colors for representative light & dark natural themes
        var glacier = AppThemeService.GetDescriptor(AppThemeService.GlacierSlate);
        Assert.Equal(new RgbByte(0xF2, 0xF6, 0xF9), glacier.Bg);
        Assert.Equal(new RgbByte(0x1F, 0x6F, 0x8B), glacier.Accent);

        var pine = AppThemeService.GetDescriptor(AppThemeService.MidnightPine);
        Assert.Equal(new RgbByte(0x0E, 0x17, 0x14), pine.Bg);
        Assert.Equal(new RgbByte(0x5F, 0xC7, 0x9A), pine.Accent);

        var dusk = AppThemeService.GetDescriptor(AppThemeService.AlpineDusk);
        Assert.Equal(new RgbByte(0x12, 0x15, 0x1C), dusk.Bg);
        Assert.Equal(new RgbByte(0xE8, 0xB1, 0x5C), dusk.Accent);
    }

    [Fact]
    public void StartupService_AutoStartArgs_AndLegacyMigration_WorkCorrectly()
    {
        Assert.False(StartupService.IsAutoStartArgs(null));
        Assert.False(StartupService.IsAutoStartArgs(Array.Empty<string>()));
        Assert.False(StartupService.IsAutoStartArgs(new[] { "--other" }));
        Assert.True(StartupService.IsAutoStartArgs(new[] { "--autostart" }));
        Assert.True(StartupService.IsAutoStartArgs(new[] { "--foo", "--AUTOSTART" }));

        Assert.Equal("\"C:\\Apps\\502Clip.exe\" --autostart", StartupService.BuildStartupCommand(@"C:\Apps\502Clip.exe"));
        Assert.Equal("\"C:\\Apps\\502Clip.exe\" --autostart", StartupService.BuildStartupCommand("\"C:\\Apps\\502Clip.exe\""));

        Assert.Null(StartupService.TryUpgradeLegacyStartupCommand(null));
        Assert.Null(StartupService.TryUpgradeLegacyStartupCommand("   "));
        Assert.Null(StartupService.TryUpgradeLegacyStartupCommand("\"C:\\Apps\\502Clip.exe\" --autostart"));
        Assert.Null(StartupService.TryUpgradeLegacyStartupCommand("\"C:\\Apps\\502Clip.exe\" --AUTOSTART"));
        Assert.Equal("\"C:\\Apps\\502Clip.exe\" --autostart", StartupService.TryUpgradeLegacyStartupCommand("\"C:\\Apps\\502Clip.exe\""));
    }

    public void Dispose()
    {
        _repo.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
