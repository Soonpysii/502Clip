using System.Windows.Media;
using AgyClip.Services;

namespace AgyClip.ViewModels;

/// <summary>
/// Single Source of Truth for the 8 curated Apple-inspired strip chip color swatches
/// across Light, Dark, Frosted Liquid Glass (Light), and Frosted Liquid Glass (Dark).
/// </summary>
public static class StripColorPalette
{
    public readonly record struct Swatch(SolidColorBrush Background, SolidColorBrush Border, SolidColorBrush Hover);

    private static readonly Swatch[] LightSwatches =
    {
        Create(255, 246, 239, 230, 255, 226, 211, 192, 255, 239, 228, 214), // Warm Sand
        Create(255, 230, 244, 236, 255, 196, 225, 207, 255, 217, 238, 226), // Sage Mint
        Create(255, 252, 236, 232, 255, 239, 205, 196, 255, 248, 224, 218), // Soft Coral
        Create(255, 250, 242, 215, 255, 230, 213, 161, 255, 245, 233, 195), // Butter Cream
        Create(255, 253, 238, 224, 255, 237, 208, 179, 255, 249, 226, 204), // Warm Apricot
        Create(255, 238, 243, 225, 255, 209, 221, 184, 255, 227, 235, 208), // Olive Mist
        Create(255, 248, 233, 238, 255, 230, 200, 210, 255, 242, 219, 227), // Dusty Rose
        Create(255, 236, 236, 232, 255, 211, 211, 204, 255, 226, 226, 220), // Warm Stone
    };

    private static readonly Swatch[] DarkSwatches =
    {
        Create(255, 52, 46, 40, 255, 82, 71, 60, 255, 66, 58, 50), // Warm Espresso
        Create(255, 36, 52, 44, 255, 58, 86, 72, 255, 46, 66, 56), // Deep Sage
        Create(255, 56, 41, 40, 255, 88, 63, 60, 255, 70, 52, 50), // Muted Terracotta
        Create(255, 54, 49, 34, 255, 86, 76, 50, 255, 68, 61, 42), // Warm Ochre
        Create(255, 58, 45, 36, 255, 92, 70, 54, 255, 72, 56, 45), // Burnt Apricot
        Create(255, 44, 50, 38, 255, 70, 80, 58, 255, 56, 64, 48), // Deep Olive
        Create(255, 54, 40, 48, 255, 86, 62, 76, 255, 68, 50, 60), // Smoked Rose
        Create(255, 44, 44, 50, 255, 68, 68, 78, 255, 56, 56, 64), // Charcoal Stone
    };

    // Dense milky frosted glass pills (iOS Liquid Glass Light)
    private static readonly Swatch[] GlassLightSwatches =
    {
        Create(214, 248, 244, 238, 198, 214, 224, 238, 235, 246, 240, 232), // Frosted Pearl Sand
        Create(214, 234, 248, 244, 198, 194, 224, 218, 235, 224, 244, 238), // Frosted Ice Mint
        Create(214, 252, 240, 239, 198, 234, 206, 206, 235, 250, 232, 230), // Frosted Rose Quartz
        Create(214, 236, 244, 254, 198, 196, 214, 238, 235, 226, 238, 252), // Frosted Glacial Blue
        Create(214, 252, 244, 230, 198, 232, 216, 188, 235, 250, 238, 218), // Frosted Champagne
        Create(214, 242, 240, 254, 198, 210, 206, 236, 235, 234, 232, 252), // Frosted Lavender Mist
        Create(214, 240, 248, 236, 198, 206, 224, 198, 235, 232, 244, 226), // Frosted Jade Frost
        Create(214, 242, 245, 250, 198, 206, 216, 230, 235, 234, 239, 248), // Frosted Crystal
    };

    // Dense smoked obsidian frosted glass pills (iOS Liquid Glass Dark)
    private static readonly Swatch[] GlassDarkSwatches =
    {
        Create(208, 46, 52, 68, 124, 196, 212, 242, 230, 58, 66, 86), // Smoked Slate
        Create(208, 36, 56, 58, 124, 168, 220, 224, 230, 46, 70, 72), // Smoked Teal
        Create(208, 56, 44, 58, 124, 220, 184, 224, 230, 70, 56, 72), // Smoked Plum
        Create(208, 40, 50, 68, 124, 178, 206, 246, 230, 52, 64, 86), // Smoked Sapphire
        Create(208, 58, 50, 42, 124, 228, 204, 178, 230, 72, 62, 52), // Smoked Amber
        Create(208, 48, 46, 66, 124, 200, 194, 242, 230, 60, 58, 82), // Smoked Iris
        Create(208, 40, 54, 48, 124, 178, 218, 200, 230, 52, 68, 60), // Smoked Pine
        Create(208, 44, 48, 60, 124, 188, 200, 228, 230, 56, 62, 76), // Smoked Obsidian
    };

    public static int Count => LightSwatches.Length;

    public static Swatch GetSwatch(int index)
    {
        var list = AppThemeService.CurrentTheme switch
        {
            AppThemeService.Dark => DarkSwatches,
            AppThemeService.GlassLight => GlassLightSwatches,
            AppThemeService.GlassDark => GlassDarkSwatches,
            _ => LightSwatches
        };
        int safe = ((index % list.Length) + list.Length) % list.Length;
        return list[safe];
    }

    private static Swatch Create(
        byte bgA, byte bgR, byte bgG, byte bgB,
        byte bdA, byte bdR, byte bdG, byte bdB,
        byte hvA, byte hvR, byte hvG, byte hvB) =>
        new(
            Freeze(bgA, bgR, bgG, bgB),
            Freeze(bdA, bdR, bdG, bdB),
            Freeze(hvA, hvR, hvG, hvB));

    private static SolidColorBrush Freeze(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
