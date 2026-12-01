using System.IO;
using AchievementSync.Core.Metadata;
using AchievementSync.Core.Models;
using AchievementSync.Core.Parsing;
using AchievementSync.Core.Platforms;
using AchievementSync.Core.Scanning;

namespace AchievementSync.Desktop.Services;

/// <summary>Combines AppID-scoped local metadata with platform snapshots from the current scan session.</summary>
public sealed class LocalMetadataGameLibrary(string metadataRoot)
{
    private readonly string _metadataRoot = Path.GetFullPath(metadataRoot);
    private readonly JsonAchievementParser _parser = new();

    public IReadOnlyList<GameProfile> MergeProfiles(
        IEnumerable<GameProfile> sourceProfiles,
        IEnumerable<PlatformGameSnapshot>? platformSnapshots = null)
    {
        ArgumentNullException.ThrowIfNull(sourceProfiles);
        var source = sourceProfiles.ToArray();
        var profiles = new Dictionary<string, GameProfile>(StringComparer.Ordinal);

        foreach (var group in source.Where(profile => !profile.IsNativePlatformGame)
                     .GroupBy(profile => profile.AppId, StringComparer.Ordinal))
        {
            var merged = ProfileMerger.Merge(group.Select(ToParsedProfile).ToArray()).Single();
            profiles[group.Key] = merged with
            {
                SourceFiles = group.SelectMany(profile => profile.SourceFiles)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            };
        }

        foreach (var profile in source.Where(profile => profile.IsNativePlatformGame))
            profiles[profile.Identity] = profiles.TryGetValue(profile.Identity, out var existing)
                ? MergeNativeProfiles(existing, profile)
                : profile;

        if (Directory.Exists(_metadataRoot))
        {
            IEnumerable<string> directories;
            try { directories = Directory.EnumerateDirectories(_metadataRoot).ToArray(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { directories = []; }

            foreach (var directory in directories)
            {
                var appId = Path.GetFileName(directory);
                if (!AppIdValidator.IsValid(appId)) continue;
                var progressPath = Path.Combine(directory, "achievements.json");
                if (!File.Exists(progressPath)) continue;

                try
                {
                    var parsed = _parser.Parse(progressPath, appId).Profile;
                    if (parsed is null || parsed.Achievements.Count == 0) continue;

                    if (profiles.TryGetValue(appId, out var existing))
                    {
                        var merged = ProfileMerger.Merge([ToParsedProfile(existing), parsed]).Single();
                        profiles[appId] = merged with { SourceFiles = existing.SourceFiles };
                    }
                    else
                    {
                        profiles[appId] = ToGameProfile(parsed, []);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                   or System.Security.SecurityException or ArgumentException)
                {
                    // Invalid or inaccessible cache files should not prevent the rest of the library loading.
                }
            }
        }

        if (platformSnapshots is not null)
        {
            foreach (var group in platformSnapshots
                         .Where(snapshot => !snapshot.Platform.Equals("steam", StringComparison.OrdinalIgnoreCase))
                         .GroupBy(snapshot => PlatformGameIdentity.CreateKey(snapshot.Platform, snapshot.GameId), StringComparer.Ordinal))
            {
                var profile = ToNativeGameProfile(MergeNativeSnapshots(group));
                profiles[profile.Identity] = profiles.TryGetValue(profile.Identity, out var existing)
                    ? MergeNativeProfiles(existing, profile)
                    : profile;
            }
        }

        return profiles.Values
            .OrderBy(profile => profile.IsNativePlatformGame ? profile.Platform : "steam", StringComparer.OrdinalIgnoreCase)
            .ThenBy(profile => profile.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(profile => profile.Identity, StringComparer.Ordinal)
            .ToArray();
    }

    private static PlatformGameSnapshot MergeNativeSnapshots(IEnumerable<PlatformGameSnapshot> snapshots)
    {
        using var iterator = snapshots.GetEnumerator();
        if (!iterator.MoveNext()) throw new ArgumentException("At least one platform snapshot is required.", nameof(snapshots));
        var merged = iterator.Current;
        var achievements = merged.Achievements.ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        while (iterator.MoveNext())
        {
            var snapshot = iterator.Current;
            foreach (var incoming in snapshot.Achievements)
            {
                if (!achievements.TryGetValue(incoming.Id, out var previous))
                {
                    achievements[incoming.Id] = incoming;
                    continue;
                }
                var earned = previous.EarnedKnown && previous.Earned || incoming.EarnedKnown && incoming.Earned;
                var known = previous.EarnedKnown || incoming.EarnedKnown;
                var times = new[]
                    {
                        previous.EarnedKnown && previous.Earned ? previous.EarnedTimeUnix : 0,
                        incoming.EarnedKnown && incoming.Earned ? incoming.EarnedTimeUnix : 0
                    }
                    .Where(time => time > 0).ToArray();
                achievements[incoming.Id] = previous with
                {
                    Name = previous.Name ?? incoming.Name,
                    Description = previous.Description ?? incoming.Description,
                    Earned = earned,
                    EarnedTimeUnix = !earned || times.Length == 0 ? 0 : times.Min(),
                    EarnedKnown = known,
                    IconPath = previous.IconPath ?? incoming.IconPath,
                    IconGrayPath = previous.IconGrayPath ?? incoming.IconGrayPath,
                    TrophyType = previous.TrophyType ?? incoming.TrophyType,
                    RarityPercent = previous.RarityPercent ?? incoming.RarityPercent,
                    Hidden = previous.Hidden || incoming.Hidden
                };
            }
            merged = merged with
            {
                Title = merged.Title ?? snapshot.Title,
                SourcePath = merged.SourcePath.StartsWith("local-cache://", StringComparison.OrdinalIgnoreCase)
                    || merged.SourcePath.StartsWith("session://", StringComparison.OrdinalIgnoreCase)
                    ? snapshot.SourcePath
                    : merged.SourcePath,
                InstallPath = merged.InstallPath ?? snapshot.InstallPath,
                SavePath = merged.SavePath ?? snapshot.SavePath,
                ResolvedSteamAppId = merged.ResolvedSteamAppId ?? snapshot.ResolvedSteamAppId,
                HasCompleteCatalog = merged.HasCompleteCatalog || snapshot.HasCompleteCatalog
            };
        }
        return merged with { Achievements = achievements.Values.OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray() };
    }

    private static GameProfile ToNativeGameProfile(PlatformGameSnapshot snapshot) => new(
        AppIdValidator.IsValid(snapshot.ResolvedSteamAppId) ? snapshot.ResolvedSteamAppId! : string.Empty,
        snapshot.Title,
        [snapshot.SourcePath],
        snapshot.Achievements.Select(item => new AchievementRecord(
            item.Id,
            item.Name,
            item.Description,
            item.EarnedKnown ? item.Earned : null,
            item.EarnedKnown && item.Earned && item.EarnedTimeUnix > 0 ? item.EarnedTimeUnix : null,
            item.IconPath,
            item.Hidden,
            item.TrophyType,
            item.IconGrayPath)).ToArray(),
        snapshot.HasCompleteCatalog)
    {
        Platform = snapshot.Platform,
        NativeGameId = snapshot.GameId,
        ConfiguredSourcePath = snapshot.SourcePath,
        InstallPath = snapshot.InstallPath
    };

    private static GameProfile MergeNativeProfiles(GameProfile existing, GameProfile incoming)
    {
        var achievements = existing.Achievements.ToDictionary(item => item.ApiName, StringComparer.OrdinalIgnoreCase);
        foreach (var achievement in incoming.Achievements)
        {
            if (!achievements.TryGetValue(achievement.ApiName, out var previous))
            {
                achievements[achievement.ApiName] = achievement;
                continue;
            }
            var earned = previous.IsUnlocked == true || achievement.IsUnlocked == true;
            var known = previous.IsUnlocked.HasValue || achievement.IsUnlocked.HasValue;
            var times = new[] { previous.UnlockTimeUnix ?? 0, achievement.UnlockTimeUnix ?? 0 }
                .Where(time => time > 0).ToArray();
            achievements[achievement.ApiName] = previous with
            {
                DisplayName = previous.DisplayName ?? achievement.DisplayName,
                Description = previous.Description ?? achievement.Description,
                IsUnlocked = earned ? true : known ? false : null,
                UnlockTimeUnix = !earned || times.Length == 0 ? null : times.Min(),
                IconUri = previous.IconUri ?? achievement.IconUri,
                LockedIconUri = previous.LockedIconUri ?? achievement.LockedIconUri,
                TrophyType = previous.TrophyType ?? achievement.TrophyType,
                IsHidden = previous.IsHidden || achievement.IsHidden
            };
        }
        return incoming with
        {
            Title = incoming.Title ?? existing.Title,
            SourceFiles = existing.SourceFiles.Union(incoming.SourceFiles, StringComparer.OrdinalIgnoreCase).ToArray(),
            Achievements = achievements.Values.OrderBy(item => item.ApiName, StringComparer.OrdinalIgnoreCase).ToArray(),
            HasCompleteCatalog = existing.HasCompleteCatalog || incoming.HasCompleteCatalog,
            Platform = incoming.Platform ?? existing.Platform,
            NativeGameId = incoming.NativeGameId ?? existing.NativeGameId,
            ConfiguredSourcePath = incoming.ConfiguredSourcePath ?? existing.ConfiguredSourcePath,
            InstallPath = incoming.InstallPath ?? existing.InstallPath
        };
    }

    private static ParsedProfile ToParsedProfile(GameProfile profile) => new(
        profile.AppId,
        "Local achievement profile",
        profile.SourceFiles.FirstOrDefault() ?? $"local://AppID/{profile.AppId}",
        DateTimeOffset.UtcNow,
        profile.Achievements,
        profile.HasCompleteCatalog,
        profile.Title,
        profile.UnlistedAchievementsAreLocked,
        profile.DeclaredAchievementTotal);

    private static GameProfile ToGameProfile(ParsedProfile profile, IReadOnlyList<string> sourceFiles) => new(
        profile.AppId,
        profile.Title,
        sourceFiles,
        profile.Achievements,
        profile.HasCompleteCatalog,
        profile.UnlistedAchievementsAreLocked,
        profile.DeclaredCatalogTotal);
}
