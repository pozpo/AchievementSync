using System.Text;
using System.Text.Json;
using AchievementSync.Core.Metadata;
using AchievementSync.Core.Models;
using AchievementSync.Core.Scanning.PlatformAdapters;

namespace AchievementSync.Core.Platforms;

public sealed record PlatformWriteReport(int GamesWritten, int FilesWritten, int Failed, IReadOnlyList<string> Messages);

/// <summary>Converts platform snapshots to the viewer JSON contract and writes them under the local
/// metadata folder. Steam data keeps its numeric AppID folder; every other platform uses
/// <c>_platforms/&lt;platform&gt;/&lt;id&gt;</c> so console and store ids can never overwrite Steam AppIDs.</summary>
public sealed class PlatformSnapshotStore
{
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private readonly string _root;
    private readonly string _platformRoot;
    private readonly LocalAchievementCatalogCache _catalogCache;

    public PlatformSnapshotStore(string? rootDirectory = null, string? platformRootDirectory = null)
    {
        _root = Path.GetFullPath(rootDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AchievementSync", "metadata"));
        var parent = Directory.GetParent(_root)?.FullName ?? _root;
        _platformRoot = Path.GetFullPath(platformRootDirectory ?? Path.Combine(parent, "metadata_platforms"));
        _catalogCache = new LocalAchievementCatalogCache(_root);
    }

    public string RootDirectory => _root;
    public string PlatformRootDirectory => _platformRoot;

    public string DirectoryFor(string platform, string gameId, string? title = null)
    {
        return platform.Equals("steam", StringComparison.OrdinalIgnoreCase) && IsNumericId(Sanitize(gameId))
            ? Path.Combine(_root, Sanitize(gameId))
            : Path.Combine(_platformRoot, Sanitize(platform), PlatformGameIdentity.CreateRepositorySegment(platform, gameId));
    }

    public async Task<IReadOnlyList<PlatformGameSnapshot>> LoadCachedSnapshotsAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshots = new List<PlatformGameSnapshot>();
        if (!Directory.Exists(_platformRoot)) return snapshots;

        string[] platformDirectories;
        try { platformDirectories = Directory.GetDirectories(_platformRoot); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return snapshots; }

        foreach (var platformDirectory in platformDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var platform = Path.GetFileName(platformDirectory);
            string[] gameDirectories;
            try { gameDirectories = Directory.GetDirectories(platformDirectory); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { continue; }
            foreach (var gameDirectory in gameDirectories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var infoPath = Path.Combine(gameDirectory, "game-info.json");
                    var statePath = Path.Combine(gameDirectory, "achievements.json");
                    var definitionPath = Path.Combine(gameDirectory, "achievement-definitions.json");
                    if (!File.Exists(infoPath)) continue;
                    var info = JsonSerializer.Deserialize<PlatformGameInfo>(
                        await File.ReadAllTextAsync(infoPath, cancellationToken).ConfigureAwait(false),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (info is null || string.IsNullOrWhiteSpace(info.GameId)) continue;

                    var achievements = new Dictionary<string, PlatformAchievement>(StringComparer.OrdinalIgnoreCase);
                    if (File.Exists(definitionPath))
                    {
                        var definitions = JsonSerializer.Deserialize<PlatformAchievementDefinition[]>(
                            await File.ReadAllTextAsync(definitionPath, cancellationToken).ConfigureAwait(false),
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
                        foreach (var definition in definitions.Where(item => !string.IsNullOrWhiteSpace(item.Id)))
                        {
                            achievements[definition.Id] = new PlatformAchievement(
                                definition.Id, definition.Name, definition.Description,
                                IconPath: definition.IconPath, IconGrayPath: definition.IconGrayPath,
                                TrophyType: definition.TrophyType, RarityPercent: definition.RarityPercent,
                                Hidden: definition.Hidden, EarnedKnown: false);
                        }
                    }

                    if (File.Exists(statePath))
                    {
                        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(statePath, cancellationToken)
                            .ConfigureAwait(false), new JsonDocumentOptions { MaxDepth = 64 });
                        if (document.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var property in document.RootElement.EnumerateObject())
                            {
                                if (property.Value.ValueKind != JsonValueKind.Object
                                    || !property.Value.TryGetProperty("earned", out var earnedElement)
                                    || SteamAppIdResolver.NormalizeEarnedFlag(earnedElement) is not { } earned) continue;
                                var earnedTime = property.Value.TryGetProperty("earned_time", out var timeElement)
                                    ? SteamAppIdResolver.NormalizeUnixSeconds(timeElement)
                                    : 0;
                                var definition = achievements.TryGetValue(property.Name, out var existing) ? existing : null;
                                achievements[property.Name] = new PlatformAchievement(
                                    property.Name,
                                    definition?.Name,
                                    definition?.Description,
                                    earned,
                                    earned ? earnedTime : 0,
                                    definition?.IconPath,
                                    definition?.IconGrayPath,
                                    definition?.TrophyType,
                                    definition?.RarityPercent,
                                    definition?.Hidden ?? false,
                                    EarnedKnown: true);
                            }
                        }
                    }

                    if (achievements.Count == 0) continue;
                    snapshots.Add(new PlatformGameSnapshot(
                        info.Platform,
                        info.GameId,
                        info.Title,
                        !string.IsNullOrWhiteSpace(info.SourcePath)
                            && (File.Exists(Environment.ExpandEnvironmentVariables(info.SourcePath))
                                || Directory.Exists(Environment.ExpandEnvironmentVariables(info.SourcePath)))
                            ? Environment.ExpandEnvironmentVariables(info.SourcePath)
                            : $"local-cache://metadata_platforms/{Path.GetFileName(platformDirectory)}/{Path.GetFileName(gameDirectory)}",
                        achievements.Values.OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray(),
                        "local-cache")
                    {
                        InstallPath = info.InstallPath,
                        SavePath = info.SavePath,
                        ResolvedSteamAppId = AppIdValidator.IsValid(info.ResolvedSteamAppId) ? info.ResolvedSteamAppId : null,
                        HasCompleteCatalog = info.HasCompleteCatalog,
                        DefinitionSourcePath = info.DefinitionSourcePath,
                        ProgressSourcePath = info.ProgressSourcePath,
                        ConfiguredSourceId = info.ConfiguredSourceId
                    });
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                                                   or NotSupportedException or System.Security.SecurityException)
                {
                    // One partial or corrupt local snapshot must not hide other cached games.
                }
            }
        }
        return MergeCachedSnapshots(snapshots);
    }

