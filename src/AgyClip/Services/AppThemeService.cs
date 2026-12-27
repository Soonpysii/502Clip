namespace AgyClip.Services;

public readonly record struct RgbByte(byte R, byte G, byte B);

public sealed class ThemePaletteDescriptor
{
    public string Id { get; }
    public string LocalizationKey { get; }
    public bool IsDark { get; }
    public bool IsGlass { get; }
    public bool IsNatural { get; }
    public RgbByte Bg { get; }
    public RgbByte Surface { get; }
    public RgbByte Accent { get; }
    public RgbByte Text { get; }

    public ThemePaletteDescriptor(
        string id,
        string localizationKey,
        bool isDark,
        bool isGlass,
        bool isNatural,
        RgbByte bg,
        RgbByte surface,
        RgbByte accent,
        RgbByte text)
    {
        Id = id;
        LocalizationKey = localizationKey;
        IsDark = isDark;
        IsGlass = isGlass;
        IsNatural = isNatural;
        Bg = bg;
        Surface = surface;
        Accent = accent;
        Text = text;
    }
}

/// <summary>
/// Single Source of Truth for 502Clip visual theme state:
/// 4 core Apple themes (Light, Dark, Liquid Glass Light/Dark) + 12 curated AAA-contrast Natural UI palettes.
/// Mirrors AppLocalization so any layer can query IsDark / IsGlass / Descriptor without depending on WPF Views.
/// </summary>
public static class AppThemeService
{
    public const string Light = "light";
    public const string Dark = "dark";
    public const string GlassLight = "glass-light";
    public const string GlassDark = "glass-dark";

    // 12 Curated Natural UI Palettes (01..12)
    public const string GlacierSlate = "glacier-slate";
    public const string MidnightPine = "midnight-pine";
    public const string MonsoonMoss = "monsoon-moss";
    public const string VolcanicBasalt = "volcanic-basalt";
    public const string SaharaDune = "sahara-dune";
    public const string DeepTide = "deep-tide";
    public const string BirchPaper = "birch-paper";
    public const string AuroraNight = "aurora-night";
    public const string LavenderMeadow = "lavender-meadow";
    public const string FernHollow = "fern-hollow";
    public const string CoralLagoon = "coral-lagoon";
    public const string AlpineDusk = "alpine-dusk";

