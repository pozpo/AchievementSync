using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AchievementSync.Core.Metadata;

namespace AchievementSync.Core.Enabler;

public enum EnablerTarget
{
    SteamEmulator,
    SteamColdClient,
    SteamColdLoaderWithRegularEmulator,
    UplayR2,
    UplayR1,
    UplayLumaPlay,
    EpicEmulator,
    GogUniverseLan,
    EaOrigin
}

public sealed record EnablerDetection(
    string GameDirectory,
    string? Executable,
    string? SteamAppId,
    EnablerTarget SuggestedTarget,
    IReadOnlyList<string> Evidence,
    string? LoaderDirectory = null,
    IReadOnlyList<EnablerTarget>? DetectedTargets = null,
    bool RequiresTargetSelection = false);

public sealed record EnablerPlanItem(
    string Kind,
    string Destination,
    string? Source,
    byte[]? Content,
    string Description);

public sealed record EnablerPlan(
    EnablerDetection Detection,
    EnablerTarget Target,
    string? MetadataGameId,
    IReadOnlyList<EnablerPlanItem> Items,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string> Blockers);

public enum EnablerApplyStatus
{
    Succeeded,
    CompletedWithWarnings,
    PartiallyApplied,
    Failed,
    RolledBack
}

public sealed record EnablerApplyResult(
    int FilesWritten,
    int FilesSkipped,
    IReadOnlyList<string> Messages,
    EnablerApplyStatus Status = EnablerApplyStatus.Succeeded,
    int FilesFailed = 0);
public sealed record EnablerGeneratorRefreshResult(bool Attempted, bool Succeeded, string Message);

/// <summary>Native, PowerShell-free Achievement Enabler. Detects how a game is distributed, then
/// prepares the emulator configuration and copies bundled payload files from the local adapter
/// archive. Existing files are backed up once as <c>.achievementsync-backup</c> before replacement.</summary>
public sealed class AchievementEnablerService
{
    private static readonly UTF8Encoding Utf8WithoutBom = new(false);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Regex NumericSteamId = new(@"^[1-9][0-9]{0,9}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SafeGameId = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> ApplyLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> JokerWatchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _adaptersRoot;
    private readonly string _metadataRoot;
    private readonly string _universeLanDataRoot;
    private readonly string _localAppDataRoot;
    private readonly string _applicationDataRoot;
    private readonly string _desktopDirectory;

    public AchievementEnablerService(string? adaptersRoot = null, string? metadataRoot = null, string? universeLanDataRoot = null,
        string? localAppDataRoot = null, string? applicationDataRoot = null, string? desktopDirectory = null)
    {
        _adaptersRoot = ResolveAdaptersRoot(adaptersRoot);
        _localAppDataRoot = Path.GetFullPath(localAppDataRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        _applicationDataRoot = Path.GetFullPath(applicationDataRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        _desktopDirectory = Path.GetFullPath(desktopDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        _metadataRoot = Path.GetFullPath(metadataRoot ?? Path.Combine(
            _localAppDataRoot, "AchievementSync", "metadata"));
        _universeLanDataRoot = Path.GetFullPath(universeLanDataRoot ?? Path.Combine(_localAppDataRoot, "UniverseLAN"));
    }

    public string AdaptersRoot => _adaptersRoot;

    private static string ResolveAdaptersRoot(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured)) return Path.GetFullPath(configured);
        var baseDirectory = AppContext.BaseDirectory;
        foreach (var candidate in new[] { Path.Combine(baseDirectory, "adapters"), @"C:\AchievementSync\adapters" })
            if (Directory.Exists(candidate)) return candidate;
        return Path.Combine(baseDirectory, "adapters");
    }

    public EnablerDetection Detect(string gamePathOrExecutable) =>
        DetectAsync(gamePathOrExecutable).GetAwaiter().GetResult();

    public Task<EnablerDetection> DetectAsync(string gamePathOrExecutable) =>
        DetectAsync(gamePathOrExecutable, explicitExecutablePath: null);

    public async Task<EnablerDetection> DetectAsync(string gamePathOrExecutable, string? explicitExecutablePath)
    {
        var full = Path.GetFullPath(gamePathOrExecutable);
        var isFile = File.Exists(full) && !Directory.Exists(full);
        var executable = !string.IsNullOrWhiteSpace(explicitExecutablePath) && File.Exists(explicitExecutablePath)
            ? Path.GetFullPath(explicitExecutablePath)
            : (isFile ? full : null);
        var originalRoot = isFile ? Path.GetDirectoryName(full)! : full;
        var directory = originalRoot;
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);

        var evidence = new List<string>();

        // Scan once, retaining the selected root even when a loader DLL lives below it.
        var allFiles = SafeEnumerateFiles(originalRoot);
        var files = allFiles.Select(Path.GetFileName).Where(name => name is not null).Select(name => name!).ToList();
        bool Has(string name) => files.Contains(name, StringComparer.OrdinalIgnoreCase);
        bool HasAny(params string[] names) => names.Any(Has);
        var steamApiFiles = allFiles.Where(file => Path.GetFileName(file).Equals("steam_api.dll", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(file).Equals("steam_api64.dll", StringComparison.OrdinalIgnoreCase)).ToArray();
        var hasSteam = steamApiFiles.Length > 0;
        var hasR2 = HasAny("upc_r2_loader.dll", "upc_r2_loader64.dll", "uplay_r2_loader.dll", "uplay_r2_loader64.dll");
        var hasR1 = HasAny("upc_r1_loader.dll", "upc_r1_loader64.dll", "uplay_r1_loader.dll", "uplay_r1_loader64.dll", "upc_r1.dll", "UbisoftGameLauncher64_Load.dll");
        var galaxyFiles = allFiles.Where(file => Path.GetFileName(file).Equals("Galaxy.dll", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(file).Equals("Galaxy64.dll", StringComparison.OrdinalIgnoreCase)).ToArray();
        var rootPrefix = Path.GetFullPath(originalRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var gogInfoFiles = allFiles.Where(file => file.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetDirectoryName(file), originalRoot, StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(file).StartsWith("goggame-", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(file).EndsWith(".info", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var hasGog = gogInfoFiles.Length > 0 && galaxyFiles.Length > 0;
        var hasEpicStore = Directory.Exists(Path.Combine(originalRoot, ".egstore"));
        var hasEpicSdk = HasAny("EOSSDK-Win64-Shipping.dll", "EOSSDK-Win32-Shipping.dll");
        var hasEpic = hasEpicStore || hasEpicSdk;
        var hasEa = File.Exists(Path.Combine(originalRoot, "__Installer", "installerdata.xml"))
            || File.Exists(Path.Combine(originalRoot, "installerdata.xml"));
        var hasLumaPlay = HasAny("LumaPlay_x64.exe", "LumaPlay_x86.exe")
            || Directory.Exists(Path.Combine(originalRoot, "LumaPlayFiles"));

        var detectedTargets = new List<EnablerTarget>();
        if (hasLumaPlay) detectedTargets.Add(EnablerTarget.UplayLumaPlay);
        if (hasR2) detectedTargets.Add(EnablerTarget.UplayR2);
        if (hasR1) detectedTargets.Add(EnablerTarget.UplayR1);
        if (hasGog) detectedTargets.Add(EnablerTarget.GogUniverseLan);
        if (hasEpic) detectedTargets.Add(EnablerTarget.EpicEmulator);
        if (hasEa) detectedTargets.Add(EnablerTarget.EaOrigin);
        if (hasSteam) detectedTargets.Add(EnablerTarget.SteamEmulator);

        // GOG's root goggame-*.info manifest separates GOG installs from Galaxy
        // SDK DLLs shipped by Steam/Epic games for cross-play.
        var strongTargets = new List<EnablerTarget>();
        if (hasR1) strongTargets.Add(EnablerTarget.UplayR1);
        if (hasR2) strongTargets.Add(EnablerTarget.UplayR2);
        if (hasEa) strongTargets.Add(EnablerTarget.EaOrigin);
        if (hasEpicStore) strongTargets.Add(EnablerTarget.EpicEmulator);
        if (hasLumaPlay) strongTargets.Add(EnablerTarget.UplayLumaPlay);
        var requiresTargetSelection = !hasGog && detectedTargets.Distinct().Count() > 1;

        EnablerTarget target;
        if (hasGog)
        {
            target = EnablerTarget.GogUniverseLan;
            evidence.Add($"GOG installation manifest ({Path.GetFileName(gogInfoFiles[0])}) and Galaxy library were found.");
            if (hasSteam || hasEpic) evidence.Add("Steam/Epic libraries were also found; the GOG manifest identifies this as a GOG installation.");
        }
        else if (requiresTargetSelection)
        {
            target = strongTargets.FirstOrDefault();
            if (target == default && !strongTargets.Contains(default)) target = detectedTargets[0];
            evidence.Add("Multiple platform markers were found. Choose the applicable emulator before planning: "
                + string.Join(", ", detectedTargets.Distinct().Select(TargetDisplayName)) + ".");
        }
        else if (hasR2)
        {
            target = EnablerTarget.UplayR2;
            evidence.Add("Ubisoft Connect R2 loader found.");
        }
        else if (hasR1)
        {
            target = EnablerTarget.UplayR1;
            evidence.Add("Ubisoft Connect R1 loader found.");
        }
        else if (hasLumaPlay)
        {
            target = EnablerTarget.UplayLumaPlay;
            evidence.Add("Existing LumaPlay files found.");
        }
        else if (hasEa)
        {
            target = EnablerTarget.EaOrigin;
            evidence.Add("EA/Origin installerdata.xml marker found in the selected game root.");
        }
        else if (hasSteam)
        {
            target = EnablerTarget.SteamEmulator;
            evidence.Add(hasEpic
                ? "Steam API library found. An EOS SDK library is also present; Steam is selected unless you choose Epic manually."
                : "Steam API library found; regular Steam emulator is selected.");
        }
        else if (hasEpic)
        {
            target = EnablerTarget.EpicEmulator;
            evidence.Add(hasEpicStore ? "Epic Games .egstore metadata found." : "Epic EOS SDK library found.");
        }
        else
        {
            target = EnablerTarget.SteamEmulator;
            evidence.Add("No platform-specific marker was found; Steam regular emulator is the default option.");
        }

        if (steamApiFiles.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
            evidence.Add("Steam API libraries are present in multiple folders; the executable selection will determine placement.");

        // Auto-discover game executable if a folder was selected (needed by ColdClient, Epic, GOG, EA)
        if (executable is null)
        {
            var candidates = FindCandidateExecutables(originalRoot, target);
            if (candidates.Count > 0)
            {
                executable = candidates[0];
                evidence.Add(candidates.Count == 1
                    ? $"Game executable auto-selected: '{Path.GetRelativePath(originalRoot, executable)}'."
                    : $"Found {candidates.Count} executable(s); auto-selected '{Path.GetRelativePath(originalRoot, executable)}' (you can change it in Game executable).");
            }
        }
        else
        {
            evidence.Add($"Selected game executable: '{Path.GetFileName(executable)}'.");
        }

        var loaderDirectory = originalRoot;
        var exeDirectory = executable is null ? null : Path.GetDirectoryName(executable);
        var detectedLoader = target switch
        {
            EnablerTarget.SteamEmulator => steamApiFiles.FirstOrDefault(file => string.Equals(Path.GetDirectoryName(file), exeDirectory, StringComparison.OrdinalIgnoreCase))
                ?? (steamApiFiles.Length == 1 ? steamApiFiles[0] : null),
            EnablerTarget.UplayR1 => FindExistingLoader(originalRoot, executable, ["upc_r1_loader.dll", "upc_r1_loader64.dll", "uplay_r1_loader.dll", "uplay_r1_loader64.dll", "upc_r1.dll", "UbisoftGameLauncher64_Load.dll"], out _),
            EnablerTarget.UplayR2 => FindExistingLoader(originalRoot, executable, ["upc_r2_loader.dll", "upc_r2_loader64.dll", "uplay_r2_loader.dll", "uplay_r2_loader64.dll"], out _),
            EnablerTarget.GogUniverseLan => FindExistingLoader(originalRoot, executable, ["Galaxy.dll", "Galaxy64.dll"], out _),
            EnablerTarget.EpicEmulator => FindExistingLoader(originalRoot, executable, ["EOSSDK-Win64-Shipping.dll", "EOSSDK-Win32-Shipping.dll"], out _),
            _ => null
        };
        if (detectedLoader is not null) loaderDirectory = Path.GetDirectoryName(detectedLoader)!;

        string? steamAppId = null;
        if (target == EnablerTarget.GogUniverseLan)
        {
            steamAppId = FindGogAppId(originalRoot);
            if (steamAppId is not null)
                evidence.Add($"GOG App ID resolved from goggame-*.info: {steamAppId}.");
        }
        else if (target == EnablerTarget.EpicEmulator)
        {
            steamAppId = AdapterOnlineMetadataService.FindLocalEpicNamespace(originalRoot);
            if (steamAppId is not null)
            {
                evidence.Add($"Epic namespace resolved from .egstore manifest: {steamAppId}.");
            }
            else
            {
                var epicTitle = InferGameTitle(originalRoot, executable);
                if (!string.IsNullOrWhiteSpace(epicTitle))
                {
                    var (ns, matchedTitle) = await AdapterOnlineMetadataService.LookupEpicNamespaceAsync(epicTitle).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(ns))
                    {
                        steamAppId = ns;
                        evidence.Add($"Epic namespace resolved via egdata.app ({matchedTitle ?? epicTitle}): {ns}.");
                    }
                }
            }
        }
        else if (target == EnablerTarget.EaOrigin)
        {
            var xmlPath = ResolveInstallerDataPath(originalRoot);
            var (xmlTitle, _, xmlContentId, _, _) = ParseInstallerDataSummary(xmlPath);
            var lookupTitle = !string.IsNullOrWhiteSpace(xmlTitle) ? xmlTitle : InferGameTitle(originalRoot, executable);
            var cachedOrOnline = await AdapterOnlineMetadataService.LookupEaCatalogAsync(lookupTitle, xmlContentId).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(cachedOrOnline?.SteamAppId))
            {
                steamAppId = cachedOrOnline.SteamAppId;
                evidence.Add($"Cross-listed Steam AppID resolved via ITAD/EA catalog: {steamAppId}.");
            }
            if (!string.IsNullOrWhiteSpace(cachedOrOnline?.OfrId))
            {
                evidence.Add($"EA Offer ID resolved: {cachedOrOnline.OfrId}.");
            }
        }

        if (steamAppId is null && target is not (EnablerTarget.GogUniverseLan or EnablerTarget.EpicEmulator))
        {
            steamAppId = await ReadSteamAppIdAsync(directory);
            if (steamAppId is null && Directory.GetParent(directory)?.FullName is { } parentDir)
            {
                steamAppId = await ReadSteamAppIdAsync(parentDir);
            }
        }

        // Uplay→Steam AppID mapping: if a Uplay loader was detected, try to resolve the Steam AppID.
        if (steamAppId is null && (hasR1 || hasR2))
        {
            var uplayId = ReadUplayAppId(originalRoot);
            if (uplayId is not null)
            {
                steamAppId = UplaySteamMapper.LookupSteamAppId(uplayId);
                if (steamAppId is not null)
                    evidence.Add($"Uplay ID {uplayId} mapped to Steam AppID {steamAppId} via Uplay→Steam mapping.");
            }
        }

        if (steamAppId is not null && target is not (EnablerTarget.GogUniverseLan or EnablerTarget.EpicEmulator))
            evidence.Add($"Steam AppID resolved: {steamAppId}.");
        if (Has("steam_api64.dll")) evidence.Add("64-bit Steam API library found (steam_api64.dll).");
        if (Has("steam_api.dll")) evidence.Add("32-bit Steam API library found (steam_api.dll).");

        return new EnablerDetection(originalRoot, executable, steamAppId, target, evidence,
            loaderDirectory, detectedTargets.Distinct().ToArray(), requiresTargetSelection);
    }

    public IReadOnlyList<string> FindCandidateExecutables(string rootDirectory, EnablerTarget? target = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
            return [];

        var fullRoot = Path.GetFullPath(rootDirectory);
        var folderName = Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var results = new List<string>();

        if (target is null or EnablerTarget.GogUniverseLan)
        {
            var shortcutTarget = ResolveGogLaunchShortcutTarget(fullRoot);
            if (!string.IsNullOrWhiteSpace(shortcutTarget) && File.Exists(shortcutTarget))
                results.Add(Path.GetFullPath(shortcutTarget));
        }

        var excludedSegments = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "_ColdClient", "release", "generate_emu_config", "parse_achievements_schema",
            "parse_controller_vdf", "nepice_settings", "epic_output", "adapters",
            "core", "__Installer", "__overlay"
        };

        var discovered = new List<string>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(fullRoot, "*.exe", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                MaxRecursionDepth = 6
            }))
            {
                var rel = Path.GetRelativePath(fullRoot, file);
                var segments = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (segments.Take(segments.Length - 1).Any(s => excludedSegments.Contains(s)))
                    continue;

                var fileName = Path.GetFileName(file);
                if (IsIgnoredSetupOrEmulatorExecutable(fileName))
                    continue;

                discovered.Add(Path.GetFullPath(file));
            }
        }
        catch { }

        var ordered = discovered
            .OrderByDescending(p => Path.GetFileName(p).Contains("Shipping", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(p => !string.IsNullOrWhiteSpace(folderName) &&
                                    Path.GetFileNameWithoutExtension(p).Contains(folderName, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(p => p.Contains("Binaries", StringComparison.OrdinalIgnoreCase))
            .ThenBy(p => p.Count(c => c == Path.DirectorySeparatorChar))
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase);

        foreach (var path in ordered)
        {
            if (!results.Contains(path, StringComparer.OrdinalIgnoreCase))
                results.Add(path);
        }

        return results;
    }

    private static bool IsIgnoredSetupOrEmulatorExecutable(string fileName)
    {
        if (IsUtilityExecutable(fileName)) return true;
        var lower = fileName.ToLowerInvariant();
        return lower.EndsWith("_trial.exe", StringComparison.Ordinal)
               || lower.Contains("unitycrashhandler", StringComparison.Ordinal)
               || lower.StartsWith("steamclient_loader_", StringComparison.Ordinal)
               || lower.StartsWith("universallanserver", StringComparison.Ordinal)
               || lower == "origin_unwrapper.exe"
               || lower == "generate_emu_config.exe"
               || lower == "lumaplay_x64.exe"
               || lower == "lumaplay_x86.exe"
               || lower == "ueprereqsetup_x64.exe"
               || lower == "ue4prereqsetup_x64.exe";
    }

    private static string? ResolveGogLaunchShortcutTarget(string rootDirectory)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var lnk = Directory.EnumerateFiles(rootDirectory, "Launch *.lnk", SearchOption.TopDirectoryOnly).FirstOrDefault();
            if (lnk is null) return null;
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return null;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(lnk);
            string? target = shortcut.TargetPath as string;
            return !string.IsNullOrWhiteSpace(target) && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? target
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? InferGameTitle(string directory, string? executable)
    {
        if (!string.IsNullOrWhiteSpace(executable) && File.Exists(executable))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(executable);
                if (!string.IsNullOrWhiteSpace(info.ProductName) && !IsGenericTitle(info.ProductName))
                    return CleanGameTitle(info.ProductName);
            }
            catch { }
        }
        var folder = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.IsNullOrWhiteSpace(folder) ? null : CleanGameTitle(folder);
    }

    private static string? FindSteamApiFolder(string root)
    {
        if (File.Exists(Path.Combine(root, "steam_api64.dll")) || File.Exists(Path.Combine(root, "steam_api.dll")))
            return root;

        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "steam_api*.dll", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 3,
                IgnoreInaccessible = true
            }))
            {
                var name = Path.GetFileName(file);
                if (name.Equals("steam_api64.dll", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("steam_api.dll", StringComparison.OrdinalIgnoreCase))
                {
                    return Path.GetDirectoryName(file);
                }
            }
        }
        catch { }

        return null;
    }

    public EnablerPlan BuildPlan(EnablerDetection detection, EnablerTarget? target = null, string? gameIdOverride = null,
        bool includeSteamStubHelpers = false, bool targetSelectionConfirmed = false)
    {
        var chosen = target ?? detection.SuggestedTarget;
        var items = new List<EnablerPlanItem>();
        var warnings = new List<string>();
        var notes = new List<string>();
        var blockers = new List<string>();
        var normalizedDirectory = Path.GetFullPath(detection.GameDirectory);
        if (!Directory.Exists(normalizedDirectory)) throw new DirectoryNotFoundException(normalizedDirectory);
        detection = detection with { GameDirectory = normalizedDirectory };
        if (detection.RequiresTargetSelection && !targetSelectionConfirmed)
            blockers.Add("Detection found multiple platform markers. Open the emulator list and choose the target explicitly before generating a plan.");
        var gameId = string.IsNullOrWhiteSpace(gameIdOverride) ? null : gameIdOverride.Trim();
        if (gameId is null)
        {
            if (chosen == EnablerTarget.GogUniverseLan)
                gameId = FindGogAppId(detection.GameDirectory) ?? detection.SteamAppId;
            else
                gameId = detection.SteamAppId;
        }
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            if (!SafeGameId.IsMatch(gameId) || gameId is "." or "..")
                throw new ArgumentException("The game ID can contain only letters, numbers, periods, underscores, and dashes.", nameof(gameIdOverride));
            if ((chosen is EnablerTarget.SteamEmulator or EnablerTarget.SteamColdClient or EnablerTarget.SteamColdLoaderWithRegularEmulator) && !NumericSteamId.IsMatch(gameId))
                throw new ArgumentException("Steam AppIDs must contain 1 to 10 digits and cannot be zero.", nameof(gameIdOverride));
        }
        switch (chosen)
        {
            case EnablerTarget.SteamEmulator:
                BuildSteamRegularPlan(detection, gameId, items, notes, blockers);
                break;
            case EnablerTarget.SteamColdClient:
                BuildSteamColdClientPlan(detection, gameId, items, notes, blockers, includeSteamStubHelpers);
                break;
            case EnablerTarget.SteamColdLoaderWithRegularEmulator:
                BuildSteamColdLoaderWithRegularEmulatorPlan(detection, gameId, items, notes, warnings, blockers);
                break;
            case EnablerTarget.UplayR1:
            case EnablerTarget.UplayR2:
                BuildUplayPlan(detection, chosen, gameId, items, notes, warnings, blockers);
                break;
            case EnablerTarget.UplayLumaPlay:
                BuildLumaPlayPlan(detection, gameId, items, notes, warnings, blockers);
                break;
            case EnablerTarget.EpicEmulator:
                BuildEpicPlan(detection, gameId, items, notes, warnings, blockers);
                break;
            case EnablerTarget.GogUniverseLan:
                BuildGogPlan(detection, gameId, items, notes, warnings, blockers);
                break;
            case EnablerTarget.EaOrigin:
                BuildEaPlan(detection, gameId, items, notes, warnings, blockers);
                break;
        }

