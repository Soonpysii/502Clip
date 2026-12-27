using System.Collections.Concurrent;
using System.Windows.Media;
using AgyClip.Services;
using MediaColor = System.Windows.Media.Color;

namespace AgyClip.ViewModels;

/// <summary>
/// Single Source of Truth for the 8 curated strip chip color swatches across the 4 core themes
/// (Light, Dark, Frosted Liquid Glass Light/Dark) and all 12 Natural UI palettes.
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

    private static readonly Swatch[] GlassLightSwatches =
    {
        Create(214, 248, 244, 238, 198, 214, 224, 238, 235, 246, 240, 232),
        Create(214, 234, 248, 244, 198, 194, 224, 218, 235, 224, 244, 238),
        Create(214, 252, 240, 239, 198, 234, 206, 206, 235, 250, 232, 230),
        Create(214, 236, 244, 254, 198, 196, 214, 238, 235, 226, 238, 252),
        Create(214, 252, 244, 230, 198, 232, 216, 188, 235, 250, 238, 218),
        Create(214, 242, 240, 254, 198, 210, 206, 236, 235, 234, 232, 252),
        Create(214, 240, 248, 236, 198, 206, 224, 198, 235, 232, 244, 226),
        Create(214, 242, 245, 250, 198, 206, 216, 230, 235, 234, 239, 248),
    };

    private static readonly Swatch[] GlassDarkSwatches =
    {
        Create(208, 46, 52, 68, 124, 196, 212, 242, 230, 58, 66, 86),
        Create(208, 36, 56, 58, 124, 168, 220, 224, 230, 46, 70, 72),
        Create(208, 56, 44, 58, 124, 220, 184, 224, 230, 70, 56, 72),
        Create(208, 40, 50, 68, 124, 178, 206, 246, 230, 52, 64, 86),
        Create(208, 58, 50, 42, 124, 228, 204, 178, 230, 72, 62, 52),
        Create(208, 48, 46, 66, 124, 200, 194, 242, 230, 60, 58, 82),
        Create(208, 40, 54, 48, 124, 178, 218, 200, 230, 52, 68, 60),
        Create(208, 44, 48, 60, 124, 188, 200, 228, 230, 56, 62, 76),
    };

    private static readonly ConcurrentDictionary<string, Swatch[]> NaturalSwatchCache = new(StringComparer.OrdinalIgnoreCase);

    public static int Count => LightSwatches.Length;

    public static Swatch GetSwatch(int index)
    {
        var desc = AppThemeService.CurrentDescriptor;
        Swatch[] list = desc.IsNatural
            ? NaturalSwatchCache.GetOrAdd(desc.Id, _ => BuildNaturalSwatches(desc))
            : desc.Id switch
            {
                AppThemeService.Dark => DarkSwatches,
                AppThemeService.GlassLight => GlassLightSwatches,
                AppThemeService.GlassDark => GlassDarkSwatches,
                _ => LightSwatches
            };

        int safe = ((index % list.Length) + list.Length) % list.Length;
        return list[safe];
    }

    /// <summary>
    /// Harmonizes the 8 strip chip swatches with each Natural UI palette by gently tinting base swatches
    /// toward the active theme's surface &amp; accent so strip chips feel native to the selected theme.
    /// </summary>
    private static Swatch[] BuildNaturalSwatches(ThemePaletteDescriptor desc)
    {
        var baseSet = desc.IsDark ? DarkSwatches : LightSwatches;
        var surf = MediaColor.FromRgb(desc.Surface.R, desc.Surface.G, desc.Surface.B);
        var acc = MediaColor.FromRgb(desc.Accent.R, desc.Accent.G, desc.Accent.B);
        var txt = MediaColor.FromRgb(desc.Text.R, desc.Text.G, desc.Text.B);

        var result = new Swatch[baseSet.Length];
        for (int i = 0; i < baseSet.Length; i++)
        {
            var s = baseSet[i];
            if (i == 0)
            {
                // First chip carries a subtle accent-tinted signature tone
                var bg = Blend(surf, acc, desc.IsDark ? 0.22 : 0.14);
                var bd = Blend(bg, acc, desc.IsDark ? 0.34 : 0.28);
                var hv = Blend(bg, acc, desc.IsDark ? 0.14 : 0.12);
                result[i] = new Swatch(Freeze(bg), Freeze(bd), Freeze(hv));
            }
            else
            {
                var bg = Blend(s.Background.Color, surf, desc.IsDark ? 0.52 : 0.42);
                var bd = Blend(bg, txt, desc.IsDark ? 0.20 : 0.16);
                var hv = Blend(bg, acc, desc.IsDark ? 0.14 : 0.10);
                result[i] = new Swatch(Freeze(bg), Freeze(bd), Freeze(hv));
            }
        }
        return result;
    }

    private static MediaColor Blend(MediaColor a, MediaColor b, double t) =>
        MediaColor.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));

    private static Swatch Create(
        byte bgA, byte bgR, byte bgG, byte bgB,
        byte bdA, byte bdR, byte bdG, byte bdB,
        byte hvA, byte hvR, byte hvG, byte hvB) =>
        new(
            Freeze(MediaColor.FromArgb(bgA, bgR, bgG, bgB)),
            Freeze(MediaColor.FromArgb(bdA, bdR, bdG, bdB)),
            Freeze(MediaColor.FromArgb(hvA, hvR, hvG, hvB)));

    private static SolidColorBrush Freeze(MediaColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
