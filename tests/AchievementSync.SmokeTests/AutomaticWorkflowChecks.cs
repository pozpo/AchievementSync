using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AchievementSync.Core.Platforms;
using AchievementSync.Core.Settings;
using AchievementSync.Core.Synchronization;
using AchievementSync.Desktop.ViewModels;

/// <summary>
/// Focused smoke checks for the unlock-triggered GitHub sync, the post-session save backup, the playtime
/// visibility binding and the native-save AppID lookup cache. They run the same Core code paths the app uses.
/// </summary>
static class AutomaticWorkflowChecks
{
    public static async Task RunAsync(
        string tempRoot,
        string repositoryRoot,
        Action<bool, string> check,
        Func<Func<bool>, bool> runOnStaThread)
    {
        await CheckAutomaticGitHubSyncAsync(repositoryRoot, check);
        await CheckAutomaticSaveBackupDiscoveryAsync(Path.Combine(tempRoot, "workflow-saves"), repositoryRoot, check);
        await CheckSaveStabilityAsync(Path.Combine(tempRoot, "workflow-stability"), check);
        await CheckNativeLookupCacheAsync(Path.Combine(tempRoot, "workflow-cache"), check);
        CheckPlaytimeVisibilityBinding(repositoryRoot, check, runOnStaThread);
    }

    // ---------------------------------------------------------------------------------------------
    // 1. Automatic GitHub sync
    // ---------------------------------------------------------------------------------------------
    private static async Task CheckAutomaticGitHubSyncAsync(string repositoryRoot, Action<bool, string> check)
    {
        const string appId = "730";
        var metadata = new[]
        {
            new AchievementExportFile("AppID/730/achievements.json", "730", 1,
                """{"ACH_LOCAL":{"earned":true,"earned_time":1700000100}}"""),
            new AchievementExportFile("AppID/999/achievements.json", "999", 1,
                """{"ACH_OTHER":{"earned":true,"earned_time":1700000500}}"""),
        };
        var snapshots = new[]
        {
            new PlatformGameSnapshot("gog", "gog-42", "Auto Sync Game", "",
            [
                new PlatformAchievement("ACH_GOG", Earned: true, EarnedTimeUnix: 1700000200),
                new PlatformAchievement("ACH_LOCAL", Earned: false),
            ]),
            new PlatformGameSnapshot("epic", "epic-ns", "Auto Sync Game", "",
            [
                new PlatformAchievement("ACH_EPIC", Earned: true, EarnedTimeUnix: 1700000300),
            ]),
            new PlatformGameSnapshot("epic", "other-game", "Other Game", "",
            [
                new PlatformAchievement("ACH_OTHER2", Earned: true, EarnedTimeUnix: 1700000600),
            ]),
        };
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["gog:gog-42"] = "730",
            ["epic:epic-ns"] = "730",
            ["epic:other-game"] = "999",
        };
        var blacklist = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gog:gog-42" };
        var resolver = new SteamAppIdResolver((_, _) => Task.FromResult<string?>(null));

        var manualPlan = await PlatformAchievementExportBuilder.BuildAsync(
            metadata, snapshots, resolver, overrides, blacklist);
        var automaticPlan = await PlatformAchievementExportBuilder.BuildAsync(
            metadata, snapshots, resolver, overrides, blacklist,
            onlyAppIds: new HashSet<string>(StringComparer.Ordinal) { appId });

