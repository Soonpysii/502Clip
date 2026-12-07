using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Storage;
using AgyClip.ViewModels;
using AgyClip.Views.Controls;
using Xunit;

namespace AgyClip.Tests;

public sealed class FavoritesAndGripPetTests : IDisposable
{
    private readonly string _tempDir;

    public FavoritesAndGripPetTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "502Clip_v120_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void Favorites_FilterProtectFromClearAndPrune_AndPersistAcrossBackup()
    {
        var dbPath = Path.Combine(_tempDir, "fav.db");
        using var repo = new SqliteClipRepository(dbPath);
        repo.Initialize();

        long id1 = repo.CreateManualSnippet("Hello Favorite One", "Fav1", null, "notepad.exe", "notepad.exe", PinScope.None);
        Thread.Sleep(15);
        long id2 = repo.CreateManualSnippet("Regular Note Two", "Reg2", null, "notepad.exe", "notepad.exe", PinScope.None);
        Thread.Sleep(15);
        long id3 = repo.CreateManualSnippet("Another Favorite Three", "Fav3", null, "code.exe", "code.exe", PinScope.None);

        var orderBefore = repo.QueryItems(ViewScopeMode.AllHistory, null).Select(i => i.Id).ToList();
        Assert.Equal([id3, id2, id1], orderBefore);

        repo.SetFavorite(id1, true);
        repo.SetFavorite(id3, true);

        // Toggling favorite must NEVER change item sort order
        var orderAfter = repo.QueryItems(ViewScopeMode.AllHistory, null).Select(i => i.Id).ToList();
        Assert.Equal(orderBefore, orderAfter);

        // Favorites-only query returns starred items across all apps without changing scope tabs
        var favs = repo.QueryItems(ViewScopeMode.CurrentApp, "notepad.exe", favoritesOnly: true);
        Assert.Equal(2, favs.Count);
        Assert.All(favs, item => Assert.True(item.IsFavorite));

        // Search inside favorites works cleanly
        var searchedFavs = repo.QueryItems(ViewScopeMode.CurrentApp, "notepad.exe", searchKeyword: "Three", favoritesOnly: true);
        Assert.Single(searchedFavs);
        Assert.Equal(id3, searchedFavs[0].Id);

        // Clearing unpinned history deletes non-favorited regular item but protects favorites
        int deleted = repo.ClearUnpinnedHistory();
        Assert.Equal(1, deleted);
        Assert.Null(repo.GetItemById(id2));
        Assert.NotNull(repo.GetItemById(id1));
        Assert.NotNull(repo.GetItemById(id3));

        // Unfavorite works cleanly
        repo.SetFavorite(id1, false);
        var remainingFavs = repo.QueryItems(ViewScopeMode.AllHistory, null, favoritesOnly: true);
        Assert.Single(remainingFavs);
        Assert.Equal(id3, remainingFavs[0].Id);

        // Backup export & import preserves IsFavorite flag
        var backupPath = Path.Combine(_tempDir, "backup.db");
        repo.ExportSingleFileBackup(backupPath);

        var restoredPath = Path.Combine(_tempDir, "restored.db");
        using var restored = new SqliteClipRepository(restoredPath);
        restored.Initialize();
        int imported = restored.ImportBackup(backupPath, merge: true);
        Assert.True(imported >= 2);
        var restoredFavs = restored.QueryItems(ViewScopeMode.AllHistory, null, favoritesOnly: true);
        Assert.Single(restoredFavs);
        Assert.Equal("Fav3", restoredFavs[0].Title);
    }

