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
    private static readonly SolidColorBrush NeutralPillBgLight = FreezeBrush(System.Windows.Media.Color.FromRgb(242, 242, 247));
    private static readonly SolidColorBrush NeutralPillFgLight = FreezeBrush(System.Windows.Media.Color.FromRgb(99, 99, 102));
    private static readonly SolidColorBrush NeutralPillBgDark = FreezeBrush(System.Windows.Media.Color.FromRgb(46, 46, 56));
    private static readonly SolidColorBrush NeutralPillFgDark = FreezeBrush(System.Windows.Media.Color.FromRgb(186, 186, 198));
    private static readonly SolidColorBrush AppPinBrush = FreezeBrush(System.Windows.Media.Color.FromRgb(255, 159, 10));
    private static readonly SolidColorBrush GlobalPinBrushLight = FreezeBrush(System.Windows.Media.Color.FromRgb(29, 29, 31));
    private static readonly SolidColorBrush GlobalPinBrushDark = FreezeBrush(System.Windows.Media.Color.FromRgb(235, 235, 242));
    private static readonly SolidColorBrush FavoriteActiveBrush = FreezeBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush FavoriteIdleBrush = FreezeBrush(System.Windows.Media.Color.FromRgb(142, 142, 147));
    private static readonly SolidColorBrush TransparentBrush = FreezeBrush(Colors.Transparent);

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
    public bool IsFavorite => Model.IsFavorite;
    public string FavoriteIcon => Model.IsFavorite ? "★" : "☆";
    public SolidColorBrush FavoriteBrush => Model.IsFavorite ? FavoriteActiveBrush : FavoriteIdleBrush;
    public string FavoriteTooltip => Model.IsFavorite
        ? AppLocalization.T("Str_FavoriteRemove")
        : AppLocalization.T("Str_FavoriteAdd");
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
        ClipContentType.Code => AppLocalization.T("Str_TypeCode"),
        ClipContentType.Image => AppLocalization.T("Str_TypeImage"),
        ClipContentType.Files => AppLocalization.T("Str_TypeFiles"),
        ClipContentType.RichText => AppLocalization.T("Str_TypeRichText"),
        ClipContentType.Custom => AppLocalization.T("Str_TypeCustom"),
        _ => AppLocalization.T("Str_TypeText")
    };

    public SolidColorBrush TypeBadgeBrush => AppThemeService.IsDark ? NeutralPillBgDark : NeutralPillBgLight;
    public SolidColorBrush TypeBadgeForeground => AppThemeService.IsDark ? NeutralPillFgDark : NeutralPillFgLight;

    public SolidColorBrush PinStripeBrush => Model.PinScope switch
    {
        PinScope.AppPinned => AppPinBrush,
        PinScope.GlobalPinned => AppThemeService.IsDark ? GlobalPinBrushDark : GlobalPinBrushLight,
        _ => TransparentBrush
    };

    public string PinIcon => Model.PinScope switch
    {
        PinScope.GlobalPinned => "◆",
        PinScope.AppPinned => "●",
        _ => "○"
    };

    public string PinTooltip => Model.PinScope switch
    {
        PinScope.GlobalPinned => AppLocalization.T("Str_PinGlobalUnpin"),
        PinScope.AppPinned => AppLocalization.T("Str_PinAppUnpin"),
        _ => AppLocalization.T("Str_PinToApp")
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

        CompactHorizontalLabel = BuildCompactLabel(model, maxChars: 6);
        CompactVerticalLabel = BuildCompactLabel(model, maxChars: 6);

        var swatch = StripColorPalette.GetSwatch(colorIndex);
        ChipBackgroundBrush = swatch.Background;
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
        if (diff.TotalSeconds < 45) return AppLocalization.T("Str_TimeJustNow");
        if (diff.TotalMinutes < 60) return AppLocalization.F("Str_TimeMinAgo", (int)diff.TotalMinutes);
        if (dt.Date == DateTime.Today) return dt.ToString("HH:mm");
        if (dt.Date == DateTime.Today.AddDays(-1)) return AppLocalization.F("Str_TimeYesterday", dt.ToString("HH:mm"));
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
