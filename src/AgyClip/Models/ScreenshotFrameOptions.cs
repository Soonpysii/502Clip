namespace AgyClip.Models;

public enum ScreenshotFrameStyle
{
    None = 0,
    Minimal = 1,
    Card = 2,
    Elevated = 3
}

/// <summary>
/// Pure domain configuration for decorative screenshot image frames baked into exported PNG/DIB.
/// </summary>
public sealed record ScreenshotFrameOptions(
    ScreenshotFrameStyle Style = ScreenshotFrameStyle.None,
    uint BorderArgb = 0xFFD1D1D6,
    int BorderThicknessPx = 2)
{
    public static ScreenshotFrameOptions None { get; } = new(ScreenshotFrameStyle.None, 0xFFD1D1D6, 2);
}
