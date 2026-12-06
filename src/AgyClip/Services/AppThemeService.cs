namespace AgyClip.Services;

/// <summary>
/// Single Source of Truth for 502Clip Light/Dark theme state.
/// Mirrors AppLocalization so any layer can query IsDark without depending on WPF Views.
/// </summary>
public static class AppThemeService
{
    public const string Light = "light";
    public const string Dark = "dark";

    private static string _currentTheme = Light;

    public static string CurrentTheme => _currentTheme;
    public static bool IsDark => string.Equals(_currentTheme, Dark, StringComparison.OrdinalIgnoreCase);

    public static event EventHandler<string>? ThemeChanged;

    public static string NormalizeTheme(string? theme) =>
        string.Equals(theme?.Trim(), Dark, StringComparison.OrdinalIgnoreCase) ? Dark : Light;

    public static void SetTheme(string? theme)
    {
        var normalized = NormalizeTheme(theme);
        if (string.Equals(_currentTheme, normalized, StringComparison.Ordinal))
            return;

        _currentTheme = normalized;
        ThemeChanged?.Invoke(null, normalized);
    }
}
