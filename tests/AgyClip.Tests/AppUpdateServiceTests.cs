using System.IO;
using System.Text;
using AgyClip.Services;
using Xunit;

namespace AgyClip.Tests;

public sealed class AppUpdateServiceTests
{
    [Fact]
    public void CompareVersions_HandlesPrefixesAndSemVerOrdering()
    {
        Assert.True(AppUpdateService.CompareVersions("1.13.0", "1.12.0") > 0);
        Assert.True(AppUpdateService.CompareVersions("v2.0.0", "1.13.9") > 0);
        Assert.Equal(0, AppUpdateService.CompareVersions("v1.13.0", "1.13.0"));
        Assert.True(AppUpdateService.CompareVersions("1.12.9", "1.13.0") < 0);
        Assert.Equal(0, AppUpdateService.CompareVersions("1.13.0-beta", "1.13.0"));
    }

    [Fact]
    public void ParseOfficialManifest_ReadsAllFieldsAndDefaultsReleasePage()
    {
        const string json = """
        {
          "version": "v1.14.0",
          "publishedAt": "2026-12-20",
          "installerUrl": "https://502clip.com/downloads/502Clip-Setup-1.14.0.exe",
          "portableUrl": "https://502clip.com/downloads/502Clip-Portable-1.14.0-win-x64.zip",
          "sha256Installer": "abc123",
          "sha256Portable": "def456",
          "notesZh": "新增功能",
          "notesEn": "New features"
        }
        """;

        var manifest = AppUpdateService.ParseOfficialManifest(json);
        Assert.NotNull(manifest);
        Assert.Equal("1.14.0", manifest!.Version);
        Assert.Equal("502clip.com", manifest.SourceName);
        Assert.Equal(AppUpdateService.OfficialWebsiteUrl, manifest.ReleasePageUrl);
        Assert.Equal("https://502clip.com/downloads/502Clip-Setup-1.14.0.exe", manifest.InstallerUrl);
        Assert.Equal("https://502clip.com/downloads/502Clip-Portable-1.14.0-win-x64.zip", manifest.PortableUrl);
        Assert.Equal("abc123", manifest.Sha256Installer);
        Assert.Equal("def456", manifest.Sha256Portable);
    }

    [Fact]
    public void ParseGitHubRelease_ResolvesSetupAndPortableAssets()
    {
        const string ghJson = """
        {
          "tag_name": "v2.1.0",
          "html_url": "https://github.com/Soonpysii/502Clip/releases/tag/v2.1.0",
          "body": "Release notes",
          "assets": [
            { "name": "502Clip-Setup-2.1.0.exe", "browser_download_url": "https://example.com/setup.exe" },
            { "name": "502Clip-Portable-2.1.0-win-x64.zip", "browser_download_url": "https://example.com/portable.zip" }
          ]
        }
        """;

        var manifest = AppUpdateService.ParseGitHubRelease(ghJson);
        Assert.NotNull(manifest);
        Assert.Equal("2.1.0", manifest!.Version);
        Assert.Equal("GitHub", manifest.SourceName);
        Assert.Equal("https://example.com/setup.exe", manifest.InstallerUrl);
        Assert.Equal("https://example.com/portable.zip", manifest.PortableUrl);
    }

    [Fact]
    public void DetectIsInstalledVersion_And_ComputeFileSha256_WorkDeterministically()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "502Clip_upd_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.False(AppUpdateService.DetectIsInstalledVersion(tempDir));

            var uninsPath = Path.Combine(tempDir, "unins000.exe");
            File.WriteAllText(uninsPath, "502Clip", Encoding.UTF8);
            Assert.True(AppUpdateService.DetectIsInstalledVersion(tempDir));

            var hash = AppUpdateService.ComputeFileSha256(uninsPath);
            Assert.Equal(64, hash.Length);
            Assert.Equal(hash, AppUpdateService.ComputeFileSha256(uninsPath));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