    private static readonly ThemePaletteDescriptor[] Catalog =
    {
        // Core 4 themes
        new(Light, "Str_ThemeLight", isDark: false, isGlass: false, isNatural: false,
            new(0xF5, 0xF5, 0xF7), new(0xFF, 0xFF, 0xFF), new(0xFF, 0x6B, 0x00), new(0x1C, 0x1C, 0x1E)),
        new(Dark, "Str_ThemeDark", isDark: true, isGlass: false, isNatural: false,
            new(0x19, 0x1B, 0x1A), new(0x21, 0x23, 0x22), new(0xFF, 0x7A, 0x1A), new(0xF5, 0xF5, 0xF7)),
        new(GlassLight, "Str_ThemeGlassLight", isDark: false, isGlass: true, isNatural: false,
            new(0xF2, 0xF2, 0xF7), new(0xFF, 0xFF, 0xFF), new(0xFF, 0x6B, 0x00), new(0x1C, 0x1C, 0x1E)),
        new(GlassDark, "Str_ThemeGlassDark", isDark: true, isGlass: true, isNatural: false,
            new(0x19, 0x1B, 0x1A), new(0x24, 0x26, 0x25), new(0xFF, 0x7A, 0x1A), new(0xF5, 0xF5, 0xF7)),

        // 01 Glacier Slate (Light) — #F2F6F9 / #E1EAF0 / #1F6F8B / #142A36
        new(GlacierSlate, "Str_ThemeGlacierSlate", isDark: false, isGlass: false, isNatural: true,
            new(0xF2, 0xF6, 0xF9), new(0xE1, 0xEA, 0xF0), new(0x1F, 0x6F, 0x8B), new(0x14, 0x2A, 0x36)),
        // 02 Midnight Pine (Dark) — #0E1714 / #172420 / #5FC79A / #E3EEE8
        new(MidnightPine, "Str_ThemeMidnightPine", isDark: true, isGlass: false, isNatural: true,
            new(0x0E, 0x17, 0x14), new(0x17, 0x24, 0x20), new(0x5F, 0xC7, 0x9A), new(0xE3, 0xEE, 0xE8)),
        // 03 Monsoon Moss (Light) — #F3F6EE / #E4EBDA / #386C2E / #1C2B1A
        new(MonsoonMoss, "Str_ThemeMonsoonMoss", isDark: false, isGlass: false, isNatural: true,
            new(0xF3, 0xF6, 0xEE), new(0xE4, 0xEB, 0xDA), new(0x38, 0x6C, 0x2E), new(0x1C, 0x2B, 0x1A)),
        // 04 Volcanic Basalt (Dark) — #15171A / #1F2328 / #F0915A / #E8EAED
        new(VolcanicBasalt, "Str_ThemeVolcanicBasalt", isDark: true, isGlass: false, isNatural: true,
            new(0x15, 0x17, 0x1A), new(0x1F, 0x23, 0x28), new(0xF0, 0x91, 0x5A), new(0xE8, 0xEA, 0xED)),
        // 05 Sahara Dune (Light) — #FBF5EC / #F2E6D3 / #A34A18 / #2E2118
        new(SaharaDune, "Str_ThemeSaharaDune", isDark: false, isGlass: false, isNatural: true,
            new(0xFB, 0xF5, 0xEC), new(0xF2, 0xE6, 0xD3), new(0xA3, 0x4A, 0x18), new(0x2E, 0x21, 0x18)),
        // 06 Deep Tide (Dark) — #0B1622 / #132434 / #4FB3D9 / #E2EDF4
        new(DeepTide, "Str_ThemeDeepTide", isDark: true, isGlass: false, isNatural: true,
            new(0x0B, 0x16, 0x22), new(0x13, 0x24, 0x34), new(0x4F, 0xB3, 0xD9), new(0xE2, 0xED, 0xF4)),
        // 07 Birch Paper (Light) — #FAF8F2 / #EFEADC / #7A5D0F / #23211B
        new(BirchPaper, "Str_ThemeBirchPaper", isDark: false, isGlass: false, isNatural: true,
            new(0xFA, 0xF8, 0xF2), new(0xEF, 0xEA, 0xDC), new(0x7A, 0x5D, 0x0F), new(0x23, 0x21, 0x1B)),
        // 08 Aurora Night (Dark) — #0D1020 / #171B31 / #A78BFA / #E8E9F5
        new(AuroraNight, "Str_ThemeAuroraNight", isDark: true, isGlass: false, isNatural: true,
            new(0x0D, 0x10, 0x20), new(0x17, 0x1B, 0x31), new(0xA7, 0x8B, 0xFA), new(0xE8, 0xE9, 0xF5)),
        // 09 Lavender Meadow (Light) — #F8F6FC / #ECE7F6 / #6D4FC2 / #241E33
        new(LavenderMeadow, "Str_ThemeLavenderMeadow", isDark: false, isGlass: false, isNatural: true,
            new(0xF8, 0xF6, 0xFC), new(0xEC, 0xE7, 0xF6), new(0x6D, 0x4F, 0xC2), new(0x24, 0x1E, 0x33)),
        // 10 Fern Hollow (Dark) — #10160F / #1A2317 / #A9D15E / #E6EDDF
        new(FernHollow, "Str_ThemeFernHollow", isDark: true, isGlass: false, isNatural: true,
            new(0x10, 0x16, 0x0F), new(0x1A, 0x23, 0x17), new(0xA9, 0xD1, 0x5E), new(0xE6, 0xED, 0xDF)),
        // 11 Coral Lagoon (Light) — #FDF6F3 / #F6E6E0 / #B23A34 / #2F1D1B
        new(CoralLagoon, "Str_ThemeCoralLagoon", isDark: false, isGlass: false, isNatural: true,
            new(0xFD, 0xF6, 0xF3), new(0xF6, 0xE6, 0xE0), new(0xB2, 0x3A, 0x34), new(0x2F, 0x1D, 0x1B)),
        // 12 Alpine Dusk (Dark) — #12151C / #1C212C / #E8B15C / #E9EBF0
        new(AlpineDusk, "Str_ThemeAlpineDusk", isDark: true, isGlass: false, isNatural: true,
            new(0x12, 0x15, 0x1C), new(0x1C, 0x21, 0x2C), new(0xE8, 0xB1, 0x5C), new(0xE9, 0xEB, 0xF0))
    };

    private static readonly Dictionary<string, ThemePaletteDescriptor> Lookup =
        Catalog.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);

    private static string _currentTheme = Light;

    public static IReadOnlyList<ThemePaletteDescriptor> AllThemes => Catalog;

    public static string CurrentTheme => _currentTheme;

    public static ThemePaletteDescriptor CurrentDescriptor => GetDescriptor(_currentTheme);

    public static bool IsDark => CurrentDescriptor.IsDark;

    public static bool IsGlass => CurrentDescriptor.IsGlass;

    public static event EventHandler<string>? ThemeChanged;

    public static ThemePaletteDescriptor GetDescriptor(string? theme)
    {
        var t = theme?.Trim();
        if (!string.IsNullOrEmpty(t) && Lookup.TryGetValue(t!, out var desc))
            return desc;
        return Catalog[0];
    }

    public static string NormalizeTheme(string? theme) => GetDescriptor(theme).Id;

    public static void SetTheme(string? theme)
    {
        var normalized = NormalizeTheme(theme);
        if (string.Equals(_currentTheme, normalized, StringComparison.Ordinal))
            return;

        _currentTheme = normalized;
        ThemeChanged?.Invoke(null, normalized);
    }
}
