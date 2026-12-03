using System.IO;
using System.Text.RegularExpressions;
using AgyClip.Services;
using Xunit;

namespace AgyClip.Tests;

public sealed class LocalizationTests
{
    private static string ResolveSrcRoot()
    {
        var start = Path.GetDirectoryName(typeof(LocalizationTests).Assembly.Location) ?? AppContext.BaseDirectory;
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "AgyClip");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/AgyClip");
    }

    [Fact]
    public void AllLocalizationKeys_HaveNonEmptyChineseAndEnglishTranslations()
    {
        var zh = AppLocalization.GetStringsFor(AppLocalization.ZhCn).ToDictionary(k => k.Key, v => v.Value);
        var en = AppLocalization.GetStringsFor(AppLocalization.EnUs).ToDictionary(k => k.Key, v => v.Value);

        Assert.NotEmpty(zh);
        Assert.Equal(zh.Count, en.Count);

        foreach (var key in AppLocalization.AllKeys)
        {
            Assert.False(string.IsNullOrWhiteSpace(zh[key]), $"Missing zh-CN text for {key}");
            Assert.False(string.IsNullOrWhiteSpace(en[key]), $"Missing en-US text for {key}");
        }
    }

    [Fact]
    public void EveryReferencedDynamicResourceAndCodeKey_ExistsInAppLocalization()
    {
        var srcRoot = ResolveSrcRoot();
        var knownKeys = new HashSet<string>(AppLocalization.AllKeys, StringComparer.Ordinal);
        var xamlRegex = new Regex(@"DynamicResource\s+(Str_[A-Za-z0-9_]+)", RegexOptions.Compiled);
        var csRegex = new Regex(@"AppLocalization\.(?:T|F)\(\s*""(Str_[A-Za-z0-9_]+)""", RegexOptions.Compiled);

        var missing = new List<string>();

        foreach (var file in Directory.EnumerateFiles(srcRoot, "*.xaml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in xamlRegex.Matches(text))
            {
                var key = m.Groups[1].Value;
                if (!knownKeys.Contains(key))
                    missing.Add($"{Path.GetFileName(file)}: {key}");
            }
        }

        foreach (var file in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in csRegex.Matches(text))
            {
                var key = m.Groups[1].Value;
                if (!knownKeys.Contains(key))
                    missing.Add($"{Path.GetFileName(file)}: {key}");
            }
        }

        Assert.Empty(missing);
    }

    [Fact]
    public void NormalizeAndSwitchLanguage_SupportsOnlyChineseAndEnglish()
    {
        var prev = AppLocalization.CurrentLanguage;
        try
        {
            Assert.Equal(AppLocalization.ZhCn, AppLocalization.NormalizeLanguage(null));
            Assert.Equal(AppLocalization.ZhCn, AppLocalization.NormalizeLanguage("fr-FR"));
            Assert.Equal(AppLocalization.EnUs, AppLocalization.NormalizeLanguage("en-US"));

            AppLocalization.SetLanguage(AppLocalization.EnUs);
            Assert.True(AppLocalization.IsEnglish);
            Assert.Equal("Preferences", AppLocalization.T("Str_SettingsTitle"));

            AppLocalization.SetLanguage(AppLocalization.ZhCn);
            Assert.False(AppLocalization.IsEnglish);
            Assert.Equal("偏好设置", AppLocalization.T("Str_SettingsTitle"));
        }
        finally
        {
            AppLocalization.SetLanguage(prev);
        }
    }
}
