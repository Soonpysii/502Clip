using System.Windows;
using AgyClip.Services;

namespace AgyClip.Infrastructure;

/// <summary>
/// Synchronizes AppLocalization (Single Source of Truth) into WPF Application.Current.Resources
/// so every XAML {DynamicResource Str_*} switches immediately without restarting the app.
/// </summary>
public static class LocalizationBridge
{
    private static ResourceDictionary? _activeDict;

    public static void Initialize(string? language)
    {
        AppLocalization.LanguageChanged -= OnLanguageChanged;
        AppLocalization.LanguageChanged += OnLanguageChanged;
        AppLocalization.SetLanguage(language);
        ApplyToApplicationResources(AppLocalization.CurrentLanguage);
    }

    private static void OnLanguageChanged(object? sender, string lang)
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;

        if (app.Dispatcher.CheckAccess())
            ApplyToApplicationResources(lang);
        else
            app.Dispatcher.Invoke(() => ApplyToApplicationResources(lang));
    }

    private static void ApplyToApplicationResources(string lang)
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;

        var newDict = new ResourceDictionary();
        foreach (var (key, value) in AppLocalization.GetStringsFor(lang))
            newDict[key] = value;

        var merged = app.Resources.MergedDictionaries;
        if (_activeDict is not null)
        {
            int idx = merged.IndexOf(_activeDict);
            if (idx >= 0)
            {
                merged[idx] = newDict;
                _activeDict = newDict;
                return;
            }
        }

        merged.Add(newDict);
        _activeDict = newDict;
    }
}
