using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using AgyClip.Native;
using AgyClip.Services;
using MediaColor = System.Windows.Media.Color;

namespace AgyClip.Infrastructure;

/// <summary>
/// Synchronizes AppThemeService ("light" / "dark" / "glass-light" / "glass-dark") into WPF Application.Current.Resources
/// so every {DynamicResource *Brush} switches cleanly in real time, and updates native Win32 title bars.
/// Zero shaders / zero DropShadowEffect: Liquid Glass themes use dense frosted optical gradients + specular rims.
/// </summary>
public static class ThemeBridge
{
    private static ResourceDictionary? _activeDict;

    public static void Initialize(string? theme)
    {
        AppThemeService.ThemeChanged -= OnThemeChanged;
        AppThemeService.ThemeChanged += OnThemeChanged;
        AppThemeService.SetTheme(theme);
        ApplyToApplicationResources(AppThemeService.CurrentTheme);
    }

    public static void ApplyTitleBar(Window window)
    {
        if (window is null) return;
        void Apply()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
                Win32WindowStyles.ApplyImmersiveDarkTitleBar(hwnd, AppThemeService.IsDark);
        }

        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            Apply();
        else
            window.SourceInitialized += (_, _) => Apply();
    }

    private static void OnThemeChanged(object? sender, string theme)
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;

        if (app.Dispatcher.CheckAccess())
            ApplyToApplicationResources(theme);
        else
            app.Dispatcher.Invoke(() => ApplyToApplicationResources(theme));
    }

    private static void ApplyToApplicationResources(string theme)
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;

        var normalized = AppThemeService.NormalizeTheme(theme);
        bool dark = AppThemeService.IsDark;
        var newDict = normalized switch
        {
            AppThemeService.Dark => BuildDarkDictionary(),
            AppThemeService.GlassLight => BuildGlassLightDictionary(),
            AppThemeService.GlassDark => BuildGlassDarkDictionary(),
            _ => BuildLightDictionary()
        };

        var merged = app.Resources.MergedDictionaries;
        if (_activeDict is not null)
        {
            int idx = merged.IndexOf(_activeDict);
            if (idx >= 0)
            {
                merged[idx] = newDict;
                _activeDict = newDict;
                SyncAllWindowTitleBars(app, dark);
                return;
            }
        }

        merged.Add(newDict);
        _activeDict = newDict;
        SyncAllWindowTitleBars(app, dark);
    }

    private static void SyncAllWindowTitleBars(System.Windows.Application app, bool dark)
    {
        foreach (Window win in app.Windows)
        {
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd != IntPtr.Zero)
                Win32WindowStyles.ApplyImmersiveDarkTitleBar(hwnd, dark);
        }
    }

    private static ResourceDictionary BuildLightDictionary()
    {
        var d = new ResourceDictionary();
        d["BgPrimaryBrush"] = Brush(0xF5, 0xF5, 0xF7);
        d["BgSecondaryBrush"] = Brush(0xEC, 0xEC, 0xEF);
        d["BgSegmentedTrackBrush"] = Brush(0xE8, 0xE8, 0xED);
        d["BgGripPillBrush"] = Brush(0xE8, 0xE8, 0xED);
        d["BgCardBrush"] = Brush(0xFF, 0xFF, 0xFF);
        d["BgCardHoverBrush"] = Brush(0xFC, 0xFC, 0xFE);
        d["BgElevatedBrush"] = Brush(0xFF, 0xFF, 0xFF);
        d["BgInputBrush"] = Brush(0xFF, 0xFF, 0xFF);
        d["BgMenuBrush"] = Brush(0xFC, 0xFF, 0xFF, 0xFF);
        d["BgHoverTintBrush"] = Brush(0x18, 0x00, 0x00, 0x00);
        d["BgSubtleHoverBrush"] = Brush(0xEF, 0xEF, 0xF4);
        d["BgStageBrush"] = Brush(0xF5, 0xF5, 0xF7);

        d["BorderSubtleBrush"] = Brush(0xE5, 0xE5, 0xEA);
        d["BorderDividerBrush"] = Brush(0xDF, 0xDF, 0xE5);
        d["BorderStrongBrush"] = Brush(0xCF, 0xCF, 0xD6);

        d["AccentBrush"] = Brush(0x1C, 0x1C, 0x1E);
        d["SuccessBrush"] = Brush(0x34, 0xC7, 0x59);
        d["SuccessBgBrush"] = Brush(0xEF, 0xFB, 0xF2);
        d["SuccessChipBgBrush"] = Brush(0xDC, 0xFC, 0xE7);
        d["SuccessChipInkBrush"] = Brush(0x15, 0x80, 0x3D);
        d["WarningBrush"] = Brush(0xFF, 0x95, 0x00);
        d["BrandOrangeBrush"] = Brush(0xFF, 0x6B, 0x00);
        d["BrandOrangeSoftBrush"] = Brush(0xFF, 0xF3, 0xEB);
        d["DangerBrush"] = Brush(0xFF, 0x3B, 0x30);

        d["TextPrimaryBrush"] = Brush(0x1C, 0x1C, 0x1E);
        d["TextSecondaryBrush"] = Brush(0x63, 0x63, 0x66);
        d["TextMutedBrush"] = Brush(0x8E, 0x8E, 0x93);
        d["GripThumbBrush"] = Brush(0xC7, 0xC7, 0xCC);
        d["CaretBrush"] = Brush(0x1C, 0x1C, 0x1E);
        d["SelectionBgBrush"] = Brush(0xD1, 0xD1, 0xD6);
        d["DropOverlayBgBrush"] = Brush(0xF0, 0xFF, 0xF3, 0xEB);

        d["ShellSurfaceBrush"] = Linear(
            (MediaColor.FromRgb(0xFD, 0xFD, 0xFE), 0.0),
            (MediaColor.FromRgb(0xF6, 0xF6, 0xF8), 0.5),
            (MediaColor.FromRgb(0xEF, 0xEF, 0xF3), 1.0));
        d["ShellGlassSheenBrush"] = Brush(0x00, 0xFF, 0xFF, 0xFF);
        d["ShellInnerHighlightBrush"] = Linear(
            (MediaColor.FromArgb(0xF2, 0xFF, 0xFF, 0xFF), 0.0),
            (MediaColor.FromArgb(0x55, 0xFF, 0xFF, 0xFF), 0.35),
            (MediaColor.FromArgb(0x18, 0xFF, 0xFF, 0xFF), 1.0));
        d["PrimaryButtonGradientBrush"] = Linear(
            (MediaColor.FromRgb(0x2C, 0x2C, 0x30), 0.0),
            (MediaColor.FromRgb(0x1A, 0x1A, 0x1D), 1.0));
        d["BrandOrangeGradientBrush"] = Linear(
            (MediaColor.FromRgb(0xFF, 0x7B, 0x1F), 0.0),
            (MediaColor.FromRgb(0xF4, 0x5D, 0x00), 1.0));
        return d;
    }

    private static ResourceDictionary BuildDarkDictionary()
    {
        var d = new ResourceDictionary();
        d["BgPrimaryBrush"] = Brush(0x19, 0x1B, 0x1A);
        d["BgSecondaryBrush"] = Brush(0x20, 0x22, 0x21);
        d["BgSegmentedTrackBrush"] = Brush(0x14, 0x16, 0x15);
        d["BgGripPillBrush"] = Brush(0x27, 0x29, 0x28);
        d["BgCardBrush"] = Brush(0x21, 0x23, 0x22);
        d["BgCardHoverBrush"] = Brush(0x29, 0x2B, 0x2A);
        d["BgElevatedBrush"] = Brush(0x2A, 0x2C, 0x2B);
        d["BgInputBrush"] = Brush(0x15, 0x17, 0x16);
        d["BgMenuBrush"] = Brush(0xFA, 0x22, 0x24, 0x23);
        d["BgHoverTintBrush"] = Brush(0x1E, 0xFF, 0xFF, 0xFF);
        d["BgSubtleHoverBrush"] = Brush(0x30, 0x32, 0x31);
        d["BgStageBrush"] = Brush(0x1D, 0x1F, 0x1E);

        d["BorderSubtleBrush"] = Brush(0x2E, 0x30, 0x2F);
        d["BorderDividerBrush"] = Brush(0x29, 0x2B, 0x2A);
        d["BorderStrongBrush"] = Brush(0x3B, 0x3D, 0x3C);

        d["AccentBrush"] = Brush(0xF5, 0xF5, 0xF7);
        d["SuccessBrush"] = Brush(0x30, 0xD1, 0x58);
        d["SuccessBgBrush"] = Brush(0x24, 0x30, 0xD1, 0x58);
        d["SuccessChipBgBrush"] = Brush(0x2E, 0x30, 0xD1, 0x58);
        d["SuccessChipInkBrush"] = Brush(0x63, 0xE6, 0x86);
        d["WarningBrush"] = Brush(0xFF, 0x9F, 0x0A);
        d["BrandOrangeBrush"] = Brush(0xFF, 0x7A, 0x1A);
        d["BrandOrangeSoftBrush"] = Brush(0x33, 0xFF, 0x6B, 0x00);
        d["DangerBrush"] = Brush(0xFF, 0x45, 0x3A);

        d["TextPrimaryBrush"] = Brush(0xF5, 0xF5, 0xF7);
        d["TextSecondaryBrush"] = Brush(0xA1, 0xA1, 0xA6);
        d["TextMutedBrush"] = Brush(0x78, 0x78, 0x7D);
        d["GripThumbBrush"] = Brush(0x54, 0x56, 0x55);
        d["CaretBrush"] = Brush(0xF5, 0xF5, 0xF7);
        d["SelectionBgBrush"] = Brush(0x3E, 0x40, 0x3F);
        d["DropOverlayBgBrush"] = Brush(0xEB, 0x26, 0x1C, 0x15);

        d["ShellSurfaceBrush"] = Linear(
            (MediaColor.FromRgb(0x22, 0x24, 0x23), 0.0),
            (MediaColor.FromRgb(0x1C, 0x1E, 0x1D), 0.5),
            (MediaColor.FromRgb(0x18, 0x1A, 0x19), 1.0));
        d["ShellGlassSheenBrush"] = Brush(0x00, 0xFF, 0xFF, 0xFF);
        d["ShellInnerHighlightBrush"] = Linear(
            (MediaColor.FromArgb(0x22, 0xFF, 0xFF, 0xFF), 0.0),
            (MediaColor.FromArgb(0x0C, 0xFF, 0xFF, 0xFF), 0.35),
            (MediaColor.FromArgb(0x04, 0xFF, 0xFF, 0xFF), 1.0));
        d["PrimaryButtonGradientBrush"] = Linear(
            (MediaColor.FromRgb(0x38, 0x3A, 0x39), 0.0),
            (MediaColor.FromRgb(0x2B, 0x2D, 0x2C), 1.0));
        d["BrandOrangeGradientBrush"] = Linear(
            (MediaColor.FromRgb(0xFF, 0x85, 0x2B), 0.0),
            (MediaColor.FromRgb(0xF0, 0x5E, 0x00), 1.0));
        return d;
    }

    /// <summary>
    /// iOS Frosted Liquid Glass (Light): systemThickMaterialLight neutral pearl-white frost with zero blue-slate cast
    /// and crisp pure-white specular rim refraction.
    /// </summary>
    private static ResourceDictionary BuildGlassLightDictionary()
    {
        var d = new ResourceDictionary();
        d["BgPrimaryBrush"] = Brush(0xF2, 0xF2, 0xF7);
        d["BgSecondaryBrush"] = Brush(0xD4, 0xE5, 0xE5, 0xEA);
        d["BgSegmentedTrackBrush"] = Brush(0xC2, 0xE2, 0xE2, 0xE7);
        d["BgGripPillBrush"] = Brush(0xCC, 0xE5, 0xE5, 0xEA);
        d["BgCardBrush"] = Brush(0xE8, 0xFF, 0xFF, 0xFF);
        d["BgCardHoverBrush"] = Brush(0xF6, 0xFF, 0xFF, 0xFF);
        d["BgElevatedBrush"] = Brush(0xF2, 0xFF, 0xFF, 0xFF);
        d["BgInputBrush"] = Brush(0xE6, 0xFF, 0xFF, 0xFF);
        d["BgMenuBrush"] = Brush(0xF4, 0xFA, 0xFA, 0xFC);
        d["BgHoverTintBrush"] = Brush(0x12, 0x00, 0x00, 0x00);
        d["BgSubtleHoverBrush"] = Brush(0xCC, 0xEA, 0xEA, 0xEF);
        d["BgStageBrush"] = Brush(0xE0, 0xF2, 0xF2, 0xF7);

        d["BorderSubtleBrush"] = Brush(0x22, 0x00, 0x00, 0x00);
        d["BorderDividerBrush"] = Brush(0x18, 0x00, 0x00, 0x00);
        d["BorderStrongBrush"] = Brush(0x34, 0x00, 0x00, 0x00);

        d["AccentBrush"] = Brush(0x1C, 0x1C, 0x1E);
        d["SuccessBrush"] = Brush(0x34, 0xC7, 0x59);
        d["SuccessBgBrush"] = Brush(0xE0, 0xED, 0xFA, 0xF0);
        d["SuccessChipBgBrush"] = Brush(0xE2, 0xD9, 0xF9, 0xE3);
        d["SuccessChipInkBrush"] = Brush(0x15, 0x7A, 0x39);
        d["WarningBrush"] = Brush(0xFF, 0x95, 0x00);
        d["BrandOrangeBrush"] = Brush(0xFF, 0x6B, 0x00);
        d["BrandOrangeSoftBrush"] = Brush(0xE0, 0xFF, 0xF2, 0xE8);
        d["DangerBrush"] = Brush(0xFF, 0x3B, 0x30);

        d["TextPrimaryBrush"] = Brush(0x1C, 0x1C, 0x1E);
        d["TextSecondaryBrush"] = Brush(0x63, 0x63, 0x66);
        d["TextMutedBrush"] = Brush(0x8E, 0x8E, 0x93);
        d["GripThumbBrush"] = Brush(0xC7, 0xC7, 0xCC);
        d["CaretBrush"] = Brush(0x1C, 0x1C, 0x1E);
        d["SelectionBgBrush"] = Brush(0xD1, 0xD1, 0xD6);
        d["DropOverlayBgBrush"] = Brush(0xEA, 0xFF, 0xF3, 0xEB);

        d["ShellSurfaceBrush"] = Diagonal(
            (MediaColor.FromArgb(0xED, 0xFF, 0xFF, 0xFF), 0.0),
            (MediaColor.FromArgb(0xE2, 0xF7, 0xF7, 0xF9), 0.48),
            (MediaColor.FromArgb(0xE8, 0xF0, 0xF0, 0xF4), 1.0));
        d["ShellGlassSheenBrush"] = Diagonal(
            (MediaColor.FromArgb(0x64, 0xFF, 0xFF, 0xFF), 0.0),
            (MediaColor.FromArgb(0x1C, 0xFF, 0xFF, 0xFF), 0.34),
            (MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.64),
            (MediaColor.FromArgb(0x28, 0xFF, 0xFF, 0xFF), 1.0));
        d["ShellInnerHighlightBrush"] = Diagonal(
            (MediaColor.FromArgb(0xFC, 0xFF, 0xFF, 0xFF), 0.0),
            (MediaColor.FromArgb(0x7A, 0xFF, 0xFF, 0xFF), 0.36),
            (MediaColor.FromArgb(0x24, 0xFF, 0xFF, 0xFF), 0.70),
            (MediaColor.FromArgb(0x88, 0xFF, 0xFF, 0xFF), 1.0));
        d["PrimaryButtonGradientBrush"] = Linear(
            (MediaColor.FromArgb(0xEE, 0x2C, 0x2C, 0x2E), 0.0),
            (MediaColor.FromArgb(0xF5, 0x1C, 0x1C, 0x1E), 1.0));
        d["BrandOrangeGradientBrush"] = Linear(
            (MediaColor.FromRgb(0xFF, 0x7E, 0x22), 0.0),
            (MediaColor.FromRgb(0xF2, 0x5B, 0x00), 1.0));
        return d;
    }

    /// <summary>
    /// iOS Frosted Liquid Glass (Dark): systemThickMaterialDark pure smoked graphite (#191B1A base) with zero
    /// navy/indigo cast and neutral pure-white inner specular rim.
    /// </summary>
    private static ResourceDictionary BuildGlassDarkDictionary()
    {
        var d = new ResourceDictionary();
        d["BgPrimaryBrush"] = Brush(0x19, 0x1B, 0x1A);
        d["BgSecondaryBrush"] = Brush(0xC4, 0x25, 0x27, 0x26);
        d["BgSegmentedTrackBrush"] = Brush(0xBA, 0x14, 0x16, 0x15);
        d["BgGripPillBrush"] = Brush(0xC6, 0x2B, 0x2D, 0x2C);
        d["BgCardBrush"] = Brush(0xC4, 0x24, 0x26, 0x25);
        d["BgCardHoverBrush"] = Brush(0xDC, 0x2E, 0x30, 0x2F);
        d["BgElevatedBrush"] = Brush(0xE2, 0x2F, 0x31, 0x30);
        d["BgInputBrush"] = Brush(0xCC, 0x16, 0x18, 0x17);
        d["BgMenuBrush"] = Brush(0xF0, 0x22, 0x24, 0x23);
        d["BgHoverTintBrush"] = Brush(0x1E, 0xFF, 0xFF, 0xFF);
        d["BgSubtleHoverBrush"] = Brush(0xC8, 0x35, 0x37, 0x36);
        d["BgStageBrush"] = Brush(0xC8, 0x1C, 0x1E, 0x1D);

        d["BorderSubtleBrush"] = Brush(0x24, 0xFF, 0xFF, 0xFF);
        d["BorderDividerBrush"] = Brush(0x1A, 0xFF, 0xFF, 0xFF);
        d["BorderStrongBrush"] = Brush(0x38, 0xFF, 0xFF, 0xFF);

        d["AccentBrush"] = Brush(0xF5, 0xF5, 0xF7);
        d["SuccessBrush"] = Brush(0x30, 0xD1, 0x58);
        d["SuccessBgBrush"] = Brush(0x30, 0x30, 0xD1, 0x58);
        d["SuccessChipBgBrush"] = Brush(0x38, 0x30, 0xD1, 0x58);
        d["SuccessChipInkBrush"] = Brush(0x6B, 0xE8, 0x8D);
        d["WarningBrush"] = Brush(0xFF, 0x9F, 0x0A);
        d["BrandOrangeBrush"] = Brush(0xFF, 0x7A, 0x1A);
        d["BrandOrangeSoftBrush"] = Brush(0x3C, 0xFF, 0x6B, 0x00);
        d["DangerBrush"] = Brush(0xFF, 0x45, 0x3A);

        d["TextPrimaryBrush"] = Brush(0xF5, 0xF5, 0xF7);
        d["TextSecondaryBrush"] = Brush(0xAE, 0xAE, 0xB2);
        d["TextMutedBrush"] = Brush(0x8E, 0x8E, 0x93);
        d["GripThumbBrush"] = Brush(0x63, 0x63, 0x66);
        d["CaretBrush"] = Brush(0xF5, 0xF5, 0xF7);
        d["SelectionBgBrush"] = Brush(0x48, 0x48, 0x4A);
        d["DropOverlayBgBrush"] = Brush(0xE8, 0x26, 0x1C, 0x15);

        d["ShellSurfaceBrush"] = Diagonal(
            (MediaColor.FromArgb(0xE2, 0x26, 0x28, 0x27), 0.0),
            (MediaColor.FromArgb(0xD8, 0x1D, 0x1F, 0x1E), 0.48),
            (MediaColor.FromArgb(0xE4, 0x17, 0x19, 0x18), 1.0));
        d["ShellGlassSheenBrush"] = Diagonal(
            (MediaColor.FromArgb(0x24, 0xFF, 0xFF, 0xFF), 0.0),
            (MediaColor.FromArgb(0x0A, 0xFF, 0xFF, 0xFF), 0.32),
            (MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.62),
            (MediaColor.FromArgb(0x14, 0xFF, 0xFF, 0xFF), 1.0));
        d["ShellInnerHighlightBrush"] = Diagonal(
            (MediaColor.FromArgb(0x4E, 0xFF, 0xFF, 0xFF), 0.0),
            (MediaColor.FromArgb(0x1C, 0xFF, 0xFF, 0xFF), 0.36),
            (MediaColor.FromArgb(0x08, 0xFF, 0xFF, 0xFF), 0.70),
            (MediaColor.FromArgb(0x2E, 0xFF, 0xFF, 0xFF), 1.0));
        d["PrimaryButtonGradientBrush"] = Linear(
            (MediaColor.FromArgb(0xEB, 0x3A, 0x3C, 0x3B), 0.0),
            (MediaColor.FromArgb(0xF2, 0x2B, 0x2D, 0x2C), 1.0));
        d["BrandOrangeGradientBrush"] = Linear(
            (MediaColor.FromRgb(0xFF, 0x86, 0x2D), 0.0),
            (MediaColor.FromRgb(0xF0, 0x5E, 0x00), 1.0));
        return d;
    }

    private static SolidColorBrush Brush(byte r, byte g, byte b) => Brush(255, r, g, b);

    private static SolidColorBrush Brush(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(MediaColor.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    private static LinearGradientBrush Linear(params (MediaColor Color, double Offset)[] stops)
    {
        var lg = new LinearGradientBrush { StartPoint = new System.Windows.Point(0, 0), EndPoint = new System.Windows.Point(0, 1) };
        foreach (var (c, o) in stops)
            lg.GradientStops.Add(new GradientStop(c, o));
        lg.Freeze();
        return lg;
    }

    private static LinearGradientBrush Diagonal(params (MediaColor Color, double Offset)[] stops)
    {
        var lg = new LinearGradientBrush { StartPoint = new System.Windows.Point(0, 0), EndPoint = new System.Windows.Point(1, 1) };
        foreach (var (c, o) in stops)
            lg.GradientStops.Add(new GradientStop(c, o));
        lg.Freeze();
        return lg;
    }
}
