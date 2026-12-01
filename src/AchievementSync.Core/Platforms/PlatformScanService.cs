using System.Text;
using System.Text.Json;
using AchievementSync.Core.Metadata;
using AchievementSync.Core.Models;
using AchievementSync.Core.Scanning.PlatformAdapters;

namespace AchievementSync.Core.Platforms;

public sealed record PlatformWriteReport(int GamesWritten, int FilesWritten, int Failed, IReadOnlyList<string> Messages);

/// <summary>Writes verified Steam snapshots to the AppID metadata folder. Native platform snapshots
/// remain in memory and are read again from their configured sources on the next scan.</summary>
public sealed class PlatformSnapshotStore
{
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private readonly string _root;
    private readonly LocalAchievementCatalogCache _catalogCache;

    public PlatformSnapshotStore(string? rootDirectory = null, string? platformRootDirectory = null)
    {
        _root = Path.GetFullPath(rootDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AchievementSync", "metadata"));
        _catalogCache = new LocalAchievementCatalogCache(_root);
    }

    public string RootDirectory => _root;

    public string DirectoryFor(string platform, string gameId, string? title = null)
    {
        if (!platform.Equals("steam", StringComparison.OrdinalIgnoreCase) || !AppIdValidator.IsValid(gameId))
            throw new ArgumentException("Only verified Steam AppIDs have a local metadata directory.", nameof(gameId));
        return Path.Combine(_root, gameId);
    }

    /// <summary>Native snapshots are deliberately session-only; source files are rescanned on startup.</summary>
    public Task<IReadOnlyList<PlatformGameSnapshot>> LoadCachedSnapshotsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<PlatformGameSnapshot>>([]);
    }

    public static IReadOnlyList<PlatformGameSnapshot> MergeSnapshots(IEnumerable<PlatformGameSnapshot> snapshots)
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
                    || existing.SourcePath.StartsWith("session://", StringComparison.OrdinalIgnoreCase)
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
            if (!snapshot.Platform.Equals("steam", StringComparison.OrdinalIgnoreCase)
                || !AppIdValidator.IsValid(snapshot.GameId)) continue;
            if (snapshot.Achievements.Count == 0) continue;
            try
            {
                AppMetadataLayout.RemoveLegacyFiles(_root, snapshot.GameId);
                var directory = DirectoryFor(snapshot.Platform, snapshot.GameId, snapshot.Title);
                Directory.CreateDirectory(directory);
                var knownStates = snapshot.Achievements.Count(item => item.EarnedKnown && !string.IsNullOrWhiteSpace(item.Id));
                if (knownStates > 0)
                {
                    var states = await MergeStatesAsync(Path.Combine(directory, "achievements.json"), snapshot,
                        null, cancellationToken).ConfigureAwait(false);
                    await WriteAtomicAsync(Path.Combine(directory, "achievements.json"), states, cancellationToken).ConfigureAwait(false);
                    files++;
                }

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

public sealed record PlatformRunStatus(
    string Platform,
    string DisplayName,
    bool IsConfigured,
    string? Hint,
    int GamesFound,
    string Status,
    bool IsAvailable = true,
    string? ImportDetails = null)
{
    public string Availability => !IsAvailable ? "Unavailable" : GamesFound > 0 ? "Detected" : IsConfigured ? "Configured" : "Unavailable";
    public string ParserCapabilities => PlatformParserCapabilities.Describe(Platform);
}

public static class PlatformParserCapabilities
{
    public static string Describe(string platform) => platform.ToLowerInvariant() switch
    {
        "steam" => "UserGameStatsSchema_{AppID}.bin, UserGameStats_{user}_{AppID}.bin; userdata/{account}/{AppID}/stats/{achievements.bin|achievements.json|user_stats.bin} (Valve KV or JSON).",
        "xbox" or "gfwl" => "achievements.dat (16-byte XBLessness records) and achievements.json with recognized earned/unlocked fields.",
        "xboxpc" => "MicrosoftGame.config for installed-game matching; achievement catalog and progress from the authenticated Xbox Network API.",
        "xbox360" => "Xenia *.gpd binary profiles; recognized recomp progress in *.json, *.toml and *.tsv files.",
        "playstation" => "RPCS3 TROPCONF.SFM + TROPUSR.DAT; ShadPS4 TROP*.XML and trophy icons; Kyty trophies_*.json and supported trophy archives/configs.",
        "gog" => "Galaxy Applications/<client>/Gameplay/<user>/gameplay.db; reads the achievement SQLite table.",
        "epic" => "NemirtingasEpicEmu achievements_db.json definitions and achievements.json player state.",
        "uplay" => "Ubisoft *.spool progress and local achievement cache; optional RUNE achievements.cfg (INI/JSON); HKCU\\SOFTWARE\\LumaPlay registry values when enabled.",
        "ea" => "EADesktopVerbose.log and EADesktopVerbose.bak; parses achievement events and merges log rotation.",
        "recomp" => "PS4 TROPHY*.TRP with npbind.dat, decrypted XML/JSON and launcher logs; PS3/LADXHD JSON, XML, DAT, TXT, SAV and INI source records.",
        "switch2" or "switch2recomp" => "Optional achievements.json only (recognized earned/unlocked fields); save/profile files are not treated as achievement definitions.",
        "retroachievements" => "Official RetroAchievements Web API catalog and per-user progress; no local achievement file parser.",
        _ => "No file parser is registered for this platform."
    };
}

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
            var adapterAvailable = adapter.IsConfiguredFor(options);
            var configuredSourceAvailable = configuredSources.Any(source =>
                Directory.Exists(Environment.ExpandEnvironmentVariables(source.SourcePath)));
            var isConfigured = adapterAvailable || configuredSources.Length > 0;
            var isAvailable = adapterAvailable || configuredSourceAvailable;
            var messageStart = messages.Count;
            if (!isConfigured)
            {
                statuses.Add(new PlatformRunStatus(adapter.Platform, adapter.DisplayName, false,
                    adapter.ConfigurationHint, 0, "Not configured", IsAvailable: false));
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
                    !isAvailable ? "Configured source is unavailable"
                        : platformGameCount == 0 ? "No compatible achievement data detected" : $"{platformGameCount} game(s) detected",
                    isAvailable,
                    string.Join(" ", messages.Skip(messageStart).Distinct(StringComparer.Ordinal))));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                statuses.Add(new PlatformRunStatus(adapter.Platform, adapter.DisplayName, isConfigured, adapter.ConfigurationHint, 0,
                    $"Failed: {exception.GetType().Name}", isAvailable, exception.Message));
                messages.Add($"{adapter.DisplayName}: a malformed or unavailable source was skipped ({exception.GetType().Name}).");
            }
        }

        var write = await _store.SaveAsync(snapshots, cancellationToken).ConfigureAwait(false);
        messages.AddRange(write.Messages);
        return new PlatformScanReport(statuses, snapshots.Count, write.FilesWritten, messages)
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
