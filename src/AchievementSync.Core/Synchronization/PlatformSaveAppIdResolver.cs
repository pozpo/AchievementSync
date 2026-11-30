using AchievementSync.Core.Metadata;
using AchievementSync.Core.Enabler;
using AchievementSync.Core.Models;
using AchievementSync.Core.Platforms;

namespace AchievementSync.Core.Synchronization;

/// <summary>Moves discovered platform saves under their exact Steam AppID when a safe mapping exists.</summary>
public static class PlatformSaveAppIdResolver
{
    private const int MaximumTitleLookupsPerPass = 24;

    public static async Task<IReadOnlyList<DiscoveredSaveFile>> ResolveAsync(
        IReadOnlyList<DiscoveredSaveFile> saves,
        IReadOnlyList<PlatformGameSnapshot> snapshots,
        SteamAppIdResolver resolver,
        IReadOnlyDictionary<string, string>? userOverrides = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(saves);
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(resolver);

        var snapshotsByKey = snapshots
            .GroupBy(snapshot => SnapshotKey(snapshot.Platform, snapshot.GameId), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var resolvedByFolder = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var titleLookups = 0;

        foreach (var group in saves
                     .Where(save => !string.IsNullOrWhiteSpace(save.BackupFolder))
                     .GroupBy(save => save.BackupFolder!, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var segments = group.Key.Split('/');
            if (segments.Length < 4 || !segments[0].Equals("AppID", StringComparison.Ordinal)
                || !segments[1].Equals("_platforms", StringComparison.Ordinal)) continue;

            var taggedSave = group.First();
            var platform = taggedSave.NativePlatform ?? segments[2];
            var gameId = taggedSave.NativeGameId
                ?? (segments.Length == 5 ? segments[4] : string.Empty);
            if (string.IsNullOrWhiteSpace(gameId)) continue;
            var key = SnapshotKey(platform, gameId);
            var snapshot = snapshotsByKey.GetValueOrDefault(key)
                ?? new PlatformGameSnapshot(platform, gameId, IsOpaqueGameId(gameId) ? null : gameId,
                    group.First().SourcePath, []);

            var overrideKey = SteamAppIdResolver.BuildOverrideKey(snapshot.Platform, snapshot.GameId);
            var hasOverride = userOverrides is not null
                && (userOverrides.ContainsKey(overrideKey) || userOverrides.ContainsKey(snapshot.GameId));
            var hasDirectUplayMap = UplaySteamMapper.LookupSteamAppId(snapshot.GameId) is not null
                && (snapshot.Platform.Contains("uplay", StringComparison.OrdinalIgnoreCase)
                    || snapshot.Platform.Contains("ubisoft", StringComparison.OrdinalIgnoreCase));
            var hasUsableTitle = !string.IsNullOrWhiteSpace(snapshot.Title)
                && !snapshot.Title.All(char.IsAsciiDigit);
            if (!hasOverride && !hasDirectUplayMap && hasUsableTitle && titleLookups >= MaximumTitleLookupsPerPass)
                continue;
            if (!hasOverride && !hasDirectUplayMap && hasUsableTitle) titleLookups++;

            var result = await resolver.ResolveAsync(snapshot, userOverrides, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (AppIdValidator.IsValid(result.ResolvedSteamAppId))
                resolvedByFolder[group.Key] = result.ResolvedSteamAppId!;
        }

        return saves.Select(save =>
        {
            if (save.BackupFolder is null
                || !resolvedByFolder.TryGetValue(save.BackupFolder, out var appId)) return save;

            var segments = save.BackupFolder.Split('/');
            var currentPrefix = save.BackupFolder + "/save/";
            var suffix = save.RepoPath.StartsWith(currentPrefix, StringComparison.Ordinal)
                ? save.RepoPath[currentPrefix.Length..]
                : save.RelativePath.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
            var rootSegment = segments.Length >= 5
                ? segments[3]
                : SaveFileDiscoverer.SanitizeRepositorySegment(save.NativePlatform ?? segments[2]);
            return save with
            {
                AppId = appId,
                RepoPath = $"AppID/{appId}/save/{rootSegment}/{suffix}",
                BackupFolder = null
            };
        }).ToArray();
    }

    private static string SnapshotKey(string platform, string gameId) =>
        PlatformGameIdentity.CreateKey(platform, gameId);

    private static bool IsOpaqueGameId(string value) =>
        value.All(char.IsAsciiDigit)
        || (value.Length == 32 && value.All(Uri.IsHexDigit))
        || (value.Length == 8 && value.All(Uri.IsHexDigit))
        || System.Text.RegularExpressions.Regex.IsMatch(value,
            @"^(?:NPWR|CUSA|PPSA|BLUS|BLES|NPUB|NPEB)\d+",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}
