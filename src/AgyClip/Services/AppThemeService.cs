namespace AgyClip.Services;

/// <summary>
/// Single Source of Truth for 502Clip visual theme state:
/// Light, Dark, iOS Frosted Liquid Glass (Light), and iOS Frosted Liquid Glass (Dark).
/// Mirrors AppLocalization so any layer can query IsDark / IsGlass without depending on WPF Views.
/// </summary>
public static class AppThemeService
{
    public const string Light = "light";
    public const string Dark = "dark";
    public const string GlassLight = "glass-light";
    public const string GlassDark = "glass-dark";

    private static string _currentTheme = Light;

    public static string CurrentTheme => _currentTheme;

    public static bool IsDark =>
        string.Equals(_currentTheme, Dark, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(_currentTheme, GlassDark, StringComparison.OrdinalIgnoreCase);

    public static bool IsGlass =>
        string.Equals(_currentTheme, GlassLight, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(_currentTheme, GlassDark, StringComparison.OrdinalIgnoreCase);

    public static event EventHandler<string>? ThemeChanged;

    public static string NormalizeTheme(string? theme)
    {
        var t = theme?.Trim();
        if (string.Equals(t, Dark, StringComparison.OrdinalIgnoreCase)) return Dark;
        if (string.Equals(t, GlassLight, StringComparison.OrdinalIgnoreCase)) return GlassLight;
        if (string.Equals(t, GlassDark, StringComparison.OrdinalIgnoreCase)) return GlassDark;
        return Light;
    }

    public static void SetTheme(string? theme)
    {
        var normalized = NormalizeTheme(theme);
        if (string.Equals(_currentTheme, normalized, StringComparison.Ordinal))
            return;

        _currentTheme = normalized;
        ThemeChanged?.Invoke(null, normalized);
    }
}
