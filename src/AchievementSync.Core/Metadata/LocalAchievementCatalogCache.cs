using System.Collections.Concurrent;
using System.Net.Http;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AchievementSync.Core.Models;
using AchievementSync.Core.Parsing;
using AchievementSync.Core.Scanning;

namespace AchievementSync.Core.Metadata;

public sealed record AchievementCatalogCacheUpdate(int GamesUpdated, int ImagesStored, int Failed);

/// <summary>
/// Stores achievement definitions and artwork separately from the viewer progress file.
/// Catalog sources are read-only; local copies are written to Metadata/&lt;AppID&gt;/catalog.json
/// and Metadata/&lt;AppID&gt;/images/.
/// </summary>
public sealed class LocalAchievementCatalogCache
{
    private const int MaximumIconBytes = 512 * 1024;
    private const int MaximumCatalogEntries = 5000;
    private const long MaximumImageCacheBytesPerApp = 64L * 1024 * 1024;
    private const long MaximumImageCacheBytesTotal = 1024L * 1024 * 1024;
    private const int MaximumCachedImagesPerApp = 4096;
    private const int MaximumCachedImagesTotal = 100_000;
    private static readonly ConcurrentDictionary<string, Lazy<ImageCacheBudget>> ImageCacheBudgets = new(StringComparer.OrdinalIgnoreCase);
    // A download that just failed is not retried for a while, so one unreachable icon cannot
    // trigger a new network attempt on every scan, window open or catalog refresh.
    private static readonly TimeSpan IconFailureCooldown = TimeSpan.FromMinutes(30);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> RecentIconFailures = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient DefaultHttp = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck
            },
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(8)
        };
        // Steam's image CDN can take more than three seconds to finish a cold TLS request.
        // Keep this bounded, but don't silently abandon icons on a slower connection.
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AchievementSync/1.0.0 (+desktop game metadata lookup)");
        return client;
    }
    private readonly string _metadataRoot;
    private readonly string[] _generatorRoots;
    private readonly HttpClient _http;
    private readonly JsonAchievementParser _jsonParser = new();
    private readonly IniAchievementParser _iniParser = new();

    public LocalAchievementCatalogCache(string? metadataRoot = null, string? adaptersRoot = null, HttpClient? httpClient = null)
    {
        _metadataRoot = Path.GetFullPath(metadataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AchievementSync", "Metadata"));
        _generatorRoots = FindGeneratorRoots(adaptersRoot).ToArray();
        _http = httpClient ?? DefaultHttp;
    }

    public async Task<AchievementCatalogCacheUpdate> UpdateAsync(
        IReadOnlyList<DiscoveredAchievementFile> sourceFiles,
        CancellationToken cancellationToken = default)
    {
        // Also trims caches left by older versions, even when this scan has no catalog sources.
        _ = GetImageCacheBudget();
        var updated = 0;
        var images = 0;
        var failed = 0;
        foreach (var group in sourceFiles.Where(file => AppIdValidator.IsValid(file.AppId))
                     .GroupBy(file => file.AppId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var catalog = FindBestCatalog(group.Key, group);
            if (catalog is null) continue;
            try
            {
                var before = CountImages(group.Key);
                var cached = await CacheCatalogAsync(group.Key, catalog, cancellationToken).ConfigureAwait(false);
                if (cached is null) { failed++; continue; }
                updated++;
                images += Math.Max(0, CountImages(group.Key) - before);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or HttpRequestException)
            {
                failed++;
            }
        }

        return new AchievementCatalogCacheUpdate(updated, images, failed);
    }

    public ParsedProfile? LoadCatalog(string appId)
    {
        if (!AppIdValidator.IsValid(appId)) return null;
        var path = CatalogPath(appId);
        AppMetadataLayout.RemoveLegacyFiles(_metadataRoot, appId);
        var file = AppCatalogFileStore.Read(path, appId, persistRepairs: true);
        if (file is not { Achievements.Count: > 0 }) return null;
        var achievements = file.Achievements.Select(item =>
        {
            var resolvedIcon = AchievementIconResolver.Resolve(item.Icon, path, appId);
            var resolvedLockedIcon = AchievementIconResolver.Resolve(item.IconGray, path, appId);
            var icon = IsValidMetadataImageUri(resolvedIcon) ? resolvedIcon : null;
            var lockedIcon = IsValidMetadataImageUri(resolvedLockedIcon) ? resolvedLockedIcon : null;
            return new AchievementRecord(
                item.Name,
                string.IsNullOrWhiteSpace(item.DisplayName)
                    ? AchievementIdentity.HumanizeApiName(item.Name)
                    : item.DisplayName,
                item.Description,
                IsUnlocked: null,
                UnlockTimeUnix: null,
                IconUri: icon,
                IsHidden: item.Hidden,
                LockedIconUri: lockedIcon);
        }).ToArray();
        return new ParsedProfile(
            appId,
            file.Source ?? "Cached achievement catalog",
            path,
            file.UpdatedAtUtc,
            achievements,
            file.IsComplete,
            file.Name,
            DeclaredCatalogTotal: file.DeclaredTotal,
            CommunityFetchedAtUtc: file.CommunityFetchedAtUtc);
    }

    /// <summary>Copies catalog art into this AppID's Metadata folder and returns the local catalog.</summary>
    public async Task<ParsedProfile?> CacheCatalogAsync(
        string appId,
        ParsedProfile catalog,
        CancellationToken cancellationToken = default,
        string source = "local",
        int? declaredTotal = null)
    {
        if (!AppIdValidator.IsValid(appId) || !string.Equals(appId, catalog.AppId, StringComparison.Ordinal)
            || catalog.Achievements.Count == 0) return null;
        var normalized = NormalizeCatalog(catalog);
        if (normalized.Achievements.Count == 0 || !HasCatalogDetails(normalized)) return null;

        AppMetadataLayout.RemoveLegacyFiles(_metadataRoot, appId);
        var cachedFile = AppCatalogFileStore.Read(CatalogPath(appId), appId);
        var cached = LoadCatalog(appId);
        var effectiveDeclaredTotal = declaredTotal ?? catalog.DeclaredCatalogTotal ?? cached?.DeclaredCatalogTotal;
        var isComplete = catalog.HasCompleteCatalog || cached?.HasCompleteCatalog == true;
        if (cached is not null)
        {
            var cachedCatalog = NormalizeCatalog(cached);
            var incomingCatalog = normalized;
            var incomingGame = new GameProfile(appId, normalized.Title, [normalized.FilePath],
                normalized.Achievements, normalized.HasCompleteCatalog);
            // Fresh public definitions must replace stale or incomplete cached text. For local
            // imports, the existing online cache remains the preferred source of descriptions.
            var merged = source.Equals("steam-community", StringComparison.OrdinalIgnoreCase)
                || source.Equals("viewer", StringComparison.OrdinalIgnoreCase)
                    ? ProfileMerger.EnrichWithCatalog(
                        new GameProfile(appId, cachedCatalog.Title, [cachedCatalog.FilePath], cachedCatalog.Achievements,
                            cachedCatalog.HasCompleteCatalog, DeclaredAchievementTotal: cachedCatalog.DeclaredCatalogTotal),
                        normalized)
                    : ProfileMerger.EnrichWithCatalog(incomingGame, cachedCatalog);
            normalized = normalized with
            {
                // ProfileMerger intentionally keeps only already-local image URIs. Restore
                // trusted HTTPS catalog icons after merging text/progress so this cache can
                // download them into Metadata/<AppID>/images below.
                Achievements = RestoreIncomingIconUris(merged.Achievements, incomingCatalog.Achievements),
                HasCompleteCatalog = isComplete || merged.HasCompleteCatalog
            };
        }
        if (string.Equals(source, "steam-community", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(catalog.Title))
        {
            // Older community-page parsing treated the game's hero art as an achievement.
            // Remove that synthetic title row from existing caches while refreshing them.
            var gameTitleKey = AchievementIdentity.NormalizeDisplayName(catalog.Title);
            normalized = normalized with
            {
                Achievements = normalized.Achievements.Where(achievement =>
                    !(achievement.ApiName.StartsWith("name:", StringComparison.OrdinalIgnoreCase)
                      && string.Equals(AchievementIdentity.NormalizeDisplayName(achievement.DisplayName),
                          gameTitleKey, StringComparison.Ordinal))).ToArray()
            };
        }
        isComplete = isComplete || normalized.HasCompleteCatalog
            || (effectiveDeclaredTotal is > 0 && normalized.Achievements.Count >= effectiveDeclaredTotal.Value);
        normalized = normalized with { HasCompleteCatalog = isComplete, DeclaredCatalogTotal = effectiveDeclaredTotal };

        var appDirectory = Path.Combine(_metadataRoot, appId);
        var imageDirectory = Path.Combine(appDirectory, "images");
        Directory.CreateDirectory(imageDirectory);
        var imageCacheBudget = GetImageCacheBudget();

        // Cache earned and locked artwork independently. Existing valid files remain reusable even
        // when the other variant is missing. Canonical URLs share one pending download across both.
        var entries = normalized.Achievements.Take(MaximumCatalogEntries).ToArray();
        var existingIcons = GetExistingIcons(cachedFile, appDirectory);
        var iconPaths = new string?[entries.Length];
        var iconGrayPaths = new string?[entries.Length];
        var iconSources = new string?[entries.Length];
        var iconGraySources = new string?[entries.Length];
        var pendingStores = new Dictionary<string, Task<string?>>(StringComparer.Ordinal);
        using var parallelism = new SemaphoreSlim(4, 4);
        for (var index = 0; index < entries.Length; index++)
        {
            var achievement = entries[index];
            if (existingIcons.TryGetValue(achievement.ApiName, out var existingIcon))
            {
                iconPaths[index] = existingIcon.Earned;
                iconGrayPaths[index] = existingIcon.Locked;
            }

            QueueIconSource(achievement.IconUri, iconPaths[index], iconSources, index);
            QueueIconSource(achievement.LockedIconUri, iconGrayPaths[index], iconGraySources, index);
        }
        await Task.WhenAll(pendingStores.Values).ConfigureAwait(false);
        for (var index = 0; index < entries.Length; index++)
        {
            if (iconSources[index] is { } storedSource)
                iconPaths[index] = await pendingStores[storedSource].ConfigureAwait(false);
            if (iconGraySources[index] is { } storedGraySource)
                iconGrayPaths[index] = await pendingStores[storedGraySource].ConfigureAwait(false);
        }

        var rows = entries.Select((achievement, index) => new AppCatalogAchievement(
            achievement.ApiName,
            AchievementIdentity.IsIdentifierLikeDisplayName(achievement.ApiName, achievement.DisplayName)
                ? achievement.Description ?? AchievementIdentity.HumanizeApiName(achievement.ApiName)
                : achievement.DisplayName,
            achievement.Description,
            iconPaths[index],
            achievement.IsHidden,
            iconGrayPaths[index])).ToArray();
        if (rows.Length == 0) return null;

        // Write catalog.json only when something actually changed. A community refresh still
        // re-stamps the file, but at most once a day.
        var catalogName = normalized.Title ?? cachedFile?.Name;
        var communityRefresh = string.Equals(source, "steam-community", StringComparison.OrdinalIgnoreCase);
        var unchanged = cachedFile is not null
            && cachedFile.IsComplete == isComplete
            && cachedFile.DeclaredTotal == effectiveDeclaredTotal
            && string.Equals(cachedFile.Name, catalogName, StringComparison.Ordinal)
            && cachedFile.Achievements.SequenceEqual(rows)
            && (!communityRefresh
                || (cachedFile.CommunityFetchedAtUtc is { } lastFetched
                    && DateTimeOffset.UtcNow - lastFetched < TimeSpan.FromDays(1)));
        if (!unchanged)
        {
            Directory.CreateDirectory(appDirectory);
            await AppCatalogFileStore.WriteAsync(CatalogPath(appId), new AppCatalogFile(
                appId,
                catalogName,
                cachedFile?.AchievementsTotal,
                cachedFile?.SteamMetadataCheckedAtUtc,
                communityRefresh
                    ? DateTimeOffset.UtcNow
                    : cachedFile?.CommunityFetchedAtUtc,
                DateTimeOffset.UtcNow,
                isComplete,
                source,
                effectiveDeclaredTotal,
                rows), cancellationToken).ConfigureAwait(false);
        }
        var referencedImages = rows.SelectMany(row => new[] { row.Icon, row.IconGray })
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(Path.Combine(imageDirectory,
                Path.GetFileName(path!.Replace('/', Path.DirectorySeparatorChar)))))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        imageCacheBudget.RemoveUnreferencedImages(appId, imageDirectory, referencedImages);
        return LoadCatalog(appId);

        void QueueIconSource(string? source, string? existingPath, string?[] sources, int index)
        {
            if (existingPath is not null) return;
            var canonical = CanonicalIconSource(appId, source);
            sources[index] = canonical;
            if (canonical is not null && !pendingStores.ContainsKey(canonical))
                pendingStores[canonical] = StoreIconLimitedAsync(
                    appId, canonical, imageDirectory, imageCacheBudget, parallelism, cancellationToken);
        }
    }

    private ParsedProfile? FindBestCatalog(string appId, IEnumerable<DiscoveredAchievementFile> sources)
    {
        ParsedProfile? best = null;
        var bestScore = 0;
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            AddCandidate(candidates, source.Path);
            // A generated achievements_schema.json beside the helper script has no AppID
            // marker and can belong to whichever game was processed last. Import only
            // the AppID-scoped source and generator outputs instead.
            var current = Path.GetDirectoryName(source.Path);
            for (var depth = 0; current is not null && depth < 10; depth++, current = Path.GetDirectoryName(current))
                AddOutputCandidates(candidates, current, appId);
        }

        foreach (var root in _generatorRoots) AddOutputCandidates(candidates, root, appId);

        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            var parsed = ParseCandidate(path, appId);
            if (parsed is null || !HasCatalogDetails(parsed)) continue;
            var score = CatalogScore(parsed);
            if (score <= bestScore) continue;
            best = parsed;
            bestScore = score;
        }

        return best;
    }

    private ParsedProfile? ParseCandidate(string path, string appId)
    {
        var parsed = string.Equals(Path.GetExtension(path), ".ini", StringComparison.OrdinalIgnoreCase)
            ? _iniParser.Parse(path, appId)
            : _jsonParser.Parse(path, appId);
        // A usable partial catalog still improves the library and should be cached.
        // Completeness is persisted separately so partial local data is never reported as final.
        if (parsed.Profile is not { Achievements.Count: > 0 } profile || !HasCatalogDetails(profile)) return null;
        return NormalizeCatalog(profile with { FilePath = path });
    }

    private static ParsedProfile NormalizeCatalog(ParsedProfile profile) => profile with
    {
        Achievements = profile.Achievements.Select(achievement => achievement with
        {
            ApiName = string.IsNullOrWhiteSpace(achievement.ApiName)
                ? AchievementIdentity.FromDisplayName(achievement.DisplayName)
                : achievement.ApiName,
            IsUnlocked = null,
            UnlockTimeUnix = null
        }).Where(achievement => !string.IsNullOrWhiteSpace(achievement.ApiName)).ToArray(),
        HasCompleteCatalog = profile.HasCompleteCatalog
    };

    private static IReadOnlyList<AchievementRecord> RestoreIncomingIconUris(
        IReadOnlyList<AchievementRecord> merged,
        IReadOnlyList<AchievementRecord> incoming)
    {
        var incomingByApiName = incoming
            .Where(item => !string.IsNullOrWhiteSpace(item.ApiName))
            .GroupBy(item => item.ApiName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var incomingByDisplayName = incoming
            .Where(item => !string.IsNullOrWhiteSpace(item.DisplayName))
            .GroupBy(item => AchievementIdentity.NormalizeDisplayName(item.DisplayName), StringComparer.Ordinal)
            .Where(group => group.Key.Length > 0)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        return merged.Select(item =>
        {
            AchievementRecord? source = null;
            if (!string.IsNullOrWhiteSpace(item.ApiName)) incomingByApiName.TryGetValue(item.ApiName, out source);
            if (source is null && !string.IsNullOrWhiteSpace(item.DisplayName))
                incomingByDisplayName.TryGetValue(AchievementIdentity.NormalizeDisplayName(item.DisplayName), out source);
            if (source is null) return item;

            return item with
            {
                IconUri = PreferCachedOrIncomingIcon(item.IconUri, source.IconUri),
                LockedIconUri = PreferCachedOrIncomingIcon(item.LockedIconUri, source.LockedIconUri)
            };
        }).ToArray();
    }

    private static string? PreferCachedOrIncomingIcon(string? cachedIcon, string? incomingIcon)
    {
        if (IsValidMetadataImageUri(cachedIcon)) return cachedIcon;
        if (Uri.TryCreate(incomingIcon, UriKind.Absolute, out var incomingUri)
            && incomingUri.Scheme == Uri.UriSchemeHttps) return incomingIcon;
        return cachedIcon;
    }

    private static bool HasCatalogDetails(ParsedProfile profile) => profile.Achievements.Count > 0
        && profile.Achievements.Any(achievement =>
            !string.IsNullOrWhiteSpace(achievement.DisplayName)
            || !string.IsNullOrWhiteSpace(achievement.Description)
            || !string.IsNullOrWhiteSpace(achievement.IconUri));

    private static int CatalogScore(ParsedProfile profile) => profile.Achievements.Sum(achievement =>
        (string.IsNullOrWhiteSpace(achievement.DisplayName) ? 0 : 4)
        + (string.IsNullOrWhiteSpace(achievement.Description) ? 0 : 4)
        + (string.IsNullOrWhiteSpace(achievement.IconUri) ? 0 : 2));

    private async Task<string?> StoreIconLimitedAsync(
        string appId,
        string icon,
        string imageDirectory,
        ImageCacheBudget imageCacheBudget,
        SemaphoreSlim parallelism,
        CancellationToken cancellationToken)
    {
        await parallelism.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await StoreIconAsync(appId, icon, imageDirectory, imageCacheBudget, cancellationToken).ConfigureAwait(false);
        }
        finally { parallelism.Release(); }
    }

    /// <summary>Earned and locked icons this AppID's catalog.json points at that exist as valid images.</summary>
    private static Dictionary<string, (string? Earned, string? Locked)> GetExistingIcons(AppCatalogFile? file, string appDirectory)
    {
        var icons = new Dictionary<string, (string? Earned, string? Locked)>(StringComparer.OrdinalIgnoreCase);
        if (file is null) return icons;
        foreach (var row in file.Achievements)
        {
            if (string.IsNullOrWhiteSpace(row.Name) || icons.ContainsKey(row.Name)) continue;

            string? ValidPath(string? candidate)
            {
                if (string.IsNullOrWhiteSpace(candidate)) return null;
                var fullPath = Path.Combine(appDirectory, candidate.Replace('/', Path.DirectorySeparatorChar));
                return IsValidImageFile(fullPath) ? candidate : null;
            }

            var earned = ValidPath(row.Icon);
            var locked = ValidPath(row.IconGray);
            if (earned is not null || locked is not null)
                icons[row.Name] = (earned, locked);
        }

        return icons;
    }

    /// <summary>
    /// Puts every spelling of the same Steam icon (legacy or current path, any Steam host, or a bare
    /// icon hash from the appcache) into one canonical form, so one icon is always one file.
    /// Local files are returned unchanged.
    /// </summary>
    private static string? CanonicalIconSource(string appId, string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;
        var trimmed = icon.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute))
        {
            if (absolute.Scheme is "http" or "https")
                return AchievementIconResolver.Resolve(trimmed, null, appId) ?? trimmed;
            return trimmed;
        }

        if (Path.IsPathRooted(trimmed)) return trimmed;
        return AchievementIconResolver.Resolve(trimmed, null, appId);
    }

    private async Task<string?> StoreIconAsync(
        string appId,
        string? icon,
        string imageDirectory,
        ImageCacheBudget imageCacheBudget,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;
        Uri? uri = Uri.TryCreate(icon, UriKind.Absolute, out var parsed) ? parsed : null;
        if (uri?.Scheme == Uri.UriSchemeHttp && IsKnownSteamIconHost(uri.Host))
            uri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
        string? localSource = uri?.IsFile == true ? uri.LocalPath : uri is null && Path.IsPathRooted(icon) ? icon : null;
        if (localSource is not null && !File.Exists(localSource)) return null;
        if (localSource is null && (uri is null || uri.Scheme != Uri.UriSchemeHttps)) return null;
        if (localSource is not null
            && TryGetImagePathRelativeToCache(localSource, imageDirectory) is { } cachedImage)
            return IsValidImageFile(localSource) ? cachedImage : null;

        var extension = GetImageExtension(localSource ?? uri!.AbsolutePath);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{appId}\n{icon}")))[..24].ToLowerInvariant();
        var relative = $"images/{key}{extension}";
        var destination = Path.Combine(Path.GetDirectoryName(imageDirectory)!, relative.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(destination))
        {
            if (IsValidImageFile(destination)) return relative;
            imageCacheBudget.Forget(destination);
            try { File.Delete(destination); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        }

        if (localSource is null
            && RecentIconFailures.TryGetValue(destination, out var failedAt)
            && DateTimeOffset.UtcNow - failedAt < IconFailureCooldown) return null;

        var temporary = destination + ".tmp-" + Guid.NewGuid().ToString("N");
        var reserved = false;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                if (localSource is not null)
                {
                    await using var input = new FileStream(localSource, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    if (input.Length is <= 0 or > MaximumIconBytes) return null;
                    if (!imageCacheBudget.TryReserve(appId, destination, input.Length)) return null;
                    reserved = true;
                    if (!await CopyImageWithinLimitAsync(input, output, cancellationToken).ConfigureAwait(false)) return null;
                }
                else
                {
                    byte[]? imageBytes = null;
                    foreach (var downloadUri in GetDownloadUris(uri!))
                    {
                        imageBytes = await TryDownloadImageAsync(downloadUri, cancellationToken).ConfigureAwait(false);
                        if (imageBytes is not null) break;
                    }
                    if (imageBytes is null)
                    {
                        RecentIconFailures[destination] = DateTimeOffset.UtcNow;
                        return null;
                    }
                    if (!imageCacheBudget.TryReserve(appId, destination, imageBytes.Length)) return null;
                    reserved = true;
                    await output.WriteAsync(imageBytes, cancellationToken).ConfigureAwait(false);
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            if (!IsValidImageFile(temporary))
            {
                if (localSource is null) RecentIconFailures[destination] = DateTimeOffset.UtcNow;
                return null;
            }

            // Close the exclusive temporary-file handle before renaming; Windows
            // rejects moving a file that is still open with FileShare.None.
            File.Move(temporary, destination, overwrite: true);
            imageCacheBudget.Commit(destination);
            reserved = false;
            RecentIconFailures.TryRemove(destination, out _);
            return relative;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or HttpRequestException
                                           or OperationCanceledException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
        finally
        {
            if (reserved) imageCacheBudget.Release(destination);
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string GetImageExtension(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif" ? extension : ".img";
    }

    private static async Task<bool> CopyImageWithinLimitAsync(
        Stream input,
        Stream output,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (output.Length + read > MaximumIconBytes) return false;
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return output.Length > 0;
    }

    private static string? TryGetImagePathRelativeToCache(string path, string imageDirectory)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var fullImageDirectory = Path.GetFullPath(imageDirectory);
            var relative = Path.GetRelativePath(fullImageDirectory, fullPath);
            if (Path.IsPathRooted(relative)
                || relative.Equals("..", StringComparison.Ordinal)
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal)) return null;
            return "images/" + relative.Replace(Path.DirectorySeparatorChar, '/');
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or SecurityException)
        {
            return null;
        }
    }

    private static bool IsKnownSteamIconHost(string host) =>
        string.Equals(host, "steamcdn-a.akamaihd.net", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "media.steampowered.com", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "shared.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "cdn.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks that a cached metadata URI points to a readable image file.</summary>
    public static bool IsValidMetadataImageUri(string? imageUri)
    {
        if (!AchievementIdentity.IsMetadataImageUri(imageUri)
            || !Uri.TryCreate(imageUri, UriKind.Absolute, out var uri)) return false;
        return IsValidImageFile(uri.LocalPath);
    }

    private static bool IsValidImageFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < 12 || stream.Length > MaximumIconBytes) return false;
            Span<byte> header = stackalloc byte[12];
            if (stream.Read(header) < header.Length) return false;
            return IsSupportedImageHeader(header);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                           or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool IsSupportedImageHeader(ReadOnlySpan<byte> header) =>
        header.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })
        || header.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })
        || header[..6].SequenceEqual("GIF87a"u8)
        || header[..6].SequenceEqual("GIF89a"u8)
        || header[..2].SequenceEqual("BM"u8)
        || (header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8));

    private static IEnumerable<Uri> GetDownloadUris(Uri original)
    {
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { original.AbsoluteUri };
        var path = original.AbsolutePath;
        const string legacyPath = "/steamcommunity/public/images/apps/";
        const string currentPath = "/community_assets/images/apps/";
        if (path.Contains(legacyPath, StringComparison.OrdinalIgnoreCase))
        {
            urls.Add(new UriBuilder(original)
            {
                Scheme = Uri.UriSchemeHttps,
                Host = "shared.fastly.steamstatic.com",
                Port = -1,
                Path = path.Replace(legacyPath, currentPath, StringComparison.OrdinalIgnoreCase)
            }.Uri.AbsoluteUri);
        }
        else if (path.Contains(currentPath, StringComparison.OrdinalIgnoreCase))
        {
            var fileName = Path.GetFileName(path);
            var legacy = $"https://steamcdn-a.akamaihd.net{legacyPath}{fileName}";
            urls.Add(legacy);
        }

        if (path.Contains(legacyPath, StringComparison.OrdinalIgnoreCase))
        {
            var relative = path[(path.IndexOf(legacyPath, StringComparison.OrdinalIgnoreCase) + legacyPath.Length)..];
            urls.Add($"https://steamcdn-a.akamaihd.net{legacyPath}{relative}");
            urls.Add($"https://cdn.akamai.steamstatic.com{legacyPath}{relative}");
        }

        foreach (var url in urls)
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) yield return uri;
    }

    private async Task<byte[]?> TryDownloadImageAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is <= 0 or > MaximumIconBytes) return null;
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType is not null && !mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;

            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await input.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaximumIconBytes) return null;
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            return buffer.Length == 0 ? null : buffer.ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException
                                           or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static IEnumerable<string> FindGeneratorRoots(string? adaptersRoot)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Games\generate_emu_config",
            @"C:\Games\GSE Uplay R2 semi-auto AW Joker combined V11\generate_emu_config",
            @"C:\AchievementSync\adapters\generate_emu_config",
            @"C:\AchievementSync\adapters\Achievement-Enabler-main\generate_emu_config"
        };

        if (!string.IsNullOrWhiteSpace(adaptersRoot))
        {
            var configured = Path.GetFullPath(adaptersRoot);
            roots.Add(Path.Combine(configured, "generate_emu_config"));
            roots.Add(Path.Combine(configured, "Achievement-Enabler-main", "generate_emu_config"));
            if (Path.GetFileName(configured).Equals("generate_emu_config", StringComparison.OrdinalIgnoreCase)) roots.Add(configured);
            AddAdapterGeneratorChildren(roots, configured);
        }
        AddAdapterGeneratorChildren(roots, Path.Combine(AppContext.BaseDirectory, "adapters"));
        AddAdapterGeneratorChildren(roots, @"C:\AchievementSync\adapters");

        var gamesRoot = @"C:\Games";
        if (Directory.Exists(gamesRoot))
        {
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(gamesRoot, "*", SearchOption.TopDirectoryOnly))
                {
                    var candidate = Path.Combine(directory, "generate_emu_config");
                    if (Directory.Exists(candidate)) roots.Add(candidate);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        return roots.Where(Directory.Exists);
    }

    private static void AddAdapterGeneratorChildren(HashSet<string> roots, string adaptersRoot)
    {
        if (!Directory.Exists(adaptersRoot)) return;
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(adaptersRoot, "*", SearchOption.TopDirectoryOnly))
            {
                var candidate = Path.Combine(directory, "generate_emu_config");
                if (Directory.Exists(candidate)) roots.Add(candidate);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    private static void AddOutputCandidates(HashSet<string> candidates, string root, string appId)
    {
        foreach (var outputName in new[] { "_OUTPUT", "output" })
        {
            AddCandidate(candidates, Path.Combine(root, outputName, appId, "steam_settings", "achievements.json"));
            AddCandidate(candidates, Path.Combine(root, "generate_emu_config", outputName, appId, "steam_settings", "achievements.json"));
        }
    }

    private static void AddCandidate(HashSet<string> candidates, string path)
    {
        try { candidates.Add(Path.GetFullPath(path)); }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException) { }
    }

    private string CatalogPath(string appId) => Path.Combine(_metadataRoot, appId, "catalog.json");

    private ImageCacheBudget GetImageCacheBudget()
    {
        var root = Path.GetFullPath(_metadataRoot);
        return ImageCacheBudgets.GetOrAdd(root, static path =>
            new Lazy<ImageCacheBudget>(() => new ImageCacheBudget(path), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    private int CountImages(string appId)
    {
        var directory = Path.Combine(_metadataRoot, appId, "images");
        try { return Directory.Exists(directory) ? Directory.GetFiles(directory).Length : 0; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>Tracks and bounds the persistent achievement artwork cache on disk.</summary>
    private sealed class ImageCacheBudget
    {
        private readonly object _gate = new();
        private readonly string _metadataRoot;
        private readonly Dictionary<string, CachedImage> _images = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string AppId, long Bytes)> _reservations = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _appBytes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _appCounts = new(StringComparer.Ordinal);
        private long _totalBytes;

        public ImageCacheBudget(string metadataRoot)
        {
            _metadataRoot = metadataRoot;
            LoadExistingImages();
            TrimToLimits();
        }

        public bool TryReserve(string appId, string path, long bytes)
        {
            if (bytes is <= 0 or > MaximumIconBytes) return false;
            var fullPath = Path.GetFullPath(path);
            lock (_gate)
            {
                if (_images.ContainsKey(fullPath) || _reservations.ContainsKey(fullPath) || File.Exists(fullPath)) return false;
                var appBytes = _appBytes.GetValueOrDefault(appId);
                var appCount = _appCounts.GetValueOrDefault(appId);
                while (appBytes + bytes > MaximumImageCacheBytesPerApp || appCount >= MaximumCachedImagesPerApp)
                {
                    if (!DeleteOldestManagedImage(appId)) return false;
                    appBytes = _appBytes.GetValueOrDefault(appId);
                    appCount = _appCounts.GetValueOrDefault(appId);
                }
                while (_totalBytes + bytes > MaximumImageCacheBytesTotal
                       || _images.Count + _reservations.Count >= MaximumCachedImagesTotal)
                    if (!DeleteOldestManagedImage(null)) return false;

                _reservations[fullPath] = (appId, bytes);
                _appBytes[appId] = appBytes + bytes;
                _appCounts[appId] = appCount + 1;
                _totalBytes += bytes;
                return true;
            }
        }

        public void Commit(string path)
        {
            var fullPath = Path.GetFullPath(path);
            lock (_gate)
            {
                if (!_reservations.Remove(fullPath, out var reservation)) return;
                var writeTime = File.Exists(fullPath) ? File.GetLastWriteTimeUtc(fullPath) : DateTime.UtcNow;
                _images[fullPath] = new CachedImage(reservation.AppId, reservation.Bytes, writeTime, IsManagedImagePath(fullPath));
            }
        }

        public void Release(string path)
        {
            var fullPath = Path.GetFullPath(path);
            lock (_gate)
            {
                if (_reservations.Remove(fullPath, out var reservation)) RemoveUsage(reservation.AppId, reservation.Bytes);
            }
        }

        public void Forget(string path)
        {
            var fullPath = Path.GetFullPath(path);
            lock (_gate)
            {
                if (_images.Remove(fullPath, out var image)) RemoveUsage(image.AppId, image.Bytes);
            }
        }

        public void RemoveUnreferencedImages(string appId, string imageDirectory, IReadOnlySet<string> referencedPaths)
        {
            var directory = Path.GetFullPath(imageDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            lock (_gate)
            {
                var stalePaths = _images.Where(pair => pair.Value.AppId == appId
                                                       && pair.Value.Managed
                                                       && pair.Key.StartsWith(directory, StringComparison.OrdinalIgnoreCase)
                                                       && !referencedPaths.Contains(pair.Key))
                    .Select(pair => pair.Key).ToArray();
                foreach (var path in stalePaths) DeleteImage(path);
            }
        }

        private void LoadExistingImages()
        {
            if (!Directory.Exists(_metadataRoot)) return;
            try
            {
                foreach (var appDirectory in Directory.EnumerateDirectories(_metadataRoot, "*", SearchOption.TopDirectoryOnly))
                {
                    var appId = Path.GetFileName(appDirectory);
                    if (!AppIdValidator.IsValid(appId)) continue;
                    var imagesDirectory = Path.Combine(appDirectory, "images");
                    if (!Directory.Exists(imagesDirectory)) continue;
                    foreach (var path in Directory.EnumerateFiles(imagesDirectory, "*", SearchOption.TopDirectoryOnly))
                    {
                        try
                        {
                            var info = new FileInfo(path);
                            if (!info.Exists) continue;
                            if (IsTemporaryImagePath(path))
                            {
                                if (DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromHours(1)) info.Delete();
                                continue;
                            }
                            if (IsManagedImagePath(path) && (info.Length < 12 || info.Length > MaximumIconBytes))
                            {
                                try
                                {
                                    info.Delete();
                                    continue;
                                }
                                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
                                {
                                    // Keep undeletable files in the budget so they block further growth.
                                }
                            }
                            _images[Path.GetFullPath(path)] = new CachedImage(appId, info.Length, info.LastWriteTimeUtc,
                                IsManagedImagePath(path));
                            _appBytes[appId] = _appBytes.GetValueOrDefault(appId) + info.Length;
                            _appCounts[appId] = _appCounts.GetValueOrDefault(appId) + 1;
                            _totalBytes += info.Length;
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                           or ArgumentException or SecurityException) { }
                    }
                    var catalogPath = Path.Combine(appDirectory, "catalog.json");
                    var catalog = AppCatalogFileStore.Read(catalogPath, appId);
                    if (!File.Exists(catalogPath) || catalog is not null)
                    {
                        // One icon per achievement: grey icons left by older versions are no longer referenced.
                        var referencedPaths = (catalog?.Achievements ?? [])
                            .Select(row => row.Icon ?? row.IconGray)
                            .Where(icon => !string.IsNullOrWhiteSpace(icon))
                            .Select(icon => Path.GetFullPath(Path.Combine(appDirectory,
                                icon!.Replace('/', Path.DirectorySeparatorChar))))
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        RemoveUnreferencedImages(appId, imagesDirectory, referencedPaths);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException) { }
        }

        private void TrimToLimits()
        {
            lock (_gate)
            {
                foreach (var appId in _appBytes.Keys.ToArray())
                {
                    var appImages = _images.Where(pair => pair.Value.AppId == appId && pair.Value.Managed)
                        .OrderBy(pair => pair.Value.LastWriteUtc).Select(pair => pair.Key).ToArray();
                    foreach (var path in appImages)
                    {
                        if (_appBytes.GetValueOrDefault(appId) <= MaximumImageCacheBytesPerApp
                            && _appCounts.GetValueOrDefault(appId) <= MaximumCachedImagesPerApp) break;
                        DeleteImage(path);
                    }
                }

                var oldestImages = _images.Where(pair => pair.Value.Managed)
                    .OrderBy(pair => pair.Value.LastWriteUtc).Select(pair => pair.Key).ToArray();
                foreach (var path in oldestImages)
                {
                    if (_totalBytes <= MaximumImageCacheBytesTotal && _images.Count <= MaximumCachedImagesTotal) break;
                    DeleteImage(path);
                }
            }
        }

        private bool DeleteOldestManagedImage(string? appId)
        {
            var oldest = _images.Where(pair => pair.Value.Managed
                                               && (appId is null || pair.Value.AppId == appId))
                .OrderBy(pair => pair.Value.LastWriteUtc).Select(pair => pair.Key).FirstOrDefault();
            return oldest is not null && DeleteImage(oldest);
        }

        private bool DeleteImage(string path)
        {
            if (!_images.TryGetValue(path, out var image)) return false;
            try
            {
                if (File.Exists(path)) File.Delete(path);
                _images.Remove(path);
                RemoveUsage(image.AppId, image.Bytes);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                return false;
            }
        }

        private void RemoveUsage(string appId, long bytes)
        {
            _totalBytes = Math.Max(0, _totalBytes - bytes);
            _appBytes[appId] = Math.Max(0, _appBytes.GetValueOrDefault(appId) - bytes);
            _appCounts[appId] = Math.Max(0, _appCounts.GetValueOrDefault(appId) - 1);
        }

        private static bool IsTemporaryImagePath(string path) =>
            Path.GetFileName(path).Contains(".tmp-", StringComparison.OrdinalIgnoreCase);

        private static bool IsManagedImagePath(string path)
        {
            var extension = Path.GetExtension(path);
            if (extension is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif" or ".img")) return false;
            var name = Path.GetFileNameWithoutExtension(path);
            return name.Length == 24 && name.All(Uri.IsHexDigit);
        }

        private sealed record CachedImage(string AppId, long Bytes, DateTime LastWriteUtc, bool Managed);
    }
}
