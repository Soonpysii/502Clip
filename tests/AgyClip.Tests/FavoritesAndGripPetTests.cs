using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Storage;
using AgyClip.ViewModels;
using AgyClip.Views.Controllers;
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
        Assert.Equal([id1, id2, id3], orderBefore);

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

        Assert.True(pets.Count >= 12);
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
        Assert.Contains(pets, p => p.Id == "wooden-fish");

        // Reference .502pet assets and guide must be seeded automatically so pets/ is never empty
        Assert.True(File.Exists(Path.Combine(petsDir, "elec-mouse.502pet")));
        Assert.True(File.Exists(Path.Combine(petsDir, "pixel-mario.502pet")));
        Assert.True(File.Exists(Path.Combine(petsDir, "pixel-luigi.502pet")));
        Assert.True(File.Exists(Path.Combine(petsDir, "iron-hero.502pet")));
        Assert.True(File.Exists(Path.Combine(petsDir, "princess-zelda.502pet")));
        Assert.True(File.Exists(Path.Combine(petsDir, "wooden-fish.502pet")));
        Assert.True(File.Exists(Path.Combine(petsDir, "README-制作指南.txt")));
        Assert.Equal(12, pets.Count); // Seeded reference copies must not duplicate built-ins

        foreach (var pet in pets.Where(p => p.Mode == "pixel"))
        {
            Assert.Equal(GripPetDefinition.CurrentSchemaVersion, pet.SchemaVersion);
            Assert.NotNull(pet.Pixel);
            Assert.Equal(32, pet.Pixel!.Width);
            Assert.Equal(32, pet.Pixel.Height);
            Assert.Equal(9, pet.GetDefinedStateCount());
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
            Assert.True(stateSet.Full.Count >= 4);
            Assert.True(stateSet.Pet.Count >= 4);
            Assert.True(stateSet.Satisfied.Count >= 4);
            Assert.Single(stateSet.Hungry);

            var allFrames = stateSet.Idle
                .Concat(stateSet.React)
                .Concat(stateSet.Drag)
                .Concat(stateSet.Sleep)
                .Concat(stateSet.Feed)
                .Concat(stateSet.Full)
                .Concat(stateSet.Pet)
                .Concat(stateSet.Satisfied)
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

        Assert.Equal("pixel-cat", store.Current.GripPetId);
        Assert.Equal(DockEdge.Right, store.Current.DefaultDockEdge);
        Assert.Equal(WindowDisplayMode.CompactVertical, store.Current.DisplayMode);
        Assert.True(store.Current.CompactStripAutoHideAsPet);
        Assert.False(store.Current.AutoHideWhenDocked);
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
        // Prompt includes concrete v2 9-state skeleton, latest 30-feed / 15s-pet rules, and parseable JSON
        var prompt = GripPetCatalogService.BuildAiPromptTemplate();
        Assert.Contains("\"states\":", prompt);
        Assert.Contains("\"react\":", prompt);
        Assert.Contains("\"feed\":", prompt);
        Assert.Contains("\"full\":", prompt);
        Assert.Contains("\"pet\":", prompt);
        Assert.Contains("\"satisfied\":", prompt);
        Assert.Contains("\"hungry\":", prompt);
        Assert.Contains("15 秒", prompt);
        Assert.Contains("30 次", prompt);
        Assert.Contains("二维数组", prompt);
        Assert.Contains("严禁重复同名键", prompt);

        // Extract and validate the embedded JSON skeleton inside the prompt itself
        int jsonStart = prompt.IndexOf('{');
        int jsonEnd = prompt.LastIndexOf('}');
        Assert.True(jsonStart >= 0 && jsonEnd > jsonStart);
        var skeletonPet = GripPetCatalogService.TryParsePetJson(prompt.Substring(jsonStart, jsonEnd - jsonStart + 1));
        Assert.NotNull(skeletonPet);
        Assert.Equal(9, skeletonPet!.GetDefinedStateCount());
        var skeletonRendered = GripPetRenderer.RenderStateSet(skeletonPet);
        Assert.NotEmpty(skeletonRendered.Feed);
        Assert.NotEmpty(skeletonRendered.Full);
        Assert.NotEmpty(skeletonRendered.Pet);
        Assert.NotEmpty(skeletonRendered.Satisfied);
        Assert.NotEmpty(skeletonRendered.Hungry);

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

        Assert.Equal(AppThemeService.GlassDark, store.Current.Theme);
        AppThemeService.SetTheme("dark");
        Assert.True(AppThemeService.IsDark);
        Assert.False(AppThemeService.IsGlass);
        var darkBg = StripColorPalette.GetSwatch(0).Background.Color;

        AppThemeService.SetTheme(AppThemeService.GlassLight);
        Assert.False(AppThemeService.IsDark);
        Assert.True(AppThemeService.IsGlass);
        var glassLightBg = StripColorPalette.GetSwatch(0).Background.Color;
        Assert.True(glassLightBg.A is >= 190 and < 255); // Dense frosted translucency

        AppThemeService.SetTheme(AppThemeService.GlassDark);
        Assert.True(AppThemeService.IsDark);
        Assert.True(AppThemeService.IsGlass);
        var glassDarkBg = StripColorPalette.GetSwatch(0).Background.Color;
        Assert.True(glassDarkBg.A is >= 190 and < 255);
        Assert.NotEqual(glassLightBg, glassDarkBg);

        AppThemeService.SetTheme("light");
        Assert.False(AppThemeService.IsDark);
        Assert.False(AppThemeService.IsGlass);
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

        // Verify 10-minute sleep & 1-minute slow fade-out constants + 30-feed Full & 15s-pet Satisfied milestones
        Assert.Equal(10L * 60L * 1000L, GripPetActivityBus.IdleSleepThresholdMs);
        Assert.Equal(10L * 60L * 1000L, GripPetControl.IdleSleepMs);
        Assert.Equal(60_000L, GripPetControl.MoodHoldDurationMs);
        Assert.Equal(15_000L, GripPetActivityBus.PetBlissDurationThresholdMs);
        Assert.Equal(10_000L, GripPetActivityBus.MilestoneGlowIdleReleaseMs);

        GripPetActivityBus.ResetSatisfactionProgress();
        long ft = 5_000_000;
        for (int i = 1; i <= 29; i++)
        {
            GripPetActivityBus.RecordFeedProgress(ft + i * 300L, out bool fullBefore);
            Assert.False(fullBefore);
        }
        var fullGlow = GripPetActivityBus.RecordFeedProgress(ft + 30 * 300L, out bool reachedFull);
        Assert.True(reachedFull);
        Assert.Equal(GripPetGlowKind.FeedFullMilestone, fullGlow);

        // Next feed starts fresh toward next 30
        GripPetActivityBus.RecordFeedProgress(ft + 31 * 300L, out bool fullReset);
        Assert.False(fullReset);

        // 15s cumulative wheel petting triggers Satisfied mood + PetBlissMilestone celebration glow
        GripPetActivityBus.ResetSatisfactionProgress();
        long pt = 6_000_000;
        bool reachedBliss = false;
        GripPetGlowKind? blissGlow = null;
        // 60 wheel ticks spaced 250ms apart -> ~15.0s cumulative petting
        for (int i = 0; i < 65; i++)
        {
            var g = GripPetActivityBus.RecordPetProgress(pt + i * 250L, out bool blissNow);
            if (blissNow)
            {
                reachedBliss = true;
                blissGlow = g;
                Assert.True(i >= 58); // Must not trigger prematurely before ~15s!
                break;
            }
        }
        Assert.True(reachedBliss);
        Assert.Equal(GripPetGlowKind.PetBlissMilestone, blissGlow);

        // Slow 1-minute fade curve: 0 during first 35s, smoothly fades across last 25s, 1.0 at 60s
        long moodStart = 7_000_000;
        long moodEnd = moodStart + GripPetControl.MoodHoldDurationMs;
        Assert.Equal(0.0, GripPetControl.ComputeMoodFadeProgress(moodStart + 10_000, moodEnd), 3);
        Assert.Equal(0.0, GripPetControl.ComputeMoodFadeProgress(moodStart + 35_000, moodEnd), 3);
        double midFade = GripPetControl.ComputeMoodFadeProgress(moodEnd - GripPetControl.MoodFadeWindowMs / 2, moodEnd);
        Assert.InRange(midFade, 0.45, 0.55);
        Assert.Equal(1.0, GripPetControl.ComputeMoodFadeProgress(moodEnd, moodEnd), 3);

        // Sustained milestone hold keeps glow alive while user continues within 10s, releases strictly after >10s idle
        GripPetActivityBus.ResetSatisfactionProgress();
        long holdStart = 8_000_000;
        GripPetActivityBus.ActivateMilestoneHold(GripPetGlowKind.PetBlissMilestone, holdStart);
        Assert.True(GripPetActivityBus.IsMilestoneHoldActiveAt(holdStart + 9_500));
        Assert.True(GripPetActivityBus.TryKeepAliveMilestoneHold(holdStart + 9_500, out var keptKind));
        Assert.Equal(GripPetGlowKind.PetBlissMilestone, keptKind);
        // Extended by another 10s from holdStart + 9_500 -> still active at +18_000!
        Assert.True(GripPetActivityBus.IsMilestoneHoldActiveAt(holdStart + 18_000));
        Assert.False(GripPetActivityBus.ReleaseMilestoneHoldIfExpired(holdStart + 18_000));
        // After >10s of silence (at +20_000), hold expires & releases cleanly
        bool releaseEventFired = false;
        Action onRel = () => releaseEventFired = true;
        GripPetActivityBus.MilestoneHoldReleased += onRel;
        try
        {
            Assert.True(GripPetActivityBus.ReleaseMilestoneHoldIfExpired(holdStart + 20_000));
            Assert.True(releaseEventFired);
            Assert.False(GripPetActivityBus.IsMilestoneHoldActiveAt(holdStart + 20_000));
        }
        finally
        {
            GripPetActivityBus.MilestoneHoldReleased -= onRel;
        }

        // Standard Panel edge glow must be significantly wider than Compact Strip glow,
        // and milestone prism rotation must be visibly faster than normal continuous interaction flow
        var stdMetrics = AppleGlowOverlayControl.ComputeSpreadMetrics(360, 540, isMilestone: true);
        var stripMetrics = AppleGlowOverlayControl.ComputeSpreadMetrics(480, 44, isMilestone: true);
        Assert.True(stdMetrics.VSpread >= 34.0 && stdMetrics.HSpread >= 34.0);
        Assert.True(stdMetrics.VSpread > stripMetrics.VSpread * 1.5);
        Assert.True(stdMetrics.RimThickness > stripMetrics.RimThickness);
        Assert.True(AppleGlowOverlayControl.GetRotationPeriodMs(GripPetGlowKind.FeedFullMilestone) < AppleGlowOverlayControl.GetRotationPeriodMs(GripPetGlowKind.FeedStep) / 2);
        Assert.True(AppleGlowOverlayControl.GetRotationPeriodMs(GripPetGlowKind.PetBlissMilestone) < AppleGlowOverlayControl.GetRotationPeriodMs(GripPetGlowKind.PetStep) / 2);
    }

    [Fact]
    public void GripPetGrowth_CurveWeightsIsolationDecayAndAppIconUnlockWorkCorrectly()
    {
        // 1. Curve is strictly fast-early, slow-late
        double lv1 = GripPetGrowthService.XpRequiredForLevelUp(1);
        double lv2 = GripPetGrowthService.XpRequiredForLevelUp(2);
        double lv5 = GripPetGrowthService.XpRequiredForLevelUp(5);
        double lv10 = GripPetGrowthService.XpRequiredForLevelUp(10);
        double lv20 = GripPetGrowthService.XpRequiredForLevelUp(20);
        Assert.Equal(20.0, lv1);
        Assert.True(lv1 < lv2 && lv2 < lv5 && lv5 < lv10 && lv10 < lv20);
        Assert.True((lv20 - lv10) > (lv10 - lv1));

        // 10-year curve calibration (~3h/day ≈ 850 XP/day -> ~3.1M XP across 3,650 days to reach Lv.99)
        double totalToMax = GripPetGrowthService.TotalXpForLevel(GripPetGrowthConstants.MaxLevel);
        Assert.InRange(totalToMax, 2_800_000.0, 3_600_000.0);
        Assert.Equal(GripPetGrowthConstants.MaxLevel, GripPetGrowthService.ComputeLevel(totalToMax).Level);

        var petsDir = Path.Combine(_tempDir, "growth_pets");
        var catalog = new GripPetCatalogService(petsDir);
        var mouse = catalog.GetActivePet("elec-mouse");
        var cat = catalog.GetActivePet("pixel-cat");
        var dots = catalog.GetActivePet("dots");

        var growth = new GripPetGrowthService(petsDir);
        Assert.False(growth.GetSnapshot(dots).IsSupported);

        // 2. Weighted XP: FeatureUse (+10, 2s debounce) > Feed (+3 / +4 bonus) > Pet (+1.5 / +3 bonus)
        long t = 10_000_000;
        var s1 = growth.RecordFeatureUse(mouse, t);
        Assert.Equal(10.0, s1.TotalXp, 3);
        Assert.Equal(1, s1.FeatureUseCount);

        // Within 2s debounce -> ignored
        var s1Debounced = growth.RecordFeatureUse(mouse, t + 800);
        Assert.Equal(10.0, s1Debounced.TotalXp, 3);
        Assert.Equal(1, s1Debounced.FeatureUseCount);

        // Feed + Pet add smaller weights
        var s2 = growth.RecordFeed(mouse, satisfiedBonus: false, t + 3_000);
        Assert.Equal(13.0, s2.TotalXp, 3);
        var s3 = growth.RecordPet(mouse, satisfiedBonus: false, t + 4_000);
        Assert.Equal(14.5, s3.TotalXp, 3);
        var s4 = growth.RecordFeed(mouse, satisfiedBonus: true, t + 5_000); // +7 -> 21.5 -> Lv.2!
        Assert.Equal(21.5, s4.TotalXp, 3);
        Assert.Equal(2, s4.Level);
        Assert.False(s4.IsAppIconUnlocked);

        // 3. Per-pet independence & custom nickname persistence
        growth.SetCustomName(mouse.Id, "皮卡小将");
        growth.SetCustomName(cat.Id, "橘座");
        Assert.Equal("皮卡小将", growth.GetDisplayName(mouse));
        Assert.Equal("橘座", growth.GetDisplayName(cat));
        Assert.Equal(1, growth.GetSnapshot(cat).Level);
        Assert.Equal(0.0, growth.GetSnapshot(cat).TotalXp, 3);

        // 4. Reach Lv.5 unlocks App Icon permanently (even after mild decay)
        bool unlockedEventFired = false;
        growth.PetLevelUp += (_, args) =>
        {
            if (args.PetId == mouse.Id && args.JustUnlockedAppIcon)
                unlockedEventFired = true;
        };

        long curT = t + 10_000;
        for (int i = 0; i < 28; i++)
        {
            curT += 3_000;
            growth.RecordFeatureUse(mouse, curT);
        }

        var lv5Snap = growth.GetSnapshot(mouse);
        Assert.True(lv5Snap.Level >= GripPetGrowthConstants.AppIconUnlockLevel);
        Assert.True(lv5Snap.IsAppIconUnlocked);
        Assert.True(unlockedEventFired);

        // 5. Gentle decay: 0 decay inside 24h grace, -0.5 XP/h after 24h, floor at Lv.1 (0 XP), benched pet unaffected
        double xpBefore = lv5Snap.TotalXp;
        growth.ApplyDecayIfNeeded(mouse.Id, curT + 23L * 3600L * 1000L);
        Assert.Equal(xpBefore, growth.GetSnapshot(mouse).TotalXp, 3);

        // 44h idle -> 20h past 24h grace -> -10 XP
        growth.ApplyDecayIfNeeded(mouse.Id, curT + 44L * 3600L * 1000L);
        Assert.Equal(xpBefore - 10.0, growth.GetSnapshot(mouse).TotalXp, 2);
        Assert.True(growth.IsAppIconUnlocked(mouse.Id)); // Milestone stays unlocked

        // Give cat small XP and decay 500h -> capped and floored at 0 XP / Lv.1
        growth.RecordFeed(cat, satisfiedBonus: false, curT);
        growth.ApplyDecayIfNeeded(cat.Id, curT + 500L * 3600L * 1000L);
        Assert.Equal(0.0, growth.GetSnapshot(cat).TotalXp, 3);
        Assert.Equal(1, growth.GetSnapshot(cat).Level);

        // 6. Persistence across restart
        growth.Flush();
        var reloaded = new GripPetGrowthService(petsDir);
        Assert.Equal("皮卡小将", reloaded.GetDisplayName(mouse));
        Assert.Equal("橘座", reloaded.GetDisplayName(cat));
        Assert.Equal(xpBefore - 10.0, reloaded.GetSnapshot(mouse).TotalXp, 2);
        Assert.True(reloaded.IsAppIconUnlocked(mouse.Id));

        // 7. True-alpha 32x32 tray icon synthesis from rendered pet sprite succeeds cleanly
        var frames = GripPetRenderer.RenderFrames(mouse);
        Assert.NotEmpty(frames);
        using var trayIcon = AppIconCoordinator.CreateTrayIconFromBitmapSource(frames[0].Image, isPixelArt: true);
        Assert.NotNull(trayIcon);
        Assert.Equal(32, trayIcon!.Width);
        Assert.Equal(32, trayIcon.Height);
    }
}