        check(manualPlan.Files.Any(file => file.AppId == "999")
            && automaticPlan.Files.Count > 0
            && automaticPlan.Files.All(file => file.AppId == appId),
            "automatic sync export is limited to the unlocked AppID while the manual export still covers every AppID");
        var automaticPaths = automaticPlan.Files.Select(file => file.RelativePath).Order(StringComparer.Ordinal).ToArray();
        check(automaticPaths.SequenceEqual(new[]
            {
                "AppID/730/Epic.platform", "AppID/730/GOG.platform", "AppID/730/achievements.json", "AppID/730/blacklist",
            })
            && automaticPlan.Files.Where(file => !file.RelativePath.EndsWith(".json", StringComparison.Ordinal))
                .All(file => file.Json.Length == 0),
            "automatic sync export includes achievements.json, empty GOG and Epic platform markers, and the blacklist marker");
        check(manualPlan.Files.Where(file => file.AppId == appId).OrderBy(file => file.RelativePath, StringComparer.Ordinal)
                .Select(file => (file.RelativePath, file.Json))
                .SequenceEqual(automaticPlan.Files.OrderBy(file => file.RelativePath, StringComparer.Ordinal)
                    .Select(file => (file.RelativePath, file.Json))),
            "automatic sync produces byte-identical files to the manual multi-platform exporter for the same AppID");
        using (var automaticDocument = JsonDocument.Parse(
                   automaticPlan.Files.Single(file => file.RelativePath == "AppID/730/achievements.json").Json))
        {
            var root = automaticDocument.RootElement;
            check(root.GetProperty("ACH_LOCAL").GetProperty("earned").GetBoolean()
                && root.GetProperty("ACH_LOCAL").GetProperty("earned_time").GetInt64() == 1700000100
                && root.GetProperty("ACH_GOG").GetProperty("earned_time").GetInt64() == 1700000200
                && root.GetProperty("ACH_EPIC").GetProperty("earned_time").GetInt64() == 1700000300
                && !root.TryGetProperty("ACH_OTHER", out _) && !root.TryGetProperty("ACH_OTHER2", out _),
                "automatic sync merges metadata with every platform source and never downgrades an earned achievement");
        }

        // The actual push payload through the real GitHub client against a synthetic repository.
        var remote = new FakeGitHubRepository();
        remote.Files["AppID/730/achievements.json"] =
            """{"ACH_REMOTE_ONLY":{"earned":true,"earned_time":1699999999},"ACH_LOCAL":{"earned":true,"earned_time":1700000050}}""";
        using (var http = remote.CreateClient())
        {
            var client = new GitHubAchievementSyncClient(http);
            var legacyBranchSettings = new AppSettings { GitHubBranch = "main" };
            var target = new GitHubSyncTarget("pozpo", "viewer", legacyBranchSettings.GitHubBranch);
            const string token = "github_pat_synthetic";
            var preview = await client.BuildPreviewAsync(token, target, automaticPlan.Files);
            check(preview.Changes.Select(change => change.RelativePath).Order(StringComparer.Ordinal)
                    .SequenceEqual(automaticPaths)
                && preview.Changes.Single(change => change.RelativePath.EndsWith("achievements.json", StringComparison.Ordinal))
                    .NewUnlockCount == 2,
                "automatic sync preview proposes the achievements file and all markers, counting only the genuinely new unlocks");

            var push = await client.PushAsync(token, preview);
            check(push.Pushed && remote.PushedFiles.Keys.OrderBy(path => path, StringComparer.Ordinal)
                    .SequenceEqual(automaticPaths.Append("AppID/730/restoration-manifest.json").Order(StringComparer.Ordinal))
                && remote.PushedFiles.Keys.All(path => path.StartsWith("AppID/730/", StringComparison.Ordinal)),
                "automatic sync push payload contains the multi-platform files for one AppID and nothing else");
            check(remote.PushedFiles["AppID/730/GOG.platform"].Length == 0
                && remote.PushedFiles["AppID/730/Epic.platform"].Length == 0
                && remote.PushedFiles["AppID/730/blacklist"].Length == 0,
                "automatic sync uploads platform and blacklist markers as empty files");
            using (var pushedDocument = JsonDocument.Parse(remote.PushedFiles["AppID/730/achievements.json"]))
            {
                var root = pushedDocument.RootElement;
                check(root.GetProperty("ACH_REMOTE_ONLY").GetProperty("earned").GetBoolean()
                    && root.GetProperty("ACH_REMOTE_ONLY").GetProperty("earned_time").GetInt64() == 1699999999
                    && root.GetProperty("ACH_LOCAL").GetProperty("earned_time").GetInt64() == 1700000050
                    && root.GetProperty("ACH_GOG").GetProperty("earned").GetBoolean()
                    && root.GetProperty("ACH_EPIC").GetProperty("earned").GetBoolean(),
                    "automatic sync preserves remote-only unlocks and the earliest known unlock timestamps");
            }

            // A second automatic pass over an already synchronized repository uploads nothing.
            foreach (var (path, content) in remote.PushedFiles) remote.Files[path] = content;
            var blobPostsBefore = remote.BlobPosts;
            var repeatPreview = await client.BuildPreviewAsync(token, target, automaticPlan.Files);
            check(repeatPreview.Changes.Count == 0 && remote.BlobPosts == blobPostsBefore,
                "automatic sync skips uploading files that are already identical in the repository");

            // Repository safety checks stay in force: a private repository is refused before any upload.
            remote.IsPrivate = true;
            var refusedPrivate = false;
            try { _ = await client.BuildPreviewAsync(token, target, automaticPlan.Files); }
            catch (GitHubApiException) { refusedPrivate = true; }
            remote.IsPrivate = false;
            check(refusedPrivate && remote.BlobPosts == blobPostsBefore,
                "automatic sync keeps the public-repository safety check and does not upload when it fails");
        }

