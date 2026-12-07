namespace AgyClip.Models;

public static class GripPetGrowthConstants
{
    public const int MinLevel = 1;
    public const int MaxLevel = 99;
    public const int AppIconUnlockLevel = 5;

    public const double FeatureUseXp = 10.0;
    public const double FeedStepXp = 3.0;
    public const double FeedSatisfiedBonusXp = 4.0;
    public const double PetStepXp = 1.5;
    public const double PetSatisfiedBonusXp = 3.0;

    public const long FeatureUseDebounceMs = 2_000;
    public const long DecayGraceMs = 24L * 3600L * 1000L; // 24h no-decay grace window
    public const double DecayXpPerHour = 0.5;             // Very gentle decay after 24h
    public const double MaxSingleDecayXp = 120.0;         // Cap per offline stretch
}

/// <summary>
/// Persisted per-pet independent identity and growth record (stored in pets/pet_profiles.json).
/// </summary>
public sealed class GripPetGrowthProfile
{
    public string PetId { get; set; } = string.Empty;
    public string? CustomName { get; set; }
    public double TotalXp { get; set; }
    public int HighestLevelReached { get; set; } = GripPetGrowthConstants.MinLevel;
    public long LastInteractionUtcMs { get; set; }
    public int FeatureUseCount { get; set; }
    public int FeedCount { get; set; }
    public int PetCount { get; set; }
}

/// <summary>
/// Immutable computed view of a pet's name, level, XP progress, and unlock milestones.
/// </summary>
public sealed class GripPetGrowthSnapshot
{
    public string PetId { get; init; } = string.Empty;
    public string DefaultName { get; init; } = string.Empty;
    public string CustomName { get; init; } = string.Empty;
    public string DisplayName => string.IsNullOrWhiteSpace(CustomName) ? DefaultName : CustomName;
    public int Level { get; init; } = GripPetGrowthConstants.MinLevel;
    public int HighestLevelReached { get; init; } = GripPetGrowthConstants.MinLevel;
    public double CurrentLevelXp { get; init; }
    public double NextLevelXp { get; init; } = 20.0;
    public double TotalXp { get; init; }
    public double ProgressRatio => Level >= GripPetGrowthConstants.MaxLevel
        ? 1.0
        : (NextLevelXp <= 0 ? 0.0 : Math.Max(0.0, Math.Min(1.0, CurrentLevelXp / NextLevelXp)));
    public int FeatureUseCount { get; init; }
    public int FeedCount { get; init; }
    public int PetCount { get; init; }
    public bool IsSupported { get; init; } = true;
    public bool IsAppIconUnlocked => IsSupported &&
        (HighestLevelReached >= GripPetGrowthConstants.AppIconUnlockLevel ||
         Level >= GripPetGrowthConstants.AppIconUnlockLevel);
}

public sealed class GripPetLevelUpEventArgs : EventArgs
{
    public string PetId { get; }
    public int PreviousLevel { get; }
    public int NewLevel { get; }
    public bool JustUnlockedAppIcon { get; }

    public GripPetLevelUpEventArgs(string petId, int previousLevel, int newLevel, bool justUnlockedAppIcon)
    {
        PetId = petId;
        PreviousLevel = previousLevel;
        NewLevel = newLevel;
        JustUnlockedAppIcon = justUnlockedAppIcon;
    }
}

public interface IGripPetGrowthService
{
    event EventHandler<GripPetLevelUpEventArgs>? PetLevelUp;
    event EventHandler? ProfileChanged;

    GripPetGrowthSnapshot GetSnapshot(GripPetDefinition pet, long? nowUtcMs = null);
    string GetDisplayName(GripPetDefinition pet);
    string? GetCustomName(string petId);
    void SetCustomName(string petId, string? customName);
    bool IsAppIconUnlocked(string petId);

    GripPetGrowthSnapshot RecordFeatureUse(GripPetDefinition pet, long? nowUtcMs = null);
    GripPetGrowthSnapshot RecordFeed(GripPetDefinition pet, bool satisfiedBonus, long? nowUtcMs = null);
    GripPetGrowthSnapshot RecordPet(GripPetDefinition pet, bool satisfiedBonus, long? nowUtcMs = null);

    void ApplyDecayIfNeeded(string activePetId, long? nowUtcMs = null);
    void Flush();
}
