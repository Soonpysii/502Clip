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
        d["BgStageBrush"] = Brush(0xF7, 0xF8, 0xFC);

        d["BorderSubtleBrush"] = Brush(0xE5, 0xE5, 0xEA);
        d["BorderDividerBrush"] = Brush(0xDF, 0xDF, 0xE5);
        d["BorderStrongBrush"] = Brush(0xCF, 0xCF, 0xD6);

        d["AccentBrush"] = Brush(0x1D, 0x1D, 0x1F);
        d["SuccessBrush"] = Brush(0x30, 0xB9, 0x54);
        d["SuccessBgBrush"] = Brush(0xEF, 0xFB, 0xF2);
        d["SuccessChipBgBrush"] = Brush(0xDC, 0xFC, 0xE7);
        d["SuccessChipInkBrush"] = Brush(0x15, 0x80, 0x3D);
        d["WarningBrush"] = Brush(0xFF, 0x9F, 0x0A);
        d["BrandOrangeBrush"] = Brush(0xFF, 0x6B, 0x00);
        d["BrandOrangeSoftBrush"] = Brush(0xFF, 0xF3, 0xEB);
        d["DangerBrush"] = Brush(0xFF, 0x3B, 0x30);

        d["TextPrimaryBrush"] = Brush(0x1D, 0x1D, 0x1F);
        d["TextSecondaryBrush"] = Brush(0x6E, 0x6E, 0x73);
        d["TextMutedBrush"] = Brush(0x8E, 0x8E, 0x93);
        d["GripThumbBrush"] = Brush(0xC7, 0xC7, 0xCC);
        d["CaretBrush"] = Brush(0x1D, 0x1D, 0x1F);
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
        d["BgPrimaryBrush"] = Brush(0x16, 0x16, 0x1A);
        d["BgSecondaryBrush"] = Brush(0x20, 0x20, 0x26);
        d["BgSegmentedTrackBrush"] = Brush(0x24, 0x24, 0x2B);
        d["BgGripPillBrush"] = Brush(0x2A, 0x2A, 0x32);
        d["BgCardBrush"] = Brush(0x21, 0x21, 0x27);
        d["BgCardHoverBrush"] = Brush(0x29, 0x29, 0x31);
        d["BgElevatedBrush"] = Brush(0x28, 0x28, 0x30);
        d["BgInputBrush"] = Brush(0x1A, 0x1A, 0x20);
        d["BgMenuBrush"] = Brush(0xFA, 0x22, 0x22, 0x28);
        d["BgHoverTintBrush"] = Brush(0x24, 0xFF, 0xFF, 0xFF);
        d["BgSubtleHoverBrush"] = Brush(0x30, 0x30, 0x39);
        d["BgStageBrush"] = Brush(0x1A, 0x1A, 0x20);

        d["BorderSubtleBrush"] = Brush(0x32, 0x32, 0x3B);
        d["BorderDividerBrush"] = Brush(0x2D, 0x2D, 0x36);
        d["BorderStrongBrush"] = Brush(0x45, 0x45, 0x52);

        d["AccentBrush"] = Brush(0xF2, 0xF2, 0xF7);
        d["SuccessBrush"] = Brush(0x34, 0xD3, 0x99);
        d["SuccessBgBrush"] = Brush(0x24, 0x34, 0xD3, 0x99);
        d["SuccessChipBgBrush"] = Brush(0x2A, 0x34, 0xD3, 0x99);
        d["SuccessChipInkBrush"] = Brush(0x6E, 0xE7, 0xB7);
        d["WarningBrush"] = Brush(0xFB, 0xBF, 0x24);
        d["BrandOrangeBrush"] = Brush(0xFF, 0x7A, 0x1A);
        d["BrandOrangeSoftBrush"] = Brush(0x33, 0xFF, 0x6B, 0x00);
        d["DangerBrush"] = Brush(0xFF, 0x5C, 0x5C);

        d["TextPrimaryBrush"] = Brush(0xF2, 0xF2, 0xF7);
        d["TextSecondaryBrush"] = Brush(0xA4, 0xA4, 0xB0);
        d["TextMutedBrush"] = Brush(0x7C, 0x7C, 0x88);
        d["GripThumbBrush"] = Brush(0x52, 0x52, 0x60);
        d["CaretBrush"] = Brush(0xF2, 0xF2, 0xF7);
        d["SelectionBgBrush"] = Brush(0x48, 0x48, 0x58);
        d["DropOverlayBgBrush"] = Brush(0xEB, 0x2B, 0x1D, 0x14);

        d["ShellSurfaceBrush"] = Linear(
            (MediaColor.FromRgb(0x22, 0x22, 0x28), 0.0),
            (MediaColor.FromRgb(0x1C, 0x1C, 0x21), 0.5),
            (MediaColor.FromRgb(0x16, 0x16, 0x1B), 1.0));
        d["ShellGlassSheenBrush"] = Brush(0x00, 0xFF, 0xFF, 0xFF);
        d["ShellInnerHighlightBrush"] = Linear(
            (MediaColor.FromArgb(0x28, 0xFF, 0xFF, 0xFF), 0.0),
            (MediaColor.FromArgb(0x10, 0xFF, 0xFF, 0xFF), 0.35),
            (MediaColor.FromArgb(0x04, 0xFF, 0xFF, 0xFF), 1.0));
        d["PrimaryButtonGradientBrush"] = Linear(
            (MediaColor.FromRgb(0x3E, 0x3E, 0x48), 0.0),
            (MediaColor.FromRgb(0x2E, 0x2E, 0x37), 1.0));
        d["BrandOrangeGradientBrush"] = Linear(
            (MediaColor.FromRgb(0xFF, 0x85, 0x2B), 0.0),
            (MediaColor.FromRgb(0xF0, 0x5E, 0x00), 1.0));
        return d;
    }

    /// <summary>
    /// iOS 26 Frosted Liquid Glass (Light): dense milky-pearl frost (~89% opacity) with diagonal fluid sheen
    /// and crisp icy specular rim refraction. Never overly see-through; text stays razor sharp over any desktop.
    /// </summary>
    private static ResourceDictionary BuildGlassLightDictionary()
    {
        var d = new ResourceDictionary();
        d["BgPrimaryBrush"] = Brush(0xEE, 0xF2, 0xF8);
        d["BgSecondaryBrush"] = Brush(0xC8, 0xDC, 0xE3, 0xEE);
        d["BgSegmentedTrackBrush"] = Brush(0xA6, 0xD2, 0xDA, 0xE8);
        d["BgGripPillBrush"] = Brush(0xB4, 0xDA, 0xE1, 0xEE);
        d["BgCardBrush"] = Brush(0xD8, 0xFF, 0xFF, 0xFF);
        d["BgCardHoverBrush"] = Brush(0xEB, 0xFF, 0xFF, 0xFF);
        d["BgElevatedBrush"] = Brush(0xEA, 0xFB, 0xFC, 0xFF);
        d["BgInputBrush"] = Brush(0xD4, 0xFF, 0xFF, 0xFF);
        d["BgMenuBrush"] = Brush(0xEC, 0xF6, 0xF9, 0xFD);
        d["BgHoverTintBrush"] = Brush(0x1C, 0x26, 0x38, 0x58);
        d["BgSubtleHoverBrush"] = Brush(0xB8, 0xE4, 0xEC, 0xF8);
        d["BgStageBrush"] = Brush(0xD0, 0xF4, 0xF7, 0xFC);

        d["BorderSubtleBrush"] = Brush(0xB4, 0xC6, 0xD3, 0xE4);
        d["BorderDividerBrush"] = Brush(0xA6, 0xBF, 0xCD, 0xE0);
        d["BorderStrongBrush"] = Brush(0xDC, 0xB8, 0xC8, 0xDF);

        d["AccentBrush"] = Brush(0x14, 0x18, 0x22);
        d["SuccessBrush"] = Brush(0x2A, 0xB4, 0x56);
        d["SuccessBgBrush"] = Brush(0xDC, 0xEB, 0xFB, 0xF0);
        d["SuccessChipBgBrush"] = Brush(0xDC, 0xD6, 0xFA, 0xE2);
        d["SuccessChipInkBrush"] = Brush(0x13, 0x7A, 0x38);
        d["WarningBrush"] = Brush(0xF5, 0x9E, 0x0B);
        d["BrandOrangeBrush"] = Brush(0xFF, 0x6B, 0x00);
        d["BrandOrangeSoftBrush"] = Brush(0xD8, 0xFF, 0xF0, 0xE5);
        d["DangerBrush"] = Brush(0xEE, 0x39, 0x32);

        d["TextPrimaryBrush"] = Brush(0x14, 0x17, 0x20);
        d["TextSecondaryBrush"] = Brush(0x4E, 0x56, 0x68);
        d["TextMutedBrush"] = Brush(0x74, 0x7E, 0x92);
        d["GripThumbBrush"] = Brush(0xA8, 0xB5, 0xC9);
        d["CaretBrush"] = Brush(0x14, 0x17, 0x20);
        d["SelectionBgBrush"] = Brush(0xC2, 0xD2, 0xE8);
        d["DropOverlayBgBrush"] = Brush(0xE8, 0xFF, 0xF2, 0xE8);

        d["ShellSurfaceBrush"] = Diagonal(
            (MediaColor.FromArgb(0xE8, 0xFB, 0xFD, 0xFF), 0.0),
            (MediaColor.FromArgb(0xDF, 0xEE, 0xF4, 0xFB), 0.48),
            (MediaColor.FromArgb(0xE5, 0xE6, 0xEE, 0xF8), 1.0));
        d["ShellGlassSheenBrush"] = Diagonal(
            (MediaColor.FromArgb(0x66, 0xFF, 0xFF, 0xFF), 0.0),
            (MediaColor.FromArgb(0x1A, 0xFF, 0xFF, 0xFF), 0.34),
            (MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.62),
            (MediaColor.FromArgb(0x36, 0xD4, 0xE6, 0xFF), 1.0));
        d["ShellInnerHighlightBrush"] = Diagonal(
            (MediaColor.FromArgb(0xFA, 0xFF, 0xFF, 0xFF), 0.0),
            (MediaColor.FromArgb(0x70, 0xFF, 0xFF, 0xFF), 0.35),
            (MediaColor.FromArgb(0x28, 0xC8, 0xDE, 0xFF), 0.72),
            (MediaColor.FromArgb(0x88, 0xFF, 0xFF, 0xFF), 1.0));
        d["PrimaryButtonGradientBrush"] = Linear(
            (MediaColor.FromArgb(0xEC, 0x24, 0x2A, 0x36), 0.0),
            (MediaColor.FromArgb(0xF5, 0x16, 0x1A, 0x24), 1.0));
        d["BrandOrangeGradientBrush"] = Linear(
            (MediaColor.FromRgb(0xFF, 0x7E, 0x22), 0.0),
            (MediaColor.FromRgb(0xF2, 0x5B, 0x00), 1.0));
        return d;
    }

    /// <summary>
    /// iOS 26 Frosted Liquid Glass (Dark): dense smoked obsidian frost (~88% opacity) with cool silver-ice
    /// diagonal liquid sheen and prismatic inner specular edge. Rich matte glass feel with zero muddiness.
    /// </summary>
    private static ResourceDictionary BuildGlassDarkDictionary()
    {
        var d = new ResourceDictionary();
        d["BgPrimaryBrush"] = Brush(0x13, 0x16, 0x1F);
        d["BgSecondaryBrush"] = Brush(0xBA, 0x22, 0x28, 0x36);
        d["BgSegmentedTrackBrush"] = Brush(0xB4, 0x1A, 0x1F, 0x2B);
        d["BgGripPillBrush"] = Brush(0xB4, 0x28, 0x2F, 0x40);
        d["BgCardBrush"] = Brush(0xBC, 0x24, 0x2A, 0x38);
        d["BgCardHoverBrush"] = Brush(0xD6, 0x2F, 0x36, 0x48);
        d["BgElevatedBrush"] = Brush(0xDC, 0x28, 0x2F, 0x3E);
        d["BgInputBrush"] = Brush(0xC2, 0x19, 0x1E, 0x29);
        d["BgMenuBrush"] = Brush(0xEA, 0x1D, 0x22, 0x2E);
        d["BgHoverTintBrush"] = Brush(0x28, 0xE6, 0xEE, 0xFF);
        d["BgSubtleHoverBrush"] = Brush(0xBA, 0x34, 0x3C, 0x50);
        d["BgStageBrush"] = Brush(0xC0, 0x1C, 0x21, 0x2E);

        d["BorderSubtleBrush"] = Brush(0x46, 0xD8, 0xE4, 0xFF);
        d["BorderDividerBrush"] = Brush(0x36, 0xD0, 0xDC, 0xFF);
        d["BorderStrongBrush"] = Brush(0x66, 0xDC, 0xE8, 0xFF);

        d["AccentBrush"] = Brush(0xF4, 0xF7, 0xFF);
        d["SuccessBrush"] = Brush(0x34, 0xD3, 0x99);
        d["SuccessBgBrush"] = Brush(0x34, 0x34, 0xD3, 0x99);
        d["SuccessChipBgBrush"] = Brush(0x3E, 0x34, 0xD3, 0x99);
        d["SuccessChipInkBrush"] = Brush(0x7C, 0xF0, 0xC2);
        d["WarningBrush"] = Brush(0xFB, 0xBF, 0x24);
        d["BrandOrangeBrush"] = Brush(0xFF, 0x7A, 0x1A);
        d["BrandOrangeSoftBrush"] = Brush(0x42, 0xFF, 0x70, 0x0A);
        d["DangerBrush"] = Brush(0xFF, 0x62, 0x62);

        d["TextPrimaryBrush"] = Brush(0xF5, 0xF7, 0xFC);
        d["TextSecondaryBrush"] = Brush(0xB4, 0xBC, 0xCF);
        d["TextMutedBrush"] = Brush(0x86, 0x90, 0xA8);
        d["GripThumbBrush"] = Brush(0x60, 0x6A, 0x82);
        d["CaretBrush"] = Brush(0xF5, 0xF7, 0xFC);
        d["SelectionBgBrush"] = Brush(0x4C, 0x58, 0x74);
        d["DropOverlayBgBrush"] = Brush(0xE8, 0x2B, 0x1D, 0x14);

        d["ShellSurfaceBrush"] = Diagonal(
            (MediaColor.FromArgb(0xE2, 0x21, 0x26, 0x34), 0.0),
            (MediaColor.FromArgb(0xDC, 0x19, 0x1D, 0x28), 0.5),
            (MediaColor.FromArgb(0xE6, 0x13, 0x16, 0x20), 1.0));
        d["ShellGlassSheenBrush"] = Diagonal(
            (MediaColor.FromArgb(0x28, 0xFF, 0xFF, 0xFF), 0.0),
            (MediaColor.FromArgb(0x0C, 0xA8, 0xC6, 0xFF), 0.34),
            (MediaColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 0.64),
            (MediaColor.FromArgb(0x18, 0xB8, 0xD2, 0xFF), 1.0));
        d["ShellInnerHighlightBrush"] = Diagonal(
            (MediaColor.FromArgb(0x5E, 0xFF, 0xFF, 0xFF), 0.0),
            (MediaColor.FromArgb(0x24, 0xB0, 0xCA, 0xFF), 0.38),
            (MediaColor.FromArgb(0x0C, 0xFF, 0xFF, 0xFF), 0.72),
            (MediaColor.FromArgb(0x3A, 0xD8, 0xE6, 0xFF), 1.0));
        d["PrimaryButtonGradientBrush"] = Linear(
            (MediaColor.FromArgb(0xE6, 0x3C, 0x45, 0x5A), 0.0),
            (MediaColor.FromArgb(0xF0, 0x2B, 0x32, 0x44), 1.0));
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