        if (chosen is EnablerTarget.SteamEmulator or EnablerTarget.SteamColdClient or EnablerTarget.SteamColdLoaderWithRegularEmulator
            or EnablerTarget.UplayR1 or EnablerTarget.UplayR2)
        {
            AddCachedSteamPercentages(chosen, gameId, detection.GameDirectory, items, notes, warnings);
            AddAchievementWatcherSchemaExport(detection.GameDirectory, gameId, items, notes, warnings);
        }

        if (chosen != EnablerTarget.UplayLumaPlay)
            AddJokerverseConfigWatcher(detection, chosen, gameId, items, notes, warnings);

        var plan = new EnablerPlan(detection, chosen, gameId, items, warnings, notes, blockers);
        var overwriteCount = items
            .Where(item => !item.Kind.Equals("delete", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Destination)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count(File.Exists);
        if (overwriteCount > 0)
            warnings.Add($"{overwriteCount} existing file(s) will be backed up with a timestamp before replacement.");
        ValidatePlanPaths(plan);
        return plan;
    }

    private void AddCachedSteamPercentages(EnablerTarget target, string? gameId, string gameDirectory,
        List<EnablerPlanItem> items, List<string> notes, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(gameId) || !NumericSteamId.IsMatch(gameId))
        {
            warnings.Add("Global Steam achievement percentages were skipped because no numeric cross-listed Steam AppID is available.");
            return;
        }

        var cachePath = Path.Combine(_metadataRoot, gameId, "achievementpercentages.json");
        if (!AdapterOnlineMetadataService.HasValidSteamAchievementPercentages(cachePath))
        {
            warnings.Add($"Global Steam percentages are unavailable for AppID {gameId}. Enable metadata refresh while online, or keep using the emulator without percentage data.");
            return;
        }

        var matchedCount = 0;
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (!string.Equals(Path.GetFileName(item.Destination), "achievements.json", StringComparison.OrdinalIgnoreCase)) continue;
            byte[]? original = item.Content;
            if (original is null && item.Source is not null && File.Exists(item.Source))
            {
                try { original = File.ReadAllBytes(item.Source); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            if (original is null) continue;
            var enriched = InjectCachedPercentages(original, cachePath, out var count);
            if (enriched is null || count == 0) continue;
            matchedCount += count;
            items[index] = new EnablerPlanItem("write", item.Destination, null, enriched,
                item.Description + " with cached global unlock percentages");
        }

        if (matchedCount == 0 && target is (EnablerTarget.UplayR1 or EnablerTarget.UplayR2)
            && TryReadPercentageMap(cachePath, out var cachedValues))
            matchedCount = cachedValues.Count;

        if (matchedCount == 0)
        {
            warnings.Add($"Cached Steam percentages for AppID {gameId} did not match any generated achievement identifiers; no percentage metadata was added.");
            return;
        }

        var catalogDestination = items.FirstOrDefault(item =>
            string.Equals(Path.GetFileName(item.Destination), "achievements.json", StringComparison.OrdinalIgnoreCase))?.Destination;
        var destinationFolder = catalogDestination is null
            ? gameDirectory
            : Path.GetDirectoryName(catalogDestination) ?? gameDirectory;
        var percentageDestination = Path.Combine(destinationFolder, "achievementpercentages.json");
        if (!items.Any(item => string.Equals(Path.GetFullPath(item.Destination), Path.GetFullPath(percentageDestination), StringComparison.OrdinalIgnoreCase)))
        {
            items.Add(CopyItem(percentageDestination, cachePath,
                $"Steam global achievement percentages ({gameId}, exact identifier matches)"));
        }
        notes.Add($"Injected cached global unlock percentages into {matchedCount} matching achievement record(s) and added the percentage summary file.");
    }

    private static byte[]? InjectCachedPercentages(byte[] original, string cachePath, out int matchedCount)
    {
        matchedCount = 0;
        try
        {
            if (JsonNode.Parse(original) is not JsonArray catalog || !TryReadPercentageMap(cachePath, out var values)) return null;
            foreach (var item in catalog.OfType<JsonObject>())
            {
                var name = item["name"]?.ToString();
                if (string.IsNullOrWhiteSpace(name) || !values.TryGetValue(name, out var percentage)) continue;
                item["unlock_percentage"] = percentage;
                matchedCount++;
            }
            return matchedCount == 0 ? null : JsonSerializer.SerializeToUtf8Bytes(catalog, JsonOptions);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or IOException)
        {
            matchedCount = 0;
            return null;
        }
    }

    private static bool TryReadPercentageMap(string cachePath, out Dictionary<string, double> values)
    {
        values = new Dictionary<string, double>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(cachePath));
            if (!document.RootElement.TryGetProperty("achievements", out var achievements)
                || achievements.ValueKind != JsonValueKind.Array) return false;
            foreach (var item in achievements.EnumerateArray())
            {
                if (!item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("percent", out var percent) || percent.ValueKind != JsonValueKind.Number) continue;
                var value = percent.GetDouble();
                if (double.IsFinite(value) && value is >= 0 and <= 100) values[name.GetString()!] = value;
            }
            return values.Count > 0;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void AddAchievementWatcherSchemaExport(string gameDirectory, string? appId,
        List<EnablerPlanItem> items, List<string> notes, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(appId) || !NumericSteamId.IsMatch(appId)) return;
        var targetRoot = Path.Combine(_applicationDataRoot, "Achievement Watcher", "steam_cache", "schema");
        if (!Directory.Exists(targetRoot))
        {
            warnings.Add("Achievement Watcher schema export was skipped because its steam_cache schema folder is not installed. Emulator setup is unaffected.");
            return;
        }
        var output = FindSteamOutput(gameDirectory, appId);
        var sourceRoot = output is null ? null : Path.Combine(output, "Achievement Watcher", "steam_cache", "schema");
        if (sourceRoot is null || !Directory.Exists(sourceRoot))
        {
            warnings.Add($"No Achievement Watcher schema export was generated for AppID {appId}. Refresh the Steam generator metadata if you use Achievement Watcher.");
            return;
        }

        var exported = 0;
        foreach (var localeDirectory in Directory.EnumerateDirectories(targetRoot, "*", SearchOption.TopDirectoryOnly))
        {
            var locale = Path.GetFileName(localeDirectory);
            var sourceLocale = Path.Combine(sourceRoot, locale);
            if (!Directory.Exists(sourceLocale)) sourceLocale = Path.Combine(sourceRoot, "english");
            if (!Directory.Exists(sourceLocale)) continue;
            foreach (var source in Directory.EnumerateFiles(sourceLocale, "*.db", SearchOption.TopDirectoryOnly))
            {
                if (!Path.GetFileName(source).Contains(appId, StringComparison.OrdinalIgnoreCase)) continue;
                items.Add(CopyItem(Path.Combine(localeDirectory, Path.GetFileName(source)), source,
                    $"Achievement Watcher {locale} schema for AppID {appId}"));
                exported++;
            }
        }

