using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.ViewModels;

public sealed class ClipItemViewModel : INotifyPropertyChanged
{
    private static readonly SolidColorBrush NeutralPillBg = FreezeBrush(System.Windows.Media.Color.FromRgb(242, 242, 247));
    private static readonly SolidColorBrush NeutralPillFg = FreezeBrush(System.Windows.Media.Color.FromRgb(99, 99, 102));
    private static readonly SolidColorBrush AppPinBrush = FreezeBrush(System.Windows.Media.Color.FromRgb(255, 159, 10));
    private static readonly SolidColorBrush GlobalPinBrush = FreezeBrush(System.Windows.Media.Color.FromRgb(29, 29, 31));
    private static readonly SolidColorBrush TransparentBrush = FreezeBrush(Colors.Transparent);

    // 8 distinct curated Apple-inspired soft warm/natural tones (zero blue-purple)
    private static readonly (SolidColorBrush Bg, SolidColorBrush Border, SolidColorBrush Hover)[] StripPalette =
    {
        (FreezeBrush(System.Windows.Media.Color.FromRgb(246, 239, 230)), FreezeBrush(System.Windows.Media.Color.FromRgb(226, 211, 192)), FreezeBrush(System.Windows.Media.Color.FromRgb(239, 228, 214))), // Warm Sand
        (FreezeBrush(System.Windows.Media.Color.FromRgb(230, 244, 236)), FreezeBrush(System.Windows.Media.Color.FromRgb(196, 225, 207)), FreezeBrush(System.Windows.Media.Color.FromRgb(217, 238, 226))), // Sage Mint
        (FreezeBrush(System.Windows.Media.Color.FromRgb(252, 236, 232)), FreezeBrush(System.Windows.Media.Color.FromRgb(239, 205, 196)), FreezeBrush(System.Windows.Media.Color.FromRgb(248, 224, 218))), // Soft Coral
        (FreezeBrush(System.Windows.Media.Color.FromRgb(250, 242, 215)), FreezeBrush(System.Windows.Media.Color.FromRgb(230, 213, 161)), FreezeBrush(System.Windows.Media.Color.FromRgb(245, 233, 195))), // Butter Cream
        (FreezeBrush(System.Windows.Media.Color.FromRgb(253, 238, 224)), FreezeBrush(System.Windows.Media.Color.FromRgb(237, 208, 179)), FreezeBrush(System.Windows.Media.Color.FromRgb(249, 226, 204))), // Warm Apricot
        (FreezeBrush(System.Windows.Media.Color.FromRgb(238, 243, 225)), FreezeBrush(System.Windows.Media.Color.FromRgb(209, 221, 184)), FreezeBrush(System.Windows.Media.Color.FromRgb(227, 235, 208))), // Olive Mist
        (FreezeBrush(System.Windows.Media.Color.FromRgb(248, 233, 238)), FreezeBrush(System.Windows.Media.Color.FromRgb(230, 200, 210)), FreezeBrush(System.Windows.Media.Color.FromRgb(242, 219, 227))), // Dusty Rose
        (FreezeBrush(System.Windows.Media.Color.FromRgb(236, 236, 232)), FreezeBrush(System.Windows.Media.Color.FromRgb(211, 211, 204)), FreezeBrush(System.Windows.Media.Color.FromRgb(226, 226, 220))), // Warm Stone
    };

    private bool _justCopied;

    public ClipItem Model { get; }
    public long Id => Model.Id;
    public string AppKey => Model.AppKey;
    public string ProfileKey => Model.ProfileKey;
    public ClipContentType ContentType => Model.ContentType;
    public PinScope PinScope => Model.PinScope;
    public string? Title => Model.Title;
    public bool HasTitle => !string.IsNullOrWhiteSpace(Model.Title);
    public string? Note => Model.Note;
    public bool HasNote => !string.IsNullOrWhiteSpace(Model.Note);
    public string PreviewText => Model.PreviewText;
    public bool HasPlainText => !string.IsNullOrEmpty(Model.PlainText);
    public bool IsCode => Model.ContentType == ClipContentType.Code;
    public bool IsPinned => Model.PinScope != PinScope.None;
    public BitmapImage? ThumbnailImage { get; }
    public bool HasThumbnail => ThumbnailImage is not null;
    public bool ShowAppBadge { get; }
    public string AppBadgeText { get; }

    // Minimalist strip mode labels & distinct tinted Apple backgrounds
    public string CompactHorizontalLabel { get; }
    public string CompactVerticalLabel { get; }
    public SolidColorBrush ChipBackgroundBrush { get; }
    public SolidColorBrush ChipBorderBrush { get; }
    public SolidColorBrush ChipHoverBrush { get; }

    public string TypeBadgeText => Model.ContentType switch
    {
        ClipContentType.Code => "代码",
        ClipContentType.Image => "图片",
        ClipContentType.Files => "文件",
        ClipContentType.RichText => "富文本",
        ClipContentType.Custom => "自定义",
        _ => "文本"
    };

    public SolidColorBrush TypeBadgeBrush => NeutralPillBg;
    public SolidColorBrush TypeBadgeForeground => NeutralPillFg;

    public SolidColorBrush PinStripeBrush => Model.PinScope switch
    {
        PinScope.AppPinned => AppPinBrush,
        PinScope.GlobalPinned => GlobalPinBrush,
        _ => TransparentBrush
    };

    public string PinIcon => Model.PinScope switch
    {
        PinScope.GlobalPinned => "★",
        PinScope.AppPinned => "●",
        _ => "○"
    };