    private static IReadOnlyList<PlatformGameSnapshot> MergeCachedSnapshots(IEnumerable<PlatformGameSnapshot> snapshots)
    {
        var merged = new Dictionary<string, PlatformGameSnapshot>(StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
        {
            if (!PlatformGameIdentityKey(snapshot.Platform, snapshot.GameId, out var key)) continue;
            if (!merged.TryGetValue(key, out var existing))
            {
                merged[key] = snapshot;
                continue;
            }

            var achievements = existing.Achievements.ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var incoming in snapshot.Achievements)
            {
                if (!achievements.TryGetValue(incoming.Id, out var previous))
                {
                    achievements[incoming.Id] = incoming;
                    continue;
                }
                var earned = previous.EarnedKnown && previous.Earned || incoming.EarnedKnown && incoming.Earned;
                var known = previous.EarnedKnown || incoming.EarnedKnown;
                var time = earned ? EarliestKnownTime(
                    previous.EarnedKnown && previous.Earned ? previous.EarnedTimeUnix : 0,
                    incoming.EarnedKnown && incoming.Earned ? incoming.EarnedTimeUnix : 0) : 0;
                achievements[incoming.Id] = previous with
                {
                    Name = previous.Name ?? incoming.Name,
                    Description = previous.Description ?? incoming.Description,
                    Earned = earned,
                    EarnedTimeUnix = time,
                    EarnedKnown = known,
                    IconPath = previous.IconPath ?? incoming.IconPath,
                    IconGrayPath = previous.IconGrayPath ?? incoming.IconGrayPath,
                    TrophyType = previous.TrophyType ?? incoming.TrophyType,
                    RarityPercent = previous.RarityPercent ?? incoming.RarityPercent,
                    Hidden = previous.Hidden || incoming.Hidden
                };
            }

            merged[key] = existing with
            {
                Title = existing.Title ?? snapshot.Title,
                SourcePath = existing.SourcePath.StartsWith("local-cache://", StringComparison.OrdinalIgnoreCase)
                    ? snapshot.SourcePath
                    : existing.SourcePath,
                InstallPath = existing.InstallPath ?? snapshot.InstallPath,
                SavePath = existing.SavePath ?? snapshot.SavePath,
                ResolvedSteamAppId = existing.ResolvedSteamAppId ?? snapshot.ResolvedSteamAppId,
                DefinitionSourcePath = existing.DefinitionSourcePath ?? snapshot.DefinitionSourcePath,
                ProgressSourcePath = existing.ProgressSourcePath ?? snapshot.ProgressSourcePath,
                ConfiguredSourceId = existing.ConfiguredSourceId ?? snapshot.ConfiguredSourceId,
                HasCompleteCatalog = existing.HasCompleteCatalog || snapshot.HasCompleteCatalog,
                Achievements = achievements.Values.OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray()
            };
        }
        return merged.Values.OrderBy(item => item.Platform, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.GameId, StringComparer.OrdinalIgnoreCase).ToArray();

        static bool PlatformGameIdentityKey(string platform, string gameId, out string key)
        {
            try
            {
                key = PlatformGameIdentity.CreateKey(platform, gameId);
                return true;
            }
            catch (ArgumentException)
            {
                key = string.Empty;
                return false;
            }
        }
    }