        if (exported == 0)
            warnings.Add($"The generator produced no AppID-specific Achievement Watcher schema files for {appId}; existing schema files were left unchanged.");
        else
            notes.Add($"Prepared {exported} Achievement Watcher schema file(s) across the installed language folders. Only this AppID's schema files are included.");
    }

    private void AddJokerverseConfigWatcher(EnablerDetection detection, EnablerTarget target, string? gameId,
        List<EnablerPlanItem> items, List<string> notes, List<string> warnings)
    {
        var appId = target == EnablerTarget.GogUniverseLan
            ? FindGogAppId(detection.GameDirectory) ?? gameId
            : gameId;
        if (string.IsNullOrWhiteSpace(appId) || !SafeGameId.IsMatch(appId)) return;
        var appRoot = Path.Combine(_applicationDataRoot, "Achievements");
        if (!Directory.Exists(appRoot))
        {
            warnings.Add("The Jokerverse Achievements app was not detected in the user profile. Its configuration integration was skipped; emulator setup is unaffected.");
            return;
        }
        var executable = detection.Executable;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
        {
            warnings.Add("Jokerverse configuration integration was skipped because no game executable was selected.");
            return;
        }
        var arguments = target is EnablerTarget.SteamEmulator or EnablerTarget.SteamColdClient
            or EnablerTarget.SteamColdLoaderWithRegularEmulator or EnablerTarget.UplayR1 or EnablerTarget.UplayR2
                ? GetSteamLaunchArguments(detection.GameDirectory, gameId, notes)
                : string.Empty;
        var payload = new JokerWatchPayload(appId, Path.GetFullPath(executable), Path.GetFileName(executable), arguments,
            !string.IsNullOrWhiteSpace(arguments));
        var configDirectory = Path.Combine(appRoot, "configs");
        items.Add(new EnablerPlanItem("joker-watch", configDirectory, null,
            JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions),
            $"Watch Jokerverse for AppID {appId} and patch this game's executable settings for up to three minutes"));
        notes.Add("A bounded background watcher will update only Jokerverse configurations whose appid exactly matches this game. It checks for up to three minutes and then exits.");
    }

    public EnablerApplyResult Apply(EnablerPlan plan, CancellationToken cancellationToken = default, IProgress<string>? progress = null)
    {
        if (plan.Blockers.Count > 0)
            throw new InvalidOperationException("This plan cannot be applied until its required files or settings are available: " + string.Join("; ", plan.Blockers));

        var lockKey = Path.GetFullPath(plan.Detection.GameDirectory);
        var gameLock = ApplyLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        try { gameLock.Wait(cancellationToken); }
        catch (OperationCanceledException)
        {
            return new EnablerApplyResult(0, 0, ["Application canceled before any file operation began."], EnablerApplyStatus.RolledBack);
        }
        try
        {
            var written = 0;
            var skipped = 0;
            var messages = new List<string>();
            var undo = new List<Action>();
            var allowedSourceRoots = GetAllowedCopySourceRoots(plan);
            string? lastPatchedEaExe = null;
            Exception? failure = null;

            foreach (var item in plan.Items)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report($"Applying: {item.Description}");
                    ValidateItemPath(plan, item, allowedSourceRoots);

                    if (item.Kind.Equals("joker-watch", StringComparison.OrdinalIgnoreCase))
                    {
                        var watcher = JsonSerializer.Deserialize<JokerWatchPayload>(item.Content ?? [])
                            ?? throw new InvalidDataException("The Jokerverse watcher settings are invalid.");
                        StartJokerverseConfigWatcher(item.Destination, watcher);
                        messages.Add($"Started a bounded Jokerverse configuration watcher for AppID {watcher.AppId}; it will stop after three minutes.");
                        written++;
                        continue;
                    }

                    if (item.Kind.Equals("shortcut", StringComparison.OrdinalIgnoreCase))
                    {
                        var shortcut = JsonSerializer.Deserialize<ShortcutPayload>(item.Content ?? [])
                            ?? throw new InvalidDataException("The desktop shortcut configuration is invalid.");
                        var root = AllowedRootFor(plan, item.Destination);
                        Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
                        EnsureNoChildReparsePoint(root, item.Destination);
                        var temporary = Path.Combine(Path.GetDirectoryName(item.Destination)!,
                            Path.GetFileNameWithoutExtension(item.Destination) + ".achievementsync-tmp-" + Guid.NewGuid().ToString("N") + ".lnk");
                        string? backup;
                        try
                        {
                            CreateShellShortcut(temporary, shortcut);
                            if (!File.Exists(temporary) || new FileInfo(temporary).Length == 0)
                                throw new IOException("Windows did not create a valid shortcut file.");
                            backup = BackupExistingFile(item.Destination);
                            AtomicReplacePrepared(temporary, item.Destination);
                        }
                        finally
                        {
                            if (File.Exists(temporary)) File.Delete(temporary);
                        }
                        TrackRestore(undo, item.Destination, backup);
                        if (backup is not null) messages.Add($"Previous shortcut backed up: {Path.GetFileName(backup)}");
                        messages.Add($"Desktop shortcut created: {Path.GetFileName(item.Destination)}");
                        written++;
                        continue;
                    }

                    if (item.Kind.Equals("delete", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!File.Exists(item.Destination))
                        {
                            skipped++;
                            messages.Add($"Already absent: {Path.GetFileName(item.Destination)}");
                            continue;
                        }
                        var backup = BackupExistingFile(item.Destination)
                            ?? throw new IOException($"Could not back up {Path.GetFileName(item.Destination)} before deletion.");
                        File.Delete(item.Destination);
                        undo.Add(() => File.Copy(backup, item.Destination, overwrite: true));
                        messages.Add($"Removed {Path.GetFileName(item.Destination)} after saving a backup at {Path.GetFileName(backup)}.");
                        written++;
                        continue;
                    }

                    if (item.Kind.Equals("patch-ea-exe", StringComparison.OrdinalIgnoreCase))
                    {
                        var destination = Path.GetFullPath(item.Destination);
                        var bakPath = destination + ".BAK";
                        if (File.Exists(destination) && OriginExePatcher.InspectExecutable(destination).ImportsAnadius)
                        {
                            skipped++;
                            lastPatchedEaExe = destination;
                            messages.Add($"Already patched: {Path.GetFileName(destination)}");
                            continue;
                        }

                        var sourcePath = File.Exists(bakPath) ? bakPath : (item.Source ?? destination);
                        if (!File.Exists(sourcePath))
                            throw new FileNotFoundException("The original EA executable is missing; no patch was applied.", sourcePath);

                        var patchedBytes = OriginExePatcher.PatchExecutable(sourcePath, plan.Detection.GameDirectory);
                        var parent = Path.GetDirectoryName(destination)!;
                        var temporary = Path.Combine(parent, Path.GetFileName(destination) + ".achievementsync-tmp-" + Guid.NewGuid().ToString("N"));
                        string? backup = null;
                        var hadDestination = File.Exists(destination);
                        try
                        {
                            EnsureNoChildReparsePoint(AllowedRootFor(plan, destination), temporary);
                            awaitWriteBytes(temporary, patchedBytes);
                            if (!OriginExePatcher.InspectExecutable(temporary).ImportsAnadius)
                                throw new InvalidDataException("The patched executable did not pass import validation.");
                            if (hadDestination)
                            {
                                if (!File.Exists(bakPath))
                                {
                                    File.Copy(destination, bakPath, overwrite: false);
                                    messages.Add($"Original executable backed up to {Path.GetFileName(bakPath)}.");
                                }
                                backup = BackupExistingFile(destination);
                            }
                            AtomicReplacePrepared(temporary, destination);
                        }
                        finally
                        {
                            if (File.Exists(temporary)) File.Delete(temporary);
                        }

                        var restoreBackup = backup;
                        undo.Add(() =>
                        {
                            if (restoreBackup is not null && File.Exists(restoreBackup)) File.Copy(restoreBackup, destination, overwrite: true);
                            else if (File.Exists(destination)) File.Delete(destination);
                        });
                        lastPatchedEaExe = destination;
                        messages.Add($"Patched and validated EA executable: {Path.GetFileName(destination)}");
                        written++;
                        continue;
                    }

                    if (item.Kind.Equals("rename", StringComparison.OrdinalIgnoreCase))
                    {
                        if (item.Source is null || !File.Exists(item.Source))
                            throw new FileNotFoundException("The file to back up by rename is missing.", item.Source);
                        if (File.Exists(item.Destination))
                            throw new IOException($"The backup destination already exists: {Path.GetFileName(item.Destination)}");
                        Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
                        File.Move(item.Source, item.Destination);
                        undo.Add(() =>
                        {
                            if (File.Exists(item.Destination) && !File.Exists(item.Source)) File.Move(item.Destination, item.Source);
                        });
                        messages.Add($"Backed up {Path.GetFileName(item.Source)} as {Path.GetFileName(item.Destination)}.");
                        written++;
                        continue;
                    }

                    if (item.Kind.Equals("copy", StringComparison.OrdinalIgnoreCase)
                        || item.Kind.Equals("lumaplay-wrapper", StringComparison.OrdinalIgnoreCase))
                    {
                        if (item.Source is null || !File.Exists(item.Source)
                            || !allowedSourceRoots.Any(root => IsPathWithin(root, item.Source)))
                            throw new FileNotFoundException($"The bundled or generated payload for {Path.GetFileName(item.Destination)} is missing.", item.Source);

                        ValidateGeneratedContent(item.Destination, File.ReadAllBytes(item.Source));
                        var backup = WritePreparedFile(item.Destination, item.Source, null, AllowedRootFor(plan, item.Destination));
                        TrackRestore(undo, item.Destination, backup);
                        if (backup is not null) messages.Add($"Backup saved: {Path.GetFileName(backup)}");
                        written++;
                        continue;
                    }

                    if (item.Content is null)
                        throw new InvalidDataException($"The plan has no content for {Path.GetFileName(item.Destination)}.");
                    var contentToWrite = item.Content;
                    if (lastPatchedEaExe is not null &&
                        Path.GetFileName(item.Destination).Equals("anadius.cfg", StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(lastPatchedEaExe))
                    {
                        var cfgText = Utf8WithoutBom.GetString(contentToWrite);
                        if (cfgText.Contains("\"DENUVO_EXE_HASH\"", StringComparison.Ordinal))
                        {
                            var exeSha1 = ComputeFileSha1Hex(lastPatchedEaExe);
                            if (!string.IsNullOrEmpty(exeSha1))
                            {
                                cfgText = cfgText.Replace("\"DENUVO_EXE_HASH\"", $"\"{exeSha1}\"", StringComparison.Ordinal);
                                contentToWrite = Utf8WithoutBom.GetBytes(cfgText);
                            }
                        }
                    }
                    ValidateGeneratedContent(item.Destination, contentToWrite);
                    var savedBackup = WritePreparedFile(item.Destination, null, contentToWrite, AllowedRootFor(plan, item.Destination));
                    TrackRestore(undo, item.Destination, savedBackup);
                    if (savedBackup is not null) messages.Add($"Backup saved: {Path.GetFileName(savedBackup)}");
                    written++;
                }
                catch (Exception exception)
                {
                    failure = exception;
                    messages.Add($"{Path.GetFileName(item.Destination)} failed ({exception.GetType().Name}: {exception.Message}).");
                    break;
                }
            }

            if (failure is null)
            {
                var status = plan.Warnings.Count > 0 || skipped > 0
                    ? EnablerApplyStatus.CompletedWithWarnings
                    : EnablerApplyStatus.Succeeded;
                return new EnablerApplyResult(written, skipped, messages, status);
            }

            var rollbackFailures = new List<string>();
            for (var i = undo.Count - 1; i >= 0; i--)
            {
                try { undo[i](); }
                catch (Exception rollbackException)
                {
                    rollbackFailures.Add(rollbackException.Message);
                    messages.Add("Rollback failed: " + rollbackException.Message);
                }
            }

            var statusAfterFailure = rollbackFailures.Count > 0
                ? EnablerApplyStatus.PartiallyApplied
                : failure is OperationCanceledException || written > 0
                    ? EnablerApplyStatus.RolledBack
                    : EnablerApplyStatus.Failed;
            if (failure is OperationCanceledException)
                messages.Add(rollbackFailures.Count == 0 ? "Application canceled; completed changes were rolled back." : "Application canceled; some changes could not be restored.");
            else
                messages.Add(rollbackFailures.Count == 0 ? "Application stopped; completed changes were rolled back." : "Application stopped; inspect the recovery files and restore the listed backups manually.");
            return new EnablerApplyResult(written, skipped, messages, statusAfterFailure, 1);
        }
        finally
        {
            gameLock.Release();
        }

        static void awaitWriteBytes(string path, byte[] bytes)
        {
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, FileOptions.WriteThrough);
            output.Write(bytes);
            output.Flush(flushToDisk: true);
        }
    }

    private static void TrackRestore(List<Action> undo, string destination, string? backup)
    {
        undo.Add(() =>
        {
            if (backup is not null && File.Exists(backup)) File.Copy(backup, destination, overwrite: true);
            else if (File.Exists(destination)) File.Delete(destination);
        });
    }

    private string GetSteamLaunchArguments(string gameRoot, string? appId, List<string> notes)
    {
        if (string.IsNullOrWhiteSpace(appId) || !NumericSteamId.IsMatch(appId))
        {
            notes.Add("Steam launch arguments were unavailable because no numeric Steam AppID was resolved; using the standard Steam platform argument.");
            return "-pc-platform=Steam";
        }

        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory);
        var candidates = new[]
        {
            Path.Combine(gameRoot, appId + "_manifest.txt"),
            Path.Combine(gameRoot, "steamcmd", appId + "_manifest.txt"),
            string.IsNullOrWhiteSpace(systemDrive) ? string.Empty : Path.Combine(systemDrive, "steamcmd", appId + "_manifest.txt")
        };
        foreach (var manifest in candidates.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var bytes = File.ReadAllBytes(manifest);
                var text = bytes.Length >= 2 && bytes[0] == 0xff && bytes[1] == 0xfe
                    ? Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2)
                    : bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf
                        ? Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
                        : Encoding.UTF8.GetString(bytes);
                var parsed = SteamLaunchOptionsParser.ParseDefaultWindowsArguments(text);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed))
                {
                    notes.Add($"Steam launch arguments were read from {manifest}.");
                    return parsed;
                }
                if (parsed is not null)
                {
                    notes.Add($"Steam launch metadata at {manifest} contains no Windows launch arguments; using the standard Steam platform argument.");
                    return "-pc-platform=Steam";
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                notes.Add($"Steam launch metadata at {manifest} could not be read ({exception.GetType().Name}); using the standard Steam platform argument.");
            }
        }

        notes.Add($"No Steam launch manifest was found for AppID {appId}; using the original launch fallback argument -pc-platform=Steam.");
        return "-pc-platform=Steam";
    }

    private static void ValidateGeneratedContent(string destination, byte[] content)
    {
        var extension = Path.GetExtension(destination);
        if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            using var _ = JsonDocument.Parse(content);
            return;
        }

        if (extension.Equals(".ini", StringComparison.OrdinalIgnoreCase))
        {
            var text = Utf8WithoutBom.GetString(content);
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException($"Generated INI file '{Path.GetFileName(destination)}' is empty.");
            foreach (var line in text.Split(["\r\n", "\n"], StringSplitOptions.None))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith('[') && (!trimmed.EndsWith(']') || trimmed.Length < 3))
                    throw new InvalidDataException($"Generated INI file '{Path.GetFileName(destination)}' contains an invalid section header.");
            }
        }
    }

    private static void RequireRuntimeFiles(string runtimeRoot, params string[] relativePaths)
    {
        var missing = relativePaths.Where(relativePath =>
        {
            var path = Path.Combine(runtimeRoot, relativePath);
            return !File.Exists(path) || new FileInfo(path).Length == 0;
        }).ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException($"The bundled runtime at '{runtimeRoot}' is incomplete: {string.Join(", ", missing)} is missing or empty.");
    }

    private static void AtomicReplacePrepared(string temporary, string destination)
    {
        if (File.Exists(destination))
        {
            try { File.Replace(temporary, destination, destinationBackupFileName: null, ignoreMetadataErrors: true); }
            catch (PlatformNotSupportedException) { File.Move(temporary, destination, overwrite: true); }
        }
        else
        {
            File.Move(temporary, destination);
        }
    }

    private static void CreateShellShortcut(string destination, ShortcutPayload payload)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Native Windows desktop shortcuts are available only on Windows.");
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("Windows Script Host shortcut support is unavailable.");
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(destination);
        shortcut.TargetPath = payload.TargetPath;
        shortcut.Arguments = payload.Arguments;
        shortcut.WorkingDirectory = payload.WorkingDirectory;
        shortcut.IconLocation = payload.IconPath;
        shortcut.WindowStyle = 1;
        shortcut.Save();
    }

    private static void StartJokerverseConfigWatcher(string configsDirectory, JokerWatchPayload payload)
    {
        var key = Path.GetFullPath(configsDirectory) + "|" + payload.AppId;
        var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        JokerWatchers.AddOrUpdate(key, cancellation, (_, previous) =>
        {
            previous.Cancel();
            return cancellation;
        });
        _ = Task.Run(async () =>
        {
            try
            {
                var root = Path.GetDirectoryName(Path.GetFullPath(configsDirectory))!;
                var timer = Stopwatch.StartNew();
                while (!cancellation.IsCancellationRequested && timer.Elapsed < TimeSpan.FromMinutes(3))
                {
                    if (Directory.Exists(configsDirectory))
                    {
                        try
                        {
                            foreach (var path in Directory.EnumerateFiles(configsDirectory, "*.json", SearchOption.TopDirectoryOnly))
                            {
                                cancellation.Token.ThrowIfCancellationRequested();
                                try
                                {
                                    var info = new FileInfo(path);
                                    if (info.Length is <= 0 or > 4 * 1024 * 1024) continue;
                                    EnsureNoChildReparsePoint(root, path);
                                    var bytes = File.ReadAllBytes(path);
                                    if (JsonNode.Parse(bytes) is not JsonObject config) continue;
                                    var appId = config.FirstOrDefault(pair => pair.Key.Equals("appid", StringComparison.OrdinalIgnoreCase)).Value?.ToString();
                                    if (!string.Equals(appId, payload.AppId, StringComparison.Ordinal)) continue;

                                    var changed = SetJsonProperty(config, "executable", payload.Executable);
                                    changed |= SetJsonProperty(config, "process_name", payload.ProcessName);
                                    if (payload.PatchArguments) changed |= SetJsonProperty(config, "arguments", payload.Arguments);
                                    if (!changed) continue;
                                    WritePreparedFile(path, null, JsonSerializer.SerializeToUtf8Bytes(config, JsonOptions), root);
                                }
                                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
                            }
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                    }
                    try { await Task.Delay(TimeSpan.FromSeconds(2), cancellation.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                cancellation.Dispose();
                if (JokerWatchers.TryGetValue(key, out var current) && ReferenceEquals(current, cancellation))
                    JokerWatchers.TryRemove(key, out _);
            }
        });
    }

    private static bool SetJsonProperty(JsonObject obj, string propertyName, string value)
    {
        var actualName = obj.Select(pair => pair.Key)
            .FirstOrDefault(key => key.Equals(propertyName, StringComparison.OrdinalIgnoreCase)) ?? propertyName;
        if (string.Equals(obj[actualName]?.ToString(), value, StringComparison.Ordinal)) return false;
        obj[actualName] = value;
        return true;
    }

    /// <summary>
    /// Runs the configured generate_emu_config executable for an AppID. Its existing login and
    /// refresh-token files stay in the generator folder; neither is read or copied by this app.
    /// The returned output is only used to prepare a reviewable plan.
    /// </summary>
    public async Task<EnablerGeneratorRefreshResult> RefreshSteamMetadataAsync(
        string appId,
        CancellationToken cancellationToken = default)
    {
        if (!NumericSteamId.IsMatch(appId))
            return new EnablerGeneratorRefreshResult(false, false, "A valid Steam AppID is required to refresh generated metadata.");

        EmbeddedGeneratorRuntime.EnsureReady();
        var generatorRoot = EmbeddedGeneratorRuntime.IsReady
            ? EmbeddedGeneratorRuntime.RootPath
            : FindGeneratorRoots().FirstOrDefault(root => File.Exists(Path.Combine(root, "generate_emu_config.exe")));
        if (generatorRoot is null)
            return new EnablerGeneratorRefreshResult(false, false,
                "The configured generator was not found. The plan will use existing generated output, if available.");

        var executable = Path.Combine(generatorRoot, "generate_emu_config.exe");
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = generatorRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-aw", "-cdx", "-clean", "-token", "-skip_inv", appId })
            startInfo.ArgumentList.Add(argument);

        startInfo.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";

        var credentialStore = new SteamCredentialStore();
        EmbeddedGeneratorRuntime.RestoreRefreshToken(credentialStore);
        var credentials = credentialStore.Read();
        if (credentials is not null)
        {
            startInfo.EnvironmentVariables["GSE_CFG_USERNAME"] = credentials.Username;
            startInfo.EnvironmentVariables["GSE_CFG_PASSWORD"] = credentials.Password;
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return new EnablerGeneratorRefreshResult(true, false, "The metadata generator could not be started; existing output will be used if available.");

            var standardOutputDrain = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var standardErrorDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await Task.WhenAll(standardOutputDrain, standardErrorDrain).ConfigureAwait(false);
                EmbeddedGeneratorRuntime.SyncRefreshTokenToStore(credentialStore);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                if (cancellationToken.IsCancellationRequested) throw;
                return new EnablerGeneratorRefreshResult(true, false, "Metadata refresh timed out; existing output will be used if available.");
            }

            if (process.ExitCode != 0 && FindSteamOutput(string.Empty, appId) is null)
                return new EnablerGeneratorRefreshResult(true, false,
                    $"The metadata generator exited with code {process.ExitCode}; existing output will be used if available.");
            if (FindSteamOutput(string.Empty, appId) is null)
                return new EnablerGeneratorRefreshResult(true, false,
                    "The generator finished but did not produce an AppID achievement catalog; existing output will be used if available.");

            var tokenPath = Path.Combine(generatorRoot, "refresh_tokens.json");
            if (File.Exists(tokenPath) && credentials is not null)
            {
                try
                {
                    credentials.RefreshToken = File.ReadAllText(tokenPath);
                    credentialStore.Write(credentials);
                }
                catch { }
            }

            var percentageMessage = string.Empty;
            var achievementCatalog = FindSteamAchievementsFile(string.Empty, appId);
            if (achievementCatalog is not null)
            {
                var cachePath = Path.Combine(_metadataRoot, appId, "achievementpercentages.json");
                var percentageRefresh = await AdapterOnlineMetadataService.RefreshSteamAchievementPercentagesAsync(
                    appId, achievementCatalog, cachePath, cancellationToken).ConfigureAwait(false);
                percentageMessage = " " + percentageRefresh.Message;
            }
            else
            {
                percentageMessage = " Global Steam percentages were not fetched because the generated achievement catalog is missing.";
            }

            return new EnablerGeneratorRefreshResult(true, true,
                "Fresh AppID metadata is ready. The generator's sign-in files were left in their original folder." + percentageMessage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new EnablerGeneratorRefreshResult(true, false, "Metadata refresh was canceled. Existing output will be used if available.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                           or System.ComponentModel.Win32Exception or InvalidOperationException
                                           or System.Security.SecurityException)
        {
            return new EnablerGeneratorRefreshResult(true, false,
                $"The metadata generator could not complete ({exception.GetType().Name}); existing output will be used if available.");
        }
    }

    private void BuildSteamRegularPlan(EnablerDetection detection, string? gameId, List<EnablerPlanItem> items,
        List<string> notes, List<string> blockers)
    {
        var architecture = ReadExecutableIs64Bit(detection.Executable);
        var deploymentTargets = new List<(string Name, string Path)>();
        var candidateNames = architecture switch
        {
            true => new[] { "steam_api64.dll" },
            false => new[] { "steam_api.dll" },
            _ => new[] { "steam_api64.dll", "steam_api.dll" }
        };
        foreach (var name in candidateNames)
        {
            var existing = FindExistingLoader(detection.GameDirectory, detection.Executable, [name], out var ambiguous);
            if (ambiguous)
            {
                blockers.Add($"More than one {name} was found. Select the game executable that uses it before planning.");
                continue;
            }
            if (existing is not null) deploymentTargets.Add((name, existing));
        }
        if (deploymentTargets.Count == 0)
        {
            if (architecture is null)
                blockers.Add("No Steam API DLL or readable game executable architecture was found. Select a valid game executable before planning.");
            else
            {
                var name = architecture.Value ? "steam_api64.dll" : "steam_api.dll";
                var executableDirectory = detection.Executable is null ? detection.GameDirectory : Path.GetDirectoryName(detection.Executable)!;
                deploymentTargets.Add((name, Path.Combine(executableDirectory, name)));
            }
        }

        var directory = deploymentTargets.FirstOrDefault().Path is { Length: > 0 } selectedApi
            ? Path.GetDirectoryName(selectedApi) ?? detection.GameDirectory
            : detection.Executable is null ? detection.GameDirectory : Path.GetDirectoryName(detection.Executable)!;
        var settings = Path.Combine(directory, "steam_settings");

        // Ensure embedded regular emulator runtime is ready
        string? bundledRuntime = null;
        try
        {
            bundledRuntime = EmbeddedRegularEmulatorRuntime.EnsureReady();
        }
        catch (InvalidOperationException exception)
        {
            blockers.Add(exception.Message);
        }

        // Replace steam_api64.dll and steam_api.dll with Goldberg emulator
        if (bundledRuntime is not null)
        {
            foreach (var (name, destination) in deploymentTargets)
            {
                var source = Path.Combine(bundledRuntime, name);
                if (File.Exists(source) && new FileInfo(source).Length > 0)
                    items.Add(CopyItem(destination, source, $"Goldberg Steam emulator ({(name.Contains("64", StringComparison.Ordinal) ? "64-bit" : "32-bit")})"));
                else
                    blockers.Add($"The bundled Steam emulator resource '{name}' is missing or empty.");
            }
        }
        else
        {
            blockers.Add("The bundled Goldberg Steam emulator could not be extracted. Reinstall or update AchievementSync before creating this plan.");
        }

        if (!string.IsNullOrWhiteSpace(gameId))
        {
            items.Add(TextItem(Path.Combine(settings, "steam_appid.txt"), gameId, "Steam AppID used by the emulator"));
            var output = FindSteamOutput(detection.GameDirectory, gameId);
            var outputSettings = output is null ? null : Path.Combine(output, "steam_settings");
            if (outputSettings is not null && File.Exists(Path.Combine(outputSettings, "achievements.json")))
            {
                foreach (var name in new[] { "achievements.json", "configs.app.ini", "stats.json" })
                {
                    var source = Path.Combine(outputSettings, name);
                    if (File.Exists(source)) items.Add(CopyItem(Path.Combine(settings, name), source, $"Generated Steam metadata: {name}"));
                }
                foreach (var name in new[] { "img", "controller" })
                {
                    var source = Path.Combine(outputSettings, name);
                    if (Directory.Exists(source)) AddDirectoryCopyPlan(source, Path.Combine(settings, name), items,
                        name == "img" ? "Generated achievement artwork" : "Generated controller metadata");
                }
                notes.Add($"Steam definitions, INI, and artwork will be copied from {outputSettings}. AchievementSync's {Path.Combine(_metadataRoot, gameId, "achievements.json")} stores earned state only and is not the emulator catalog.");
            }
            else
            {
                blockers.Add($"No generated Steam catalog was found for AppID {gameId}. Generate or refresh its Steam metadata before applying; achievements.json and the optional img artwork folder are required by the adapter.");
            }
        }
        else
        {
            blockers.Add("No Steam AppID was detected. Set the numeric AppID in the wizard before generating a plan.");
        }

        var userConfig = Path.Combine(settings, "configs.user.ini");
        if (!File.Exists(userConfig))
            items.Add(TextItem(userConfig, "[user::general]\r\naccount_name=AchievementSync\r\nlanguage=english\r\n",
                "Steam emulator user configuration"));
        else
            notes.Add("Existing steam_settings\\configs.user.ini was preserved.");

        if (!string.IsNullOrWhiteSpace(detection.Executable))
        {
            var launchArguments = GetSteamLaunchArguments(detection.GameDirectory, gameId, notes);
            items.Add(CreateShortcutPlanItem(EnablerTarget.SteamEmulator,
                Path.GetFileNameWithoutExtension(detection.Executable), detection.Executable,
                Path.GetDirectoryName(detection.Executable)!, launchArguments, detection.Executable));
        }
        else
            notes.Add("Select a game executable to create a desktop shortcut.");

        notes.Add($"The regular Steam emulator replaces the selected game's {string.Join(" and ", deploymentTargets.Select(target => target.Name))} in '{directory}' and uses its steam_settings folder.");
    }

    private void BuildSteamColdLoaderWithRegularEmulatorPlan(EnablerDetection detection, string? gameId, List<EnablerPlanItem> items,
        List<string> notes, List<string> warnings, List<string> blockers)
    {
        if (ReadExecutableIs64Bit(detection.Executable) != true)
        {
            blockers.Add("The bundled ColdLoader and version.dll proxy are x64 only. Select a 64-bit game executable for this target.");
            return;
        }
        var directory = detection.Executable is not null
            ? Path.GetDirectoryName(detection.Executable) ?? detection.GameDirectory
            : detection.GameDirectory;
        var settings = Path.Combine(directory, "steam_settings");

        AddColdLoaderPayloadItems(detection, gameId, items, blockers, combinedWithRegular: true);

        // Ensure embedded Regular Emulator runtime is ready (for steam_api64.dll/steam_api.dll replacement)
        string? regularRuntime = null;
        try
        {
            regularRuntime = EmbeddedRegularEmulatorRuntime.EnsureReady();
            RequireRuntimeFiles(regularRuntime, "steam_api64.dll", "steam_api.dll");
        }
        catch (InvalidOperationException exception) { blockers.Add(exception.Message); }

        if (regularRuntime is not null)
        {
            var steamApi64Source = Path.Combine(regularRuntime, "steam_api64.dll");
            var steamApi32Source = Path.Combine(regularRuntime, "steam_api.dll");

            var originalSteamApi64 = Path.Combine(directory, "steam_api64.dll");
            var originalSteamApi32 = Path.Combine(directory, "steam_api.dll");

            if (File.Exists(originalSteamApi64))
            {
                if (!File.Exists(originalSteamApi64 + ".bak"))
                    items.Add(RenameItem(originalSteamApi64, originalSteamApi64 + ".bak", "Backup original steam_api64.dll to .bak"));
                if (File.Exists(steamApi64Source))
                    items.Add(CopyItem(originalSteamApi64, steamApi64Source, "Goldberg Steam emulator (64-bit) replacing steam_api64.dll (loaded directly by game)"));
            }

            if (File.Exists(originalSteamApi32))
            {
                if (!File.Exists(originalSteamApi32 + ".bak"))
                    items.Add(RenameItem(originalSteamApi32, originalSteamApi32 + ".bak", "Backup original steam_api.dll to .bak"));
                if (File.Exists(steamApi32Source))
                    items.Add(CopyItem(originalSteamApi32, steamApi32Source, "Goldberg Steam emulator (32-bit) replacing steam_api.dll (loaded directly by game)"));
            }
        }
        else
        {
            blockers.Add("The bundled Regular Emulator (steam_api64.dll/steam_api.dll) could not be extracted.");
        }

        AddSteamCatalogItems(detection.GameDirectory, settings, gameId, items, notes, blockers);

        var userConfig = Path.Combine(settings, "configs.user.ini");
        if (!File.Exists(userConfig))
            items.Add(TextItem(userConfig, "[user::general]\r\naccount_name=AchievementSync\r\nlanguage=english\r\n",
                "Steam emulator user configuration"));
        else
            notes.Add("Existing steam_settings\\configs.user.ini was preserved.");

        if (!string.IsNullOrWhiteSpace(detection.Executable))
        {
            var launchArguments = GetSteamLaunchArguments(detection.GameDirectory, gameId, notes);
            items.Add(CreateShortcutPlanItem(EnablerTarget.SteamColdLoaderWithRegularEmulator,
                Path.GetFileNameWithoutExtension(detection.Executable), detection.Executable,
                Path.GetDirectoryName(detection.Executable)!, launchArguments, detection.Executable));
        }

        warnings.Add("The bundled version.dll proxy loads coldloader.dll when the game loads version.dll. If this game does not load version.dll, the ColdLoader hook will not start automatically.");
        notes.Add(
            "Combined load chain: The game's version.dll proxy loads coldloader.dll beside the executable; ColdLoader reads coldloader.ini, loads steamclient64.dll and GameOverlayRenderer64.dll, while the game's replaced steam_api64.dll reads steam_settings\\.");
    }

    private static void AddColdLoaderPayloadItems(EnablerDetection detection, string? gameId, List<EnablerPlanItem> items,
        List<string> blockers, bool combinedWithRegular)
    {
        var directory = detection.Executable is not null
            ? Path.GetDirectoryName(detection.Executable) ?? detection.GameDirectory
            : detection.GameDirectory;

        string? coldLoaderRuntime = null;
        try
        {
            coldLoaderRuntime = EmbeddedColdLoaderRuntime.EnsureReady();
            RequireRuntimeFiles(coldLoaderRuntime, "coldloader.dll", "version.dll", "coldloader.ini");
        }
        catch (InvalidOperationException exception) { blockers.Add(exception.Message); }

        string? coldClientRuntime = null;
        try
        {
            coldClientRuntime = EmbeddedColdClientRuntime.EnsureReady();
            RequireRuntimeFiles(coldClientRuntime, "steamclient_loader_x64.exe", "steamclient_loader_x86.exe",
                "steamclient.dll", "steamclient64.dll", "GameOverlayRenderer.dll", "GameOverlayRenderer64.dll");
        }
        catch (InvalidOperationException exception) { blockers.Add(exception.Message); }

        if (coldLoaderRuntime is not null)
        {
            var coldLoaderDllSource = Path.Combine(coldLoaderRuntime, "coldloader.dll");
            var coldLoaderIniSource = Path.Combine(coldLoaderRuntime, "coldloader.ini");
            if (File.Exists(coldLoaderDllSource))
                items.Add(CopyItem(Path.Combine(directory, "coldloader.dll"), coldLoaderDllSource,
                    combinedWithRegular
                        ? "ColdLoader DLL loaded by the adjacent version.dll proxy"
                        : "ColdLoader hook DLL (must be injected/loaded at game launch; sets Steam ActiveProcess & loads steamclient)"));
            if (combinedWithRegular)
            {
                var proxySource = Path.Combine(coldLoaderRuntime, "version.dll");
                if (File.Exists(proxySource))
                    items.Add(CopyItem(Path.Combine(directory, "version.dll"), proxySource,
                        "ColdLoader version.dll proxy (loads adjacent coldloader.dll)"));
                else
                    blockers.Add("The bundled ColdLoader version.dll proxy is missing. Reinstall or update AchievementSync before creating this plan.");
            }
            if (File.Exists(coldLoaderIniSource))
            {
                var ini = File.ReadAllText(coldLoaderIniSource);
                if (!string.IsNullOrWhiteSpace(gameId)) ini = SetIniValue(ini, "AppId", gameId);
                items.Add(TextItem(Path.Combine(directory, "coldloader.ini"), ini,
                    "ColdLoader config (appid + paths instructing coldloader.dll to load steamclient64.dll / steamclient.dll)"));
            }
        }
        else
        {
            blockers.Add("The bundled ColdLoader runtime could not be extracted. Reinstall or update AchievementSync before creating this plan.");
        }

        if (coldClientRuntime is not null)
        {
            var has64Api = File.Exists(Path.Combine(directory, "steam_api64.dll"));
            var has32Api = File.Exists(Path.Combine(directory, "steam_api.dll"));
            var exeIs64 = ReadExecutableIs64Bit(detection.Executable);
            bool include64 = combinedWithRegular || exeIs64 == true || has64Api || (!has32Api && exeIs64 != false);
            bool include32 = has32Api || exeIs64 == false || (!has64Api && exeIs64 is null);

            if (include64)
            {
                var overlay64 = Path.Combine(coldClientRuntime, "GameOverlayRenderer64.dll");
                var client64 = Path.Combine(coldClientRuntime, "steamclient64.dll");
                if (File.Exists(overlay64))
                    items.Add(CopyItem(Path.Combine(directory, "GameOverlayRenderer64.dll"), overlay64,
                        "Steam overlay renderer compatibility DLL (loaded by coldloader.dll)"));
                if (File.Exists(client64))
                    items.Add(CopyItem(Path.Combine(directory, "steamclient64.dll"), client64,
                        "Goldberg steamclient64 runtime (loaded by coldloader.dll via coldloader.ini)"));
            }

            if (include32)
            {
                var overlay32 = Path.Combine(coldClientRuntime, "GameOverlayRenderer.dll");
                var client32 = Path.Combine(coldClientRuntime, "steamclient.dll");
                if (File.Exists(overlay32))
                    items.Add(CopyItem(Path.Combine(directory, "GameOverlayRenderer.dll"), overlay32,
                        "Steam overlay renderer compatibility DLL 32-bit (loaded by coldloader.dll)"));
                if (File.Exists(client32))
                    items.Add(CopyItem(Path.Combine(directory, "steamclient.dll"), client32,
                        "Goldberg steamclient 32-bit runtime (loaded by coldloader.dll via coldloader.ini)"));
            }
        }
        else
        {
            blockers.Add("The bundled ColdClient support files (steamclient64.dll / GameOverlayRenderer64.dll) could not be extracted.");
        }
    }

    private void AddSteamCatalogItems(string gameDirectory, string settingsDirectory, string? gameId,
        List<EnablerPlanItem> items, List<string> notes, List<string> blockers)
    {
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            items.Add(TextItem(Path.Combine(settingsDirectory, "steam_appid.txt"), gameId, "Steam AppID used by the emulator"));
            var output = FindSteamOutput(gameDirectory, gameId);
            var outputSettings = output is null ? null : Path.Combine(output, "steam_settings");
            if (outputSettings is not null && File.Exists(Path.Combine(outputSettings, "achievements.json")))
            {
                foreach (var name in new[] { "achievements.json", "configs.app.ini", "stats.json" })
                {
                    var source = Path.Combine(outputSettings, name);
                    if (File.Exists(source)) items.Add(CopyItem(Path.Combine(settingsDirectory, name), source, $"Generated Steam metadata: {name}"));
                }
                foreach (var name in new[] { "img", "controller" })
                {
                    var source = Path.Combine(outputSettings, name);
                    if (Directory.Exists(source)) AddDirectoryCopyPlan(source, Path.Combine(settingsDirectory, name), items,
                        name == "img" ? "Generated achievement artwork" : "Generated controller metadata");
                }
                notes.Add($"Steam definitions, INI, and artwork will be copied from {outputSettings}. AchievementSync's {Path.Combine(_metadataRoot, gameId, "achievements.json")} stores earned state only and is not the emulator catalog.");
            }
            else
            {
                blockers.Add($"No generated Steam catalog was found for AppID {gameId}. Generate or refresh its Steam metadata before applying; achievements.json and the optional img artwork folder are required by the adapter.");
            }
        }
        else
        {
            blockers.Add("No Steam AppID was detected. Set the numeric AppID in the wizard before generating a plan.");
        }
    }

    private void BuildSteamColdClientPlan(EnablerDetection detection, string? gameId, List<EnablerPlanItem> items,
        List<string> notes, List<string> blockers, bool includeSteamStubHelpers)
    {
        var coldClient = Path.Combine(detection.GameDirectory, "_ColdClient");
        var settings = Path.Combine(coldClient, "steam_settings");
        var extraDlls = Path.Combine(coldClient, "extra_dlls");
        var gameTemplate = Path.Combine(detection.GameDirectory, "release", "steamclient_experimental");
        string? template = IsCompleteColdClientTemplate(gameTemplate) ? gameTemplate : null;
        string? bundledTemplate = null;

        if (template is null || includeSteamStubHelpers)
        {
            try
            {
                bundledTemplate = EmbeddedColdClientRuntime.EnsureReady();
            }
            catch (InvalidOperationException exception)
            {
                if (template is null || includeSteamStubHelpers) blockers.Add(exception.Message);
            }
        }

        template ??= bundledTemplate;
        if (template is null || !IsCompleteColdClientTemplate(template))
        {
            if (blockers.Count == 0)
                blockers.Add("The bundled ColdClient launcher template is incomplete. Reinstall or update AchievementSync before creating this plan.");
        }
        else
        {
            foreach (var name in new[]
                     {
                         "steamclient_loader_x64.exe", "steamclient_loader_x86.exe",
                         "steamclient.dll", "steamclient64.dll"
                     })
            {
                items.Add(CopyItem(Path.Combine(coldClient, name), Path.Combine(template, name), "Bundled ColdClient launcher files"));
            }

            var version = typeof(AchievementEnablerService).Assembly.GetName().Version?.ToString() ?? "unknown";
            items.Add(TextItem(Path.Combine(coldClient, "version.txt"), $"AchievementSync ColdClient template {version}\r\n",
                "ColdClient template version marker"));
            items.Add(TextItem(Path.Combine(coldClient, "link_steam_userdata.ps1"), ColdClientUserDataLinkScript,
                "ColdClient helper to link Steam userdata safely"));

            foreach (var name in new[] { "GameOverlayRenderer.dll", "GameOverlayRenderer64.dll" })
            {
                var source = Path.Combine(template, name);
                if (File.Exists(source)) items.Add(CopyItem(Path.Combine(coldClient, name), source, "ColdClient overlay compatibility file"));
            }

            if (detection.Executable is null)
            {
                blockers.Add("Select the game executable as well as its folder so the ColdClient launcher can be configured.");
            }
            else
            {
                var loaderIni = Path.Combine(template, "ColdClientLoader.ini");
                var relativeExe = Path.GetRelativePath(coldClient, detection.Executable);
                var ini = File.ReadAllText(loaderIni);
                ini = SetIniValue(ini, "Exe", relativeExe);
                if (!string.IsNullOrWhiteSpace(gameId)) ini = SetIniValue(ini, "AppId", gameId);
                var launchArguments = GetSteamLaunchArguments(detection.GameDirectory, gameId, notes);
                ini = SetIniValue(ini, "ExeCommandLine", launchArguments);
                ini = SetIniValue(ini, "DllsToInjectFolder", includeSteamStubHelpers ? "extra_dlls" : string.Empty);
                items.Add(TextItem(Path.Combine(coldClient, "ColdClientLoader.ini"), ini,
                    $"ColdClient launcher config pointing to '{Path.GetFileName(detection.Executable)}'"));
                var is64 = ReadExecutableIs64Bit(detection.Executable) ?? !File.Exists(Path.Combine(detection.GameDirectory, "steam_api.dll"));
                var recommendedLoader = is64 ? "steamclient_loader_x64.exe" : "steamclient_loader_x86.exe";
                var launcherPath = Path.Combine(coldClient, "Launch ColdClient.bat");
                var launcherContent = "@echo off\r\n" +
                    "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"%~dp0link_steam_userdata.ps1\"\r\n" +
                    "if errorlevel 1 exit /b %errorlevel%\r\n" +
                    $"\"%~dp0{recommendedLoader}\"\r\n";
                items.Add(TextItem(launcherPath, launcherContent, "ColdClient launcher with Steam userdata linking"));
                items.Add(CreateShortcutPlanItem(EnablerTarget.SteamColdClient,
                    Path.GetFileNameWithoutExtension(detection.Executable), launcherPath, coldClient,
                    iconPath: detection.Executable));
                notes.Add($"Launch the game via '{launcherPath}' (links Steam userdata, then starts the {recommendedLoader} configured for '{relativeExe}').");
            }

            if (includeSteamStubHelpers)
            {
                var helperRoot = Path.Combine(EmbeddedColdClientRuntime.RootPath, "extra_dlls");
                foreach (var name in new[] { "steamstub_x32.dll", "steamstub_x64.dll" })
                {
                    var source = Path.Combine(helperRoot, name);
                    if (File.Exists(source))
                        items.Add(CopyItem(Path.Combine(extraDlls, name), source, "Optional SteamStub compatibility helper (injected at startup)"));
                    else
                        blockers.Add($"The selected SteamStub helper {name} is missing from AchievementSync's bundled payload.");
                }
                notes.Add("SteamStub compatibility helpers are selected and will be injected at startup from _ColdClient\\extra_dlls.");
            }
            else
            {
                notes.Add("Optional SteamStub compatibility helpers are bundled but disabled by default. Select the helper option only if this game requires it.");
            }
        }

        if (!string.IsNullOrWhiteSpace(gameId))
        {
            items.Add(TextItem(Path.Combine(settings, "steam_appid.txt"), gameId, "Steam AppID used by the emulator"));
            var output = FindSteamOutput(detection.GameDirectory, gameId);
            var outputSettings = output is null ? null : Path.Combine(output, "steam_settings");
            if (outputSettings is not null && File.Exists(Path.Combine(outputSettings, "achievements.json")))
            {
                foreach (var name in new[] { "achievements.json", "configs.app.ini", "stats.json" })
                {
                    var source = Path.Combine(outputSettings, name);
                    if (File.Exists(source)) items.Add(CopyItem(Path.Combine(settings, name), source, $"Generated Steam metadata: {name}"));
                }
                foreach (var name in new[] { "img", "controller" })
                {
                    var source = Path.Combine(outputSettings, name);
                    if (Directory.Exists(source)) AddDirectoryCopyPlan(source, Path.Combine(settings, name), items,
                        name == "img" ? "Generated achievement artwork" : "Generated controller metadata");
                }
                notes.Add($"Steam definitions, INI, and artwork will be copied from {outputSettings}. AchievementSync's {Path.Combine(_metadataRoot, gameId, "achievements.json")} stores earned state only and is not the emulator catalog.");
            }
            else
            {
                blockers.Add($"No generated Steam catalog was found for AppID {gameId}. Generate or refresh its Steam metadata before applying; achievements.json and the optional img artwork folder are required by the adapter.");
            }
        }
        else
        {
            blockers.Add("No Steam AppID was detected. Set the numeric AppID in the wizard before generating a plan.");
        }

        items.Add(TextItem(Path.Combine(settings, "configs.user.ini"),
            "[user::general]\r\naccount_name=AchievementSync\r\nlanguage=english\r\n",
            "Steam emulator user configuration"));

    }

    private static bool IsCompleteColdClientTemplate(string directory) =>
        Directory.Exists(directory)
        && RequiredColdClientFiles.All(name => File.Exists(Path.Combine(directory, name)) && new FileInfo(Path.Combine(directory, name)).Length > 0);

    private const string ColdClientUserDataLinkScript =
        "$ErrorActionPreference = 'Stop'\r\n" +
        "$steamPath = (Get-ItemProperty -Path 'HKLM:\\SOFTWARE\\Valve\\Steam' -ErrorAction SilentlyContinue).InstallPath\r\n" +
        "if (-not $steamPath) { $steamPath = (Get-ItemProperty -Path 'HKLM:\\SOFTWARE\\WOW6432Node\\Valve\\Steam' -ErrorAction SilentlyContinue).InstallPath }\r\n" +
        "if (-not $steamPath) { Write-Error 'Steam install path was not found in the registry.'; exit 1 }\r\n" +
        "$source = Join-Path $steamPath 'userdata'\r\n" +
        "$target = Join-Path $PSScriptRoot 'userdata'\r\n" +
        "if (-not (Test-Path -LiteralPath $source)) { Write-Error \"Steam userdata folder not found: $source\"; exit 1 }\r\n" +
        "if (Test-Path -LiteralPath $target) {\r\n" +
        "  $item = Get-Item -LiteralPath $target -Force\r\n" +
        "  if ($item.LinkType) { Remove-Item -LiteralPath $target -Force }\r\n" +
        "  else { $backup = 'userdata_backup_' + (Get-Date -Format 'yyyyMMdd_HHmmss'); Rename-Item -LiteralPath $target -NewName $backup }\r\n" +
        "}\r\n" +
        "New-Item -ItemType Junction -Path $target -Target $source | Out-Null\r\n" +
        "if ((Get-Item -LiteralPath $target -Force).LinkType -ne 'Junction') { Write-Error 'Steam userdata junction could not be verified.'; exit 1 }\r\n";

    private static readonly string[] RequiredColdClientFiles =
    [
        "ColdClientLoader.ini",
        "steamclient_loader_x64.exe",
        "steamclient_loader_x86.exe",
        "steamclient.dll",
        "steamclient64.dll"
    ];

    private void BuildUplayPlan(EnablerDetection detection, EnablerTarget target, string? gameId,
        List<EnablerPlanItem> items, List<string> notes, List<string> warnings, List<string> blockers)
    {
        var isR2 = target == EnablerTarget.UplayR2;
        var variantName = isR2 ? "Ubisoft Connect R2" : "Ubisoft Connect R1";
        var markerNames = isR2
            ? new HashSet<string>(["uplay_r2.ini", "upc_r2.ini"], StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(["uplay_r1.ini", "upc_r1.ini"], StringComparer.OrdinalIgnoreCase);
        var markerScan = FindUbisoftConfigurationMarker(detection.GameDirectory, markerNames);
        if (markerScan.Error is not null)
        {
            blockers.Add($"Unable to verify {variantName} configuration because the selected game folder could not be fully scanned ({markerScan.Error}). Check the folder permissions and try again.");
            return;
        }
        if (!markerScan.Found)
        {
            var markerVariant = isR2 ? "Ubisoft R2" : "Ubisoft R1";
            var expectedMarkers = isR2 ? "uplay_r2.ini or upc_r2.ini" : "uplay_r1.ini or upc_r1.ini";
            blockers.Add($"{markerVariant} configuration was not detected. The selected game folder must contain {expectedMarkers} before Achievement Enabler can configure this game.");
            return;
        }

        string? bundledRuntime = null;
        try
        {
            bundledRuntime = isR2 ? EmbeddedUplayR2Runtime.EnsureReady() : EmbeddedUplayR1Runtime.EnsureReady();
            var suffix = isR2 ? "r2" : "r1";
            RequireRuntimeFiles(bundledRuntime,
                $"upc_{suffix}.ini", $"upc_{suffix}_loader.dll", $"upc_{suffix}_loader64.dll",
                $"uplay_{suffix}.ini", $"uplay_{suffix}_loader.dll", $"uplay_{suffix}_loader64.dll");
        }
        catch (Exception ex)
        {
            blockers.Add($"Failed to extract bundled {variantName} emulator: {ex.Message}");
            return;
        }

        var loaderNames = isR2
            ? new[] { "upc_r2_loader.dll", "upc_r2_loader64.dll", "uplay_r2_loader.dll", "uplay_r2_loader64.dll" }
            : new[] { "upc_r1_loader.dll", "upc_r1_loader64.dll", "uplay_r1_loader.dll", "uplay_r1_loader64.dll" };
        var loaderPath = FindExistingLoader(detection.GameDirectory, detection.Executable, loaderNames, out var ambiguous);

        if (loaderPath is null)
        {
            if (ambiguous)
            {
                blockers.Add("More than one Ubisoft loader DLL was found. Select a game executable to disambiguate the loader location.");
                return;
            }

            var is64 = ReadExecutableIs64Bit(detection.Executable) ?? true;
            var defaultDir = detection.Executable is not null ? Path.GetDirectoryName(detection.Executable)! : detection.GameDirectory;
            var defaultLoaderName = isR2
                ? (is64 ? "uplay_r2_loader64.dll" : "uplay_r2_loader.dll")
                : (is64 ? "uplay_r1_loader64.dll" : "uplay_r1_loader.dll");
            loaderPath = Path.Combine(defaultDir, defaultLoaderName);
        }

        var destination = Path.GetDirectoryName(loaderPath)!;
        var loaderName = Path.GetFileName(loaderPath);

        var isUpc = loaderName.StartsWith("upc_", StringComparison.OrdinalIgnoreCase);
        var is64Bit = Is64BitLoader(loaderName);
        var replacementDllName = isR2
            ? (isUpc ? (is64Bit ? "upc_r2_loader64.dll" : "upc_r2_loader.dll") : (is64Bit ? "uplay_r2_loader64.dll" : "uplay_r2_loader.dll"))
            : (isUpc ? (is64Bit ? "upc_r1_loader64.dll" : "upc_r1_loader.dll") : (is64Bit ? "uplay_r1_loader64.dll" : "uplay_r1_loader.dll"));
        var iniName = isUpc ? (isR2 ? "upc_r2.ini" : "upc_r1.ini") : (isR2 ? "uplay_r2.ini" : "uplay_r1.ini");

        var loaderSource = Path.Combine(bundledRuntime, replacementDllName);
        var iniSource = Path.Combine(bundledRuntime, iniName);

        if (!File.Exists(loaderSource) || new FileInfo(loaderSource).Length == 0
            || !File.Exists(iniSource) || new FileInfo(iniSource).Length == 0)
        {
            blockers.Add($"The bundled {variantName} payload is missing {replacementDllName} or {iniName}.");
            return;
        }

        if (File.Exists(loaderPath))
        {
            items.Add(RenameItem(loaderPath, loaderPath + ".BAK", $"Backup original Ubisoft loader ({loaderName})"));
        }
        items.Add(CopyItem(loaderPath, loaderSource, $"Bundled {variantName} loader ({replacementDllName})"));

        var achievementPrefix = string.Empty;
        var schemaPath = Path.Combine(destination, "achievements_schema.json");
        var rootSchemaPath = Path.Combine(detection.GameDirectory, "achievements_schema.json");

        if (!string.IsNullOrWhiteSpace(gameId))
        {
            var achievementFile = FindSteamAchievementsFile(detection.GameDirectory, gameId);
            var percentagesPath = Path.Combine(_metadataRoot, gameId, "achievementpercentages.json");
            var schema = achievementFile is null ? null : BuildUplaySchema(achievementFile, percentagesPath, out achievementPrefix);
            if (schema is not null)
            {
                items.Add(new EnablerPlanItem("write", rootSchemaPath, null, schema, "Uplay achievements schema generated from Steam catalog definitions"));
                if (!string.Equals(destination, detection.GameDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    items.Add(new EnablerPlanItem("write", schemaPath, null, schema, "Uplay achievements schema beside loader INI"));
                }
                notes.Add($"Uplay achievements schema generated with prefix '{achievementPrefix}' for Steam AppID {gameId}.");
            }
            else
            {
                notes.Add($"No existing Steam catalog output found for AppID {gameId}. If achievements are needed, use 'Refresh this AppID with generator'.");
            }
        }
        else
        {
            warnings.Add("No cross-listed Steam AppID was provided. Enter a Steam AppID in Game ID to generate achievements_schema.json.");
        }

        var iniText = File.ReadAllText(iniSource);
        var existingIniPath = Path.Combine(destination, iniName);
        if (File.Exists(existingIniPath))
        {
            try
            {
                var existingContent = File.ReadAllText(existingIniPath);
                var dlcMatch = Regex.Match(existingContent, @"(?s)\[DLC\].*$", RegexOptions.IgnoreCase);
                if (dlcMatch.Success)
                {
                    iniText = Regex.Replace(iniText, @"(?s)\[DLC\].*$", dlcMatch.Value.TrimEnd(), RegexOptions.IgnoreCase);
                    notes.Add($"Preserved existing [DLC] / [Items] / [Chunks] sections from {iniName}.");
                }
            }
            catch { }
        }

        var savePath = Path.Combine(_applicationDataRoot, "GSE Saves", gameId ?? "unknown");
        iniText = SetIniValue(iniText, "Achievements", "1");
        iniText = SetIniValue(iniText, "SaveType", "2");
        iniText = SetIniValue(iniText, "AchSaveType", "1");
        iniText = SetIniValue(iniText, "SavePath", savePath);
        iniText = SetIniValue(iniText, "AchSavePath", savePath);
        iniText = SetIniValue(iniText, "AchKeyPrefix", achievementPrefix);
        items.Add(TextItem(Path.Combine(destination, iniName), iniText, $"Matching Ubisoft INI ({iniName}) with achievements enabled and save/schema paths set"));

        if (!string.IsNullOrWhiteSpace(detection.Executable))
            items.Add(CreateShortcutPlanItem(target, Path.GetFileNameWithoutExtension(detection.Executable), detection.Executable,
                Path.GetDirectoryName(detection.Executable)!, arguments: GetSteamLaunchArguments(detection.GameDirectory, gameId, notes),
                iconPath: detection.Executable));
        else
            warnings.Add($"No executable was selected, so the {variantName} desktop shortcut cannot be created.");

        notes.Add($"{variantName} emulator configured in '{destination}'. Save data and earned achievements will be stored in '{savePath}'.");
    }

    private (bool Found, string? Error) FindUbisoftConfigurationMarker(
        string gameDirectory, IReadOnlySet<string> markerNames)
    {
        try
        {
            var excludedRoots = new[]
            {
                _adaptersRoot,
                _metadataRoot,
                _universeLanDataRoot,
                Path.Combine(_localAppDataRoot, "AchievementSync"),
                Path.Combine(_applicationDataRoot, "Achievements"),
                EmbeddedUplayR1Runtime.RootPath,
                EmbeddedUplayR2Runtime.RootPath,
                AppContext.BaseDirectory,
                Path.Combine(AppContext.BaseDirectory, "Resources"),
                FindSourceResourcesDirectory()
            }.Where(root => !string.IsNullOrWhiteSpace(root))
                .Select(root => Path.GetFullPath(root!))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var selectedRoot = Path.GetFullPath(gameDirectory);
            var rootAttributes = File.GetAttributes(selectedRoot);
            if ((rootAttributes & FileAttributes.Directory) == 0)
                return (false, "the selected path is not a directory");

            // Treat the selected folder itself as the installation root if it is a junction,
            // but reject nested links that resolve outside that selected installation.
            if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
            {
                var rootTarget = new DirectoryInfo(selectedRoot).ResolveLinkTarget(returnFinalTarget: true);
                if (rootTarget is null)
                    return (false, "the selected folder link could not be resolved");
                selectedRoot = Path.GetFullPath(rootTarget.FullName);
                if ((File.GetAttributes(selectedRoot) & FileAttributes.Directory) == 0)
                    return (false, "the selected folder link does not point to a directory");
            }
            if (excludedRoots.Any(root => IsPathWithin(root, selectedRoot)))
                return (false, "the selected folder is an AchievementSync application, resource, adapter, or metadata directory");

            bool IsExcluded(string path) => excludedRoots.Any(root => IsPathWithin(root, path));

            var pending = new Stack<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var found = false;
            pending.Push(selectedRoot);
            while (pending.Count > 0)
            {
                var currentDirectory = Path.GetFullPath(pending.Pop());
                var currentAttributes = File.GetAttributes(currentDirectory);
                if ((currentAttributes & FileAttributes.ReparsePoint) != 0)
                {
                    var currentTarget = new DirectoryInfo(currentDirectory).ResolveLinkTarget(returnFinalTarget: true);
                    if (currentTarget is null)
                        return (false, "a nested directory link could not be resolved");
                    currentDirectory = Path.GetFullPath(currentTarget.FullName);
                    if (!IsPathWithin(selectedRoot, currentDirectory)) continue;
                    currentAttributes = File.GetAttributes(currentDirectory);
                }
                if ((currentAttributes & FileAttributes.Directory) == 0) continue;
                if (IsExcluded(currentDirectory)) continue;
                if (!visited.Add(currentDirectory)) continue;

                foreach (var file in Directory.GetFiles(currentDirectory, "*", SearchOption.TopDirectoryOnly))
                {
                    if (!markerNames.Contains(Path.GetFileName(file))) continue;
                    var attributes = File.GetAttributes(file);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        var fileTarget = new FileInfo(file).ResolveLinkTarget(returnFinalTarget: true);
                        if (fileTarget is null)
                            return (false, "a matching marker link could not be resolved");
                        var targetPath = Path.GetFullPath(fileTarget.FullName);
                        if (!IsPathWithin(selectedRoot, targetPath) || IsExcluded(targetPath)) continue;
                        attributes = File.GetAttributes(targetPath);
                        if ((attributes & FileAttributes.Directory) != 0) continue;
                    }
                    found = true;
                }

                foreach (var childDirectory in Directory.GetDirectories(currentDirectory, "*", SearchOption.TopDirectoryOnly))
                {
                    var attributes = File.GetAttributes(childDirectory);
                    var directoryToScan = Path.GetFullPath(childDirectory);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        var directoryTarget = new DirectoryInfo(childDirectory).ResolveLinkTarget(returnFinalTarget: true);
                        if (directoryTarget is null)
                            return (false, "a nested directory link could not be resolved");
                        directoryToScan = Path.GetFullPath(directoryTarget.FullName);
                        if (!IsPathWithin(selectedRoot, directoryToScan) || IsExcluded(directoryToScan)) continue;
                        if ((File.GetAttributes(directoryToScan) & FileAttributes.Directory) == 0) continue;
                    }
                    if (IsExcluded(directoryToScan)) continue;
                    pending.Push(directoryToScan);
                }
            }

            return (found, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                           or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return (false, exception.Message);
        }
    }

    private static string? FindSourceResourcesDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src", "AchievementSync.Core", "Resources");
            if (Directory.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    private void BuildLumaPlayPlan(EnablerDetection detection, string? gameId,
        List<EnablerPlanItem> items, List<string> notes, List<string> warnings, List<string> blockers)
    {
        string? lumaRuntime = null;
        try
        {
            lumaRuntime = EmbeddedLumaPlayRuntime.EnsureReady();
            RequireRuntimeFiles(lumaRuntime, "LumaPlay_x64.exe", "LumaPlay_x86.exe",
                Path.Combine("LumaPlayFiles", "LumaPlay.ini"),
                Path.Combine("LumaPlayFiles", "LumaPlay_x64.dll"),
                Path.Combine("LumaPlayFiles", "LumaPlay_x86.dll"),
                Path.Combine("LumaPlayFiles", "LumaPlaySounds", "AchievementUnlocked.wav"));
        }
        catch (Exception ex)
        {
            blockers.Add($"Failed to extract bundled LumaPlay 2.2.6 runtime: {ex.Message}");
            return;
        }

        var executable = detection.Executable ?? FindCandidateExecutables(detection.GameDirectory, EnablerTarget.UplayLumaPlay).FirstOrDefault();
        var destination = executable is not null ? Path.GetDirectoryName(executable)! : detection.GameDirectory;
        var is64Bit = ReadExecutableIs64Bit(executable)
                      ?? File.Exists(Path.Combine(destination, "uplay_r1_loader64.dll"))
                      || !File.Exists(Path.Combine(destination, "uplay_r1_loader.dll"));

        var exeName = is64Bit ? "LumaPlay_x64.exe" : "LumaPlay_x86.exe";
        var dllName = is64Bit ? "LumaPlay_x64.dll" : "LumaPlay_x86.dll";
        var lumaFilesDest = Path.Combine(destination, "LumaPlayFiles");

        items.Add(new EnablerPlanItem("lumaplay-wrapper", Path.Combine(destination, exeName), Path.Combine(lumaRuntime, exeName), null,
            $"LumaPlay 2.2.6 launcher ({exeName})"));
        items.Add(CopyItem(Path.Combine(lumaFilesDest, dllName), Path.Combine(lumaRuntime, "LumaPlayFiles", dllName),
            $"LumaPlay 2.2.6 runtime library ({dllName})"));
        items.Add(CopyItem(Path.Combine(lumaFilesDest, "LumaPlaySounds", "AchievementUnlocked.wav"),
            Path.Combine(lumaRuntime, "LumaPlayFiles", "LumaPlaySounds", "AchievementUnlocked.wav"),
            "LumaPlay achievement unlock sound"));

        // If original Ubisoft uplay_r164.dll / uplay_r1.dll exists in Ubisoft Game Launcher, copy it to LumaPlayFiles\UbiAPI.dll
        var ubiLauncherDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Ubisoft", "Ubisoft Game Launcher");
        var originalUbiDll = is64Bit ? Path.Combine(ubiLauncherDir, "uplay_r164.dll") : Path.Combine(ubiLauncherDir, "uplay_r1.dll");
        if (File.Exists(originalUbiDll))
        {
            items.Add(CopyItem(Path.Combine(lumaFilesDest, "UbiAPI.dll"), originalUbiDll,
                "Original Ubisoft Uplay API library copied as LumaPlayFiles\\UbiAPI.dll"));
        }
        else
        {
            warnings.Add($"LumaPlay requires the original Ubisoft {(is64Bit ? "uplay_r164.dll" : "uplay_r1.dll")} copied into '{lumaFilesDest}' and renamed to UbiAPI.dll.");
        }

        // Build LumaPlay.ini with GameExe and [Achievements]
        var iniSourcePath = Path.Combine(lumaRuntime, "LumaPlayFiles", "LumaPlay.ini");
        var iniText = File.Exists(iniSourcePath) ? File.ReadAllText(iniSourcePath) : string.Empty;
        if (executable is not null)
            iniText = SetIniValue(iniText, "GameExe", Path.GetFileName(executable));

        var uplayGameId = ReadUplayAppId(destination) ?? ReadUplayAppId(detection.GameDirectory) ?? gameId ?? "0";
        var achLines = new List<string>();
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            var achFile = FindSteamAchievementsFile(detection.GameDirectory, gameId);
            if (achFile is not null && File.Exists(achFile))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(achFile));
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        int idx = 1;
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            var name = ReadLocalizedText(el, "displayName");
                            var desc = ReadLocalizedText(el, "description");
                            if (string.IsNullOrWhiteSpace(name) && el.TryGetProperty("name", out var nEl))
                                name = nEl.GetString() ?? $"Achievement {idx}";
                            var entryText = string.IsNullOrWhiteSpace(desc) ? name : $"{name} - {desc}";
                            achLines.Add($"Achievement_{idx} = {entryText}");
                            idx++;
                        }
                    }
                }
                catch { }
            }
        }

        var achSection = new StringBuilder();
        achSection.AppendLine("[Achievements]");
        achSection.AppendLine("GenerateAchievementReportOnExit = 1");
        achSection.AppendLine($"NumberOfAchievements = {achLines.Count}");
        achSection.AppendLine($"UplayGameID = {uplayGameId}");
        achSection.AppendLine();
        foreach (var line in achLines) achSection.AppendLine(line);

        if (Regex.IsMatch(iniText, @"(?ms)^\[Achievements\].*?(?=^\[|\z)"))
        {
            iniText = Regex.Replace(iniText, @"(?ms)^\[Achievements\].*?(?=^\[|\z)", achSection.ToString().TrimEnd() + "\r\n\r\n");
        }
        else
        {
            iniText = iniText.TrimEnd() + "\r\n\r\n" + achSection.ToString();
        }

        items.Add(TextItem(Path.Combine(lumaFilesDest, "LumaPlay.ini"), iniText,
            "LumaPlay configuration (LumaPlayFiles/LumaPlay.ini) with GameExe and [Achievements]"));
        var lumaLauncher = Path.Combine(destination, exeName);
        if (executable is not null)
            items.Add(CreateShortcutPlanItem(EnablerTarget.UplayLumaPlay, Path.GetFileNameWithoutExtension(executable),
                lumaLauncher, destination, GetSteamLaunchArguments(detection.GameDirectory, gameId, notes), executable));
        notes.Add($"LumaPlay 2.2.6 ({(is64Bit ? "x64" : "x86")}) configured in '{destination}'. Launch the game via '{exeName}'. Enable the LumaPlay Watcher in Platforms/Settings to monitor HKCU\\SOFTWARE\\LumaPlay.");
    }

    public async Task<EnablerGeneratorRefreshResult> RefreshEpicMetadataAsync(
        string? gameIdOrNamespace, string? gameDirectory = null, CancellationToken cancellationToken = default)
    {
        var ns = gameIdOrNamespace?.Trim();
        if (string.IsNullOrWhiteSpace(ns) && !string.IsNullOrWhiteSpace(gameDirectory))
        {
            ns = AdapterOnlineMetadataService.FindLocalEpicNamespace(gameDirectory);
            if (string.IsNullOrWhiteSpace(ns))
            {
                var title = InferGameTitle(gameDirectory, null);
                if (!string.IsNullOrWhiteSpace(title))
                    (ns, _) = await AdapterOnlineMetadataService.LookupEpicNamespaceAsync(title, cancellationToken).ConfigureAwait(false);
            }
        }

        if (string.IsNullOrWhiteSpace(ns))
            return new EnablerGeneratorRefreshResult(false, false, "Enter or detect an Epic namespace / sandboxId to fetch Epic achievements.");

        if (NumericSteamId.IsMatch(ns))
        {
            return await RefreshSteamMetadataAsync(ns, cancellationToken).ConfigureAwait(false);
        }

        return await AdapterOnlineMetadataService.RefreshEpicAchievementsAsync(ns, cancellationToken).ConfigureAwait(false);
    }

    public async Task<EnablerGeneratorRefreshResult> RefreshGogMetadataAsync(
        EnablerDetection detection, CancellationToken cancellationToken = default)
    {
        var galaxyNames = new[] { "Galaxy64.dll", "Galaxy.dll" };
        var galaxyDll = FindExistingLoader(detection.GameDirectory, detection.Executable, galaxyNames, out _);
        string? sdkVer = null;
        bool is64 = ReadExecutableIs64Bit(detection.Executable) ?? true;

        if (galaxyDll is not null && File.Exists(galaxyDll))
        {
            is64 = Path.GetFileName(galaxyDll).Equals("Galaxy64.dll", StringComparison.OrdinalIgnoreCase);
            sdkVer = ReadDllVersionString(galaxyDll);
        }

        return await AdapterOnlineMetadataService.RefreshGogUniverseLanAsync(sdkVer, is64, cancellationToken).ConfigureAwait(false);
    }

    public async Task<EnablerGeneratorRefreshResult> RefreshEaMetadataAsync(
        EnablerDetection detection, string? steamAppIdOverride, CancellationToken cancellationToken = default)
    {
        var xmlPath = ResolveInstallerDataPath(detection.GameDirectory);
        var (xmlTitle, _, xmlContentId, _, _) = ParseInstallerDataSummary(xmlPath);
        var title = !string.IsNullOrWhiteSpace(xmlTitle) ? xmlTitle : InferGameTitle(detection.GameDirectory, detection.Executable);
        var catalog = await AdapterOnlineMetadataService.LookupEaCatalogAsync(title, xmlContentId, cancellationToken).ConfigureAwait(false);

        var resolvedSteamId = !string.IsNullOrWhiteSpace(steamAppIdOverride) && NumericSteamId.IsMatch(steamAppIdOverride.Trim())
            ? steamAppIdOverride.Trim()
            : catalog?.SteamAppId ?? detection.SteamAppId;

        if (!string.IsNullOrWhiteSpace(resolvedSteamId) && NumericSteamId.IsMatch(resolvedSteamId))
        {
            var steamRes = await RefreshSteamMetadataAsync(resolvedSteamId, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(catalog?.OfrId))
                return new EnablerGeneratorRefreshResult(true, steamRes.Succeeded, $"EA Offer {catalog.OfrId} ready. {steamRes.Message}");
            return steamRes;
        }

        return catalog is not null
            ? new EnablerGeneratorRefreshResult(true, true, $"EA catalog info cached ({catalog.OfrId ?? catalog.ContentId}).")
            : new EnablerGeneratorRefreshResult(true, false, "Could not resolve EA offer or cross-listed Steam AppID; using local installerdata.xml.");
    }

    private void BuildEpicPlan(EnablerDetection detection, string? gameId,
        List<EnablerPlanItem> items, List<string> notes, List<string> warnings, List<string> blockers)
    {
        string? epicRuntime = null;
        try
        {
            epicRuntime = EmbeddedEpicRuntime.EnsureReady();
            RequireRuntimeFiles(epicRuntime, "EOSSDK-Win64-Shipping.dll", "EOSSDK-Win32-Shipping.dll", "NemirtingasEpicEmu.json");
        }
        catch (Exception ex)
        {
            blockers.Add($"Failed to extract bundled Nemirtingas Epic Emulator: {ex.Message}");
            return;
        }

        var executable = detection.Executable ?? FindCandidateExecutables(detection.GameDirectory, EnablerTarget.EpicEmulator).FirstOrDefault();
        var sdkNames = new[] { "EOSSDK-Win64-Shipping.dll", "EOSSDK-Win32-Shipping.dll" };
        var sdkDll = FindExistingLoader(detection.GameDirectory, executable, sdkNames, out var ambiguous);

        if (sdkDll is null)
        {
            if (ambiguous)
            {
                blockers.Add("More than one EOSSDK loader DLL was found. Select a specific game executable to disambiguate.");
                return;
            }

            var is64 = ReadExecutableIs64Bit(executable) ?? true;
            var defaultDir = executable is not null ? Path.GetDirectoryName(executable)! : detection.GameDirectory;
            var defaultDllName = is64 ? "EOSSDK-Win64-Shipping.dll" : "EOSSDK-Win32-Shipping.dll";
            sdkDll = Path.Combine(defaultDir, defaultDllName);
        }

        var destination = Path.GetDirectoryName(sdkDll)!;
        var isWin32 = Path.GetFileName(sdkDll).Contains("Win32", StringComparison.OrdinalIgnoreCase);
        var sourceDllName = isWin32 ? "EOSSDK-Win32-Shipping.dll" : "EOSSDK-Win64-Shipping.dll";
        var sourceDllPath = Path.Combine(epicRuntime, sourceDllName);

        if (!File.Exists(sourceDllPath) || new FileInfo(sourceDllPath).Length == 0)
        {
            blockers.Add($"Bundled Nemirtingas EOSSDK DLL '{sourceDllName}' not found in runtime.");
            return;
        }

        if (File.Exists(sdkDll) && !File.Exists(sdkDll + ".BAK"))
        {
            items.Add(RenameItem(sdkDll, sdkDll + ".BAK", $"Backup original {Path.GetFileName(sdkDll)} to .BAK"));
        }
        items.Add(CopyItem(sdkDll, sourceDllPath, $"Nemirtingas Epic Emulator (_no_network) EOSSDK replacement ({sourceDllName})"));

        var settingsDir = Path.Combine(destination, "nepice_settings");
        var templateJsonPath = Path.Combine(epicRuntime, "NemirtingasEpicEmu.json");
        var namespaceOrAppId = AdapterOnlineMetadataService.FindLocalEpicNamespace(detection.GameDirectory);
        if (string.IsNullOrWhiteSpace(namespaceOrAppId) && !NumericSteamId.IsMatch(gameId ?? string.Empty))
            namespaceOrAppId = gameId;
        if (!AdapterOnlineMetadataService.LooksLikeEpicNamespace(namespaceOrAppId))
        {
            blockers.Add("A valid 32-character Epic product namespace was not found. Select the game folder with its .egstore manifest or enter the confirmed namespace before planning; no placeholder config will be generated.");
            return;
        }
        var crossListedSteamAppId = NumericSteamId.IsMatch(gameId ?? string.Empty)
            ? gameId
            : NumericSteamId.IsMatch(detection.SteamAppId ?? string.Empty) ? detection.SteamAppId : null;

        var epicUserId = "17380c2a51230d05a341a2319657af57";
        if (File.Exists(templateJsonPath) && new FileInfo(templateJsonPath).Length > 0)
        {
            try
            {
                var jsonNode = JsonNode.Parse(File.ReadAllBytes(templateJsonPath));
                if (jsonNode?["EOSEmu"]?["Application"] is JsonObject appObj)
                    appObj["AppId"] = namespaceOrAppId;
                if (jsonNode?["EOSEmu"]?["User"]?["EpicId"]?.ToString() is { Length: > 0 } eid)
                    epicUserId = eid;
                var configBytes = JsonSerializer.SerializeToUtf8Bytes(jsonNode, JsonOptions);
                items.Add(new EnablerPlanItem("write", Path.Combine(settingsDir, "NemirtingasEpicEmu.json"), null, configBytes,
                    "Nemirtingas Epic Emulator configuration (nepice_settings/NemirtingasEpicEmu.json)"));
            }
            catch
            {
                items.Add(CopyItem(Path.Combine(settingsDir, "NemirtingasEpicEmu.json"), templateJsonPath,
                    "Nemirtingas Epic Emulator configuration template"));
            }
        }

        // 1. Prefer native Epic achievements_db.json + achievements_images fetched from api.epicgames.dev
        bool copiedEpicAchievements = false;
        if (!string.IsNullOrWhiteSpace(namespaceOrAppId) && namespaceOrAppId != "00000000000000000000000000000000")
        {
            var epicOutDir = AdapterOnlineMetadataService.GetEpicNamespaceOutputDir(namespaceOrAppId);
            var epicDbFile = Path.Combine(epicOutDir, "achievements_db.json");
            var epicImgDir = Path.Combine(epicOutDir, "achievements_images");
            if (File.Exists(epicDbFile))
            {
                items.Add(CopyItem(Path.Combine(settingsDir, "achievements_db.json"), epicDbFile,
                    "Epic achievements database fetched from api.epicgames.dev"));
                if (Directory.Exists(epicImgDir))
                {
                    AddDirectoryCopyPlan(epicImgDir, Path.Combine(settingsDir, "achievements_images"), items,
                        "Epic achievement icons fetched from api.epicgames.dev");
                }
                notes.Add($"Epic localized achievements_db.json and icons copied from '{epicOutDir}'.");
                copiedEpicAchievements = true;
            }
        }

        // 2. Fallback: cross-listed Steam achievements schema if available
        if (!copiedEpicAchievements && !string.IsNullOrWhiteSpace(crossListedSteamAppId))
        {
            var steamAchFile = FindSteamAchievementsFile(detection.GameDirectory, crossListedSteamAppId);
            if (steamAchFile is not null)
            {
                var epicDbBytes = BuildEpicAchievementsDb(steamAchFile);
                if (epicDbBytes is not null)
                {
                    items.Add(new EnablerPlanItem("write", Path.Combine(settingsDir, "achievements_db.json"), null, epicDbBytes,
                        "Epic achievements database generated from Steam definitions"));
                    notes.Add("Epic achievements database (achievements_db.json) generated from cross-listed Steam catalog.");
                }

                var steamOutput = FindSteamOutput(detection.GameDirectory, crossListedSteamAppId);
                var imgDir = steamOutput is null ? null : Path.Combine(steamOutput, "steam_settings", "img");
                if (imgDir is not null && Directory.Exists(imgDir))
                {
                    AddDirectoryCopyPlan(imgDir, Path.Combine(settingsDir, "achievements_images"), items, "Epic achievement artwork");
                }
            }
            else
            {
                warnings.Add($"No Epic achievements_db.json was found for '{namespaceOrAppId}'. Keep Refresh enabled and enter the Epic namespace (or cross-listed Steam AppID) to fetch achievements_db.json and achievement icons.");
            }
        }

        if (executable is not null && File.Exists(executable))
        {
            var exeDir = Path.GetDirectoryName(executable)!;
            var exeLeaf = Path.GetFileName(executable);
            var folderTitle = Path.GetFileName(detection.GameDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var rawGameName = !string.IsNullOrWhiteSpace(folderTitle) && !IsGenericTitle(folderTitle)
                ? folderTitle
                : Path.GetFileNameWithoutExtension(executable);
            var invalid = Path.GetInvalidFileNameChars();
            var safeGameName = new string(rawGameName.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
            var launchBatPath = Path.Combine(exeDir, $"Launch {safeGameName}.bat");
            var launchBatContent = $"@echo off\r\ncd /d \"%~dp0\"\r\nstart /b \"{rawGameName}\" \"{exeLeaf}\" -AUTH_LOGIN=unused -AUTH_PASSWORD=cdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcd -AUTH_TYPE=exchangecode -epicapp={namespaceOrAppId} -epicenv=Prod -EpicPortal -epicusername=\"Player\" -epicuserid=4340353b292a150000e7d9b5a47b6343 -epicsandboxid={namespaceOrAppId} -epiclocale=en\r\n";
            items.Add(TextItem(launchBatPath, launchBatContent, $"Epic exchange-code launcher script (Launch {safeGameName}.bat)"));
            items.Add(CreateShortcutPlanItem(EnablerTarget.EpicEmulator, rawGameName, launchBatPath, exeDir, iconPath: executable));
        }
        else
        {
            warnings.Add("No game executable selected: Launch *.bat (required for -AUTH_TYPE=exchangecode -epicapp / -epicsandboxid) was not created. Select Game executable and regenerate the plan.");
        }

        var nemirSaveDir = Path.Combine(_applicationDataRoot, "NemirtingasEpicEmu", epicUserId, namespaceOrAppId!);
        notes.Add($"Nemirtingas Epic Emulator (_no_network) configured with namespace '{namespaceOrAppId}' in '{settingsDir}'. Emulator saves unlocks under '{nemirSaveDir}'.");
    }

    private void BuildGogPlan(EnablerDetection detection, string? gameId,
        List<EnablerPlanItem> items, List<string> notes, List<string> warnings, List<string> blockers)
    {
        string? bundledRuntime = null;
        try
        {
            bundledRuntime = EmbeddedUniverseLanRuntime.EnsureReady();
            RequireRuntimeFiles(bundledRuntime, "Galaxy.dll", "Galaxy64.dll", "UniverseLANServer.exe", "UniverseLANServer64.exe", "UniverseLAN.ini",
                Path.Combine("UniverseLANData", "Achievements.ini"), Path.Combine("UniverseLANData", "Config.ini"),
                Path.Combine("UniverseLANData", "DLC.ini"), Path.Combine("UniverseLANData", "Stats.ini"),
                Path.Combine("UniverseLANData", "UserData.ini"), Path.Combine("UniverseLANData", "Avatars", "files", "me.png"),
                Path.Combine("UniverseLANServerData", "Config.ini"), Path.Combine("UniverseLANServerData", "Avatars", "me.png"));
        }
        catch (Exception ex)
        {
            blockers.Add($"Failed to extract bundled UniverseLAN emulator: {ex.Message}");
            return;
        }

        var executable = detection.Executable ?? FindCandidateExecutables(detection.GameDirectory, EnablerTarget.GogUniverseLan).FirstOrDefault();
        var galaxyNames = new[] { "Galaxy64.dll", "Galaxy.dll" };
        var galaxyDll = FindExistingLoader(detection.GameDirectory, executable, galaxyNames, out var ambiguous);

        if (galaxyDll is null)
        {
            if (ambiguous)
            {
                blockers.Add("More than one Galaxy.dll was found. Select a game executable to disambiguate.");
                return;
            }

            var is64 = ReadExecutableIs64Bit(executable) ?? true;
            var defaultDir = executable is not null ? Path.GetDirectoryName(executable)! : detection.GameDirectory;
            var defaultDllName = is64 ? "Galaxy64.dll" : "Galaxy.dll";
            galaxyDll = Path.Combine(defaultDir, defaultDllName);
        }

        var destination = Path.GetDirectoryName(galaxyDll)!;
        var is64Bit = Path.GetFileName(galaxyDll).Equals("Galaxy64.dll", StringComparison.OrdinalIgnoreCase);
        var replacementDllName = is64Bit ? "Galaxy64.dll" : "Galaxy.dll";
        var serverExeName = is64Bit ? "UniverseLANServer64.exe" : "UniverseLANServer.exe";

        // UniverseLAN must not replace the original library unless the SDK version can be
        // identified and a compatible bundled or cached runtime has been located.
        if (!File.Exists(galaxyDll))
        {
            blockers.Add($"The game has no Galaxy SDK library at the selected loader location. Select the game executable or provide the original Galaxy.dll / Galaxy64.dll before configuring UniverseLAN.");
            return;
        }
        string? gameSdkVersion = ReadDllVersionString(galaxyDll);
        if (string.IsNullOrWhiteSpace(gameSdkVersion))
        {
            blockers.Add($"The SDK version in {Path.GetFileName(galaxyDll)} could not be read. The original Galaxy DLL will be left untouched because compatibility cannot be confirmed.");
            return;
        }
        string gogSourceFolder = bundledRuntime;
        if (!string.IsNullOrWhiteSpace(gameSdkVersion))
        {
            var matchedFolder = AdapterOnlineMetadataService.FindMatchingUniverseLanFolder(gameSdkVersion, is64Bit, out var matchMethod);
            if (matchedFolder is not null)
            {
                gogSourceFolder = matchedFolder;
                notes.Add($"Matched GOG Galaxy SDK {gameSdkVersion} via {matchMethod}.");
            }
            else
            {
                var bundledSdkVersion = ReadDllVersionString(Path.Combine(bundledRuntime, replacementDllName)) ?? "1.99.0.0";
                blockers.Add(
                    $"No compatible UniverseLAN build matched the game's {replacementDllName} SDK version '{gameSdkVersion}' (bundled version is '{bundledSdkVersion}'). " +
                    "The original Galaxy DLL will be left untouched. Install a compatible UniverseLAN runtime through an AchievementSync update or use a previously cached compatible runtime.");
                return;
            }
        }
        var sourceDllPath = Path.Combine(gogSourceFolder, replacementDllName);
        var sourceServerPath = Path.Combine(gogSourceFolder, serverExeName);

        if (!File.Exists(sourceDllPath) || new FileInfo(sourceDllPath).Length == 0
            || !File.Exists(sourceServerPath) || new FileInfo(sourceServerPath).Length == 0)
        {
            blockers.Add($"UniverseLAN files '{replacementDllName}' or '{serverExeName}' not found in '{gogSourceFolder}'.");
            return;
        }

        if (File.Exists(galaxyDll) && !File.Exists(galaxyDll + ".BAK"))
        {
            items.Add(RenameItem(galaxyDll, galaxyDll + ".BAK", $"Backup original Galaxy library ({replacementDllName}) to .BAK"));
        }
        items.Add(CopyItem(galaxyDll, sourceDllPath, $"UniverseLAN Galaxy emulator replacement ({replacementDllName})"));
        items.Add(CopyItem(Path.Combine(destination, serverExeName), sourceServerPath, $"UniverseLAN server executable ({serverExeName})"));

        // Architecture cleanup (deploy_universelan.ps1): remove unneeded opposite-bitness binaries if present
        // Keep opposite-architecture original files. They may be used by another executable
        // in a mixed-bitness install and are not needed to make the selected game work.

        var localAppDataUniverseLan = _universeLanDataRoot;
        var iniDest = Path.Combine(localAppDataUniverseLan, "UniverseLAN.ini");
        var iniSource = File.Exists(Path.Combine(gogSourceFolder, "UniverseLAN.ini"))
            ? Path.Combine(gogSourceFolder, "UniverseLAN.ini")
            : Path.Combine(bundledRuntime, "UniverseLAN.ini");
        if (File.Exists(iniSource))
        {
            if (!File.Exists(iniDest))
                items.Add(CopyItem(iniDest, iniSource, "UniverseLAN main configuration (LocalAppData/UniverseLAN/UniverseLAN.ini)"));
            else
                notes.Add("Existing LocalAppData\\UniverseLAN\\UniverseLAN.ini preserved (not overwritten).");
        }

        var gogId = FindGogAppId(detection.GameDirectory) ?? gameId;
        if (!string.IsNullOrWhiteSpace(gogId))
        {
            var appDataTarget = Path.Combine(localAppDataUniverseLan, gogId);

            var dataSrc = Directory.Exists(Path.Combine(gogSourceFolder, "UniverseLANData"))
                ? Path.Combine(gogSourceFolder, "UniverseLANData")
                : Path.Combine(bundledRuntime, "UniverseLANData");
            if (Directory.Exists(dataSrc))
                AddMissingDirectoryCopyPlan(dataSrc, Path.Combine(appDataTarget, "UniverseLANData"), items,
                    "UniverseLAN client data template (missing files only)", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Achievements.ini" });

            var catalogCandidates = new[] { gameId, detection.SteamAppId }
                .Where(candidate => NumericSteamId.IsMatch(candidate ?? string.Empty))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var catalogMatch = catalogCandidates
                .Select(candidate => (AppId: candidate!, Path: FindSteamAchievementsFile(detection.GameDirectory, candidate)))
                .FirstOrDefault(candidate => candidate.Path is not null);
            var catalogAppId = catalogMatch.AppId;
            var steamAchievements = catalogMatch.Path;
            if (steamAchievements is not null)
            {
                var achievementsPath = Path.Combine(appDataTarget, "UniverseLANData", "Achievements.ini");
                var existingAchievements = File.Exists(achievementsPath) ? File.ReadAllText(achievementsPath) : null;
                var generatedAchievements = UniverseLanAchievementDefinitions.Build(steamAchievements, existingAchievements);
                if (generatedAchievements is not null)
                {
                    items.Add(TextItem(achievementsPath, generatedAchievements,
                        $"UniverseLAN achievement definitions generated from AppID {catalogAppId}"));
                    notes.Add($"Generated UniverseLAN achievement definitions from the catalog for AppID {catalogAppId}.");
                }
                else
                {
                    warnings.Add($"The catalog for AppID {catalogAppId} contained no usable achievement definitions; no example Achievements.ini was installed.");
                }
            }
            else
            {
                warnings.Add($"No achievement catalog was found for AppID {catalogAppId}. Refresh or generate that AppID's catalog before planning GOG achievement definitions.");
            }

            var serverDataSrc = Directory.Exists(Path.Combine(gogSourceFolder, "UniverseLANServerData"))
                ? Path.Combine(gogSourceFolder, "UniverseLANServerData")
                : Path.Combine(bundledRuntime, "UniverseLANServerData");
            if (Directory.Exists(serverDataSrc))
                AddMissingDirectoryCopyPlan(serverDataSrc, Path.Combine(appDataTarget, "UniverseLANServerData"), items, "UniverseLAN server data template (missing files only)");

            notes.Add($"UniverseLAN data for GOG App ID {gogId} deployed to '{appDataTarget}'. Existing progress/INI files are preserved.");
        }
        else
        {
            warnings.Add("Could not determine GOG App ID (no goggame-<id>.info found). Enter the numeric GOG ID in Game ID to deploy game-specific UniverseLAN data.");
        }

        // Generate paired UniverseLANServer + game launcher (mirrors gog_universelan\make_shortcut.ps1)
        if (executable is not null && File.Exists(executable))
        {
            var exeDir = Path.GetDirectoryName(executable)!;
            var serverExeDest = Path.Combine(destination, serverExeName);
            var psLauncherPath = Path.Combine(exeDir, "_ae_gog_launch.ps1");
            var launchArguments = GetSteamLaunchArguments(detection.GameDirectory, gameId, notes);
            var safeArguments = launchArguments.Replace("'", "''", StringComparison.Ordinal);
            var psLauncherContent =
                "$ErrorActionPreference = 'SilentlyContinue'\r\n" +
                $"$serverProc = Start-Process -FilePath '{serverExeDest.Replace("'", "''")}' -WorkingDirectory '{destination.Replace("'", "''")}' -PassThru\r\n" +
                "Start-Sleep -Milliseconds 100\r\n" +
                $"$gameProc = Start-Process -FilePath '{executable.Replace("'", "''")}' -WorkingDirectory '{exeDir.Replace("'", "''")}' -ArgumentList '{safeArguments}' -PassThru\r\n" +
                "while ((-not $serverProc.HasExited) -and (-not $gameProc.HasExited)) {\r\n" +
                "    Start-Sleep -Milliseconds 500\r\n" +
                "}\r\n" +
                "if (-not $gameProc.HasExited) { Stop-Process -Id $gameProc.Id -Force }\r\n" +
                "if (-not $serverProc.HasExited) { Stop-Process -Id $serverProc.Id -Force }\r\n";
            items.Add(TextItem(psLauncherPath, psLauncherContent, "UniverseLAN linked server + game launcher (_ae_gog_launch.ps1)"));

            var batPath = Path.Combine(exeDir, "Launch with UniverseLAN.bat");
            var batContent = "@echo off\r\npowershell.exe -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"%~dp0_ae_gog_launch.ps1\"\r\n";
            items.Add(TextItem(batPath, batContent, "GOG UniverseLAN paired launcher (starts UniverseLANServer + game together)"));
            items.Add(CreateShortcutPlanItem(EnablerTarget.GogUniverseLan,
                Path.GetFileNameWithoutExtension(executable), batPath, exeDir, iconPath: executable));
        }
        else
        {
            warnings.Add($"No game executable selected: paired launcher (_ae_gog_launch.ps1) was not created. Start '{serverExeName}' alongside the game when playing.");
        }

        notes.Add($"UniverseLAN emulator files placed in '{destination}'.");
    }

    private void BuildEaPlan(EnablerDetection detection, string? gameId,
        List<EnablerPlanItem> items, List<string> notes, List<string> warnings, List<string> blockers)
    {
        string? eaRuntime = null;
        try
        {
            eaRuntime = EmbeddedEaOriginRuntime.EnsureReady();
            RequireRuntimeFiles(eaRuntime, "anadius64.dll", "anadius32.dll", "data.yaml");
        }
        catch (Exception ex)
        {
            blockers.Add($"Failed to extract bundled EA / Origin emulator: {ex.Message}");
            return;
        }

        var executable = detection.Executable ?? FindCandidateExecutables(detection.GameDirectory, EnablerTarget.EaOrigin).FirstOrDefault();
        if (executable is null)
        {
            blockers.Add("Select the EA/Origin game executable so anadius DLL, executable import patch, and anadius.cfg can be placed beside it.");
            return;
        }

        var destination = Path.GetDirectoryName(executable)!;
        var installerDataPath = ResolveInstallerDataPath(detection.GameDirectory) ?? string.Empty;

        var inspection = OriginExePatcher.InspectExecutable(executable);
        if (!inspection.IsValidPe)
        {
            blockers.Add($"The selected EA executable could not be inspected as a valid Windows PE file ({inspection.StatusMessage}). The emulator DLL and import cannot be installed safely.");
            return;
        }
        if (!inspection.ImportsAnadius && !inspection.CanPatch)
        {
            blockers.Add($"The selected EA executable cannot be patched safely ({inspection.StatusMessage}). No DLL or configuration will be applied.");
            return;
        }
        var is64 = inspection.Is64Bit;
        if (File.Exists(installerDataPath))
        {
            var xmlBitness = ReadInstallerDataBitness(installerDataPath, Path.GetFileName(executable));
            if (xmlBitness.HasValue) is64 = xmlBitness.Value;
        }

        var dllName = is64 ? "anadius64.dll" : "anadius32.dll";
        var sourceDllPath = Path.Combine(eaRuntime, dllName);

        if (!File.Exists(sourceDllPath) || new FileInfo(sourceDllPath).Length == 0)
        {
            blockers.Add($"Bundled anadius emulator DLL '{dllName}' not found in runtime.");
            return;
        }

        items.Add(CopyItem(Path.Combine(destination, dllName), sourceDllPath, $"anadius EA/Origin emulator library ({dllName})"));

        // Patch the game executable (unwrap .ooa Origin DRM if present + add .anadius import table entry)
        if (inspection.IsValidPe)
        {
            if (inspection.ImportsAnadius)
            {
                notes.Add(inspection.StatusMessage);
            }
            else if (inspection.CanPatch)
            {
                var sourceExe = inspection.HasBak ? executable + ".BAK" : executable;
                items.Add(new EnablerPlanItem(
                    "patch-ea-exe",
                    executable,
                    sourceExe,
                    null,
                    inspection.HasOoaSection
                        ? $"Unwrap Origin DRM (.ooa) & add {dllName} import to {Path.GetFileName(executable)} (original backed up to .BAK)"
                        : $"Add {dllName} import table entry to {Path.GetFileName(executable)} (original backed up to .BAK)"));
            }
            else
            {
                warnings.Add(inspection.StatusMessage);
            }
        }
        else notes.Add(inspection.StatusMessage);

        // Preserve original anadius.cfg on first modification (mirrors origin_helper.py)
        var existingCfgPath = Path.Combine(destination, "anadius.cfg");
        if (File.Exists(existingCfgPath) && !File.Exists(existingCfgPath + ".BAK"))
        {
            items.Add(RenameItem(existingCfgPath, existingCfgPath + ".BAK", "Backup original anadius.cfg to .BAK before updating Achievements"));
        }

        var resolvedSteamId = gameId ?? detection.SteamAppId;
        var cfgText = GenerateAnadiusCfg(detection.GameDirectory, destination, installerDataPath, resolvedSteamId, executable, out var effectiveSteamId);
        items.Add(TextItem(existingCfgPath, cfgText, "anadius EA/Origin emulator configuration (anadius.cfg)"));

        if (cfgText.Contains("DenuvoDllHash", StringComparison.OrdinalIgnoreCase)
            && !Regex.IsMatch(cfgText, @"(?im)^\s*""DenuvoToken""\s+""(?!\s|PASTE_)[^""]+"""))
            warnings.Add("This EA game uses Denuvo. AchievementSync preserved any existing Denuvo token but will not invent one; the emulator may need a valid token supplied by the game's supported configuration source.");
        if (!cfgText.Contains("AchievementsSet", StringComparison.OrdinalIgnoreCase))
            warnings.Add("No EA achievement set ID was available from installerdata.xml or cached EA metadata, so the generated configuration leaves that field unset.");

        var effectiveIdForSave = !string.IsNullOrWhiteSpace(effectiveSteamId) ? effectiveSteamId : "0";
        var saveFolder = Path.Combine(
            _localAppDataRoot, "anadius", "LSX emu", "achievement_watcher", effectiveIdForSave);
        items.Add(CreateShortcutPlanItem(EnablerTarget.EaOrigin, Path.GetFileNameWithoutExtension(executable),
            executable, destination, iconPath: executable));
        notes.Add($"anadius EA/Origin emulator deployed to '{destination}' ({dllName} + anadius.cfg). Save folder: '{saveFolder}'.");
    }

    private static void AddMissingDirectoryCopyPlan(string sourceDirectory, string destinationDirectory,
        List<EnablerPlanItem> items, string description, IReadOnlySet<string>? excludedFileNames = null)
    {
        foreach (var source in SafeEnumerateFiles(sourceDirectory))
        {
            if (excludedFileNames?.Contains(Path.GetFileName(source)) == true) continue;
            var relative = Path.GetRelativePath(sourceDirectory, source);
            var dest = Path.Combine(destinationDirectory, relative);
            if (!File.Exists(dest))
                items.Add(CopyItem(dest, source, description));
        }
    }

    private static string? ReadDllVersionString(string dllPath)
    {
        try
        {
            if (!File.Exists(dllPath)) return null;
            var vi = FileVersionInfo.GetVersionInfo(dllPath);
            if (!string.IsNullOrWhiteSpace(vi.FileVersion)) return vi.FileVersion.Trim();
            if (!string.IsNullOrWhiteSpace(vi.ProductVersion)) return vi.ProductVersion.Trim();
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveInstallerDataPath(string directory)
    {
        var candidates = new[]
        {
            Path.Combine(directory, "__Installer", "installerdata.xml"),
            Path.Combine(directory, "installerdata.xml"),
            Directory.GetParent(directory)?.FullName is { } p ? Path.Combine(p, "__Installer", "installerdata.xml") : null
        };
        return candidates.FirstOrDefault(p => p is not null && File.Exists(p));
    }

    private static (string? Title, string? Version, string? ContentId, string? Languages, string? RegKey) ParseInstallerDataSummary(string? installerDataPath)
    {
        if (string.IsNullOrWhiteSpace(installerDataPath) || !File.Exists(installerDataPath))
            return (null, null, null, null, null);

        try
        {
            var doc = System.Xml.Linq.XDocument.Load(installerDataPath);
            var titleEl = doc.Descendants("gameTitle").FirstOrDefault(e => (string?)e.Attribute("locale") == "en_US")
                          ?? doc.Descendants("gameTitle").FirstOrDefault()
                          ?? doc.Descendants("title").FirstOrDefault();
            var gameName = !string.IsNullOrWhiteSpace(titleEl?.Value) ? titleEl.Value.Trim() : null;

            var verEl = doc.Descendants("gameVersion").FirstOrDefault();
            var version = verEl?.Attribute("version")?.Value?.Trim();

            var cidEl = doc.Descendants("contentID").FirstOrDefault();
            var contentId = !string.IsNullOrWhiteSpace(cidEl?.Value) ? cidEl.Value.Trim() : null;

            var locEl = doc.Descendants("locales").FirstOrDefault();
            string? languages = null;
            if (locEl is not null && !string.IsNullOrWhiteSpace(locEl.Value))
            {
                var sorted = locEl.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .OrderBy(s => s, StringComparer.Ordinal);
                languages = string.Join(",", sorted);
            }

            var rawXml = File.ReadAllText(installerDataPath);
            var regMatch = Regex.Match(rawXml, @"\[HKEY[^\\]+\\(.+?\\)Install Dir\]", RegexOptions.IgnoreCase);
            var regKey = regMatch.Success ? regMatch.Groups[1].Value + "Locale" : null;

            return (gameName, version, contentId, languages, regKey);
        }
        catch
        {
            return (null, null, null, null, null);
        }
    }

    private static string ComputeFileSha1Hex(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(stream));
        }
        catch
        {
            return string.Empty;
        }
    }

    private static byte[]? BuildEpicAchievementsDb(string steamAchievementsFile)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(steamAchievementsFile));
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            var array = new JsonArray();
            foreach (var achievement in document.RootElement.EnumerateArray())
            {
                if (!achievement.TryGetProperty("name", out var nameVal) || nameVal.ValueKind != JsonValueKind.String) continue;
                var name = nameVal.GetString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name)) continue;

                var displayName = ReadLocalizedText(achievement, "displayName");
                var description = ReadLocalizedText(achievement, "description");
                var hidden = achievement.TryGetProperty("hidden", out var hiddenVal) && hiddenVal.GetInt32() != 0;

                var obj = new JsonObject
                {
                    ["AchievementId"] = name,
                    ["UnlockedDisplayName"] = new JsonObject { ["default"] = displayName, ["en"] = displayName },
                    ["UnlockedDescription"] = new JsonObject { ["default"] = description, ["en"] = description },
                    ["LockedDisplayName"] = new JsonObject { ["default"] = displayName, ["en"] = displayName },
                    ["LockedDescription"] = new JsonObject { ["default"] = description, ["en"] = description },
                    ["FlavorText"] = new JsonObject { ["default"] = string.Empty },
                    ["UnlockedIconUrl"] = name,
                    ["LockedIconUrl"] = name + "_locked",
                    ["IsHidden"] = hidden,
                    ["StatsThresholds"] = new JsonArray()
                };
                array.Add(obj);
            }
            return array.Count == 0 ? null : JsonSerializer.SerializeToUtf8Bytes(array, JsonOptions);
        }
        catch { return null; }
    }

    private string GenerateAnadiusCfg(string gameFolder, string destination, string installerDataPath,
        string? steamAppId, string? executablePath, out string? effectiveSteamId)
    {
        var existingCfgPath = Path.Combine(destination, "anadius.cfg");
        string? existingText = null;
        if (File.Exists(existingCfgPath))
        {
            try { existingText = File.ReadAllText(existingCfgPath); } catch { }
        }

        var (xmlTitle, xmlVersion, xmlContentId, xmlLanguages, xmlRegKey) = ParseInstallerDataSummary(installerDataPath);
        var gameName = xmlTitle ?? "EA Game";
        var version = xmlVersion ?? "1.0.0.0";
        var contentId = xmlContentId ?? "0";
        var languages = xmlLanguages ?? "en_US";
        var regKey = xmlRegKey ?? string.Empty;

        var catalog = AdapterOnlineMetadataService.ReadCachedEaCatalog(contentId);
        var ofrId = !string.IsNullOrWhiteSpace(catalog?.OfrId) ? catalog.OfrId : contentId;
        var contentName = !string.IsNullOrWhiteSpace(catalog?.DisplayName) ? catalog.DisplayName : gameName;
        var achievementsSet = !string.IsNullOrWhiteSpace(catalog?.AchievementsSetId)
            ? catalog.AchievementsSetId
            : (!string.IsNullOrWhiteSpace(contentId) && contentId != "0" ? contentId : null);

        effectiveSteamId = !string.IsNullOrWhiteSpace(steamAppId) ? steamAppId : catalog?.SteamAppId;

        string? dbdataPath = null;
        try
        {
            dbdataPath = Directory.EnumerateFiles(gameFolder, "dbdata.dll", SearchOption.AllDirectories).FirstOrDefault();
        }
        catch { }
        var hasDenuvo = dbdataPath is not null;
        var dllHash = dbdataPath is not null ? ComputeFileSha1Hex(dbdataPath) : string.Empty;
        if (string.IsNullOrEmpty(dllHash)) dllHash = "DENUVO_DLL_HASH";

        var inspection = !string.IsNullOrWhiteSpace(executablePath) ? OriginExePatcher.InspectExecutable(executablePath) : null;
        var exeHash = "DENUVO_EXE_HASH";
        if (inspection is not null && !string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath))
        {
            // If we aren't patching the exe during Apply, hash it now; otherwise Apply hashes the newly patched exe.
            if (!inspection.CanPatch || inspection.ImportsAnadius || !inspection.IsValidPe)
            {
                var computed = ComputeFileSha1Hex(executablePath);
                if (!string.IsNullOrEmpty(computed)) exeHash = computed;
            }
        }

        var achievementLines = new StringBuilder();
        var prefix = string.Empty;
        if (!string.IsNullOrWhiteSpace(effectiveSteamId))
        {
            var achFile = FindSteamAchievementsFile(gameFolder, effectiveSteamId);
            if (achFile is not null && File.Exists(achFile))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(achFile));
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        var names = new List<(string Id, string DisplayName)>();
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            if (el.TryGetProperty("name", out var n) && n.GetString() is { } id)
                            {
                                var disp = ReadLocalizedText(el, "displayName");
                                names.Add((id, string.IsNullOrWhiteSpace(disp) ? id : disp));
                            }
                        }

                        if (names.Count > 0)
                        {
                            prefix = ComputeCommonPrefix(names.Select(n => n.Id).ToList());
                            achievementLines.AppendLine("        \"AchievementNames\"");
                            achievementLines.AppendLine("        {");
                            foreach (var (id, disp) in names)
                            {
                                var key = !string.IsNullOrEmpty(prefix) && id.StartsWith(prefix, StringComparison.Ordinal)
                                    ? id.Substring(prefix.Length)
                                    : id;
                                achievementLines.AppendLine($"            \"{key}\"  \"{disp}\"");
                            }
                            achievementLines.AppendLine("        }");
                        }
                    }
                }
                catch { }
            }
        }

        if (!string.IsNullOrWhiteSpace(existingText))
        {
            var newAchBlock = new StringBuilder();
            newAchBlock.AppendLine("    \"Achievements\"");
            newAchBlock.AppendLine("    {");
            if (!string.IsNullOrWhiteSpace(achievementsSet))
                newAchBlock.AppendLine($"        \"AchievementsSet\"  \"{achievementsSet}\"");
            if (achievementLines.Length > 0)
            {
                newAchBlock.Append(achievementLines);
                if (!string.IsNullOrWhiteSpace(effectiveSteamId))
                    newAchBlock.AppendLine($"        \"SteamAppId\"  \"{effectiveSteamId}\"");
                if (!string.IsNullOrWhiteSpace(prefix))
                    newAchBlock.AppendLine($"        \"SteamIdPrefix\"  \"{prefix}\"");
            }
            newAchBlock.Append("    }");

            var updated = ReplaceAnadiusAchievementsBlock(existingText, newAchBlock.ToString());
            if (updated is not null)
            {
                if (hasDenuvo)
                {
                    updated = updated.Replace("\"DENUVO_DLL_HASH\"", $"\"{dllHash}\"", StringComparison.Ordinal);
                    if (exeHash != "DENUVO_EXE_HASH")
                        updated = updated.Replace("\"DENUVO_EXE_HASH\"", $"\"{exeHash}\"", StringComparison.Ordinal);
                }
                return updated;
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("\"Config2\"");
        sb.AppendLine("{");
        sb.AppendLine("    \"Game\"");
        sb.AppendLine("    {");
        sb.AppendLine($"        \"Name\"  \"{gameName}\"");
        sb.AppendLine($"        \"Version\"  \"{version}\"");
        sb.AppendLine($"        \"ContentId\"  \"{contentId}\"");
        if (hasDenuvo)
        {
            sb.AppendLine($"        \"DenuvoExeHash\"  \"{exeHash}\"");
            sb.AppendLine($"        \"DenuvoDllHash\"  \"{dllHash}\"");
        }
        sb.AppendLine($"        \"Languages\"  \"{languages}\"");
        sb.AppendLine("        \"Language\"  \"en_US\"");
        if (!string.IsNullOrWhiteSpace(regKey))
            sb.AppendLine($"        \"LanguageRegistryKey\"  \"{regKey}\"");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    \"Emulator\"");
        sb.AppendLine("    {");
        sb.AppendLine("        \"ServerPort\"  \"default\"");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    \"User\"");
        sb.AppendLine("    {");
        sb.AppendLine("        \"Username\"  \"anadius\"");
        sb.AppendLine("        \"PersonaId\"  \"1144668899\"");
        sb.AppendLine("        \"UserId\"  \"1000200030000\"");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    \"Content\"");
        sb.AppendLine("    {");
        sb.AppendLine($"        \"{ofrId}\"");
        sb.AppendLine("        {");
        sb.AppendLine($"            \"Name\"  \"{contentName}\"");
        sb.AppendLine($"            \"Version\"  \"{version}\"");
        sb.AppendLine("            \"State\"  \"INSTALLED\"");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    \"Achievements\"");
        sb.AppendLine("    {");
        if (!string.IsNullOrWhiteSpace(achievementsSet))
            sb.AppendLine($"        \"AchievementsSet\"  \"{achievementsSet}\"");
        if (achievementLines.Length > 0)
        {
            sb.Append(achievementLines);
            if (!string.IsNullOrWhiteSpace(effectiveSteamId))
                sb.AppendLine($"        \"SteamAppId\"  \"{effectiveSteamId}\"");
            if (!string.IsNullOrWhiteSpace(prefix))
                sb.AppendLine($"        \"SteamIdPrefix\"  \"{prefix}\"");
        }
        sb.AppendLine("    }");
        sb.AppendLine("}");

        return sb.ToString();
    }

    private static string? ReplaceAnadiusAchievementsBlock(string existingText, string newAchBlock)
    {
        var marker = Regex.Match(existingText, @"(?m)^[ \t]*""Achievements""[ \t]*\r?$");
        if (marker.Success)
        {
            int braceOpen = existingText.IndexOf('{', marker.Index);
            if (braceOpen >= 0)
            {
                int depth = 0;
                int endIdx = -1;
                for (int i = braceOpen; i < existingText.Length; i++)
                {
                    if (existingText[i] == '{') depth++;
                    else if (existingText[i] == '}')
                    {
                        depth--;
                        if (depth == 0) { endIdx = i; break; }
                    }
                }
                if (endIdx > braceOpen)
                    return existingText[..marker.Index] + newAchBlock + existingText[(endIdx + 1)..];
            }
        }

        var trimmed = existingText.TrimEnd();
        if (trimmed.EndsWith('}'))
        {
            var before = trimmed[..^1].TrimEnd();
            return before + "\r\n\r\n" + newAchBlock + "\r\n}\r\n";
        }
        return null;
    }

    private static string ComputeCommonPrefix(IReadOnlyList<string> strings)
    {
        if (strings.Count < 2) return string.Empty;
        var prefix = strings[0];
        for (int i = 1; i < strings.Count; i++)
        {
            int j = 0;
            while (j < prefix.Length && j < strings[i].Length && prefix[j] == strings[i][j])
                j++;
            prefix = prefix.Substring(0, j);
            if (prefix.Length == 0) return string.Empty;
        }

        if (strings.Any(s => s.Length <= prefix.Length))
        {
            int shortest = strings.Min(s => s.Length);
            prefix = shortest > 1 ? prefix.Substring(0, shortest - 1) : string.Empty;
        }

        if (prefix.Length == 0) return string.Empty;

        var suffixes = strings.Select(s => s[prefix.Length..]).ToList();
        if (suffixes.Distinct(StringComparer.Ordinal).Count() != suffixes.Count)
            return string.Empty;

        return prefix;
    }

    private static bool? ReadInstallerDataBitness(string installerDataPath, string? exeName)
    {
        try
        {
            var doc = System.Xml.Linq.XDocument.Load(installerDataPath);
            if (!string.IsNullOrWhiteSpace(exeName))
            {
                foreach (var launcher in doc.Descendants("launcher"))
                {
                    var filePath = (string?)launcher.Element("filePath");
                    if (filePath is not null && filePath.EndsWith(exeName, StringComparison.OrdinalIgnoreCase))
                    {
                        var req = (string?)launcher.Element("requires64BitOS");
                        if (req is not null) return req.Trim() == "1";
                    }
                }
            }

            var reqEl = doc.Descendants("requirements").FirstOrDefault();
            if (reqEl is not null && reqEl.Attribute("osReqs64Bit") is { } attr)
            {
                return string.Equals(attr.Value, "true", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { }
        return null;
    }

    private static EnablerPlanItem TextItem(string destination, string text, string description) =>
        new("write", destination, null, Utf8WithoutBom.GetBytes(text), description);

    private EnablerPlanItem CreateShortcutPlanItem(EnablerTarget target, string gameName, string targetPath,
        string workingDirectory, string? arguments = null, string? iconPath = null)
    {
        var shortTarget = target switch
        {
            EnablerTarget.SteamEmulator => "Steam Goldberg",
            EnablerTarget.SteamColdClient => "Steam ColdClient",
            EnablerTarget.SteamColdLoaderWithRegularEmulator => "Steam ColdLoader",
            EnablerTarget.UplayR1 => "Ubisoft R1",
            EnablerTarget.UplayR2 => "Ubisoft R2",
            EnablerTarget.UplayLumaPlay => "LumaPlay",
            EnablerTarget.EpicEmulator => "Epic Nemirtingas",
            EnablerTarget.GogUniverseLan => "GOG UniverseLAN",
            EnablerTarget.EaOrigin => "EA Origin",
            _ => target.ToString()
        };
        var safeGameName = SanitizeFileName(gameName);
        var stem = $"{safeGameName} - {shortTarget}";
        var destination = Path.Combine(_desktopDirectory, stem + ".lnk");
        var suffix = 2;
        while (File.Exists(destination) && !string.Equals(ReadShortcutTarget(destination), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase))
            destination = Path.Combine(_desktopDirectory, $"{stem} ({suffix++}).lnk");

        var payload = new ShortcutPayload(
            Path.GetFullPath(targetPath), arguments ?? string.Empty, Path.GetFullPath(workingDirectory),
            !string.IsNullOrWhiteSpace(iconPath) ? Path.GetFullPath(iconPath) : Path.GetFullPath(targetPath));
        return new EnablerPlanItem("shortcut", destination, null,
            JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions),
            $"Create desktop shortcut for {gameName} using {shortTarget}");
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "Game" : safe;
    }

    private static string? ReadShortcutTarget(string shortcutPath)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(shortcutPath)) return null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return null;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            string? path = shortcut.TargetPath as string;
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        }
        catch { return null; }
    }

    private sealed record ShortcutPayload(string TargetPath, string Arguments, string WorkingDirectory, string IconPath);
    private sealed record JokerWatchPayload(string AppId, string Executable, string ProcessName, string Arguments, bool PatchArguments);

    private static EnablerPlanItem CopyItem(string destination, string source, string description) =>
        new("copy", destination, source, null, description);

    private static EnablerPlanItem RenameItem(string from, string to, string description) =>
        new("rename", to, from, null, description);

    private string? FindPayloadDirectory(string adapterFolder, string glob)
    {
        var candidates = new[]
        {
            Path.Combine(_adaptersRoot, adapterFolder),
            Path.Combine(_adaptersRoot, "Achievement-Enabler-main", "adapters", adapterFolder),
            Path.Combine(AppContext.BaseDirectory, "adapters", adapterFolder)
        };
        foreach (var candidate in candidates.Where(Directory.Exists))
        {
            var match = Directory.EnumerateDirectories(candidate, glob).FirstOrDefault();
            if (match is not null) return match;
            if (Directory.EnumerateFiles(candidate, "*.dll").Any()) return candidate;
        }
        return null;
    }

    private string? FindSteamOutput(string gameDirectory, string gameId)
    {
        var generatorRoots = FindGeneratorRoots();
        var gamesRoot = @"C:\Games";
        if (Directory.Exists(gamesRoot))
        {
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(gamesRoot, "*", SearchOption.TopDirectoryOnly))
                {
                    var root = Path.Combine(directory, "generate_emu_config");
                    if (Directory.Exists(root)) generatorRoots.Add(root);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }

        var appData = _applicationDataRoot;
        var outputDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(gameDirectory, "generate_emu_config", "output", gameId),
            Path.Combine(gameDirectory, "generate_emu_config", "_OUTPUT", gameId),
            Path.Combine(appData, "Achievements", "configs", "schema", "steam", gameId),
            Path.Combine(appData, "Achievements", "tools", "schema_parse", "output", gameId)
        };
        foreach (var root in generatorRoots)
        {
            outputDirectories.Add(Path.Combine(root, "output", gameId));
            outputDirectories.Add(Path.Combine(root, "_OUTPUT", gameId));
        }

        return outputDirectories
            .Where(candidate => Directory.Exists(candidate) &&
                (File.Exists(Path.Combine(candidate, "steam_settings", "achievements.json")) ||
                 File.Exists(Path.Combine(candidate, "achievements.json"))))
            .OrderByDescending(candidate =>
            {
                var file = Path.Combine(candidate, "steam_settings", "achievements.json");
                if (!File.Exists(file)) file = Path.Combine(candidate, "achievements.json");
                return File.GetLastWriteTimeUtc(file);
            })
            .FirstOrDefault();
    }

    private HashSet<string> FindGeneratorRoots()
    {
        try { EmbeddedGeneratorRuntime.EnsureReady(); } catch { }
        var appData = _applicationDataRoot;
        var localAppData = _localAppDataRoot;
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            EmbeddedGeneratorRuntime.RootPath,
            Path.Combine(localAppData, "AchievementSync", "tools", "schema_parse"),
            Path.Combine(appData, "Achievements", "tools", "schema_parse"),
            @"C:\Program Files\Achievements\resources\tools\schema_parse",
            @"C:\Games\generate_emu_config",
            @"C:\Games\GSE Uplay R2 semi-auto AW Joker combined V11\generate_emu_config",
            Path.Combine(_adaptersRoot, "generate_emu_config"),
            Path.Combine(_adaptersRoot, "Achievement-Enabler-main", "generate_emu_config")
        };
        if (Directory.Exists(_adaptersRoot))
        {
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(_adaptersRoot, "*", SearchOption.TopDirectoryOnly))
                {
                    var root = Path.Combine(directory, "generate_emu_config");
                    if (Directory.Exists(root)) roots.Add(root);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return roots.Where(Directory.Exists).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private string? FindSteamAchievementsFile(string gameDirectory, string? gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId)) return null;
        var output = FindSteamOutput(gameDirectory, gameId);
        if (output is null) return null;
        var candidate = Path.Combine(output, "steam_settings", "achievements.json");
        if (File.Exists(candidate)) return candidate;
        candidate = Path.Combine(output, "achievements.json");
        return File.Exists(candidate) ? candidate : null;
    }

    private static byte[]? BuildUplaySchema(string achievementFile, string percentagesPath, out string prefix)
    {
        prefix = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(achievementFile));
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            var percentagesAvailable = TryReadPercentageMap(percentagesPath, out var percentages);
            var schema = new JsonObject();
            foreach (var achievement in document.RootElement.EnumerateArray())
            {
                if (!achievement.TryGetProperty("name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String) continue;
                var name = nameValue.GetString() ?? string.Empty;
                var match = Regex.Match(name, @"^(.*?)(?:_)?(\d+)$", RegexOptions.CultureInvariant);
                if (!match.Success) continue;
                if (string.IsNullOrEmpty(prefix)) prefix = match.Groups[1].Value + "_";
                if (!int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var numericId)) continue;
                var key = prefix + numericId.ToString(CultureInfo.InvariantCulture);
                var schemaEntry = new JsonObject
                {
                    ["displayName"] = ReadLocalizedText(achievement, "displayName"),
                    ["description"] = ReadLocalizedText(achievement, "description"),
                    ["earned"] = 0
                };
                if (percentagesAvailable && percentages.TryGetValue(name, out var percentage))
                    schemaEntry["unlock_percentage"] = percentage;
                schema[key] = schemaEntry;
            }
            return schema.Count == 0 ? null : JsonSerializer.SerializeToUtf8Bytes(schema, JsonOptions);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ReadLocalizedText(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out var value)) return string.Empty;
        if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? string.Empty;
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("english", out var english)
            && english.ValueKind == JsonValueKind.String) return english.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static string SetIniValue(string ini, string key, string value)
    {
        var pattern = $"(?im)^(\\s*{Regex.Escape(key)}\\s*=\\s*).*$";
        if (Regex.IsMatch(ini, pattern, RegexOptions.CultureInvariant))
            return Regex.Replace(ini, pattern, match => match.Groups[1].Value + value, RegexOptions.CultureInvariant);
        return ini.TrimEnd() + Environment.NewLine + key + " = " + value + Environment.NewLine;
    }

    private static string? FindExistingLoader(string gameDirectory, string? selectedExecutable,
        IReadOnlyCollection<string> names, out bool ambiguous)
    {
        ambiguous = false;
        var matches = SafeEnumerateFiles(gameDirectory)
            .Where(file => names.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count == 0) return null;

        var executableIs64Bit = ReadExecutableIs64Bit(selectedExecutable);
        if (executableIs64Bit.HasValue)
        {
            var architectureMatches = matches.Where(path => Is64BitLoader(Path.GetFileName(path)) == executableIs64Bit.Value).ToList();
            if (architectureMatches.Count > 0) matches = architectureMatches;
        }

        var preferredDirectories = new List<string>();
        if (!string.IsNullOrWhiteSpace(selectedExecutable)) preferredDirectories.Add(Path.GetDirectoryName(selectedExecutable)!);
        preferredDirectories.Add(gameDirectory);
        foreach (var directory in preferredDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var preferred = matches.Where(path => string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase)).ToList();
            if (preferred.Count == 1) return preferred[0];
            if (preferred.Count > 1) { ambiguous = true; return null; }
        }

        if (matches.Count == 1) return matches[0];
        ambiguous = true;
        return null;
    }

    private static bool Is64BitLoader(string name) =>
        name.Contains("64", StringComparison.OrdinalIgnoreCase) || name.Contains("Win64", StringComparison.OrdinalIgnoreCase);

    private static bool? ReadExecutableIs64Bit(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) return null;
        try
        {
            using var stream = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (stream.Length < 64 || reader.ReadUInt16() != 0x5A4D) return null;
            stream.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            if (peOffset < 0 || peOffset > stream.Length - 6) return null;
            stream.Position = peOffset;
            if (reader.ReadUInt32() != 0x00004550) return null;
            return reader.ReadUInt16() switch
            {
                0x8664 or 0xAA64 => true,
                0x014c => false,
                _ => null
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string? FindGogAppId(string gameDirectory)
    {
        foreach (var file in SafeEnumerateFiles(gameDirectory))
        {
            var match = Regex.Match(Path.GetFileName(file), @"^goggame-(\d+)\.info$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success) return match.Groups[1].Value;
        }
        return null;
    }

    private static void AddDirectoryCopyPlan(string sourceDirectory, string destinationDirectory,
        List<EnablerPlanItem> items, string description)
    {
        foreach (var source in SafeEnumerateFiles(sourceDirectory))
        {
            var relative = Path.GetRelativePath(sourceDirectory, source);
            items.Add(CopyItem(Path.Combine(destinationDirectory, relative), source, description));
        }
    }

    private static List<string> SafeListFiles(string directory) => SafeEnumerateFiles(directory)
        .Select(Path.GetFileName).Where(name => name is not null).Select(name => name!).ToList();

    private static List<string> SafeEnumerateFiles(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        try
        {
            const int maxFiles = 100_000;
            var files = new List<string>();
            foreach (var file in Directory.EnumerateFiles(directory, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false,
                MaxRecursionDepth = 64
            }))
            {
                if (files.Count >= maxFiles)
                    throw new InvalidDataException($"The selected folder contains more than {maxFiles:N0} files; narrow the selection and try again.");
                files.Add(file);
            }
            return files;
        }
        catch (InvalidDataException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    private static async Task<string?> ReadSteamAppIdAsync(string directory)
    {
        // Do not look for steam_appid.txt or numeric folder names.
        // Instead, extract candidate game titles from executables, platform manifests, and folder names,
        // and fetch the AppID from SteamDB / Steam store search API.
        var candidates = new List<string>();

        // 1. GOG Game Detection: check for goggame-*.info metadata in directory or parent
        try
        {
            var gogDirs = new[] { directory, Directory.GetParent(directory)?.FullName };
            foreach (var d in gogDirs)
            {
                if (d is null || !Directory.Exists(d)) continue;
                foreach (var gogInfo in Directory.GetFiles(d, "goggame-*.info", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var content = File.ReadAllText(gogInfo);
                        if (JsonNode.Parse(content) is JsonObject gogObj &&
                            gogObj.TryGetPropertyValue("name", out var nameNode) && nameNode is not null)
                        {
                            var title = nameNode.ToString();
                            if (!string.IsNullOrWhiteSpace(title))
                                candidates.Insert(0, CleanGameTitle(title));
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }

        // 2. EA / Origin Game Detection: check installerdata.xml in __Installer or root
        try
        {
            var eaCandidates = new[]
            {
                Path.Combine(directory, "__Installer", "installerdata.xml"),
                Path.Combine(directory, "installerdata.xml"),
                Directory.GetParent(directory)?.FullName is { } eaParent ? Path.Combine(eaParent, "__Installer", "installerdata.xml") : null
            };
            foreach (var eaXml in eaCandidates)
            {
                if (eaXml is not null && File.Exists(eaXml))
                {
                    var xml = File.ReadAllText(eaXml);
                    var match = System.Text.RegularExpressions.Regex.Match(xml, @"<(?:gameTitle|title)[^>]*>(.*?)</(?:gameTitle|title)>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value))
                    {
                        candidates.Insert(0, CleanGameTitle(match.Groups[1].Value));
                    }
                }
            }
        }
        catch { }

        // 3. Ubisoft Game Detection: check uplay appid mapping first
        var uplayId = ReadUplayAppId(directory) ?? (Directory.GetParent(directory)?.FullName is { } parentUplay ? ReadUplayAppId(parentUplay) : null);
        if (!string.IsNullOrWhiteSpace(uplayId))
        {
            var mapped = UplaySteamMapper.LookupSteamAppId(uplayId);
            if (!string.IsNullOrWhiteSpace(mapped))
                return mapped;
        }

        // 4. Inspect game executables in the directory, parent, and common subfolders (Binaries/Win64, bin, steam)
        try
        {
            var searchDirs = new List<string> { directory };
            if (Directory.GetParent(directory)?.FullName is { } p) searchDirs.Add(p);
            foreach (var sub in new[] { "Binaries\\Win64", "bin", "bin64", "steam", "Win64", "x64" })
            {
                var subPath = Path.Combine(directory, sub);
                if (Directory.Exists(subPath)) searchDirs.Add(subPath);
                if (Directory.GetParent(directory)?.FullName is { } parentDir)
                {
                    var parentSub = Path.Combine(parentDir, sub);
                    if (Directory.Exists(parentSub)) searchDirs.Add(parentSub);
                }
            }

            foreach (var dir in searchDirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(dir)) continue;
                var exeFiles = Directory.GetFiles(dir, "*.exe", SearchOption.TopDirectoryOnly)
                    .Where(f => !IsUtilityExecutable(Path.GetFileName(f)))
                    .ToList();

                foreach (var exe in exeFiles)
                {
                    try
                    {
                        var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
                        if (!string.IsNullOrWhiteSpace(info.ProductName) && !IsGenericTitle(info.ProductName))
                            candidates.Add(CleanGameTitle(info.ProductName));
                        if (!string.IsNullOrWhiteSpace(info.FileDescription) && !IsGenericTitle(info.FileDescription))
                            candidates.Add(CleanGameTitle(info.FileDescription));
                    }
                    catch { }

                    var exeName = Path.GetFileNameWithoutExtension(exe);
                    if (!string.IsNullOrWhiteSpace(exeName) && !IsGenericTitle(exeName))
                        candidates.Add(CleanGameTitle(exeName));
                }
            }
        }
        catch { }

        // 5. Folder name and parent folder name
        var folderName = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar));
        if (!string.IsNullOrWhiteSpace(folderName) && !IsGenericTitle(folderName))
            candidates.Add(CleanGameTitle(folderName));

        var parentName = Directory.GetParent(directory)?.Name;
        if (!string.IsNullOrWhiteSpace(parentName) && !IsGenericTitle(parentName))
            candidates.Add(CleanGameTitle(parentName));

        // Deduplicate non-empty candidate names
        var distinctCandidates = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c) && c.Length >= 2 && !long.TryParse(c, out _))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var candidate in distinctCandidates)
        {
            try
            {
                var steamDbId = await SteamDbAppIdLookup.LookupAppIdAsync(candidate).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(steamDbId))
                    return steamDbId;
            }
            catch { }
        }

        return null;
    }

    private static bool IsUtilityExecutable(string filename)
    {
        var lower = filename.ToLowerInvariant();
        return lower.StartsWith("unins") || lower.Contains("setup") || lower.Contains("installer") ||
               lower.Contains("crash") || lower.Contains("report") || lower.Contains("launcher") ||
               lower.Contains("start") || lower.Contains("config") || lower.Contains("helper") ||
               lower.Contains("redist") || lower.Contains("dxweb") || lower.Contains("vcredist");
    }

    private static bool IsGenericTitle(string name)
    {
        var lower = name.Trim().ToLowerInvariant();
        return lower is "bin" or "binaries" or "win64" or "win32" or "x64" or "x86" or "game" or "shipping"
            or "retail" or "release" or "launcher" or "main" or "client" or "app" or "build"
            || long.TryParse(name, out _); // Avoid numeric folder names
    }

    private static string CleanGameTitle(string raw)
    {
        var clean = raw;
        // Remove text in brackets/parentheses e.g. [FitGirl Repack], (v1.0), [DODI]
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"\[[^\]]*\]|\([^\)]*\)", " ");
        // Remove common release group and tag suffixes
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"(?i)([-_ ]*(CODEX|RUNE|SKIDROW|FLT|CPY|RELOADED|TENOKE|FitGirl|DODI|GOG|Steam|Repack|Multi\d+))+.*$", " ");
        // Remove version numbers e.g. v1.0.4, build 1234
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"(?i)\b(v\d+(\.\d+)*|build\s*\d+|update\s*\d+)\b", " ");
        // Replace separators with spaces
        clean = clean.Replace('_', ' ').Replace('.', ' ').Replace('-', ' ');
        // Split PascalCase if applicable (e.g. NieRAutomata -> NieR Automata)
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"([a-z])([A-Z])", "$1 $2");
        // Collapse spaces
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"\s+", " ").Trim();
        return clean;
    }

    private static string? ReadUplayAppId(string directory)
    {
        // Look for a Uplay app id file or registry-style marker in common locations.
        foreach (var candidate in new[]
                     {
                         Path.Combine(directory, "uplay_appid.txt"),
                         Path.Combine(directory, "appid.txt"),
                         Path.Combine(directory, "steam_settings", "uplay_appid.txt")
                     })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                var value = File.ReadAllText(candidate).Trim();
                if (value.Length >= 1 && value.All(char.IsAsciiDigit))
                    return value;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        return null;
    }

    private static string? WritePreparedFile(string destination, string? source, byte[]? content, string allowedRoot)
    {
        var fullDestination = Path.GetFullPath(destination);
        var parent = Path.GetDirectoryName(fullDestination) ?? throw new InvalidOperationException("The destination has no parent folder.");
        EnsureNoChildReparsePoint(allowedRoot, fullDestination);
        Directory.CreateDirectory(parent);
        EnsureNoChildReparsePoint(allowedRoot, fullDestination);
        var temporary = fullDestination + ".achievementsync-tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            if (source is not null)
            {
                File.Copy(source, temporary, overwrite: false);
            }
            else
            {
                using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    16 * 1024, FileOptions.WriteThrough);
                stream.Write(content ?? []);
                stream.Flush(flushToDisk: true);
            }

            var backup = BackupExistingFile(fullDestination);
            AtomicReplacePrepared(temporary, fullDestination);
            return backup;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private void ValidatePlanPaths(EnablerPlan plan)
    {
        var allowedSourceRoots = GetAllowedCopySourceRoots(plan);
        foreach (var item in plan.Items) ValidateItemPath(plan, item, allowedSourceRoots);
    }

    private IReadOnlyList<string> GetAllowedCopySourceRoots(EnablerPlan plan)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            _adaptersRoot,
            _metadataRoot,
            plan.Detection.GameDirectory,
            // Embedded runtime extraction directories under %LOCALAPPDATA%\AchievementSync\tools.
            // Plan items copy bundled emulator binaries and templates into the selected game folder,
            // so they must be allowed copy sources.
            EmbeddedRegularEmulatorRuntime.RootPath,
            EmbeddedColdLoaderRuntime.RootPath,
            EmbeddedColdClientRuntime.RootPath,
            EmbeddedUplayR1Runtime.RootPath,
            EmbeddedUplayR2Runtime.RootPath,
            EmbeddedLumaPlayRuntime.RootPath,
            EmbeddedEpicRuntime.RootPath,
            EmbeddedUniverseLanRuntime.RootPath,
            EmbeddedEaOriginRuntime.RootPath,
            AdapterOnlineMetadataService.EpicOutputRoot,
            AdapterOnlineMetadataService.UniverseLanReleasesRoot,
        };

        var systemDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
        var gogAeCache = Path.Combine(systemDrive + Path.DirectorySeparatorChar, "steamcmd", "_GOG", "UniverseLAN");
        if (Directory.Exists(gogAeCache)) roots.Add(gogAeCache);

        if (!string.IsNullOrWhiteSpace(plan.Detection.Executable) &&
            Path.GetDirectoryName(Path.GetFullPath(plan.Detection.Executable)) is { } exeDir)
        {
            roots.Add(exeDir);
        }

        // Generator output is allowed for targets that copy generated catalog artwork/INI.
        if (AppIdValidator.IsValid(plan.MetadataGameId))
        {
            var output = FindSteamOutput(plan.Detection.GameDirectory, plan.MetadataGameId!);
            if (output is not null) roots.Add(output);
        }

        return roots.ToArray();
    }

    private void ValidateItemPath(EnablerPlan plan, EnablerPlanItem item, IReadOnlyList<string> allowedSourceRoots)
    {
        var destRoot = AllowedRootFor(plan, item.Destination);
        if (item.Kind.Equals("delete", StringComparison.OrdinalIgnoreCase))
        {
            EnsureNoChildReparsePoint(destRoot, item.Destination);
            return;
        }
        if (item.Kind.Equals("patch-ea-exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(item.Source))
                _ = AllowedRootFor(plan, item.Source);
            EnsureNoChildReparsePoint(destRoot, item.Destination);
            return;
        }
        if (item.Kind.Equals("rename", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(item.Source))
                throw new InvalidOperationException("The plan contains a rename without a source file.");
            var renameSourceRoot = AllowedRootFor(plan, item.Source);
            EnsureNoChildReparsePoint(renameSourceRoot, item.Source);
            EnsureNoChildReparsePoint(destRoot, item.Destination);
            return;
        }
        if (item.Kind.Equals("shortcut", StringComparison.OrdinalIgnoreCase))
        {
            if (item.Content is null) throw new InvalidOperationException("The plan contains a shortcut without settings.");
            var payload = JsonSerializer.Deserialize<ShortcutPayload>(item.Content)
                ?? throw new InvalidDataException("The shortcut settings are invalid.");
            var gameRoot = Path.GetFullPath(plan.Detection.GameDirectory);
            if (!IsPathWithin(gameRoot, payload.TargetPath)
                || !IsPathWithin(gameRoot, payload.WorkingDirectory)
                || !IsPathWithin(gameRoot, payload.IconPath))
                throw new InvalidOperationException("The shortcut points outside the selected game folder.");
            var targetWillBeCreated = plan.Items.Any(candidate =>
                !ReferenceEquals(candidate, item)
                && string.Equals(Path.GetFullPath(candidate.Destination), Path.GetFullPath(payload.TargetPath), StringComparison.OrdinalIgnoreCase)
                && candidate.Kind is "write" or "copy" or "shortcut" or "lumaplay-wrapper");
            if (!File.Exists(payload.TargetPath) && !targetWillBeCreated)
                throw new FileNotFoundException("The shortcut target does not exist.", payload.TargetPath);
            EnsureNoChildReparsePoint(destRoot, item.Destination);
            return;
        }
        if (item.Kind.Equals("joker-watch", StringComparison.OrdinalIgnoreCase))
        {
            if (item.Content is null) throw new InvalidOperationException("The plan contains a Jokerverse watcher without settings.");
            var watcher = JsonSerializer.Deserialize<JokerWatchPayload>(item.Content)
                ?? throw new InvalidDataException("The Jokerverse watcher settings are invalid.");
            if (!SafeGameId.IsMatch(watcher.AppId) || !IsPathWithin(plan.Detection.GameDirectory, watcher.Executable)
                || !File.Exists(watcher.Executable))
                throw new InvalidOperationException("The Jokerverse watcher points to an invalid AppID or an executable outside the selected game folder.");
            EnsureNoChildReparsePoint(destRoot, item.Destination);
            return;
        }
        if (!item.Kind.Equals("copy", StringComparison.OrdinalIgnoreCase)
            && !item.Kind.Equals("lumaplay-wrapper", StringComparison.OrdinalIgnoreCase)) return;
        if (item.Source is null) throw new InvalidOperationException("The plan contains a copy without a source file.");
        var sourceRoot = allowedSourceRoots.FirstOrDefault(root => IsPathWithin(root, item.Source));
        if (sourceRoot is null)
            throw new InvalidOperationException("The plan contains a source outside the adapter files, selected game folder, AppID generator output, and bundled Steam launcher files.");
        EnsureNoChildReparsePoint(sourceRoot, item.Source);
    }

    private string AllowedRootFor(EnablerPlan plan, string destination)
    {
        var gameRoot = Path.GetFullPath(plan.Detection.GameDirectory);
        if (IsPathWithin(gameRoot, destination)) return gameRoot;

        if (IsPathWithin(_desktopDirectory, destination)) return _desktopDirectory;

        if (!string.IsNullOrWhiteSpace(plan.Detection.Executable) &&
            Path.GetDirectoryName(Path.GetFullPath(plan.Detection.Executable)) is { } exeDir &&
            IsPathWithin(exeDir, destination))
        {
            return exeDir;
        }

        // UniverseLAN configuration and save data are placed under %LOCALAPPDATA%\UniverseLAN
        if (IsPathWithin(_universeLanDataRoot, destination)) return _universeLanDataRoot;

        var jokerverseRoot = Path.Combine(_applicationDataRoot, "Achievements");
        if (IsPathWithin(jokerverseRoot, destination)) return jokerverseRoot;
        var watcherRoot = Path.Combine(_applicationDataRoot, "Achievement Watcher", "steam_cache", "schema");
        if (IsPathWithin(watcherRoot, destination)) return watcherRoot;

        throw new InvalidOperationException("The plan contains a destination outside the selected game or emulator folder.");
    }

    private static bool IsPathWithin(string root, string candidate)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullCandidate = Path.GetFullPath(candidate);
        return fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
               || string.Equals(fullCandidate, fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureNoChildReparsePoint(string root, string destination)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullDestination = Path.GetFullPath(destination);
        if (Directory.Exists(fullRoot) && (File.GetAttributes(fullRoot) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The allowed root folder is a symbolic link or junction.");
        var parent = Path.GetDirectoryName(fullDestination) ?? throw new InvalidOperationException("The destination has no parent folder.");
        if (!IsPathWithin(fullRoot, parent))
            throw new InvalidOperationException("The destination parent is outside the allowed folder.");

        var relative = Path.GetRelativePath(fullRoot, parent);
        var current = fullRoot;
        if (relative != ".")
        {
            foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                current = Path.Combine(current, segment);
                if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("A destination folder is a symbolic link or junction.");
            }
        }
        if (File.Exists(fullDestination) && (File.GetAttributes(fullDestination) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The destination file is a symbolic link or junction.");
    }

    private static string? BackupExistingFile(string destination)
    {
        if (!File.Exists(destination)) return null;
        var basePath = destination + ".achievementsync-backup";
        var backup = File.Exists(basePath)
            ? basePath + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)
            : basePath;
        if (File.Exists(backup)) backup += "-" + Guid.NewGuid().ToString("N");
        File.Copy(destination, backup, overwrite: false);
        return backup;
    }

    public static string TargetDisplayName(EnablerTarget target) => target switch
    {
        EnablerTarget.SteamEmulator => "Steam emulator (steam_settings + achievement JSON)",
        EnablerTarget.SteamColdLoaderWithRegularEmulator => "Steam ColdLoader + Regular Emulator (version.dll proxy + Goldberg)",
        EnablerTarget.SteamColdClient => "Steam ColdClient (standalone launcher + generated catalog)",
        EnablerTarget.UplayR2 => "Ubisoft Connect R2 emulator",
        EnablerTarget.UplayR1 => "Ubisoft Connect R1 emulator",
        EnablerTarget.UplayLumaPlay => "Ubisoft LumaPlay",
        EnablerTarget.EpicEmulator => "Epic Games (Nemirtingas emulator)",
        EnablerTarget.GogUniverseLan => "GOG (UniverseLAN)",
        EnablerTarget.EaOrigin => "EA / Origin emulator",
        _ => target.ToString()
    };
}
