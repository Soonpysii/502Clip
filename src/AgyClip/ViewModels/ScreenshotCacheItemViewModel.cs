using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AgyClip.Models;
using AgyClip.Services;

namespace AgyClip.ViewModels;

/// <summary>
/// Presentation card model for a cached screenshot entry in the "截图记录" tab.
/// </summary>
public sealed class ScreenshotCacheItemViewModel
{
    private static readonly SolidColorBrush FavoriteActiveBrush = FreezeBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush FavoriteIdleBrush = FreezeBrush(System.Windows.Media.Color.FromRgb(174, 174, 178));

    public ScreenshotCacheEntry Entry { get; }
    public string Id => Entry.Id;
    public bool IsFavorite => Entry.IsFavorite;
    public string FavoriteIcon => Entry.IsFavorite ? "★" : "☆";
    public SolidColorBrush FavoriteBrush => Entry.IsFavorite ? FavoriteActiveBrush : FavoriteIdleBrush;
    public string FavoriteTooltip => Entry.IsFavorite
        ? AppLocalization.T("Str_FavoriteRemove")
        : AppLocalization.T("Str_FavoriteAdd");
    public BitmapImage? Thumbnail { get; }
    public bool HasThumbnail => Thumbnail is not null;

    public string TargetAppName { get; }
    public string CustomTitle => Entry.CustomTitle;
    public bool HasCustomTitle => !string.IsNullOrWhiteSpace(Entry.CustomTitle);
    public string DisplayTitle { get; }
    public string TargetWindowTitle { get; }
    public bool HasWindowTitle => !string.IsNullOrWhiteSpace(TargetWindowTitle);
    public string TimeDisplay { get; }
    public string MetaLine { get; }
    public string EditBadgeText { get; }
    public bool HasEditBadge => !string.IsNullOrEmpty(EditBadgeText);
    public string TooltipSummary { get; }

    public ScreenshotCacheItemViewModel(ScreenshotCacheEntry entry, byte[]? thumbnailPng)
    {
        Entry = entry;
        Thumbnail = ImageHelper.FromPngBytes(thumbnailPng, decodePixelWidth: 320);

        TargetAppName = string.IsNullOrWhiteSpace(entry.TargetAppName)
            ? AppLocalization.T("Str_ShotCacheDesktopTarget")
            : entry.TargetAppName;

        TargetWindowTitle = string.Equals(entry.TargetWindowTitle, TargetAppName, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : entry.TargetWindowTitle;

        var localTime = DateTimeOffset.FromUnixTimeMilliseconds(entry.CapturedAtUtc).ToLocalTime();
        var titleStamp = localTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        DisplayTitle = !string.IsNullOrWhiteSpace(entry.CustomTitle)
            ? entry.CustomTitle.Trim()
            : $"{TargetAppName} · {titleStamp}";

        TimeDisplay = FormatTime(entry.CapturedAtUtc);
        MetaLine = $"{entry.PixelWidth} × {entry.PixelHeight} · {ClipContentHelper.FormatBytes(entry.TotalBytes)}";

        var badges = new List<string>();
        if (entry.Annotations.Count > 0)
            badges.Add(AppLocalization.F("Str_ShotCacheMetaAnnotations", entry.Annotations.Count));
        if (entry.Frame is { Style: not ScreenshotFrameStyle.None })
            badges.Add(AppLocalization.T("Str_ShotCacheMetaFrame"));
        EditBadgeText = string.Join(" · ", badges);

        var exactTime = localTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var headerLine = HasCustomTitle ? $"{DisplayTitle} ({TargetAppName} · {exactTime})" : $"{TargetAppName} · {exactTime}";
        TooltipSummary = HasWindowTitle
            ? $"{headerLine}\n{TargetWindowTitle}\n{MetaLine}"
            : $"{headerLine}\n{MetaLine}";
    }

    private static string FormatTime(long utcMs)
    {
        var local = DateTimeOffset.FromUnixTimeMilliseconds(utcMs).ToLocalTime();
        var now = DateTimeOffset.Now;
        if (local.Date == now.Date)
            return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == now.Date.AddDays(-1))
            return AppLocalization.F("Str_TimeYesterday", local.ToString("HH:mm", CultureInfo.InvariantCulture));
        return local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    private static SolidColorBrush FreezeBrush(System.Windows.Media.Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}
