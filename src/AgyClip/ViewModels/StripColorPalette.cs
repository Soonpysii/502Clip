using System.Windows.Media;

namespace AgyClip.ViewModels;

/// <summary>
/// Single Source of Truth for the 8 curated Apple-inspired warm/natural strip chip color swatches (zero blue-purple).
/// </summary>
public static class StripColorPalette
{
    public readonly record struct Swatch(SolidColorBrush Background, SolidColorBrush Border, SolidColorBrush Hover);

    private static readonly Swatch[] Swatches =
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

    public static int Count => Swatches.Length;

    public static Swatch GetSwatch(int index)
    {
        int safe = ((index % Swatches.Length) + Swatches.Length) % Swatches.Length;
        return Swatches[safe];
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
