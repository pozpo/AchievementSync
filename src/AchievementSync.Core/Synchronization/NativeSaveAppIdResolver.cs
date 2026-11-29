using System.Collections.Concurrent;
using AchievementSync.Core.Enabler;
using AchievementSync.Core.Metadata;
using AchievementSync.Core.Platforms;

namespace AchievementSync.Core.Synchronization;

/// <summary>Maps discovered native AppData save folders to Steam AppIDs without requiring the game to be installed.</summary>
public static class NativeSaveAppIdResolver
{
    private const int MaximumTitleLookupsPerBackup = 24;
    private static readonly TimeSpan NegativeLookupCacheDuration = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<string, CachedTitleLookup> TitleLookupCache = new(StringComparer.Ordinal);

    public static async Task<IReadOnlyList<DiscoveredSaveFile>> ResolveAsync(
        IReadOnlyList<DiscoveredSaveFile> saves,
        Func<string, CancellationToken, Task<string?>> titleLookupAsync,
        IReadOnlyDictionary<string, string>? userOverrides = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(saves);
        ArgumentNullException.ThrowIfNull(titleLookupAsync);

        var candidates = saves
            .Where(save => save.AppId.StartsWith("native-", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(save.GameTitle))
            .ToArray();
        var overridesByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var uplayAppIdsByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var save in candidates)
        {
            if (TryGetOverride(userOverrides, save.RootKey, save.GameTitle!, out var appId))
                overridesByPath[save.SourcePath] = appId;
            else if (TryResolveGoldbergUplayAppId(save, out appId))
                uplayAppIdsByPath[save.SourcePath] = appId;
        }

        var titleGroups = candidates
            .Where(save => !overridesByPath.ContainsKey(save.SourcePath))
            .Where(save => !uplayAppIdsByPath.ContainsKey(save.SourcePath))
            .GroupBy(save => NormalizeTitle(save.GameTitle!), StringComparer.Ordinal)
            .Where(group => group.Key.Length > 0)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .ToArray();

        var appIdsByTitle = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        foreach (var group in titleGroups)
        {
            if (TitleLookupCache.TryGetValue(group.Key, out var cached)
                && (cached.AppId is not null || now - cached.CachedAt < NegativeLookupCacheDuration)
                && AppIdValidator.IsValid(cached.AppId))
            {
                appIdsByTitle[group.Key] = cached.AppId!;
            }
        }

        var titleGroupsToLookup = titleGroups
            .Where(group => !TitleLookupCache.TryGetValue(group.Key, out var cached)
                || (cached.AppId is null && now - cached.CachedAt >= NegativeLookupCacheDuration))
            .Take(MaximumTitleLookupsPerBackup)
            .ToArray();
        await Parallel.ForEachAsync(titleGroupsToLookup,
            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = cancellationToken },
            async (group, token) =>
            {
                var title = group.First().GameTitle!;
                var appId = await titleLookupAsync(title, token).ConfigureAwait(false);
                var validAppId = AppIdValidator.IsValid(appId) ? appId : null;
                TitleLookupCache[group.Key] = new CachedTitleLookup(validAppId, DateTimeOffset.UtcNow);
                if (validAppId is not null) appIdsByTitle[group.Key] = validAppId;
            }).ConfigureAwait(false);

        return saves.Select(save =>
        {
            if (!save.AppId.StartsWith("native-", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(save.GameTitle)) return save;

            var appId = overridesByPath.GetValueOrDefault(save.SourcePath);
            if (appId is null) uplayAppIdsByPath.TryGetValue(save.SourcePath, out appId);
            if (appId is null) appIdsByTitle.TryGetValue(NormalizeTitle(save.GameTitle), out appId);
            var relative = save.RelativePath
                .Replace(Path.DirectorySeparatorChar, '/')
                .Replace(Path.AltDirectorySeparatorChar, '/');
            if (!AppIdValidator.IsValid(appId))
            {
                // Unknown native games still get independent save backups under the requested AppID namespace.
                // They remain clearly separated until an exact Steam mapping or user override is available.
                var nativeFolder = $"AppID/_platforms/Native/{SanitizeRepositorySegment(save.RootKey)}/{SanitizeRepositorySegment(save.GameTitle)}";
                return save with
                {
                    RepoPath = $"{nativeFolder}/save/{relative}",
                    BackupFolder = nativeFolder
                };
            }

            var repoPath = $"AppID/{appId}/save/{save.RootKey}/{relative}";
            return save with { AppId = appId!, RepoPath = repoPath, BackupFolder = null };
        }).ToArray();
    }

    private static bool TryResolveGoldbergUplayAppId(DiscoveredSaveFile save, out string appId)
    {
        appId = string.Empty;
        if (string.IsNullOrWhiteSpace(save.GameTitle)
            || NormalizeTitle(save.GameTitle) != "goldberguplayemusaves") return false;

        var segments = save.RelativePath
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < segments.Length; index++)
        {
            var candidate = segments[index];
            if (candidate.Equals("save", StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 >= segments.Length) continue;
                candidate = segments[index + 1];
            }

            var mapped = UplaySteamMapper.LookupSteamAppId(candidate);
            if (AppIdValidator.IsValid(mapped))
            {
                appId = mapped!;
                return true;
            }
        }

        return false;
    }

    private static bool TryGetOverride(
        IReadOnlyDictionary<string, string>? overrides,
        string rootKey,
        string title,
        out string appId)
    {
        appId = string.Empty;
        if (overrides is null) return false;
        var key = SteamAppIdResolver.BuildOverrideKey(rootKey, title);
        if (overrides.TryGetValue(key, out var mapped) && AppIdValidator.IsValid(mapped))
        {
            appId = mapped;
            return true;
        }
        if (overrides.TryGetValue(title, out mapped) && AppIdValidator.IsValid(mapped))
        {
            appId = mapped;
            return true;
        }
        return false;
    }

    private static string NormalizeTitle(string title) =>
        new(title.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string SanitizeRepositorySegment(string value)
    {
        var safe = new string(value.Where(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')
            .ToArray());
        while (safe.Contains("..", StringComparison.Ordinal))
            safe = safe.Replace("..", "_", StringComparison.Ordinal);
        safe = safe.Trim('.', ' ');
        if (safe.Length > 80) safe = safe[..80];
        return safe.Length == 0 ? "unknown" : safe;
    }

    private sealed record CachedTitleLookup(string? AppId, DateTimeOffset CachedAt);
}