        var viewModelSource = File.ReadAllText(Path.Combine(
            repositoryRoot, "src", "AchievementSync.Desktop", "ViewModels", "MainViewModel.cs"));
        var syncStart = viewModelSource.IndexOf("private async Task SyncUnlockedGameAsync", StringComparison.Ordinal);
        var syncEnd = viewModelSource.IndexOf("private async Task SyncAllMetadataAsync", StringComparison.Ordinal);
        var syncBody = syncStart >= 0 && syncEnd > syncStart ? viewModelSource[syncStart..syncEnd] : string.Empty;
        check(syncBody.Contains("BuildGitHubAchievementExportsAsync(operationToken, onlyAppId: appId)", StringComparison.Ordinal)
            && !syncBody.Contains("MetadataAchievementExportPlanner.Build(", StringComparison.Ordinal)
            && syncBody.Contains("Choose a repository owned by the connected GitHub account.", StringComparison.Ordinal)
            && syncBody.Contains("ReadGitHubTokenAsync(operationToken)", StringComparison.Ordinal)
            && syncBody.Contains("new GitHubSyncTarget(GitHubOwner, GitHubRepository)", StringComparison.Ordinal)
            && viewModelSource.Contains("get => \"user\";", StringComparison.Ordinal)
            && viewModelSource.Contains("if (!_settings.AutoSyncAfterUnlock) return;", StringComparison.Ordinal),
            "SyncUnlockedGameAsync uses the multi-platform exporter and keeps opt-in, token and repository-owner checks");
    }

    // ---------------------------------------------------------------------------------------------
    // 2. Automatic save backup discovery
    // ---------------------------------------------------------------------------------------------
    private static async Task CheckAutomaticSaveBackupDiscoveryAsync(
        string root, string repositoryRoot, Action<bool, string> check)
    {
        var roaming = Path.Combine(root, "wf-roaming");
        var local = Path.Combine(root, "wf-local");
        var publicRoot = Path.Combine(root, "wf-public");
        var profile = Path.Combine(root, "wf-profile");
        var xenia = Path.Combine(root, "wf-xenia");
        var emptyRoaming = Path.Combine(root, "wf-empty-roaming");
        foreach (var directory in new[] { roaming, local, publicRoot, profile, xenia, emptyRoaming })
            Directory.CreateDirectory(directory);

        string Write(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        var gseSave = Write(Path.Combine(roaming, "GSE Saves", "1900730", "remote", "profile.sav"), [1, 2, 3]);
        var nativeTitleSave = Write(Path.Combine(roaming, "NativeTitle", "Save", "profile.sav"), [4, 5, 6]);
        var otherGameSave = Write(Path.Combine(roaming, "GSE Saves", "1900570", "remote", "other.sav"), [7, 8, 9]);
        var eldenRingSave = Write(Path.Combine(roaming, "EldenRing", "ER0000.sl2"), [10, 11, 12]);
        var nightreignSave = Write(Path.Combine(roaming, "Nightreign", "76561199548635648", "NR0000.co2"), [13, 14, 15]);
        var mortalMetaSave = Write(Path.Combine(local, "MortalShell2", "Saved", "SaveGames", "MetaSaveGame.sav"), [16, 17, 18]);
        var mortalWorldSave = Write(Path.Combine(local, "MortalShell2", "Saved", "SaveGames", "WorldState_0.sav"), [19, 20, 21]);
        var unrelatedSave = Write(Path.Combine(local, "UnrelatedGame", "Save", "slot.sav"), [22, 23, 24]);
        var launcherCache = Write(Path.Combine(local, "EpicGamesLauncher", "Saved", "Data", "OC_cache.dat"), [25, 26, 27]);
        var downloadCache = Write(Path.Combine(local, "GameWithDownloads", "Saved", "PersistentDownloadDir", "WBASDK", "Save", "payload.dat"), [28, 29, 30]);
        var platformSave = Write(Path.Combine(xenia, "GameOne", "Save", "slot.sav"), [31, 32, 33]);
        var platformSettings = Write(Path.Combine(xenia, "GameOne", "Save", "settings.ini"), [34, 35, 36]);

        var titles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["1900730"] = "NativeTitle",
            ["1900570"] = "Other Game",
            ["2584270"] = "Mortal Shell II",
            ["1900999"] = "Never Played Elsewhere",
        };
        var options = new PlatformSourceOptions { XeniaRoot = xenia };
        var platformResolver = new SteamAppIdResolver((title, _) =>
            Task.FromResult<string?>(title.Equals("GameOne", StringComparison.OrdinalIgnoreCase) ? "1900100" : null));
        Task<string?> LookupTitle(string title, CancellationToken _) => Task.FromResult<string?>(title switch
        {
            "MortalShell2" => "2584270",
            "EldenRing" => "1245620",
            "Nightreign" => "2622380",
            _ => null,
        });

        var variables = new[] { "APPDATA", "LOCALAPPDATA", "PUBLIC", "USERPROFILE" };
        var originals = variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        IReadOnlyList<DiscoveredSaveFile> manual;
        try
        {
            Environment.SetEnvironmentVariable("APPDATA", roaming);
            Environment.SetEnvironmentVariable("LOCALAPPDATA", local);
            Environment.SetEnvironmentVariable("PUBLIC", publicRoot);
            Environment.SetEnvironmentVariable("USERPROFILE", profile);
            manual = await SaveDiscoveryPipeline.DiscoverAsync(
                titles, options, [], LookupTitle, platformResolver,
                userOverrides: null, roamingRootOverride: roaming, localAppDataRootOverride: local);
        }
        finally
        {
            foreach (var (name, value) in originals) Environment.SetEnvironmentVariable(name, value);
        }

        IReadOnlyList<DiscoveredSaveFile> ForGame(string appId) => SaveDiscoveryPipeline.SelectForGameSession(manual, appId);
        var paths = (IEnumerable<DiscoveredSaveFile> saves) =>
            saves.Select(save => save.SourcePath).Order(StringComparer.OrdinalIgnoreCase).ToArray();

        var mortal = ForGame("2584270");
        check(paths(mortal).SequenceEqual(new[] { mortalMetaSave, mortalWorldSave }.Order(StringComparer.OrdinalIgnoreCase))
            && mortal.All(save => save.AppId == "2584270" && save.BackupFolder is null
                && save.RepoPath.StartsWith("AppID/2584270/save/native-appdata-local/Saved/SaveGames/", StringComparison.Ordinal)),
            "automatic backup of an uninstalled Mortal Shell II session maps both AppData SaveGames files to AppID 2584270");
        check(paths(manual.Where(save => save.AppId == "2584270")).SequenceEqual(paths(mortal)),
            "automatic backup discovers and maps exactly the Mortal Shell II saves that manual Backup Saves discovers");

        var eldenRing = ForGame("1245620");
        var nightreign = ForGame("2622380");
        check(paths(eldenRing).SequenceEqual(new[] { eldenRingSave })
            && eldenRing.Single().RepoPath == "AppID/1245620/save/native-appdata-roaming/ER0000.sl2"
            && paths(nightreign).SequenceEqual(new[] { nightreignSave })
            && nightreign.Single().RepoPath == "AppID/2622380/save/native-appdata-roaming/76561199548635648/NR0000.co2",
            "automatic backup keeps Elden Ring (1245620) and Nightreign (2622380) as separate verified AppIDs");

        var emulatorGame = ForGame("1900730");
        check(paths(emulatorGame).SequenceEqual(new[] { gseSave, nativeTitleSave }.Order(StringComparer.OrdinalIgnoreCase))
            && emulatorGame.All(save => save.AppId == "1900730"),
            "automatic backup includes emulator AppID folders and native AppData folders matched by the game's title");

        var platformGame = ForGame("1900100");
        check(platformGame.Count == 1 && platformGame[0].SourcePath == platformSave
            && platformGame[0].RepoPath == "AppID/1900100/save/xenia/GameOne/Save/slot.sav",
            "automatic backup includes configured platform save folders once their Steam AppID is verified");

        var everythingTheSessionsCouldUpload = new[] { "2584270", "1245620", "2622380", "1900730", "1900100" }
            .SelectMany(id => ForGame(id)).Select(save => save.SourcePath).ToArray();
        check(!everythingTheSessionsCouldUpload.Contains(otherGameSave, StringComparer.OrdinalIgnoreCase)
            && !everythingTheSessionsCouldUpload.Contains(unrelatedSave, StringComparer.OrdinalIgnoreCase)
            && !everythingTheSessionsCouldUpload.Contains(launcherCache, StringComparer.OrdinalIgnoreCase)
            && !everythingTheSessionsCouldUpload.Contains(downloadCache, StringComparer.OrdinalIgnoreCase)
            && !everythingTheSessionsCouldUpload.Contains(platformSettings, StringComparer.OrdinalIgnoreCase)
            && manual.All(save => save.SourcePath != launcherCache && save.SourcePath != downloadCache
                && save.SourcePath != platformSettings),
            "automatic backup never uploads other games' saves, launcher or download caches, or platform settings files");
        check(ForGame("1900570").Select(save => save.SourcePath).SequenceEqual(new[] { otherGameSave })
            && ForGame("1900999").Count == 0,
            "automatic backup returns only the finished game's saves and nothing for a game without saves");

        var unresolved = manual.Where(save => save.SourcePath == unrelatedSave).ToArray();
        check(unresolved.Length == 1 && unresolved[0].AppId.StartsWith("native-", StringComparison.Ordinal)
            && unresolved[0].BackupFolder is not null
            && SaveDiscoveryPipeline.SelectForGameSession(manual, unresolved[0].AppId).Count == 0
            && SaveDiscoveryPipeline.SelectForGameSession(manual, "not-an-appid").Count == 0,
            "an AppData folder without a verified Steam AppID is never assigned one and is excluded from automatic backups");

        var viewModelSource = File.ReadAllText(Path.Combine(
            repositoryRoot, "src", "AchievementSync.Desktop", "ViewModels", "MainViewModel.cs"));
        var windowSource = File.ReadAllText(Path.Combine(repositoryRoot, "src", "AchievementSync.Desktop", "MainWindow.xaml.cs"));
        var autoStart = viewModelSource.IndexOf("public async Task AutoBackupSavesAfterGameSessionAsync", StringComparison.Ordinal);
        var autoEnd = viewModelSource.IndexOf("private async Task<Dictionary<string, string>> SnapshotGameTitlesAsync", StringComparison.Ordinal);
        var autoBody = autoStart >= 0 && autoEnd > autoStart ? viewModelSource[autoStart..autoEnd] : string.Empty;
        check(autoBody.Contains("SaveDiscoveryPipeline.SelectForGameSession(", StringComparison.Ordinal)
            && autoBody.Contains("SaveDiscoveryPipeline.DiscoverStableAsync(", StringComparison.Ordinal)
            && autoBody.Contains("RunSaveDiscoveryPipelineAsync(", StringComparison.Ordinal)
            && !autoBody.Contains("SaveFileDiscoverer.DiscoverAsync(", StringComparison.Ordinal)
            && autoBody.Contains("Task.Delay(TimeSpan.FromSeconds(2))", StringComparison.Ordinal)
            && autoBody.Contains("DiscoverAllSaveFilesAsync", StringComparison.Ordinal)
            && !autoBody.Contains("DispatcherTimer", StringComparison.Ordinal)
            && !autoBody.Contains("PeriodicTimer", StringComparison.Ordinal),
            "manual and automatic save discovery share one pipeline and automatic backup keeps its post-session settle delay");
        check(windowSource.Split("AutoBackupSavesAfterGameSessionAsync(", StringSplitOptions.None).Length - 1 == 1
            && windowSource.Contains("if (!e.Started && _viewModel.AutoBackupSavesAfterPlaytime)", StringComparison.Ordinal),
            "automatic save backup is triggered only by a finished game session and is not a background poll");
    }

    // ---------------------------------------------------------------------------------------------
    // 3. File stability before the automatic upload
    // ---------------------------------------------------------------------------------------------
    private static async Task CheckSaveStabilityAsync(string root, Action<bool, string> check)
    {
        DiscoveredSaveFile Fixture(string sha) =>
            new("730", "key", "slot.sav", "C:\\fixture\\slot.sav", 1, sha, "AppID/730/save/key/slot.sav");

        var settledCalls = 0;
        var settled = await SaveDiscoveryPipeline.DiscoverStableAsync(_ =>
        {
            settledCalls++;
            return Task.FromResult<IReadOnlyList<DiscoveredSaveFile>>([Fixture(settledCalls == 1 ? "hash-a" : "hash-b")]);
        }, TimeSpan.Zero);
        check(settledCalls == 3 && settled.Single().Sha256 == "hash-b",
            "automatic backup waits until two consecutive discovery passes agree before uploading");

        var unsettledCalls = 0;
        var unsettled = await SaveDiscoveryPipeline.DiscoverStableAsync(_ =>
        {
            unsettledCalls++;
            return Task.FromResult<IReadOnlyList<DiscoveredSaveFile>>([Fixture("hash-" + unsettledCalls)]);
        }, TimeSpan.Zero, maximumAttempts: 4);
        check(unsettledCalls == 4 && unsettled.Single().Sha256 == "hash-4",
            "automatic backup stops after a bounded number of passes when a save never settles");

        var savePath = Path.Combine(root, "GameOne", "Save", "slot.sav");
        Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
        File.WriteAllBytes(savePath, [1, 1, 1]);
        var options = new PlatformSourceOptions { XeniaRoot = root };
        var realCalls = 0;
        string? firstHash = null;
        var stable = await SaveDiscoveryPipeline.DiscoverStableAsync(async cancellationToken =>
        {
            var found = await SaveFileDiscoverer.DiscoverPlatformSavesAsync([], options, cancellationToken);
            realCalls++;
            if (realCalls == 1)
            {
                firstHash = found.Single().Sha256;
                await File.WriteAllBytesAsync(savePath, [2, 2, 2, 2], cancellationToken); // the game is still flushing
            }
            return found;
        }, TimeSpan.Zero);
        check(realCalls == 3 && stable.Count == 1 && stable[0].Sha256 != firstHash
            && stable[0].Size == 4,
            "a save still being written after the game exits is re-hashed and only the settled content is selected");
    }

    // ---------------------------------------------------------------------------------------------
    // 4. Native AppID lookup cache
    // ---------------------------------------------------------------------------------------------
    private static async Task CheckNativeLookupCacheAsync(string root, Action<bool, string> check)
    {
        var relative = Path.Combine("Saved", "SaveGames", "slot.sav");
        var probe = new DiscoveredSaveFile(
            "native-local-cacheprobegame", "native-appdata-local", relative,
            Path.Combine(root, "probe.sav"), 3, "fixture-hash",
            "AppID/native-local-cacheprobegame/save/native-appdata-local/Saved/SaveGames/slot.sav",
            GameTitle: "CacheProbeGame");
        var attempts = 0;

        var miss = await NativeSaveAppIdResolver.ResolveAsync([probe], (_, _) =>
        {
            attempts++;
            return Task.FromResult<string?>(null);
        });
        check(miss.Single().AppId == probe.AppId && miss.Single().BackupFolder is not null,
            "a native save whose title lookup fails stays under its independent folder without an AppID");

        var retried = await NativeSaveAppIdResolver.ResolveAsync([probe], (_, _) =>
        {
            attempts++;
            return Task.FromResult<string?>("1999999");
        });
        check(attempts == 2 && retried.Single().AppId == "1999999" && retried.Single().BackupFolder is null
            && retried.Single().RepoPath == "AppID/1999999/save/native-appdata-local/Saved/SaveGames/slot.sav",
            "a failed native title lookup is not cached, so the next backup pass resolves the AppID (MortalShell2 regression)");

        var cached = await NativeSaveAppIdResolver.ResolveAsync([probe], (_, _) =>
        {
            attempts++;
            throw new InvalidOperationException("A confirmed mapping must come from the cache.");
        });
        check(attempts == 2 && cached.Single().AppId == "1999999",
            "a confirmed native title mapping is reused without another Steam lookup");
    }

    // ---------------------------------------------------------------------------------------------
    // 5. Playtime visibility binding
    // ---------------------------------------------------------------------------------------------
    private static void CheckPlaytimeVisibilityBinding(
        string repositoryRoot, Action<bool, string> check, Func<Func<bool>, bool> runOnStaThread)
    {
        var propertyType = typeof(GameCardViewModel).GetProperty("PlaytimeVisibility")?.PropertyType;
        var xaml = File.ReadAllText(Path.Combine(repositoryRoot, "src", "AchievementSync.Desktop", "MainWindow.xaml"));
        var playtimeLine = xaml.Split('\n').Single(line => line.Contains("PlaytimeVisibility", StringComparison.Ordinal));
        check(propertyType == typeof(System.Windows.Visibility)
            && playtimeLine.Contains("Visibility=\"{Binding PlaytimeVisibility}\"", StringComparison.Ordinal)
            && !playtimeLine.Contains("Converter", StringComparison.Ordinal)
            && xaml.Contains("Converter={StaticResource BoolToVisibility}", StringComparison.Ordinal),
            "the playtime line binds the Visibility-typed PlaytimeVisibility property directly while other BoolToVisibility bindings are unchanged");

        var bound = runOnStaThread(() =>
        {
            var block = new System.Windows.Controls.TextBlock();
            var collapsedContext = new PlaytimeVisibilityContext { PlaytimeVisibility = System.Windows.Visibility.Collapsed };
            block.DataContext = collapsedContext;
            block.SetBinding(System.Windows.UIElement.VisibilityProperty, new System.Windows.Data.Binding("PlaytimeVisibility"));
            var collapsed = block.Visibility == System.Windows.Visibility.Collapsed;
            block.DataContext = new PlaytimeVisibilityContext { PlaytimeVisibility = System.Windows.Visibility.Visible };
            return collapsed && block.Visibility == System.Windows.Visibility.Visible;
        });
        check(bound, "a Visibility-typed PlaytimeVisibility value drives the playtime TextBlock through a plain WPF binding");
    }

    private sealed class PlaytimeVisibilityContext
    {
        public System.Windows.Visibility PlaytimeVisibility { get; init; }
    }

    // ---------------------------------------------------------------------------------------------
    // Synthetic GitHub repository used to inspect the real client's push payload
    // ---------------------------------------------------------------------------------------------
    private sealed class FakeGitHubRepository
    {
        private const string Prefix = "/repos/pozpo/viewer/";
        private readonly Dictionary<string, string> _blobs = new(StringComparer.Ordinal);

        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> PushedFiles { get; } = new(StringComparer.Ordinal);
        public int BlobPosts { get; private set; }
        public bool IsPrivate { get; set; }

        public HttpClient CreateClient() => new(new TestHttpHandler(HandleAsync));

        private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/repos/pozpo/viewer")
                return Json($"{{\"full_name\":\"pozpo/viewer\",\"default_branch\":\"main\",\"private\":{(IsPrivate ? "true" : "false")},\"permissions\":{{\"push\":true}}}}");
            if (request.Method == HttpMethod.Get && path.EndsWith("/git/ref/heads/user", StringComparison.Ordinal))
                return Json("""{"object":{"sha":"commit-old"}}""");
            if (request.Method == HttpMethod.Get && path.EndsWith("/git/commits/commit-old", StringComparison.Ordinal))
                return Json("""{"tree":{"sha":"tree-old"}}""");
            if (request.Method == HttpMethod.Get && path.StartsWith(Prefix + "contents/", StringComparison.Ordinal))
            {
                var relative = Uri.UnescapeDataString(path[(Prefix + "contents/").Length..]);
                if (!Files.TryGetValue(relative, out var content)) return new HttpResponseMessage(HttpStatusCode.NotFound);
                return Json("{\"type\":\"file\",\"encoding\":\"base64\",\"content\":\""
                    + Convert.ToBase64String(Encoding.UTF8.GetBytes(content)) + "\"}");
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/git/blobs", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var sha = "blob-" + (++BlobPosts);
                _blobs[sha] = body.RootElement.GetProperty("content").GetString() ?? string.Empty;
                return Json($"{{\"sha\":\"{sha}\"}}");
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/git/trees", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                foreach (var entry in body.RootElement.GetProperty("tree").EnumerateArray())
                    PushedFiles[entry.GetProperty("path").GetString()!] = _blobs[entry.GetProperty("sha").GetString()!];
                return Json("""{"sha":"tree-new"}""");
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/git/commits", StringComparison.Ordinal))
                return Json("""{"sha":"commit-new"}""");
            if (request.Method.Method == "PATCH" && path.EndsWith("/git/refs/heads/user", StringComparison.Ordinal))
                return Json("""{"object":{"sha":"commit-new"}}""");
            throw new InvalidOperationException($"Unexpected synthetic GitHub request: {request.Method} {path}");
        }

        private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }
}