    [Fact]
    public void GripPetCatalog_BuiltInPetsAreValidAndRenderAllFrames()
    {
        var petsDir = Path.Combine(_tempDir, "pets");
        var catalog = new GripPetCatalogService(petsDir);
        var pets = catalog.GetAllPets();

        Assert.True(pets.Count >= 11);
        Assert.Contains(pets, p => p.Id == "dots");
        Assert.Contains(pets, p => p.Id == "elec-mouse");
        Assert.Contains(pets, p => p.Id == "chomp-ball");
        Assert.Contains(pets, p => p.Id == "pixel-cat");
        Assert.Contains(pets, p => p.Id == "arcade-ghost");
        Assert.Contains(pets, p => p.Id == "cyber-bot");
        Assert.Contains(pets, p => p.Id == "happy-slime");
        Assert.Contains(pets, p => p.Id == "pixel-mario");
        Assert.Contains(pets, p => p.Id == "pixel-luigi");
        Assert.Contains(pets, p => p.Id == "iron-hero");
        Assert.Contains(pets, p => p.Id == "princess-zelda");

        // Reference .502pet assets and guide must be seeded automatically so pets/ is never empty
        Assert.True(File.Exists(Path.Combine(petsDir, "elec-mouse.502pet")));
        Assert.True(File.Exists(Path.Combine(petsDir, "pixel-mario.502pet")));
        Assert.True(File.Exists(Path.Combine(petsDir, "pixel-luigi.502pet")));
        Assert.True(File.Exists(Path.Combine(petsDir, "iron-hero.502pet")));
        Assert.True(File.Exists(Path.Combine(petsDir, "princess-zelda.502pet")));
        Assert.True(File.Exists(Path.Combine(petsDir, "README-制作指南.txt")));
        Assert.Equal(11, pets.Count); // Seeded reference copies must not duplicate built-ins

        foreach (var pet in pets.Where(p => p.Mode == "pixel"))
        {
            Assert.Equal(GripPetDefinition.CurrentSchemaVersion, pet.SchemaVersion);
            Assert.NotNull(pet.Pixel);
            Assert.Equal(32, pet.Pixel!.Width);
            Assert.Equal(32, pet.Pixel.Height);
            Assert.Equal(7, pet.GetDefinedStateCount());
            Assert.NotEmpty(pet.Pixel.Frames);
            foreach (var frame in pet.Pixel.Frames)
            {
                Assert.Equal(pet.Pixel.Height, frame.Count);
                Assert.All(frame, row => Assert.Equal(pet.Pixel.Width, row.Length));
            }

            var stateSet = GripPetRenderer.RenderStateSet(pet);
            Assert.True(stateSet.Idle.Count >= 4);
            Assert.True(stateSet.React.Count >= 4);
            Assert.True(stateSet.Drag.Count >= 3);
            Assert.Single(stateSet.Sleep);
            Assert.True(stateSet.Feed.Count >= 4);
            Assert.True(stateSet.Pet.Count >= 4);
            Assert.Single(stateSet.Hungry);

            var allFrames = stateSet.Idle
                .Concat(stateSet.React)
                .Concat(stateSet.Drag)
                .Concat(stateSet.Sleep)
                .Concat(stateSet.Feed)
                .Concat(stateSet.Pet)
                .Concat(stateSet.Hungry);
            Assert.All(allFrames, f =>
            {
                Assert.NotNull(f.Image);
                Assert.True(f.Image.IsFrozen);
                Assert.Equal(128, f.Image.PixelWidth);
                Assert.Equal(128, f.Image.PixelHeight);
                Assert.True(f.DelayMs >= 35);
            });
        }

        // Verify 30-minute hunger threshold logic and translucent dot cursor creation
        GripPetActivityBus.MarkInteractionNow();
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.False(GripPetActivityBus.IsHungryAt(nowMs + 10_000));
        Assert.True(GripPetActivityBus.IsHungryAt(nowMs + GripPetActivityBus.HungryThresholdMs + 1000));
        Assert.NotNull(Win32CursorHelper.GetSharedTranslucentDotCursor());
    }

