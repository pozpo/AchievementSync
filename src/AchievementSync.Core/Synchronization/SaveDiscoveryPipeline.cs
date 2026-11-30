using AchievementSync.Core.Metadata;
using AchievementSync.Core.Models;
using AchievementSync.Core.Platforms;

namespace AchievementSync.Core.Synchronization;

/// <summary>
/// The single save-discovery and AppID-resolution pipeline shared by manual Backup Saves and the automatic
/// post-session backup, so both find and map exactly the same legitimate saves.
/// </summary>
public static class SaveDiscoveryPipeline
{
    /// <summary>
    /// Runs normal AppID/native discovery, unlinked native AppData discovery with Steam title resolution,
    /// configured platform save discovery and platform AppID resolution, then de-duplicates by source path.
    /// Saves without a verified AppID keep their independent backup folder; no AppID is ever guessed.
    /// </summary>
    public static async Task<IReadOnlyList<DiscoveredSaveFile>> DiscoverAsync(
        IReadOnlyDictionary<string, string> titles,
        PlatformSourceOptions sourceOptions,
        IReadOnlyList<PlatformGameSnapshot> platformSnapshots,
        Func<string, CancellationToken, Task<string?>> nativeTitleLookupAsync,
        SteamAppIdResolver platformSaveResolver,
        IReadOnlyDictionary<string, string>? userOverrides = null,
        CancellationToken cancellationToken = default,
        SemaphoreSlim? platformResolverGate = null,
        string? roamingRootOverride = null,
        string? localAppDataRootOverride = null,
        Action<int, int>? nativeResolutionReported = null)
    {
        ArgumentNullException.ThrowIfNull(titles);
        ArgumentNullException.ThrowIfNull(sourceOptions);
        ArgumentNullException.ThrowIfNull(platformSnapshots);
        ArgumentNullException.ThrowIfNull(nativeTitleLookupAsync);
        ArgumentNullException.ThrowIfNull(platformSaveResolver);

        var appIdSaves = await SaveFileDiscoverer.DiscoverAsync(titles, cancellationToken).ConfigureAwait(false);
        var unlinkedNativeSaves = await SaveFileDiscoverer.DiscoverUnlinkedNativeSavesAsync(
            titles, cancellationToken, roamingRootOverride, localAppDataRootOverride).ConfigureAwait(false);
        unlinkedNativeSaves = await NativeSaveAppIdResolver.ResolveAsync(
            unlinkedNativeSaves, nativeTitleLookupAsync, userOverrides, cancellationToken).ConfigureAwait(false);
        var mapped = unlinkedNativeSaves.Count(save => AppIdValidator.IsValid(save.AppId));
        nativeResolutionReported?.Invoke(unlinkedNativeSaves.Count, mapped);

        var platformSaves = await SaveFileDiscoverer.DiscoverPlatformSavesAsync(
            platformSnapshots, sourceOptions, cancellationToken).ConfigureAwait(false);
        if (platformResolverGate is not null) await platformResolverGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            platformSaves = await PlatformSaveAppIdResolver.ResolveAsync(
                platformSaves, platformSnapshots, platformSaveResolver, userOverrides, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            platformResolverGate?.Release();
        }

        return appIdSaves.Concat(unlinkedNativeSaves).Concat(platformSaves)
            .GroupBy(save => save.SourcePath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    /// <summary>
    /// Restricts discovered saves to the exact tracked identity. Native source saves retain their platform identity
    /// through Steam mapping, while other games and unresolved unassociated saves remain excluded.
    /// </summary>
    public static IReadOnlyList<DiscoveredSaveFile> SelectForGameSession(
        IEnumerable<DiscoveredSaveFile> discovered, string identity)
    {
        ArgumentNullException.ThrowIfNull(discovered);
        if (!PlatformGameIdentity.IsTrackableIdentity(identity)) return [];
        if (PlatformGameIdentity.IsValidKey(identity))
            return discovered.Where(save => string.Equals(save.NativeIdentity, identity, StringComparison.Ordinal)
                || (string.Equals(save.AppId, identity, StringComparison.Ordinal) && save.BackupFolder is not null)).ToArray();
        return discovered
            .Where(save => string.Equals(save.AppId, identity, StringComparison.Ordinal)
                && save.BackupFolder is null)
            .ToArray();
    }

    /// <summary>
    /// Re-discovers until two consecutive snapshots (path + SHA-256) match, so a save the game is still flushing
    /// after the process exits is not uploaded half-written. Returns the last snapshot if it never settles.
    /// </summary>
    public static async Task<IReadOnlyList<DiscoveredSaveFile>> DiscoverStableAsync(
        Func<CancellationToken, Task<IReadOnlyList<DiscoveredSaveFile>>> discoverAsync,
        TimeSpan settleDelay,
        int maximumAttempts = 4,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(discoverAsync);
        IReadOnlyList<DiscoveredSaveFile> previous = [];
        for (var attempt = 0; attempt < maximumAttempts; attempt++)
        {
            var current = await discoverAsync(cancellationToken).ConfigureAwait(false);
            if (attempt > 0 && HasSameSaveSnapshot(previous, current)) return current;
            previous = current;
            await Task.Delay(settleDelay, cancellationToken).ConfigureAwait(false);
        }
        return previous;
    }

    public static bool HasSameSaveSnapshot(
        IReadOnlyList<DiscoveredSaveFile> left,
        IReadOnlyList<DiscoveredSaveFile> right)
    {
        if (left.Count != right.Count) return false;
        var leftSnapshot = left.Select(item => $"{item.SourcePath}|{item.Sha256}")
            .Order(StringComparer.OrdinalIgnoreCase);
        var rightSnapshot = right.Select(item => $"{item.SourcePath}|{item.Sha256}")
            .Order(StringComparer.OrdinalIgnoreCase);
        return leftSnapshot.SequenceEqual(rightSnapshot, StringComparer.OrdinalIgnoreCase);
    }
}
