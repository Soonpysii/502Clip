using System.IO;
using System.Text;
using System.Text.Json;
using AgyClip.Models;

namespace AgyClip.Services;

/// <summary>
/// Manages independent per-pet custom nicknames, weighted growth XP (feature use > feed > pet),
/// fast-early/slow-late level progression (Lv.1-99), gentle lazy decay (>24h grace, -0.5 XP/h),
/// and the Lv.5 App Icon unlock milestone. Persists atomically to pets/pet_profiles.json.
/// </summary>
public sealed class GripPetGrowthService : IGripPetGrowthService
{
    public const string ProfilesFileName = "pet_profiles.json";
    private const int MaxCustomNameLength = 24;
    private const long SaveThrottleMs = 2_500;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private sealed class ProfilesDocument
    {
        public int SchemaVersion { get; set; } = 1;
        public Dictionary<string, GripPetGrowthProfile> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly object _sync = new();
    private readonly string _profilesPath;
    private readonly Dictionary<string, GripPetGrowthProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _lastFeatureXpByPet = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;
    private long _lastSaveUtcMs;

    public event EventHandler<GripPetLevelUpEventArgs>? PetLevelUp;
    public event EventHandler? ProfileChanged;

    public string ProfilesFilePath => _profilesPath;

    public GripPetGrowthService(string petsDirectory)
    {
        var dir = Path.GetFullPath(petsDirectory);
        _profilesPath = Path.Combine(dir, ProfilesFileName);
        LoadFromDisk();
    }

    /// <summary>
    /// 10-year companionship curve (calibrated for ~3 hours/day active use ≈ 850 XP/day -> ~3.19M XP to Lv.99).
    /// Fast early (Lv.1->2 = 20 XP, Lv.5 App Icon unlock at 276 cumulative XP), smoothly slowing over 10 years:
    /// Year 1 ≈ Lv.50 (~290k XP), Year 3 ≈ Lv.70 (~935k XP), Year 10 ≈ Lv.99 (~3.19M XP).
    /// </summary>
    public static double XpRequiredForLevelUp(int level)
    {
        int lv = Math.Max(GripPetGrowthConstants.MinLevel, level);
        double n = lv - 1;
        return Math.Round(20.0 + (25.0 * n) + (3.0 * n * n) + (0.095 * n * n * n));
    }

    public static double TotalXpForLevel(int targetLevel)
    {
        int target = Math.Max(GripPetGrowthConstants.MinLevel, Math.Min(GripPetGrowthConstants.MaxLevel, targetLevel));
        double sum = 0.0;
        for (int lv = GripPetGrowthConstants.MinLevel; lv < target; lv++)
            sum += XpRequiredForLevelUp(lv);
        return sum;
    }

    public static (int Level, double CurrentLevelXp, double NextLevelXp) ComputeLevel(double totalXp)
    {
        double remaining = double.IsNaN(totalXp) || double.IsInfinity(totalXp) || totalXp < 0 ? 0.0 : totalXp;
        int level = GripPetGrowthConstants.MinLevel;

        while (level < GripPetGrowthConstants.MaxLevel)
        {
            double need = XpRequiredForLevelUp(level);
            if (remaining + 1e-9 < need)
                return (level, remaining, need);

            remaining -= need;
            level++;
        }

        double capNeed = XpRequiredForLevelUp(GripPetGrowthConstants.MaxLevel);
        return (GripPetGrowthConstants.MaxLevel, capNeed, capNeed);
    }

    public static bool IsGrowthSupported(GripPetDefinition? pet) =>
        pet is not null && !IsClassicDots(pet.Id) && !string.Equals(pet.Mode, "dots", StringComparison.OrdinalIgnoreCase);

    public static bool IsClassicDots(string? petId) =>
        string.IsNullOrWhiteSpace(petId) || string.Equals(petId!.Trim(), GripPetDefinition.ClassicDotsId, StringComparison.OrdinalIgnoreCase);

    public GripPetGrowthSnapshot GetSnapshot(GripPetDefinition pet, long? nowUtcMs = null)
    {
        if (pet is null) throw new ArgumentNullException(nameof(pet));
        var defaultName = GripPetCatalogService.GetLocalizedName(pet);
        if (!IsGrowthSupported(pet))
        {
            return new GripPetGrowthSnapshot
            {
                PetId = pet.Id,
                DefaultName = defaultName,
                IsSupported = false
            };
        }

        lock (_sync)
        {
            var profile = GetOrCreateProfileLocked(pet.Id, nowUtcMs ?? NowMs());
            return BuildSnapshotLocked(profile, defaultName);
        }
    }

    public string GetDisplayName(GripPetDefinition pet)
    {
        if (pet is null) return string.Empty;
        var defaultName = GripPetCatalogService.GetLocalizedName(pet);
        if (!IsGrowthSupported(pet)) return defaultName;

        lock (_sync)
        {
            if (_profiles.TryGetValue(pet.Id, out var p) && !string.IsNullOrWhiteSpace(p.CustomName))
                return p.CustomName!;
            return defaultName;
        }
    }

    public string? GetCustomName(string petId)
    {
        if (IsClassicDots(petId)) return null;
        lock (_sync)
        {
            return _profiles.TryGetValue(petId, out var p) && !string.IsNullOrWhiteSpace(p.CustomName)
                ? p.CustomName
                : null;
        }
    }

    public void SetCustomName(string petId, string? customName)
    {
        if (IsClassicDots(petId)) return;

        var normalized = NormalizeCustomName(customName);
        bool changed;
        lock (_sync)
        {
            var profile = GetOrCreateProfileLocked(petId, NowMs());
            changed = !string.Equals(profile.CustomName, normalized, StringComparison.Ordinal);
            if (changed)
            {
                profile.CustomName = normalized;
                _dirty = true;
                SaveToDiskLocked(force: true);
            }
        }

        if (changed)
            ProfileChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool IsAppIconUnlocked(string petId)
    {
        if (IsClassicDots(petId)) return false;
        lock (_sync)
        {
            if (!_profiles.TryGetValue(petId, out var p))
                return false;
            var (level, _, _) = ComputeLevel(p.TotalXp);
            return p.HighestLevelReached >= GripPetGrowthConstants.AppIconUnlockLevel ||
                   level >= GripPetGrowthConstants.AppIconUnlockLevel;
        }
    }

    public GripPetGrowthSnapshot RecordFeatureUse(GripPetDefinition pet, long? nowUtcMs = null)
    {
        if (pet is null) throw new ArgumentNullException(nameof(pet));
        if (!IsGrowthSupported(pet)) return GetSnapshot(pet, nowUtcMs);

        long now = nowUtcMs ?? NowMs();
        GripPetGrowthSnapshot snapshot;
        GripPetLevelUpEventArgs? levelUp = null;
        bool changed = false;

        lock (_sync)
        {
            var profile = GetOrCreateProfileLocked(pet.Id, now);
            ApplyDecayLocked(profile, now);

            bool debounced = _lastFeatureXpByPet.TryGetValue(pet.Id, out long prevMs) &&
                             now >= prevMs &&
                             (now - prevMs) < GripPetGrowthConstants.FeatureUseDebounceMs;

            if (!debounced)
            {
                _lastFeatureXpByPet[pet.Id] = now;
                profile.FeatureUseCount++;
                levelUp = AddXpLocked(profile, GripPetGrowthConstants.FeatureUseXp, now);
                changed = true;
            }
            else
            {
                profile.LastInteractionUtcMs = Math.Max(profile.LastInteractionUtcMs, now);
            }

            snapshot = BuildSnapshotLocked(profile, GripPetCatalogService.GetLocalizedName(pet));
        }

        if (changed) ProfileChanged?.Invoke(this, EventArgs.Empty);
        if (levelUp is not null) PetLevelUp?.Invoke(this, levelUp);
        return snapshot;
    }

    public GripPetGrowthSnapshot RecordFeed(GripPetDefinition pet, bool satisfiedBonus, long? nowUtcMs = null)
    {
        if (pet is null) throw new ArgumentNullException(nameof(pet));
        if (!IsGrowthSupported(pet)) return GetSnapshot(pet, nowUtcMs);

        long now = nowUtcMs ?? NowMs();
        double gain = GripPetGrowthConstants.FeedStepXp + (satisfiedBonus ? GripPetGrowthConstants.FeedSatisfiedBonusXp : 0.0);

        GripPetGrowthSnapshot snapshot;
        GripPetLevelUpEventArgs? levelUp;

        lock (_sync)
        {
            var profile = GetOrCreateProfileLocked(pet.Id, now);
            ApplyDecayLocked(profile, now);
            profile.FeedCount++;
            levelUp = AddXpLocked(profile, gain, now);
            snapshot = BuildSnapshotLocked(profile, GripPetCatalogService.GetLocalizedName(pet));
        }

        ProfileChanged?.Invoke(this, EventArgs.Empty);
        if (levelUp is not null) PetLevelUp?.Invoke(this, levelUp);
        return snapshot;
    }

    public GripPetGrowthSnapshot RecordPet(GripPetDefinition pet, bool satisfiedBonus, long? nowUtcMs = null)
    {
        if (pet is null) throw new ArgumentNullException(nameof(pet));
        if (!IsGrowthSupported(pet)) return GetSnapshot(pet, nowUtcMs);

        long now = nowUtcMs ?? NowMs();
        double gain = GripPetGrowthConstants.PetStepXp + (satisfiedBonus ? GripPetGrowthConstants.PetSatisfiedBonusXp : 0.0);

        GripPetGrowthSnapshot snapshot;
        GripPetLevelUpEventArgs? levelUp;

        lock (_sync)
        {
            var profile = GetOrCreateProfileLocked(pet.Id, now);
            ApplyDecayLocked(profile, now);
            profile.PetCount++;
            levelUp = AddXpLocked(profile, gain, now);
            snapshot = BuildSnapshotLocked(profile, GripPetCatalogService.GetLocalizedName(pet));
        }

        ProfileChanged?.Invoke(this, EventArgs.Empty);
        if (levelUp is not null) PetLevelUp?.Invoke(this, levelUp);
        return snapshot;
    }

    public void ApplyDecayIfNeeded(string activePetId, long? nowUtcMs = null)
    {
        if (IsClassicDots(activePetId)) return;
        long now = nowUtcMs ?? NowMs();
        bool changed;

        lock (_sync)
        {
            if (!_profiles.TryGetValue(activePetId, out var profile))
                return;
            changed = ApplyDecayLocked(profile, now);
            if (changed)
                SaveToDiskLocked(force: true);
        }

        if (changed)
            ProfileChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Flush()
    {
        lock (_sync)
        {
            SaveToDiskLocked(force: true);
        }
    }

    private GripPetLevelUpEventArgs? AddXpLocked(GripPetGrowthProfile profile, double xpDelta, long nowUtcMs)
    {
        var (oldLevel, _, _) = ComputeLevel(profile.TotalXp);
        bool wasUnlocked = profile.HighestLevelReached >= GripPetGrowthConstants.AppIconUnlockLevel ||
                           oldLevel >= GripPetGrowthConstants.AppIconUnlockLevel;

        profile.TotalXp = Math.Max(0.0, profile.TotalXp + Math.Max(0.0, xpDelta));
        profile.LastInteractionUtcMs = nowUtcMs;

        var (newLevel, _, _) = ComputeLevel(profile.TotalXp);
        if (newLevel > profile.HighestLevelReached)
            profile.HighestLevelReached = newLevel;

        _dirty = true;
        bool leveledUp = newLevel > oldLevel;
        SaveToDiskLocked(force: leveledUp);

        if (!leveledUp)
            return null;

        bool nowUnlocked = profile.HighestLevelReached >= GripPetGrowthConstants.AppIconUnlockLevel;
        return new GripPetLevelUpEventArgs(profile.PetId, oldLevel, newLevel, justUnlockedAppIcon: !wasUnlocked && nowUnlocked);
    }

    private bool ApplyDecayLocked(GripPetGrowthProfile profile, long nowUtcMs)
    {
        if (profile.LastInteractionUtcMs <= 0)
        {
            profile.LastInteractionUtcMs = nowUtcMs;
            return false;
        }

        long elapsedMs = nowUtcMs - profile.LastInteractionUtcMs;
        if (elapsedMs <= GripPetGrowthConstants.DecayGraceMs)
            return false;

        double decayHours = (elapsedMs - GripPetGrowthConstants.DecayGraceMs) / 3_600_000.0;
        double loss = Math.Min(GripPetGrowthConstants.MaxSingleDecayXp, decayHours * GripPetGrowthConstants.DecayXpPerHour);
        if (loss <= 0.0 || profile.TotalXp <= 0.0)
        {
            profile.LastInteractionUtcMs = nowUtcMs;
            return false;
        }

        double previous = profile.TotalXp;
        profile.TotalXp = Math.Max(0.0, profile.TotalXp - loss);
        profile.LastInteractionUtcMs = nowUtcMs;
        if (Math.Abs(profile.TotalXp - previous) > 1e-6)
        {
            _dirty = true;
            return true;
        }
        return false;
    }

    private GripPetGrowthProfile GetOrCreateProfileLocked(string petId, long nowUtcMs)
    {
        if (!_profiles.TryGetValue(petId, out var profile))
        {
            profile = new GripPetGrowthProfile
            {
                PetId = petId,
                TotalXp = 0.0,
                HighestLevelReached = GripPetGrowthConstants.MinLevel,
                LastInteractionUtcMs = nowUtcMs
            };
            _profiles[petId] = profile;
        }
        return profile;
    }

    private static GripPetGrowthSnapshot BuildSnapshotLocked(GripPetGrowthProfile profile, string defaultName)
    {
        var (level, curXp, nextXp) = ComputeLevel(profile.TotalXp);
        int highest = Math.Max(level, Math.Max(GripPetGrowthConstants.MinLevel, profile.HighestLevelReached));
        return new GripPetGrowthSnapshot
        {
            PetId = profile.PetId,
            DefaultName = defaultName,
            CustomName = profile.CustomName ?? string.Empty,
            Level = level,
            HighestLevelReached = highest,
            CurrentLevelXp = curXp,
            NextLevelXp = nextXp,
            TotalXp = profile.TotalXp,
            FeatureUseCount = profile.FeatureUseCount,
            FeedCount = profile.FeedCount,
            PetCount = profile.PetCount,
            IsSupported = true
        };
    }

    private static string? NormalizeCustomName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw!.Trim();
        if (trimmed.Length > MaxCustomNameLength)
            trimmed = trimmed.Substring(0, MaxCustomNameLength).Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private void LoadFromDisk()
    {
        lock (_sync)
        {
            _profiles.Clear();
            try
            {
                if (!File.Exists(_profilesPath))
                    return;

                var json = File.ReadAllText(_profilesPath, Encoding.UTF8);
                var doc = JsonSerializer.Deserialize<ProfilesDocument>(json, JsonOpts);
                if (doc?.Profiles is null) return;

                foreach (var kv in doc.Profiles)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null || IsClassicDots(kv.Key))
                        continue;

                    var p = kv.Value;
                    p.PetId = kv.Key;
                    p.CustomName = NormalizeCustomName(p.CustomName);
                    p.TotalXp = double.IsNaN(p.TotalXp) || double.IsInfinity(p.TotalXp) || p.TotalXp < 0 ? 0.0 : p.TotalXp;
                    var (lv, _, _) = ComputeLevel(p.TotalXp);
                    p.HighestLevelReached = Math.Max(lv, Math.Max(GripPetGrowthConstants.MinLevel, p.HighestLevelReached));
                    _profiles[kv.Key] = p;
                }
            }
            catch
            {
                // Ignore corrupted file cleanly; starts fresh without crashing
            }
        }
    }

    private void SaveToDiskLocked(bool force)
    {
        if (!_dirty) return;
        long now = NowMs();
        if (!force && (now - _lastSaveUtcMs) < SaveThrottleMs)
            return;

        try
        {
            var dir = Path.GetDirectoryName(_profilesPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var doc = new ProfilesDocument
            {
                SchemaVersion = 1,
                Profiles = new Dictionary<string, GripPetGrowthProfile>(_profiles, StringComparer.OrdinalIgnoreCase)
            };

            var json = JsonSerializer.Serialize(doc, JsonOpts);
            var tmpPath = _profilesPath + ".tmp";
            File.WriteAllText(tmpPath, json, Encoding.UTF8);

            if (File.Exists(_profilesPath))
                File.Replace(tmpPath, _profilesPath, destinationBackupFileName: null);
            else
                File.Move(tmpPath, _profilesPath);

            _dirty = false;
            _lastSaveUtcMs = now;
        }
        catch
        {
            // Best-effort persistence if folder is read-only
        }
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
