namespace AchievementSync.Core.Models;

public sealed record GameProfile(
    string AppId,
    string? Title,
    IReadOnlyList<string> SourceFiles,
    IReadOnlyList<AchievementRecord> Achievements,
    bool HasCompleteCatalog,
    bool UnlistedAchievementsAreLocked = false,
    int? DeclaredAchievementTotal = null)
{
    /// <summary>The native source platform, when this is not a Steam AppID profile.</summary>
    public string? Platform { get; init; }

    /// <summary>The original platform-native game identifier.</summary>
    public string? NativeGameId { get; init; }

    /// <summary>The configured achievement source folder, kept separate from Steam metadata identity.</summary>
    public string? ConfiguredSourcePath { get; init; }

    /// <summary>The configured game installation folder, when it differs from the achievement source.</summary>
    public string? InstallPath { get; init; }

    public bool IsNativePlatformGame => !string.IsNullOrWhiteSpace(Platform)
        && !string.IsNullOrWhiteSpace(NativeGameId);

    /// <summary>Stable library/tracking key. Steam profiles retain their numeric AppID key.</summary>
    public string Identity => IsNativePlatformGame
        ? PlatformGameIdentity.CreateKey(Platform!, NativeGameId!)
        : AppId;

    public int UnlockedCount => Achievements.Count(item => item.IsUnlocked == true);

    public int KnownStateCount => Achievements.Count(item => item.IsUnlocked.HasValue);

    public int? TotalCount => HasCompleteCatalog
        ? Achievements.Count
        : DeclaredAchievementTotal is > 0
            ? Math.Max(DeclaredAchievementTotal.Value, Achievements.Count)
            : null;

    // A catalog alone must not imply the player has zero unlocks. Show a
    // percentage only when the available player states cover every listed row.
    public double? CompletionPercent => TotalCount is > 0
        && KnownStateCount == Achievements.Count
        ? Math.Round(UnlockedCount * 100d / TotalCount.Value, 1)
        : null;

    public AchievementRecord? LatestUnlocked => Achievements
        .Where(item => item.IsUnlocked == true && item.UnlockTimeUnix is > 0)
        .OrderByDescending(item => item.UnlockTimeUnix)
        .FirstOrDefault();
}
