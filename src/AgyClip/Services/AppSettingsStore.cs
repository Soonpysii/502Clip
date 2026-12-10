using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// Single Source of Truth for application settings. All mutations flow through Update(),
/// guaranteeing floating-point sanitization, atomic persistence, and change broadcasting.
/// </summary>
public sealed class AppSettingsStore : IAppSettingsStore
{
    private readonly IClipRepository _repository;
    private readonly object _sync = new();
    private AppSettings _current;

    public AppSettings Current
    {
        get
        {
            lock (_sync)
            {
                return _current;
            }
        }
    }

    public event EventHandler<AppSettings>? SettingsChanged;

    public AppSettingsStore(IClipRepository repository)
    {
        _repository = repository;
        _current = Sanitize(_repository.LoadSettings());
    }

    public void Update(Action<AppSettings> mutator)
    {
        if (mutator is null)
            throw new ArgumentNullException(nameof(mutator));

        AppSettings snapshot;
        lock (_sync)
        {
            mutator(_current);
            Sanitize(_current);
            _repository.SaveSettings(_current);
            snapshot = _current;
        }

        SettingsChanged?.Invoke(this, snapshot);
    }

    public void Reload()
    {
        AppSettings snapshot;
        lock (_sync)
        {
            _current = Sanitize(_repository.LoadSettings());
            snapshot = _current;
        }

        SettingsChanged?.Invoke(this, snapshot);
    }

    public static double? SanitizeCoord(double? value) =>
        value.HasValue && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value)
            ? value
            : null;

    private static AppSettings Sanitize(AppSettings settings)
    {
        settings.LastLeft = SanitizeCoord(settings.LastLeft);
        settings.LastTop = SanitizeCoord(settings.LastTop);
        settings.CompactHorizontalLeft = SanitizeCoord(settings.CompactHorizontalLeft);
        settings.CompactHorizontalTop = SanitizeCoord(settings.CompactHorizontalTop);
        settings.CompactVerticalLeft = SanitizeCoord(settings.CompactVerticalLeft);
        settings.CompactVerticalTop = SanitizeCoord(settings.CompactVerticalTop);
        settings.Language = AppLocalization.NormalizeLanguage(settings.Language);
        settings.WindowOpacity = Net48Compat.Clamp(double.IsNaN(settings.WindowOpacity) ? 0.80 : settings.WindowOpacity, 0.25, 1.0);
        settings.EdgeStripThickness = Net48Compat.Clamp(settings.EdgeStripThickness, 10, 28);
        settings.ScreenshotCacheMaxMb = Net48Compat.Clamp(settings.ScreenshotCacheMaxMb, 10, 2048);

        var cleanedPlacements = new Dictionary<string, AppStripPlacement>(StringComparer.OrdinalIgnoreCase);
        if (settings.FullscreenStripPlacements is not null)
        {
            foreach (var kv in settings.FullscreenStripPlacements)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null) continue;
                var left = SanitizeCoord(kv.Value.Left);
                var top = SanitizeCoord(kv.Value.Top);
                if (!left.HasValue || !top.HasValue) continue;
                var length = SanitizeCoord(kv.Value.Length);
                if (length.HasValue && length.Value <= 0) length = null;
                cleanedPlacements[kv.Key.Trim().ToLowerInvariant()] = new AppStripPlacement
                {
                    Left = left.Value,
                    Top = top.Value,
                    Length = length
                };
            }
        }
        settings.FullscreenStripPlacements = cleanedPlacements;
        return settings;
    }
}
