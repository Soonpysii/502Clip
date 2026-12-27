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
        var loaded = _repository.LoadSettings();
        bool needsPersist = MigrateDefaultsIfNeeded(loaded);
        if (string.IsNullOrWhiteSpace(loaded.AirDropDeviceId))
        {
            loaded.AirDropDeviceId = Guid.NewGuid().ToString("N").Substring(0, 16);
            needsPersist = true;
        }
        _current = Sanitize(loaded);
        if (needsPersist)
            _repository.SaveSettings(_current);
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
        settings.CompactPetDockLeft = SanitizeCoord(settings.CompactPetDockLeft);
        settings.CompactPetDockTop = SanitizeCoord(settings.CompactPetDockTop);
        if (settings.CompactPetDockEdge is not (null or DockEdge.Left or DockEdge.Right or DockEdge.Top))
            settings.CompactPetDockEdge = null;
        settings.Language = AppLocalization.NormalizeLanguage(settings.Language);
        settings.WindowOpacity = Net48Compat.Clamp(double.IsNaN(settings.WindowOpacity) ? 0.80 : settings.WindowOpacity, 0.05, 1.0);
        settings.EdgeStripThickness = Net48Compat.Clamp(settings.EdgeStripThickness, 10, 28);
        settings.ScreenshotCacheMaxMb = Net48Compat.Clamp(settings.ScreenshotCacheMaxMb, 10, 2048);
        settings.AirDropDeviceId = string.IsNullOrWhiteSpace(settings.AirDropDeviceId)
            ? Guid.NewGuid().ToString("N").Substring(0, 16)
            : settings.AirDropDeviceId!.Trim();
        settings.AirDropDeviceName = string.IsNullOrWhiteSpace(settings.AirDropDeviceName)
            ? null
            : settings.AirDropDeviceName!.Trim();
        settings.AirDropSaveDirectory = string.IsNullOrWhiteSpace(settings.AirDropSaveDirectory)
            ? null
            : settings.AirDropSaveDirectory!.Trim();
        if (settings.AirDropMaxStreams is not (0 or 4 or 8))
            settings.AirDropMaxStreams = 0;
        settings.AirDropTrustedDeviceIds = (settings.AirDropTrustedDeviceIds ?? new List<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!Enum.IsDefined(typeof(RemoteQualityPreset), settings.RemoteDesktopQualityPreset))
            settings.RemoteDesktopQualityPreset = RemoteQualityPreset.SmartHybrid;
        if (settings.RemoteDesktopBitrateMbps != 0)
            settings.RemoteDesktopBitrateMbps = Net48Compat.Clamp(settings.RemoteDesktopBitrateMbps, 10, 120);
        var cleanedRemoteAuth = new List<RemoteAuthorizedDevice>();
        var seenRemoteIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (settings.RemoteDesktopAuthorizedDevices is not null)
        {
            foreach (var dev in settings.RemoteDesktopAuthorizedDevices)
            {
                if (dev is null || string.IsNullOrWhiteSpace(dev.DeviceId)) continue;
                string id = dev.DeviceId.Trim();
                if (!seenRemoteIds.Add(id)) continue;
                var perm = dev.Permission is RemoteAccessPermission.Control or RemoteAccessPermission.ViewOnly
                    ? dev.Permission
                    : RemoteAccessPermission.ViewOnly;
                cleanedRemoteAuth.Add(new RemoteAuthorizedDevice
                {
                    DeviceId = id,
                    DeviceName = string.IsNullOrWhiteSpace(dev.DeviceName) ? id : dev.DeviceName.Trim(),
                    Permission = perm,
                    AuthorizedAtUtcTicks = dev.AuthorizedAtUtcTicks > 0 ? dev.AuthorizedAtUtcTicks : DateTime.UtcNow.Ticks
                });
            }
        }
        settings.RemoteDesktopAuthorizedDevices = cleanedRemoteAuth;
        settings.IgnoredProcesses = (settings.IgnoredProcesses ?? new List<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var cleanedPlacements = new Dictionary<string, AppStripPlacement>(StringComparer.OrdinalIgnoreCase);
        if (settings.FullscreenStripPlacements is not null)
        {
            foreach (var kv in settings.FullscreenStripPlacements)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null) continue;
                var sepIdx = kv.Key.IndexOf('|');
                var appKey = sepIdx > 0 ? kv.Key.Substring(0, sepIdx) : kv.Key;
                if (settings.IsFullscreenPlacementExcluded(appKey)) continue;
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

        var cleanedModes = new Dictionary<string, WindowDisplayMode>(StringComparer.OrdinalIgnoreCase);
        if (settings.FullscreenPreferredStripModes is not null)
        {
            foreach (var kv in settings.FullscreenPreferredStripModes)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                if (settings.IsFullscreenPlacementExcluded(kv.Key)) continue;
                if (kv.Value is not (WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical)) continue;
                cleanedModes[kv.Key.Trim().ToLowerInvariant()] = kv.Value;
            }
        }
        settings.FullscreenPreferredStripModes = cleanedModes;
        return settings;
    }

    private static bool MigrateDefaultsIfNeeded(AppSettings settings)
    {
        bool migrated = false;

        if (!settings.ExplorerDefaultIgnoreMigrated)
        {
            settings.IgnoredProcesses ??= new List<string>();
            if (!settings.IgnoredProcesses.Any(p => string.Equals(p.Trim(), "explorer.exe", StringComparison.OrdinalIgnoreCase)))
                settings.IgnoredProcesses.Insert(0, "explorer.exe");

            settings.ExplorerDefaultIgnoreMigrated = true;
            migrated = true;
        }

        if (!settings.RemoteClipboardSyncDefaultMigrated)
        {
            settings.RemoteDesktopClipboardSync = true;
            settings.RemoteClipboardSyncDefaultMigrated = true;
            migrated = true;
        }

        return migrated;
    }
}
