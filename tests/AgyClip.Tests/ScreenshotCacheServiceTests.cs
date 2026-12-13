using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using AgyClip.Storage;
using Xunit;

namespace AgyClip.Tests;

public sealed class ScreenshotCacheServiceTests : IDisposable
{
    private readonly string _tempDir;

    public ScreenshotCacheServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "502ClipTests_" + Guid.NewGuid().ToString("N"));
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

    private static byte[] MakeTestPng(int width, int height, Color fill, bool noisy = false)
    {
        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        if (!noisy)
        {
            using var g = Graphics.FromImage(bmp);
            g.Clear(fill);
        }
        else
        {
            var rng = new Random(fill.ToArgb());
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bmp.SetPixel(x, y, Color.FromArgb(255, rng.Next(256), rng.Next(256), rng.Next(256)));
                }
            }
        }

        var cropped = Win32ScreenCapture.CropToPngAndDib(bmp, new Rectangle(0, 0, width, height));
        return cropped.PngBytes;
    }

    private static ScreenshotTargetInfo MakeTarget(string appKey, string appName, string windowTitle) => new()
    {
        AppKey = appKey,
        AppName = appName,
        WindowTitle = windowTitle
    };

    [Fact]
    public void SaveNew_And_UpdateEdits_PreserveRawPngAndPersistMetadata()
    {
        var service = new ScreenshotCacheService(_tempDir);
        var rawPng = MakeTestPng(200, 120, Color.CornflowerBlue);
        var thumb1 = MakeTestPng(100, 60, Color.CornflowerBlue);
        var initialAnnotations = new List<ScreenshotAnnotation>
        {
            new(AnnotationTool.StepNumber, 0xFFFF6B00, 3.5, new(40, 40), new(40, 40), StepNumber: 1)
        };
        var target = MakeTarget("chrome.exe", "Google Chrome", "502Clip Release Notes");

        var saved = service.SaveNew(
            rawPng, thumb1, 200, 120, 1.25, 1.25,
            target, initialAnnotations, ScreenshotFrameOptions.None, maxCacheMb: 100);

        Assert.NotNull(saved);
        Assert.Equal("Google Chrome", saved.TargetAppName);
        Assert.Equal("502Clip Release Notes", saved.TargetWindowTitle);
        Assert.Single(saved.Annotations);
        Assert.True(File.Exists(Path.Combine(service.CacheDirectory, $"{saved.Id}.raw.png")));
        Assert.True(File.Exists(Path.Combine(service.CacheDirectory, $"{saved.Id}.thumb.png")));

        var originalRawBytes = service.ReadRawPngBytes(saved.Id);
        Assert.Equal(rawPng, originalRawBytes);

        // Re-edit with a new frame and additional annotation; raw image must remain untouched
        var updatedAnnotations = new List<ScreenshotAnnotation>(initialAnnotations)
        {
            new(AnnotationTool.Rectangle, 0xFF007AFF, 3.0, new(10, 10), new(90, 70))
        };
        var newFrame = new ScreenshotFrameOptions(ScreenshotFrameStyle.Card, 0xFFD1D1D6, 2);
        var thumb2 = MakeTestPng(100, 60, Color.DarkOrange);

        var updated = service.UpdateEdits(saved.Id, thumb2, updatedAnnotations, newFrame, maxCacheMb: 100);

        Assert.NotNull(updated);
        Assert.Equal(2, updated!.Annotations.Count);
        Assert.Equal(ScreenshotFrameStyle.Card, updated.Frame.Style);
        Assert.Equal(rawPng, service.ReadRawPngBytes(saved.Id));
        Assert.Equal(thumb2, service.ReadThumbnailPngBytes(saved.Id));

        // Reload from disk with a fresh service instance to verify index.json persistence
        var reloaded = new ScreenshotCacheService(_tempDir);
        var entries = reloaded.GetEntries();
        Assert.Single(entries);
        Assert.Equal(saved.Id, entries[0].Id);
        Assert.Equal(2, entries[0].Annotations.Count);
        Assert.Equal(ScreenshotFrameStyle.Card, entries[0].Frame.Style);
    }

    [Fact]
    public void Search_Delete_And_ClearAll_WorkAsExpected()
    {
        var service = new ScreenshotCacheService(_tempDir);
        var png = MakeTestPng(64, 48, Color.White);

        var e1 = service.SaveNew(png, png, 64, 48, 1, 1,
            MakeTarget("code.exe", "VS Code", "Program.cs"), [], ScreenshotFrameOptions.None, 100);
        var e2 = service.SaveNew(png, png, 64, 48, 1, 1,
            MakeTarget("msedge.exe", "Microsoft Edge", "GitHub Dashboard"), [], ScreenshotFrameOptions.None, 100);

        Assert.Equal(2, service.GetEntries().Count);
        Assert.Single(service.GetEntries("github"));
        Assert.Single(service.GetEntries("VS Code"));

        Assert.True(service.Delete(e1.Id));
        Assert.False(File.Exists(Path.Combine(service.CacheDirectory, $"{e1.Id}.raw.png")));
        Assert.Single(service.GetEntries());

        service.ClearAll();
        Assert.Empty(service.GetEntries());
        Assert.Equal(0, service.GetStats().EntryCount);
        Assert.False(File.Exists(Path.Combine(service.CacheDirectory, $"{e2.Id}.raw.png")));
    }

    [Fact]
    public void EnforceQuota_EvictsOldestEntriesFirst_WhenExceedingLimit()
    {
        var service = new ScreenshotCacheService(_tempDir);
        // Generate ~500 KB noisy PNGs so 3 entries exceed a 1 MB quota
        var bigPng1 = MakeTestPng(420, 420, Color.Red, noisy: true);
        var bigPng2 = MakeTestPng(420, 420, Color.Green, noisy: true);
        var bigPng3 = MakeTestPng(420, 420, Color.Blue, noisy: true);
        var thumb = MakeTestPng(64, 64, Color.Gray);

        Assert.True(bigPng1.Length > 350 * 1024, "Expected noisy PNG to exceed 350 KB for quota test");

        var first = service.SaveNew(bigPng1, thumb, 420, 420, 1, 1,
            MakeTarget("a.exe", "AppA", "First"), [], ScreenshotFrameOptions.None, maxCacheMb: 100);
        var second = service.SaveNew(bigPng2, thumb, 420, 420, 1, 1,
            MakeTarget("b.exe", "AppB", "Second"), [], ScreenshotFrameOptions.None, maxCacheMb: 100);
        var third = service.SaveNew(bigPng3, thumb, 420, 420, 1, 1,
            MakeTarget("c.exe", "AppC", "Third"), [], ScreenshotFrameOptions.None, maxCacheMb: 100);

        // Enforce 1 MB quota: oldest entry (first) should be evicted while newest (third) is preserved
        service.EnforceQuota(maxCacheMb: 1);

        var remaining = service.GetEntries();
        Assert.DoesNotContain(remaining, e => e.Id == first.Id);
        Assert.Contains(remaining, e => e.Id == third.Id);
        Assert.False(File.Exists(Path.Combine(service.CacheDirectory, $"{first.Id}.raw.png")));
        Assert.True(service.GetStats().TotalBytes <= 1024L * 1024L);
    }

    [Fact]
    public void AppSettingsStore_PersistsAndClampsScreenshotCacheSettings()
    {
        var dbPath = Path.Combine(_tempDir, "test_settings.db");
        using var repo = new SqliteClipRepository(dbPath);
        repo.Initialize();
        var store = new AppSettingsStore(repo);

        Assert.True(store.Current.EnableScreenshotCache);
        Assert.Equal(100, store.Current.ScreenshotCacheMaxMb);

        store.Update(s =>
        {
            s.EnableScreenshotCache = false;
            s.ScreenshotCacheMaxMb = 99999; // should clamp to 2048
        });

        store.Reload();
        Assert.False(store.Current.EnableScreenshotCache);
        Assert.Equal(2048, store.Current.ScreenshotCacheMaxMb);

        store.Update(s => s.ScreenshotCacheMaxMb = 2); // should clamp to 10
        store.Reload();
        Assert.Equal(10, store.Current.ScreenshotCacheMaxMb);
    }

    [Fact]
    public void BuildSuggestedFileName_IncludesSanitizedTargetAndTimestamp()
    {
        var ts = new DateTimeOffset(2026, 12, 6, 14, 58, 31, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        var name = ScreenshotCacheService.BuildSuggestedFileName("Windows: 资源/管理器", ts);

        Assert.EndsWith(".png", name, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Windows", name);
        Assert.Contains("资源", name);
        Assert.DoesNotContain(":", name);
        Assert.DoesNotContain("/", name);
        Assert.Matches(@"_\d{8}_\d{6}\.png$", name);

        var fallback = ScreenshotCacheService.BuildSuggestedFileName("   ", ts);
        Assert.StartsWith("502Clip_", fallback);
        Assert.Matches(@"^502Clip_\d{8}_\d{6}\.png$", fallback);
    }

    [Fact]
    public void Rename_PersistsCustomTitleAndIsSearchable()
    {
        var service = new ScreenshotCacheService(_tempDir);
        var png = MakeTestPng(80, 60, Color.Orange);
        var saved = service.SaveNew(png, png, 80, 60, 1, 1, MakeTarget("code.exe", "VS Code", "Program.cs"), [], ScreenshotFrameOptions.None, 100);

        Assert.True(service.Rename(saved.Id, "  架构评审截图  "));

        var reloaded = new ScreenshotCacheService(_tempDir);
        var fetched = reloaded.GetEntry(saved.Id);
        Assert.NotNull(fetched);
        Assert.Equal("架构评审截图", fetched!.CustomTitle);

        var matched = reloaded.GetEntries(searchKeyword: "架构评审");
        Assert.Single(matched);
        Assert.Equal(saved.Id, matched[0].Id);

        // Clearing custom title falls back cleanly
        Assert.True(reloaded.Rename(saved.Id, "   "));
        Assert.Equal(string.Empty, reloaded.GetEntry(saved.Id)!.CustomTitle);
    }
}