    [Fact]
    public void GripPetCatalog_ImportsCustom502PetSvgAndRawPng_AndSupportsDelete()
    {
        var petsDir = Path.Combine(_tempDir, "pets");
        var catalog = new GripPetCatalogService(petsDir);

        // 1. Import a custom AI-authored svg_paths .502pet file
        var customSvgJson = """
            {
              "schemaVersion": 1,
              "id": "mini-slime",
              "name": "果冻史莱姆",
              "nameEn": "Jelly Slime",
              "author": "AI",
              "mode": "svg_paths",
              "fps": 4,
              "bouncePx": 0.8,
              "svgPaths": {
                "viewBoxWidth": 32,
                "viewBoxHeight": 32,
                "frames": [
                  [
                    { "data": "M 5,24 C 5,11 10,7 16,7 C 22,7 27,11 27,24 Z", "fill": "#38BDF8", "stroke": "#0284C7", "strokeWidth": 1.6 }
                  ]
                ]
              }
            }
            """;
        var srcPetFile = Path.Combine(_tempDir, "mini-slime.502pet");
        File.WriteAllText(srcPetFile, customSvgJson);

        var importedSvg = catalog.ImportFromFile(srcPetFile);
        Assert.Equal("mini-slime", importedSvg.Id);
        Assert.False(importedSvg.IsBuiltIn);
        var svgFrames = GripPetRenderer.RenderFrames(importedSvg);
        Assert.Single(svgFrames);
        Assert.Equal(128, svgFrames[0].Image.PixelWidth);

        // 2. Import a plain PNG image (auto-wrapped into .502pet)
        using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.Orange);
        var pngBytes = Win32ScreenCapture.CropToPngAndDib(bmp, new Rectangle(0, 0, 32, 32)).PngBytes;
        var srcPng = Path.Combine(_tempDir, "my-mascot.png");
        File.WriteAllBytes(srcPng, pngBytes);

        var importedPng = catalog.ImportFromFile(srcPng);
        Assert.Equal("image", importedPng.Mode);
        Assert.True(File.Exists(Path.Combine(petsDir, importedPng.Id + ".502pet")));
        var imgFrames = GripPetRenderer.RenderFrames(importedPng);
        Assert.Single(imgFrames);
        Assert.True(imgFrames[0].Image.PixelWidth > 0);

        // Bind a separate PNG to the React state and verify persistence across reload
        using var reactBmp = new Bitmap(24, 24, PixelFormat.Format32bppArgb);
        using (var rg = Graphics.FromImage(reactBmp)) rg.Clear(Color.DeepSkyBlue);
        var reactPng = Path.Combine(_tempDir, "my-mascot-react.png");
        File.WriteAllBytes(reactPng, Win32ScreenCapture.CropToPngAndDib(reactBmp, new Rectangle(0, 0, 24, 24)).PngBytes);

        var updatedPng = catalog.SetCustomPetStateImage(importedPng.Id, GripPetState.React, reactPng);
        Assert.NotNull(updatedPng.Image?.StateImages);
        Assert.True(updatedPng.Image!.StateImages!.ContainsKey(GripPetStateNames.React));
        var multiStateRendered = GripPetRenderer.RenderStateSet(updatedPng);
        Assert.Single(multiStateRendered.React);
        Assert.True(multiStateRendered.React[0].Image.PixelWidth > 0);

