using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgyClip.Models;
using AgyClip.Native;
using AgyClip.Services;
using Xunit;

namespace AgyClip.Tests;

public sealed class ClipboardPipelineTests
{
    [Fact]
    public void BuildClipItem_ClassifiesCodeVsPlainText()
    {
        var code = """
            public async Task<string> FetchAsync(string url)
            {
                using var client = new HttpClient();
                return await client.GetStringAsync(url);
            }
            """;

        var codeFormats = new List<ClipFormatData>
        {
            new()
            {
                FormatId = ClipboardFormatIds.UnicodeText,
                FormatName = "CF_UNICODETEXT",
                IsCustom = false,
                RawData = ClipContentHelper.EncodeUnicodeClipboardBytes(code)
            }
        };

        var codeItem = ClipboardCaptureProcessor.BuildClipItem(codeFormats, "code.exe", "code.exe", false);
        Assert.NotNull(codeItem);
        Assert.Equal(ClipContentType.Code, codeItem!.ContentType);
        Assert.Equal(code, codeItem.PlainText);

        var plainFormats = new List<ClipFormatData>
        {
            new()
            {
                FormatId = ClipboardFormatIds.UnicodeText,
                FormatName = "CF_UNICODETEXT",
                IsCustom = false,
                RawData = ClipContentHelper.EncodeUnicodeClipboardBytes("明天下午三点开会")
            }
        };

        var plainItem = ClipboardCaptureProcessor.BuildClipItem(plainFormats, "wechat.exe", "wechat.exe", false);
        Assert.NotNull(plainItem);
        Assert.Equal(ClipContentType.Text, plainItem!.ContentType);
    }

    [Fact]
    public void BuildClipItem_DecodesPngImage_AndGeneratesThumbnail()
    {
        // Generate a valid 64x48 PNG in memory
        var bmp = BitmapSource.Create(
            64, 48, 96, 96, PixelFormats.Bgr32, null, new byte[64 * 48 * 4], 64 * 4);
        using var ms = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        encoder.Save(ms);
        var pngBytes = ms.ToArray();

        var formats = new List<ClipFormatData>
        {
            new()
            {
                FormatId = 0xC010,
                FormatName = "PNG",
                IsCustom = true,
                RawData = pngBytes
            }
        };

        var item = ClipboardCaptureProcessor.BuildClipItem(formats, "mspaint.exe", "mspaint.exe", false);
        Assert.NotNull(item);
        Assert.Equal(ClipContentType.Image, item!.ContentType);
        Assert.NotNull(item.ThumbnailPng);
        var meta = item.ParseMetadata();
        Assert.Equal(64, meta.ImageWidth);
        Assert.Equal(48, meta.ImageHeight);
    }

    [Fact]
    public void BuildClipItem_ParsesDropFiles_CF_HDROP()
    {
        // Construct a valid Unicode DROPFILES payload for 2 files
        var filesPayload = Encoding.Unicode.GetBytes(@"C:\Temp\hello.cs" + "\0" + @"C:\Temp\world.txt" + "\0\0");
        var rawDrop = new byte[20 + filesPayload.Length];
        BitConverter.GetBytes(20).CopyTo(rawDrop, 0); // pFiles offset = 20
        BitConverter.GetBytes(1).CopyTo(rawDrop, 16); // fWide = 1 (Unicode)
        Buffer.BlockCopy(filesPayload, 0, rawDrop, 20, filesPayload.Length);

        var formats = new List<ClipFormatData>
        {
            new()
            {
                FormatId = ClipboardFormatIds.HDrop,
                FormatName = "CF_HDROP",
                IsCustom = false,
                RawData = rawDrop
            }
        };

        var item = ClipboardCaptureProcessor.BuildClipItem(formats, "explorer.exe", "explorer.exe", false);
        Assert.NotNull(item);
        Assert.Equal(ClipContentType.Files, item!.ContentType);
        var meta = item.ParseMetadata();
        Assert.Equal(2, meta.FileCount);
        Assert.Contains("hello.cs", item.PreviewText);
    }

    [Fact]
    public void AppSettings_IgnoredProcesses_AndProfileMapping_CaseInsensitive()
    {
        var settings = new AppSettings();
        Assert.False(settings.AutoCaptureClipboard); // Manual-first by default
        Assert.True(settings.IsProcessIgnored("KeePass.exe"));
        Assert.True(settings.IsProcessIgnored("1PASSWORD.EXE"));
        Assert.False(settings.IsProcessIgnored("Code.exe"));

        settings.AppGroupMappings["Code.exe"] = "IDE_Group";
        Assert.Equal("ide_group", settings.ResolveProfileKey("code.exe"));
        Assert.Equal("chrome.exe", settings.ResolveProfileKey("Chrome.exe"));
    }

    [Fact]
    public void CompactStripLabels_Respect6CharLimitForBothOrientations_AndDistinctColors()
    {
        var item1 = new ClipItem { ContentType = ClipContentType.Code, Title = "分页查询模板超长标题", PlainText = "SELECT * FROM users" };
        var item2 = new ClipItem { ContentType = ClipContentType.Text, PlainText = "  \r\n快速复用代码段测试" };
        var item3 = new ClipItem { ContentType = ClipContentType.Image, PreviewText = "图片 800x600" };

        var vm1 = new AgyClip.ViewModels.ClipItemViewModel(item1, "VS Code", false, colorIndex: 0);
        var vm2 = new AgyClip.ViewModels.ClipItemViewModel(item2, "VS Code", false, colorIndex: 1);
        var vm3 = new AgyClip.ViewModels.ClipItemViewModel(item3, "VS Code", false, colorIndex: 2);

        Assert.Equal("分页查询模板", vm1.CompactHorizontalLabel);
        Assert.Equal("分页查询模板", vm1.CompactVerticalLabel);

        Assert.Equal("快速复用代码", vm2.CompactHorizontalLabel);
        Assert.Equal("快速复用代码", vm2.CompactVerticalLabel);

        Assert.Equal("图片", vm3.CompactHorizontalLabel);
        Assert.Equal("图片", vm3.CompactVerticalLabel);

        Assert.NotEqual(vm1.ChipBackgroundBrush.Color, vm2.ChipBackgroundBrush.Color);
        Assert.NotEqual(vm2.ChipBackgroundBrush.Color, vm3.ChipBackgroundBrush.Color);
    }
}