    public string PinTooltip => Model.PinScope switch
    {
        PinScope.GlobalPinned => "已置顶到全局通用（点击取消置顶）",
        PinScope.AppPinned => "已置顶到当前软件（点击取消置顶）",
        _ => "置顶到当前软件顶部"
    };

    public string MetaSummary { get; }
    public string RelativeTimeText { get; }
    public string TooltipSummary { get; }

    public bool JustCopied
    {
        get => _justCopied;
        set
        {
            if (_justCopied != value)
            {
                _justCopied = value;
                OnPropertyChanged();
            }
        }
    }

    public ClipItemViewModel(ClipItem model, string? appDisplayName, bool showAppBadge, int colorIndex = 0)
    {
        Model = model;
        ShowAppBadge = showAppBadge;
        AppBadgeText = string.IsNullOrWhiteSpace(appDisplayName)
            ? (model.AppKey == AppProfile.GlobalKey ? "全局" : model.AppKey)
            : appDisplayName;

        ThumbnailImage = ImageHelper.FromPngBytes(model.ThumbnailPng);

        var meta = model.ParseMetadata();
        MetaSummary = BuildMetaSummary(model, meta);
        RelativeTimeText = FormatRelativeTime(model.UpdatedAtUtc);
        TooltipSummary = BuildTooltip(model, meta, AppBadgeText);

        CompactHorizontalLabel = BuildCompactLabel(model, maxChars: 4);
        CompactVerticalLabel = BuildCompactLabel(model, maxChars: 2);

        int safeIdx = ((colorIndex % StripPalette.Length) + StripPalette.Length) % StripPalette.Length;
        var swatch = StripPalette[safeIdx];
        ChipBackgroundBrush = swatch.Bg;
        ChipBorderBrush = swatch.Border;
        ChipHoverBrush = swatch.Hover;
    }

    public static string BuildCompactLabel(ClipItem item, int maxChars)
    {
        string raw;
        if (!string.IsNullOrWhiteSpace(item.Title))
        {
            raw = item.Title.Trim();
        }
        else if (item.ContentType == ClipContentType.Image)
        {
            raw = "图片";
        }
        else if (item.ContentType == ClipContentType.Files)
        {
            var meta = item.ParseMetadata();
            var firstFile = meta.FilePaths.FirstOrDefault();
            raw = !string.IsNullOrWhiteSpace(firstFile)
                ? System.IO.Path.GetFileNameWithoutExtension(firstFile)
                : "文件";
            if (string.IsNullOrWhiteSpace(raw)) raw = "文件";
        }
        else if (item.ContentType == ClipContentType.Custom)
        {
            raw = "对象";
        }
        else
        {
            raw = (item.PlainText ?? item.PreviewText ?? string.Empty).Trim();
        }

        // Collapse whitespace/newlines cleanly so 2-char / 4-char labels always show meaningful characters
        var sb = new StringBuilder(maxChars);
        var enumerator = StringInfo.GetTextElementEnumerator(raw);
        int count = 0;
        while (enumerator.MoveNext() && count < maxChars)
        {
            var elem = enumerator.GetTextElement();
            if (string.IsNullOrWhiteSpace(elem))
            {
                // Skip leading spaces/newlines; keep single spaces only if we already started and have room
                continue;
            }
            sb.Append(elem);
            count++;
        }

        return sb.Length > 0 ? sb.ToString() : "片段";
    }

    private static string BuildMetaSummary(ClipItem item, ClipMetadata meta)
    {
        return item.ContentType switch
        {
            ClipContentType.Image when meta.ImageWidth > 0 =>
                $"{meta.ImageWidth}×{meta.ImageHeight} · {ClipContentHelper.FormatBytes(item.TotalBytes)}",
            ClipContentType.Files when meta.FileCount > 0 =>
                $"{meta.FileCount} 个文件",
            ClipContentType.Custom =>
                $"{meta.FormatNames.Count} 种格式 · {ClipContentHelper.FormatBytes(item.TotalBytes)}",
            _ when meta.CharCount > 0 =>
                meta.LineCount > 1
                    ? $"{meta.LineCount} 行 · {meta.CharCount} 字"
                    : $"{meta.CharCount} 字",
            _ => ClipContentHelper.FormatBytes(item.TotalBytes)
        };
    }

    private static string BuildTooltip(ClipItem item, ClipMetadata meta, string appName)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.Title))
            lines.Add($"标题：{item.Title}");
        lines.Add($"来源：{appName}  ·  体积：{ClipContentHelper.FormatBytes(item.TotalBytes)}  ·  已用：{item.UseCount} 次");
        if (meta.FormatNames.Count > 0)
            lines.Add($"保留格式：{string.Join(", ", meta.FormatNames.Take(8))}{(meta.FormatNames.Count > 8 ? " …" : "")}");
        if (!string.IsNullOrWhiteSpace(item.Note))
            lines.Add($"备注：{item.Note}");
        if (!string.IsNullOrWhiteSpace(item.PlainText))
        {
            var body = item.PlainText.Length > 600 ? item.PlainText[..600] + "\n…" : item.PlainText;
            lines.Add(string.Empty);
            lines.Add(body);
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string FormatRelativeTime(long unixMs)
    {
        var dt = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToLocalTime();
        var diff = DateTimeOffset.Now - dt;
        if (diff.TotalSeconds < 45) return "刚刚";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}分钟前";
        if (dt.Date == DateTime.Today) return dt.ToString("HH:mm");
        if (dt.Date == DateTime.Today.AddDays(-1)) return "昨天 " + dt.ToString("HH:mm");
        return dt.ToString("MM-dd HH:mm");
    }

    private static SolidColorBrush FreezeBrush(System.Windows.Media.Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