        // 3. Built-ins cannot be deleted; custom pets can be deleted cleanly
        Assert.False(catalog.DeleteCustomPet("elec-mouse"));
        Assert.True(catalog.DeleteCustomPet(importedSvg.Id));
        Assert.True(catalog.DeleteCustomPet(importedPng.Id));
        Assert.Equal("elec-mouse", catalog.GetActivePet(importedSvg.Id).Id);
    }

    [Fact]
    public void AppSettingsStore_PersistsGripPetSelection()
    {
        var dbPath = Path.Combine(_tempDir, "pet_settings.db");
        using var repo = new SqliteClipRepository(dbPath);
        repo.Initialize();
        var store = new AppSettingsStore(repo);

        Assert.Equal("elec-mouse", store.Current.GripPetId);
        store.Update(s => s.GripPetId = "chomp-ball");
        store.Reload();
        Assert.Equal("chomp-ball", store.Current.GripPetId);
    }

    [Fact]
    public void ScreenshotCache_SupportsFavoritesFilterAndPreservesOrder()
    {
        var cacheDir = Path.Combine(_tempDir, "shots");
        var cache = new ScreenshotCacheService(cacheDir);

        using var bmp = new Bitmap(64, 48, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.SteelBlue);
        var png = Win32ScreenCapture.CropToPngAndDib(bmp, new Rectangle(0, 0, 64, 48)).PngBytes;

        var s1 = cache.SaveNew(png, png, 64, 48, 1, 1, new ScreenshotTargetInfo { AppKey = "a.exe", AppName = "AppA", WindowTitle = "One" }, [], ScreenshotFrameOptions.None, 100);
        Thread.Sleep(15);
        var s2 = cache.SaveNew(png, png, 64, 48, 1, 1, new ScreenshotTargetInfo { AppKey = "b.exe", AppName = "AppB", WindowTitle = "Two" }, [], ScreenshotFrameOptions.None, 100);

        var beforeOrder = cache.GetEntries().Select(e => e.Id).ToList();
        Assert.Equal([s2.Id, s1.Id], beforeOrder);

        Assert.True(cache.SetFavorite(s1.Id, true));
        Assert.Equal(beforeOrder, cache.GetEntries().Select(e => e.Id).ToList());

        var favOnly = cache.GetEntries(favoritesOnly: true);
        Assert.Single(favOnly);
        Assert.Equal(s1.Id, favOnly[0].Id);

        // Reload from disk verifies index.json persistence
        var reloaded = new ScreenshotCacheService(cacheDir);
        Assert.Single(reloaded.GetEntries(favoritesOnly: true));
    }

    [Fact]
    public void GripPetCatalog_ToleratesAiFormattedJsonAndProvidesConcreteSkeletonPrompt()
    {
        // Prompt includes concrete v2 multi-state skeleton and anti-pitfall rules
        var prompt = GripPetCatalogService.BuildAiPromptTemplate();
        Assert.Contains("\"states\":", prompt);
        Assert.Contains("\"react\":", prompt);
        Assert.Contains("二维数组", prompt);
        Assert.Contains("严禁重复同名键", prompt);

        // Even if a third-party AI wraps JSON in markdown fences, duplicates "frames" keys as 1D arrays,
        // puts ".": "transparent" in palette, and writes 17-char rows, TryParsePetJson still recovers cleanly.
        var brokenAiJson = """
            ```json
            {
              "schemaVersion": 1,
              "id": "ai_mario",
              "name": "AI马里奥",
              "nameEn": "AI Mario",
              "mode": "pixel",
              "fps": 4.5,
              "bouncePx": 1.2,
              "pixel": {
                "width": 16,
                "height": 16,
                "palette": {
                  ".": "transparent",
                  "R": "#E52521",
                  "K": "#1A1A1A"
                },
                "frames": [
                  "................",
                  ".....KRRRK.......",
                  "....KRRRRRK......",
                  "................"
                ],
                "frames": [
                  "................",
                  "....KRRRRRK......",
                  ".....KRRRK.......",
                  "................"
                ]
              }
            }
            ```
            """;

        var pet = GripPetCatalogService.TryParsePetJson(brokenAiJson);
        Assert.NotNull(pet);
        Assert.Equal("ai_mario", pet!.Id);
        Assert.NotNull(pet.Pixel);
        Assert.Equal(2, pet.Pixel!.Frames.Count);
        Assert.False(pet.Pixel.Palette.ContainsKey("."));
        Assert.All(pet.Pixel.Frames.SelectMany(f => f), row => Assert.Equal(16, row.Length));

        var rendered = GripPetRenderer.RenderFrames(pet);
        Assert.Equal(2, rendered.Count);
        Assert.Equal(128, rendered[0].Image.PixelWidth);
    }

    [Fact]
    public void AppThemeAndWindowSnapDetector_WorkDeterministically()
    {
        // Theme normalization, persistence, and live dark swatch switching
        var dbPath = Path.Combine(_tempDir, "theme_settings.db");
        using var repo = new SqliteClipRepository(dbPath);
        repo.Initialize();
        var store = new AppSettingsStore(repo);

        Assert.Equal("light", store.Current.Theme);
        AppThemeService.SetTheme("dark");
        Assert.True(AppThemeService.IsDark);
        var darkBg = StripColorPalette.GetSwatch(0).Background.Color;

        AppThemeService.SetTheme("light");
        Assert.False(AppThemeService.IsDark);
        var lightBg = StripColorPalette.GetSwatch(0).Background.Color;
        Assert.NotEqual(lightBg, darkBg);

        store.Update(s => s.Theme = AppThemeService.Dark);
        store.Reload();
        Assert.Equal("dark", store.Current.Theme);

        // Z-order window & inner-child snap detector picks innermost child of topmost window
        var targets = new List<Win32WindowElementDetector.SnapTarget>
        {
            new(new Rectangle(120, 120, 200, 150), IsChildControl: true),
            new(new Rectangle(100, 100, 600, 400), IsChildControl: false),
            new(new Rectangle(0, 0, 1920, 1080), IsChildControl: false)
        };

        var innerHit = Win32WindowElementDetector.FindBestTargetAt(targets, 150, 150);
        Assert.Equal(new Rectangle(120, 120, 200, 150), innerHit);

        var parentHit = Win32WindowElementDetector.FindBestTargetAt(targets, 450, 350);
        Assert.Equal(new Rectangle(100, 100, 600, 400), parentHit);

        var bgHit = Win32WindowElementDetector.FindBestTargetAt(targets, 1500, 900);
        Assert.Equal(new Rectangle(0, 0, 1920, 1080), bgHit);
    }

    [Fact]
    public void GripPetSatisfactionGlow_TriggersOnFeedAndPetThresholdsWithReset()
    {
        GripPetActivityBus.ResetSatisfactionProgress();
        long t = 1_000_000;

        // 3 feeds within 12s -> FeedStep, FeedStep, FeedSatisfied, then resets
        Assert.Equal(GripPetGlowKind.FeedStep, GripPetActivityBus.RecordFeedProgress(t));
        Assert.Equal(GripPetGlowKind.FeedStep, GripPetActivityBus.RecordFeedProgress(t + 500));
        Assert.Equal(GripPetGlowKind.FeedSatisfied, GripPetActivityBus.RecordFeedProgress(t + 1000));
        Assert.Equal(GripPetGlowKind.FeedStep, GripPetActivityBus.RecordFeedProgress(t + 1500));

        // Window expiration resets feed count cleanly
        Assert.Equal(GripPetGlowKind.FeedStep, GripPetActivityBus.RecordFeedProgress(t + 20_000));

        // 6 debounced wheel pets within 8s -> 5x PetStep, 6th -> PetSatisfied
        long p = 2_000_000;
        Assert.Equal(GripPetGlowKind.PetStep, GripPetActivityBus.RecordPetProgress(p));
        Assert.Null(GripPetActivityBus.RecordPetProgress(p + 30)); // debounced rapid burst
        Assert.Equal(GripPetGlowKind.PetStep, GripPetActivityBus.RecordPetProgress(p + 120));
        Assert.Equal(GripPetGlowKind.PetStep, GripPetActivityBus.RecordPetProgress(p + 250));
        Assert.Equal(GripPetGlowKind.PetStep, GripPetActivityBus.RecordPetProgress(p + 380));
        Assert.Equal(GripPetGlowKind.PetStep, GripPetActivityBus.RecordPetProgress(p + 510));
        Assert.Equal(GripPetGlowKind.PetSatisfied, GripPetActivityBus.RecordPetProgress(p + 640));
        Assert.Equal(GripPetGlowKind.PetStep, GripPetActivityBus.RecordPetProgress(p + 780));
    }
}
