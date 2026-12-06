using System.Windows.Media;
using AgyClip.Services;

namespace AgyClip.ViewModels;

/// <summary>
/// Single Source of Truth for the 8 curated Apple-inspired warm/natural strip chip color swatches (Light + Dark).
/// </summary>
public static class StripColorPalette
{
    public readonly record struct Swatch(SolidColorBrush Background, SolidColorBrush Border, SolidColorBrush Hover);

    private static readonly Swatch[] LightSwatches =
    {
        Create(246, 239, 230, 226, 211, 192, 239, 228, 214), // Warm Sand
        Create(230, 244, 236, 196, 225, 207, 217, 238, 226), // Sage Mint
        Create(252, 236, 232, 239, 205, 196, 248, 224, 218), // Soft Coral
        Create(250, 242, 215, 230, 213, 161, 245, 233, 195), // Butter Cream
        Create(253, 238, 224, 237, 208, 179, 249, 226, 204), // Warm Apricot
        Create(238, 243, 225, 209, 221, 184, 227, 235, 208), // Olive Mist
        Create(248, 233, 238, 230, 200, 210, 242, 219, 227), // Dusty Rose
        Create(236, 236, 232, 211, 211, 204, 226, 226, 220), // Warm Stone
    };

    private static readonly Swatch[] DarkSwatches =
    {
        Create(52, 46, 40, 82, 71, 60, 66, 58, 50), // Warm Espresso
        Create(36, 52, 44, 58, 86, 72, 46, 66, 56), // Deep Sage
        Create(56, 41, 40, 88, 63, 60, 70, 52, 50), // Muted Terracotta
        Create(54, 49, 34, 86, 76, 50, 68, 61, 42), // Warm Ochre
        Create(58, 45, 36, 92, 70, 54, 72, 56, 45), // Burnt Apricot
        Create(44, 50, 38, 70, 80, 58, 56, 64, 48), // Deep Olive
        Create(54, 40, 48, 86, 62, 76, 68, 50, 60), // Smoked Rose
        Create(44, 44, 50, 68, 68, 78, 56, 56, 64), // Charcoal Stone
    };

    public static int Count => LightSwatches.Length;

    public static Swatch GetSwatch(int index)
    {
        var list = AppThemeService.IsDark ? DarkSwatches : LightSwatches;
        int safe = ((index % list.Length) + list.Length) % list.Length;
        return list[safe];
    }

    private static Swatch Create(
        byte bgR, byte bgG, byte bgB,
        byte bdR, byte bdG, byte bdB,
        byte hvR, byte hvG, byte hvB) =>
        new(
            Freeze(bgR, bgG, bgB),
            Freeze(bdR, bdG, bdB),
            Freeze(hvR, hvG, hvB));

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