    public async Task<PlatformWriteReport> SaveAsync(IReadOnlyList<PlatformGameSnapshot> snapshots,
        CancellationToken cancellationToken = default)
    {
        var written = 0;
        var files = 0;
        var failed = 0;
        var messages = new List<string>();
        foreach (var snapshot in snapshots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot.Achievements.Count == 0) continue;
            try
            {
                if (snapshot.Platform.Equals("steam", StringComparison.OrdinalIgnoreCase) && IsNumericId(snapshot.GameId))
                    AppMetadataLayout.RemoveLegacyFiles(_root, snapshot.GameId);
                var directory = DirectoryFor(snapshot.Platform, snapshot.GameId, snapshot.Title);
                Directory.CreateDirectory(directory);
                var legacyDirectory = Path.Combine(_platformRoot, Sanitize(snapshot.Platform), BuildGameIdentity(snapshot.Title, snapshot.GameId));
                var previousLegacyState = new[]
                {
                    Path.Combine(legacyDirectory, "achievements.json"),
                    Path.Combine(_root, "_platforms", Sanitize(snapshot.Platform), Sanitize(snapshot.GameId), "achievements.json")
                }.FirstOrDefault(File.Exists);
                var knownStates = snapshot.Achievements.Count(item => item.EarnedKnown && !string.IsNullOrWhiteSpace(item.Id));
                if (knownStates > 0)
                {
                    var states = await MergeStatesAsync(Path.Combine(directory, "achievements.json"), snapshot,
                        previousLegacyState, cancellationToken).ConfigureAwait(false);
                    await WriteAtomicAsync(Path.Combine(directory, "achievements.json"), states, cancellationToken).ConfigureAwait(false);
                    files++;
                }

                var achievementDefinitions = snapshot.Achievements
                    .Where(item => !string.IsNullOrWhiteSpace(item.Id))
                    .Select(item => new PlatformAchievementDefinition(
                        item.Id, item.Name, item.Description, item.IconPath, item.IconGrayPath,
                        item.TrophyType, item.RarityPercent, item.Hidden))
                    .ToArray();
                if (achievementDefinitions.Length > 0)
                {
                    var definitionsPath = Path.Combine(directory, "achievement-definitions.json");
                    var mergedDefinitions = await MergeDefinitionsAsync(definitionsPath, achievementDefinitions, cancellationToken,
                            Path.Combine(legacyDirectory, "achievement-definitions.json"))
                        .ConfigureAwait(false);
                    var definitionBytes = JsonSerializer.SerializeToUtf8Bytes(mergedDefinitions, JsonOptions);
                    await WriteAtomicAsync(definitionsPath, definitionBytes, cancellationToken)
                        .ConfigureAwait(false);
                    files++;
                }
                var infoPath = Path.Combine(directory, "game-info.json");
                var info = await MergeGameInfoAsync(infoPath, snapshot, cancellationToken).ConfigureAwait(false);
                await WriteAtomicAsync(infoPath, info, cancellationToken).ConfigureAwait(false);
                files++;
                written++;

                if (snapshot.Platform.Equals("steam", StringComparison.OrdinalIgnoreCase)
                    && AppIdValidator.IsValid(snapshot.GameId))
                {
                    var definitions = snapshot.Achievements
                        .Where(item => !string.IsNullOrWhiteSpace(item.Id))
                        .Select(item => new AchievementRecord(
                            item.Id,
                            item.Name,
                            item.Description,
                            IsUnlocked: null,
                            UnlockTimeUnix: null,
                            IconUri: item.IconPath,
                            TrophyType: item.TrophyType,
                            LockedIconUri: item.IconGrayPath))
                        .ToArray();
                    if (definitions.Length > 0)
                    {
                        try
                        {
                            var catalog = new ParsedProfile(
                                snapshot.GameId,
                                "Steam appcache achievement schema",
                                snapshot.SourcePath,
                                DateTimeOffset.UtcNow,
                                definitions,
                                HasCompleteCatalog: true,
                                Title: snapshot.Title);
                            await _catalogCache.CacheCatalogAsync(snapshot.GameId, catalog, cancellationToken,
                                source: "steam-appcache").ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or HttpRequestException
                                                           or JsonException or NotSupportedException or System.Security.SecurityException)
                        {
                            messages.Add($"Steam: achievement art for AppID {snapshot.GameId} could not be cached ({exception.GetType().Name}).");
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                failed++;
                messages.Add($"{snapshot.Platform}: a local snapshot could not be written ({exception.GetType().Name}).");
            }
        }

        return new PlatformWriteReport(written, files, failed, messages);
    }

    private static async Task<byte[]> MergeStatesAsync(string path, PlatformGameSnapshot snapshot, string? legacyPath,
        CancellationToken cancellationToken)
    {
        var merged = new SortedDictionary<string, PlatformAchievementState>(StringComparer.OrdinalIgnoreCase);
        var existingPath = File.Exists(path) ? path : legacyPath;
        if (!string.IsNullOrWhiteSpace(existingPath) && File.Exists(existingPath))
        {
            try
            {
                await using var stream = new FileStream(existingPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                    MaxDepth = 64
                }, cancellationToken).ConfigureAwait(false);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (property.Value.ValueKind != JsonValueKind.Object) continue;
                        bool? earned = null;
                        long earnedTime = 0;
                        foreach (var field in property.Value.EnumerateObject())
                        {
                            if (field.NameEquals("earned")) earned = SteamAppIdResolver.NormalizeEarnedFlag(field.Value);
                            else if (field.NameEquals("earned_time")) earnedTime = SteamAppIdResolver.NormalizeUnixSeconds(field.Value);
                        }
                        if (earned.HasValue)
                            merged[property.Name] = new PlatformAchievementState(earned.Value, earned.Value ? earnedTime : 0);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                // A malformed existing file is replaced by the freshly converted snapshot.
            }
        }

        foreach (var achievement in snapshot.Achievements.Where(item => item.EarnedKnown))
        {
            if (string.IsNullOrWhiteSpace(achievement.Id)) continue;
            if (merged.TryGetValue(achievement.Id, out var existing))
            {
                var earned = existing.Earned || achievement.Earned;
                var incomingTime = achievement.Earned ? achievement.EarnedTimeUnix : 0;
                var earnedTime = !earned ? 0 : existing.Earned && achievement.Earned
                    ? EarliestKnownTime(existing.EarnedTime, incomingTime)
                    : Math.Max(existing.Earned ? existing.EarnedTime : 0, incomingTime);
                merged[achievement.Id] = new PlatformAchievementState(
                    earned,
                    earnedTime);
            }
            else
            {
                merged[achievement.Id] = new PlatformAchievementState(achievement.Earned, achievement.EarnedTimeUnix);
            }
        }

        return JsonSerializer.SerializeToUtf8Bytes(merged, JsonOptions);
    }

    private static async Task<IReadOnlyList<PlatformAchievementDefinition>> MergeDefinitionsAsync(
        string path,
        IReadOnlyList<PlatformAchievementDefinition> incoming,
        CancellationToken cancellationToken,
        string? legacyPath = null)
    {
        var merged = new Dictionary<string, PlatformAchievementDefinition>(StringComparer.OrdinalIgnoreCase);
        var existingPath = File.Exists(path) ? path : legacyPath;
        if (!string.IsNullOrWhiteSpace(existingPath) && File.Exists(existingPath))
        {
            try
            {
                var existing = JsonSerializer.Deserialize<PlatformAchievementDefinition[]>(
                    await File.ReadAllTextAsync(existingPath, cancellationToken).ConfigureAwait(false),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
                foreach (var definition in existing.Where(item => !string.IsNullOrWhiteSpace(item.Id)))
                    merged[definition.Id] = definition;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                                               or NotSupportedException or System.Security.SecurityException)
            {
                // Keep scanning; the new snapshot can still restore the current definitions.
            }
        }

        foreach (var definition in incoming.Where(item => !string.IsNullOrWhiteSpace(item.Id)))
        {
            if (!merged.TryGetValue(definition.Id, out var previous))
            {
                merged[definition.Id] = definition;
                continue;
            }

            merged[definition.Id] = definition with
            {
                Name = definition.Name ?? previous.Name,
                Description = definition.Description ?? previous.Description,
                IconPath = definition.IconPath ?? previous.IconPath,
                IconGrayPath = definition.IconGrayPath ?? previous.IconGrayPath,
                TrophyType = definition.TrophyType ?? previous.TrophyType,
                RarityPercent = definition.RarityPercent ?? previous.RarityPercent,
                Hidden = definition.Hidden || previous.Hidden
            };
        }

        return merged.Values.OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static async Task<byte[]> MergeGameInfoAsync(
        string path,
        PlatformGameSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        PlatformGameInfo? previous = null;
        if (File.Exists(path))
        {
            try
            {
                previous = JsonSerializer.Deserialize<PlatformGameInfo>(
                    await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                                               or NotSupportedException or System.Security.SecurityException)
            {
                // A fresh adapter snapshot can reconstruct the game-info record.
            }
        }

        var sourcePath = snapshot.SourcePath.StartsWith("local-cache://", StringComparison.OrdinalIgnoreCase)
            ? previous?.SourcePath
            : snapshot.SourcePath;
        var info = new PlatformGameInfo(
            snapshot.Platform,
            snapshot.GameId,
            snapshot.Title ?? previous?.Title,
            sourcePath ?? previous?.SourcePath,
            snapshot.InstallPath ?? previous?.InstallPath,
            snapshot.SavePath ?? previous?.SavePath,
            AppIdValidator.IsValid(snapshot.ResolvedSteamAppId)
                ? snapshot.ResolvedSteamAppId
                : previous?.ResolvedSteamAppId,
            snapshot.HasCompleteCatalog || (previous?.HasCompleteCatalog ?? false),
            snapshot.DefinitionSourcePath ?? previous?.DefinitionSourcePath,
            snapshot.ProgressSourcePath ?? previous?.ProgressSourcePath,
            snapshot.ConfiguredSourceId ?? previous?.ConfiguredSourceId);
        return JsonSerializer.SerializeToUtf8Bytes(info, JsonOptions);
    }

    private static async Task WriteAtomicAsync(string path, byte[] contents, CancellationToken cancellationToken)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(contents, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
            builder.Append(char.IsLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_');
        var result = builder.ToString().Trim('.', ' ');
        return string.IsNullOrWhiteSpace(result) ? "unknown" : result;
    }

    private static long EarliestKnownTime(long left, long right) =>
        left > 0 && right > 0 ? Math.Min(left, right) : Math.Max(left, right);

    private static string BuildGameIdentity(string? title, string gameId)
    {
        var titlePart = Sanitize(string.IsNullOrWhiteSpace(title) ? "Game" : title.Trim());
        var idPart = Sanitize(gameId);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(gameId))).ToLowerInvariant()[..8];
        return $"{titlePart}--{idPart}--{hash}";
    }

    private static bool IsNumericId(string value) => value.Length > 0 && value.All(char.IsAsciiDigit);
}

public sealed record PlatformAchievementDefinition(
    string Id,
    string? Name,
    string? Description,
    string? IconPath,
    string? IconGrayPath,
    string? TrophyType,
    double? RarityPercent,
    bool Hidden);

public sealed record PlatformGameInfo(
    string Platform,
    string GameId,
    string? Title,
    string? SourcePath = null,
    string? InstallPath = null,
    string? SavePath = null,
    string? ResolvedSteamAppId = null,
    bool HasCompleteCatalog = false,
    string? DefinitionSourcePath = null,
    string? ProgressSourcePath = null,
    string? ConfiguredSourceId = null);

public sealed record PlatformRunStatus(
    string Platform,
    string DisplayName,
    bool IsConfigured,
    string? Hint,
    int GamesFound,
    string Status);

public sealed record PlatformScanReport(
    IReadOnlyList<PlatformRunStatus> Platforms,
    int GamesConverted,
    int FilesWritten,
    IReadOnlyList<string> Messages)
{
    public IReadOnlyList<PlatformGameSnapshot> Snapshots { get; init; } = [];
}

/// <summary>Runs every registered platform data adapter and writes the converted viewer JSON.</summary>
public sealed class PlatformScanService
{
    private readonly List<PlatformDataAdapter> _adapters = [];
    private readonly PlatformSnapshotStore _store;

    public PlatformScanService(PlatformSnapshotStore? store = null)
    {
        _store = store ?? new PlatformSnapshotStore();
    }

    public IReadOnlyList<PlatformDataAdapter> Adapters => _adapters;

    public Task<IReadOnlyList<PlatformGameSnapshot>> LoadCachedSnapshotsAsync(
        CancellationToken cancellationToken = default) => _store.LoadCachedSnapshotsAsync(cancellationToken);

    public Task<PlatformWriteReport> SaveRestoredSnapshotAsync(
        PlatformGameSnapshot snapshot, CancellationToken cancellationToken = default) =>
        _store.SaveAsync([snapshot], cancellationToken);

    public string SnapshotDirectoryFor(PlatformGameSnapshot snapshot) =>
        _store.DirectoryFor(snapshot.Platform, snapshot.GameId, snapshot.Title);

    public void Register(PlatformDataAdapter adapter)
    {
        if (_adapters.All(item => !string.Equals(item.Platform, adapter.Platform, StringComparison.OrdinalIgnoreCase)))
            _adapters.Add(adapter);
    }

    public async Task<PlatformScanReport> ScanAsync(PlatformSourceOptions? options = null,
        IReadOnlyCollection<string>? onlyPlatforms = null,
        CancellationToken cancellationToken = default)
    {
        options ??= PlatformSourceOptions.CreateDefault();
        var statuses = new List<PlatformRunStatus>();
        var snapshots = new List<PlatformGameSnapshot>();
        var messages = new List<string>();
        foreach (var adapter in _adapters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (onlyPlatforms is not null && onlyPlatforms.Count > 0
                && !onlyPlatforms.Contains(adapter.Platform, StringComparer.OrdinalIgnoreCase)) continue;
            var configuredSources = options.ConfiguredGameSources
                .Where(source => string.Equals(source.Platform, adapter.Platform, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(source.SourcePath))
                .ToArray();
            var isConfigured = adapter.IsConfiguredFor(options)
                || configuredSources.Any(source => Directory.Exists(Environment.ExpandEnvironmentVariables(source.SourcePath)));
            if (!isConfigured)
            {
                statuses.Add(new PlatformRunStatus(adapter.Platform, adapter.DisplayName, false,
                    adapter.ConfigurationHint, 0, "Not configured"));
                continue;
            }

            try
            {
                var collected = adapter.IsConfiguredFor(options)
                    ? await adapter.CollectAsync(options, cancellationToken).ConfigureAwait(false)
                    : new PlatformCollectResult(adapter.Platform, [], []);
                snapshots.AddRange(collected.Games);
                messages.AddRange(collected.Messages);
                foreach (var source in configuredSources)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sourcePath = Environment.ExpandEnvironmentVariables(source.SourcePath);
                    if (!Directory.Exists(sourcePath))
                    {
                        messages.Add($"{adapter.DisplayName}: configured source folder is unavailable: {Path.GetFileName(sourcePath)}.");
                        continue;
                    }
                    try
                    {
                        var sourceOptions = options.ForConfiguredGameSource(source);
                        var sourceResult = await adapter.CollectAsync(sourceOptions, cancellationToken).ConfigureAwait(false);
                        var selected = sourceResult.Games
                            .Where(game => IsWithinSource(game.SourcePath, sourcePath) || sourceResult.Games.Count == 1)
                            .Select(game => ApplyConfiguredSource(game, source))
                            .ToArray();
                        snapshots.AddRange(selected);
                        messages.AddRange(sourceResult.Messages);
                        if (selected.Length == 0)
                            messages.Add($"{adapter.DisplayName}: no game data matched configured folder {Path.GetFileName(sourcePath)}.");
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception exception)
                    {
                        messages.Add($"{adapter.DisplayName}: configured folder was skipped ({exception.GetType().Name}).");
                    }
                }
                var platformGameCount = snapshots.Count(snapshot => string.Equals(snapshot.Platform, adapter.Platform, StringComparison.OrdinalIgnoreCase));
                statuses.Add(new PlatformRunStatus(adapter.Platform, adapter.DisplayName, isConfigured, adapter.ConfigurationHint,
                    platformGameCount,
                    platformGameCount == 0 ? "No local achievement data found" : $"{platformGameCount} game(s) converted"));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                statuses.Add(new PlatformRunStatus(adapter.Platform, adapter.DisplayName, isConfigured, adapter.ConfigurationHint, 0,
                    $"Failed: {exception.GetType().Name}"));
                messages.Add($"{adapter.DisplayName}: a malformed or unavailable source was skipped ({exception.GetType().Name}).");
            }
        }

        var write = await _store.SaveAsync(snapshots, cancellationToken).ConfigureAwait(false);
        messages.AddRange(write.Messages);
        return new PlatformScanReport(statuses, write.GamesWritten, write.FilesWritten, messages)
        {
            Snapshots = snapshots
        };
    }

    private static PlatformGameSnapshot ApplyConfiguredSource(PlatformGameSnapshot snapshot, ConfiguredPlatformGameSource source)
    {
        var gameId = string.IsNullOrWhiteSpace(source.NativeGameId) ? snapshot.GameId : source.NativeGameId.Trim();
        return snapshot with
        {
            GameId = gameId,
            Title = string.IsNullOrWhiteSpace(source.Title) ? snapshot.Title : source.Title.Trim(),
            InstallPath = ExpandOptional(source.InstallPath) ?? snapshot.InstallPath,
            SavePath = ExpandOptional(source.SavePath) ?? snapshot.SavePath,
            DefinitionSourcePath = snapshot.DefinitionSourcePath ?? snapshot.SourcePath,
            ProgressSourcePath = snapshot.ProgressSourcePath ?? snapshot.SourcePath,
            ConfiguredSourceId = source.Id
        };

        static string? ExpandOptional(string? path) => string.IsNullOrWhiteSpace(path)
            ? null
            : Environment.ExpandEnvironmentVariables(path);
    }

    private static bool IsWithinSource(string sourcePath, string configuredPath)
    {
        if (sourcePath.StartsWith("local-cache://", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var source = Path.GetFullPath(sourcePath);
            var root = Path.GetFullPath(configuredPath);
            var relative = Path.GetRelativePath(root, source);
            return relative == "." || (!Path.IsPathRooted(relative)
                && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
