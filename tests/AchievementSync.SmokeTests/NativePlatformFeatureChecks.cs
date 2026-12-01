using System.Net;
using System.Net.Http;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AchievementSync.Core.Models;
using AchievementSync.Core.Platforms;
using AchievementSync.Core.Synchronization;
using AchievementSync.Core.Tracking;
using AchievementSync.Desktop.Services;
using AchievementSync.Desktop.ViewModels;

static class NativePlatformFeatureChecks
{
    public static async Task RunAsync(string tempRoot, string repositoryRoot, Action<bool, string> check)
    {
        var root = Path.Combine(tempRoot, "native-platform-workflow");
        var metadataRoot = Path.Combine(root, "metadata");
        var sourceRoot = Path.Combine(root, "source");
        var saveRoot = Path.Combine(root, "saves");
        Directory.CreateDirectory(sourceRoot);
        Directory.CreateDirectory(saveRoot);

        const string nativeGameId = "same-native-id";
        var gog = new PlatformGameSnapshot("gog", nativeGameId, "GOG Fixture", sourceRoot,
            [new PlatformAchievement("NO_PROGRESS", "Catalog only", "No player state", EarnedKnown: false)])
        {
            HasCompleteCatalog = true,
            DefinitionSourcePath = Path.Combine(sourceRoot, "definitions.json"),
            ProgressSourcePath = Path.Combine(sourceRoot, "progress.json")
        };
        var iconPath = Path.Combine(sourceRoot, "icon.png");
        var pngBytes = new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x01, 0x02, 0x03 };
        await File.WriteAllBytesAsync(iconPath, pngBytes);
        var xenia = new PlatformGameSnapshot("xbox360", nativeGameId, "Xbox Fixture", sourceRoot,
        [
            new PlatformAchievement("KNOWN_LOCKED", "Locked", "Known locked", Earned: false),
            new PlatformAchievement("KNOWN_EARNED", "Earned", "Known earned", Earned: true,
                EarnedTimeUnix: 1700000000, IconPath: iconPath, TrophyType: "gold", Hidden: true),
            new PlatformAchievement("UNKNOWN", "Unclear", "State unavailable", Earned: false, EarnedKnown: false)
        ])
        {
            HasCompleteCatalog = true,
            ResolvedSteamAppId = "730",
            InstallPath = Path.Combine(root, "installed-game"),
            SavePath = saveRoot,
            DefinitionSourcePath = Path.Combine(sourceRoot, "catalog.json"),
            ProgressSourcePath = Path.Combine(sourceRoot, "profile.json"),
            ConfiguredSourceId = "configured-xenia-fixture"
        };

        var identity = PlatformGameIdentity.CreateKey("xbox360", nativeGameId);
        var otherPlatformIdentity = PlatformGameIdentity.CreateKey("gog", nativeGameId);
        check(identity != otherPlatformIdentity
            && PlatformGameIdentity.IsValidKey(identity)
            && !PlatformGameIdentity.IsValidKey("native::" + new string('a', 64))
            && PlatformGameIdentity.IsTrackableIdentity("730"),
            "native identity is stable, valid, and distinct across platforms sharing one native ID");

        var sourceModel = new ConfiguredPlatformGameSource("configured-xenia-fixture", "xbox360", sourceRoot,
            nativeGameId, "Xbox Fixture", xenia.InstallPath, saveRoot);
        var persisted = JsonSerializer.Deserialize<AchievementSync.Core.Settings.AppSettings>(
            JsonSerializer.Serialize(new AchievementSync.Core.Settings.AppSettings { ConfiguredGameSources = [sourceModel] }));
        check(persisted?.ConfiguredGameSources?.Single().NativeGameId == nativeGameId
            && persisted.ConfiguredGameSources.Single().SavePath == saveRoot,
            "per-game platform identity and source/save paths survive settings serialization");

        var snapshotStore = new PlatformSnapshotStore(metadataRoot);
        var write = await snapshotStore.SaveAsync([gog, xenia]);
        var cached = await snapshotStore.LoadCachedSnapshotsAsync();
        var nativeProfiles = new LocalMetadataGameLibrary(metadataRoot).MergeProfiles([], [gog, xenia])
            .Where(profile => profile.IsNativePlatformGame).ToDictionary(profile => profile.Platform!, StringComparer.Ordinal);
        check(write.Failed == 0 && write.GamesWritten == 0 && cached.Count == 0
            && !Directory.Exists(metadataRoot) && nativeProfiles.Count == 2
            && nativeProfiles["gog"].AppId == string.Empty
            && nativeProfiles["gog"].Identity == otherPlatformIdentity
            && nativeProfiles["gog"].Achievements.Single().IsUnlocked is null
            && nativeProfiles["gog"].CompletionPercent is null,
            "configured native snapshots load directly into the library without local metadata directories or fabricated states");
        check(nativeProfiles["xbox360"].AppId == "730"
            && nativeProfiles["xbox360"].Identity == identity
            && nativeProfiles["xbox360"].UnlockedCount == 1
            && nativeProfiles["xbox360"].Achievements.Single(item => item.ApiName == "UNKNOWN").IsUnlocked is null
            && nativeProfiles["xbox360"].CompletionPercent is null
            && nativeProfiles["xbox360"].Achievements.Single(item => item.ApiName == "KNOWN_EARNED").IsHidden
            && nativeProfiles["xbox360"].Achievements.Single(item => item.ApiName == "KNOWN_EARNED").TrophyType == "gold",
            "mapped native games keep native identity while preserving earned, locked, unknown, hidden, and trophy metadata");

        var tracker = new AchievementUnlockTracker(Path.Combine(root, "unlock-state.json"));
        var locked = new GameProfile("730", "Xbox Fixture", [], [
            new AchievementRecord("KNOWN_LOCKED", "Locked", null, false, null),
            new AchievementRecord("UNKNOWN", "Unclear", null, null, null)
        ], false) { Platform = "xbox360", NativeGameId = nativeGameId };
        var firstObservation = tracker.ObserveMany([(locked, (string?)locked.Title),
            (nativeProfiles["gog"], (string?)nativeProfiles["gog"].Title)]);
        var newlyEarned = locked with
        {
            Achievements = [
                new AchievementRecord("KNOWN_LOCKED", "Locked", null, true, 1700000100),
                new AchievementRecord("UNKNOWN", "Unclear", null, true, 1700000200)
            ]
        };
        var unlocks = tracker.Observe(newlyEarned);
        check(firstObservation.Count == 0 && unlocks.Count == 1
            && unlocks[0].AppId == identity && unlocks[0].AchievementId == "KNOWN_LOCKED"
            && tracker.Observe(newlyEarned).Count == 0,
            "unlock tracking auto-sync input fires only once for a known locked-to-earned native achievement; unknown-to-earned stays silent");

        var savePath = Path.Combine(saveRoot, "profile", "slot.sav");
        Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
        await File.WriteAllBytesAsync(savePath, [1, 3, 3, 7]);
        var options = new PlatformSourceOptions { ConfiguredGameSources = [sourceModel] };
        var saves = await SaveFileDiscoverer.DiscoverPlatformSavesAsync([xenia], options);
        var nativeSave = saves.SingleOrDefault(save => save.SourcePath == savePath);
        var selected = SaveDiscoveryPipeline.SelectForGameSession(saves, identity);
        var backupFolder = SaveFileDiscoverer.BuildNativePlatformRepositoryFolder("xbox360", nativeGameId);
        var savePlan = nativeSave is null ? null : await SaveBackupPlanner.BuildAsync(identity, [nativeSave], null, "json",
            repositoryFolder: backupFolder);
        check(nativeSave is not null && nativeSave.NativeIdentity == identity
            && nativeSave.AppId == identity && nativeSave.BackupFolder == backupFolder
            && nativeSave.RepoPath.StartsWith(backupFolder + "/save/", StringComparison.Ordinal)
            && selected.Count == 1 && selected[0].SourcePath == savePath
            && savePlan?.EffectiveRepositoryFolder == backupFolder
            && savePlan.Manifest.AppId == identity,
            "manual and session-scoped backup keep unmapped native saves under the exact game's stable platform folder");
        check(SaveFileDiscoverer.ResolveNativeLocalPath(nativeSave!.RootKey, nativeSave.RelativePath, options)
                == savePath
            && SaveFileDiscoverer.ResolveNativeLocalPath(nativeSave.RootKey, "../outside.sav", options) is null
            && SaveFileDiscoverer.ResolveNativeLocalPath(nativeSave.RootKey, nativeSave.RelativePath,
                new PlatformSourceOptions()) is null,
            "native restore resolves only inside the currently configured save path and rejects unconfigured or traversing paths");
        var preservedExisting = await SaveFileDiscoverer.WriteRestoreFileIfMissingAsync(savePath, new byte[] { 9, 9, 9 });
        var existingBytes = await File.ReadAllBytesAsync(savePath);
        var restoredPath = Path.Combine(saveRoot, "profile", "new-slot.sav");
        var createdMissing = await SaveFileDiscoverer.WriteRestoreFileIfMissingAsync(restoredPath, new byte[] { 8, 6, 7 });
        check(!preservedExisting && existingBytes.AsSpan().SequenceEqual(new byte[] { 1, 3, 3, 7 })
            && createdMissing && (await File.ReadAllBytesAsync(restoredPath)).AsSpan().SequenceEqual(new byte[] { 8, 6, 7 }),
            "native save restore writes missing files and leaves pre-existing user files byte-for-byte unchanged");

        var resolver = new SteamAppIdResolver((_, _) => Task.FromResult<string?>(null));
        var mappedSaves = await PlatformSaveAppIdResolver.ResolveAsync(saves, [xenia], resolver,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [SteamAppIdResolver.BuildOverrideKey("xbox360", nativeGameId)] = "730"
            });
        var mappedSave = mappedSaves.Single(save => save.SourcePath == savePath);
        check(mappedSave.AppId == "730" && mappedSave.BackupFolder is null
            && mappedSave.NativeIdentity == identity && mappedSave.RepoPath.StartsWith("AppID/730/save/", StringComparison.Ordinal),
            "a verified Steam mapping keeps native identity metadata while preserving the existing AppID save-backup path");

        var configuredScanOptions = options.ForConfiguredGameSource(sourceModel);
        check(configuredScanOptions.Xbox360Root == sourceRoot
            && configuredScanOptions.ConfiguredGameSources.Single().Id == sourceModel.Id,
            "configured game scans reuse the registered platform adapter with the selected game's source folder");

        var monitorSignal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var monitor = new PlatformSourceFileMonitor())
        {
            monitor.PlatformChanged += platform => monitorSignal.TrySetResult(platform);
            monitor.Configure([("game:configured-xenia-fixture:xbox360", sourceRoot)]);
            await File.WriteAllTextAsync(Path.Combine(sourceRoot, "profile.json"), "{\"changed\":true}");
            var changedPlatform = await monitorSignal.Task.WaitAsync(TimeSpan.FromSeconds(6));
            check(changedPlatform == "xbox360",
                "a configured game's watched files trigger a refresh for that game's platform adapter");
        }

        var builder = typeof(MainViewModel).GetMethod("BuildNativePlatformExportFiles", BindingFlags.NonPublic | BindingFlags.Static);
        var xeniaFiles = builder?.Invoke(null, [xenia]) as IReadOnlyList<AchievementExportFile> ?? [];
        var gogFiles = builder?.Invoke(null, [gog]) as IReadOnlyList<AchievementExportFile> ?? [];
        var progressJson = xeniaFiles.Single(file => file.RelativePath.EndsWith("/achievements.json", StringComparison.Ordinal)).Json;
        using var progressDocument = JsonDocument.Parse(progressJson);
        var definitionsJson = xeniaFiles.Single(file => file.RelativePath.EndsWith("/achievement-definitions.json", StringComparison.Ordinal)).Json;
        check(xeniaFiles.Any(file => file.RelativePath.EndsWith("/game-info.json", StringComparison.Ordinal))
            && xeniaFiles.Any(file => file.RelativePath.EndsWith("/platform-restoration.json", StringComparison.Ordinal))
            && xeniaFiles.Any(file => file.BinaryContent?.SequenceEqual(pngBytes) == true)
            && progressDocument.RootElement.GetProperty("KNOWN_EARNED").GetProperty("earned").GetBoolean()
            && progressDocument.RootElement.GetProperty("KNOWN_LOCKED").GetProperty("earned").ValueKind == JsonValueKind.False
            && !progressDocument.RootElement.TryGetProperty("UNKNOWN", out _)
            && definitionsJson.Contains("UNKNOWN", StringComparison.Ordinal)
            && gogFiles.Single(file => file.RelativePath.EndsWith("/achievements.json", StringComparison.Ordinal)).Json.Trim() == "{}",
            "native GitHub export includes complete definitions and restoration metadata, omits unknown states, and supports zero-progress games and artwork");

        var mappedExport = await PlatformAchievementExportBuilder.BuildAsync([], [xenia],
            new SteamAppIdResolver((_, _) => Task.FromResult<string?>(null)));
        check(mappedExport.Resolutions.Single().Confidence == SteamMappingConfidence.High
            && mappedExport.CanonicalFiles.Single().RelativePath == "AppID/730/achievements.json",
            "verified Steam mappings carried by native adapters merge into the AppID export");

        var nativeAchievementFile = xeniaFiles.Single(file => file.RelativePath.EndsWith("/achievements.json", StringComparison.Ordinal));
        var nativeSegment = PlatformGameIdentity.CreateRepositorySegment("xbox360", nativeGameId);
        GitHubAchievementSyncClient.ValidateExportFilePath(
            $"AppID/_platforms/xbox360/{nativeSegment}/game-info.json", identity);
        var rejectedTraversal = false;
        try { GitHubAchievementSyncClient.ValidateExportFilePath($"AppID/_platforms/xbox360/{nativeSegment}/../achievements.json", identity); }
        catch (InvalidDataException) { rejectedTraversal = true; }
        check(rejectedTraversal && nativeAchievementFile.RelativePath.Contains($"/xbox360/{nativeSegment}/", StringComparison.Ordinal),
            "native GitHub paths are scoped to the platform-and-ID identity and reject traversal");

        var target = new GitHubSyncTarget("pozpo", "achievement-viewer", "user");
        var pushedPaths = new List<string>();
        var uploadedArtwork = false;
        using (var githubHttp = new HttpClient(new TestHttpHandler(async (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/repos/pozpo/achievement-viewer")
                return Json("{\"full_name\":\"pozpo/achievement-viewer\",\"default_branch\":\"user\",\"private\":false,\"permissions\":{\"push\":true}}");
            if (request.Method == HttpMethod.Get && path.EndsWith("/git/ref/heads/user", StringComparison.Ordinal))
                return Json("{\"object\":{\"sha\":\"native-head\"}}");
            if (request.Method == HttpMethod.Get && path.EndsWith("/git/commits/native-head", StringComparison.Ordinal))
                return Json("{\"tree\":{\"sha\":\"native-tree\"}}");
            if (request.Method == HttpMethod.Get && path.Contains("/contents/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Put && path.Contains("/contents/", StringComparison.Ordinal))
            {
                var repositoryPath = Uri.UnescapeDataString(path[(path.IndexOf("/contents/", StringComparison.Ordinal) + "/contents/".Length)..]);
                pushedPaths.Add(repositoryPath);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                var content = Convert.FromBase64String(body.RootElement.GetProperty("content").GetString()!);
                uploadedArtwork |= repositoryPath.EndsWith(".png", StringComparison.Ordinal) && content.AsSpan().SequenceEqual(pngBytes);
                return Json("{\"commit\":{\"sha\":\"native-write\",\"html_url\":\"https://github.com/pozpo/achievement-viewer/commit/native-write\"}}");
            }
            throw new InvalidOperationException($"Unexpected native achievement sync request: {request.Method} {path}");
        })))
        {
            var client = new GitHubAchievementSyncClient(githubHttp);
            var preview = await client.BuildPreviewAsync("gho_synthetic", target, xeniaFiles);
            var result = await client.PushAsync("gho_synthetic", preview);
            check(preview.Changes.Count == xeniaFiles.Count
                && preview.Changes.All(change => change.RelativePath.StartsWith("AppID/_platforms/xbox360/", StringComparison.Ordinal))
                && result.Pushed && result.UpdatedFiles == preview.Changes.Count
                && pushedPaths.Count == preview.Changes.Count && uploadedArtwork,
                "GitHub preview and upload use the actual native user-branch paths and confirm all metadata plus binary artwork commits");
        }

        var restorationJson = xeniaFiles.Single(file => file.RelativePath.EndsWith("/platform-restoration.json", StringComparison.Ordinal)).Json;
        var nativeManifest = RestorationManifest.Create(identity, "json", null, null,
        [
            new ManifestSaveEntry("native-game:" + identity, "profile/slot.sav", savePath,
                backupFolder + "/save/profile/slot.sav", 4,
                Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(savePath))))
        ], backupFolder).ToJson();
        var remoteFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [$"{backupFolder}/platform-restoration.json"] = Encoding.UTF8.GetBytes(restorationJson),
            [$"{backupFolder}/game-info.json"] = Encoding.UTF8.GetBytes(xeniaFiles.Single(file => file.RelativePath.EndsWith("/game-info.json", StringComparison.Ordinal)).Json),
            [$"{backupFolder}/achievement-definitions.json"] = Encoding.UTF8.GetBytes(definitionsJson),
            [$"{backupFolder}/achievements.json"] = Encoding.UTF8.GetBytes(progressJson),
            [$"{backupFolder}/restoration-manifest.json"] = Encoding.UTF8.GetBytes(nativeManifest),
            [$"{backupFolder}/artwork/{Path.GetFileName(xeniaFiles.Single(file => file.BinaryContent is not null).RelativePath)}"] = pngBytes,
            [$"{backupFolder}/save/profile/slot.sav"] = [1, 3, 3, 7]
        };
        var treeJson = JsonSerializer.Serialize(new
        {
            truncated = false,
            tree = remoteFiles.Keys.Select(path => new { path, type = "blob" }).ToArray()
        });
        using (var restoreHttp = new HttpClient(new TestHttpHandler((request, _) =>
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get && path.EndsWith("/git/ref/heads/user", StringComparison.Ordinal))
                return Task.FromResult(Json("{\"object\":{\"sha\":\"native-head\"}}"));
            if (request.Method == HttpMethod.Get && path.EndsWith("/git/commits/native-head", StringComparison.Ordinal))
                return Task.FromResult(Json("{\"tree\":{\"sha\":\"native-tree\"}}"));
            if (request.Method == HttpMethod.Get && path.EndsWith("/git/trees/native-tree", StringComparison.Ordinal))
                return Task.FromResult(Json(treeJson));
            const string contentsPrefix = "/repos/pozpo/achievement-viewer/contents/";
            if (request.Method == HttpMethod.Get && path.StartsWith(contentsPrefix, StringComparison.Ordinal))
            {
                var repoPath = path[contentsPrefix.Length..];
                if (!remoteFiles.TryGetValue(repoPath, out var bytes)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                return Task.FromResult(Json(JsonSerializer.Serialize(new
                {
                    type = "file", encoding = "base64", sha = "remote-blob", content = Convert.ToBase64String(bytes)
                })));
            }
            throw new InvalidOperationException($"Unexpected native restore request: {request.Method} {path}");
        })))
        {
            var source = new ConfiguredPlatformGameSource("configured-xenia-fixture", "xbox360", sourceRoot,
                nativeGameId, "Xbox Fixture", xenia.InstallPath, saveRoot);
            var restoreClient = new GitHubAchievementSyncClient(restoreHttp);
            var plans = await restoreClient.PullSaveBackupAsync("gho_synthetic", target, [],
                new PlatformSourceOptions { ConfiguredGameSources = [source] });
            var plan = plans.Single(item => item.AppId == identity && item.RepositoryFolder == backupFolder);
            check(plan.NativeGameInfoJson is not null && plan.NativeAchievementDefinitionsJson == definitionsJson
                && plan.AchievementsJson == progressJson && plan.NativeArtwork.Count == 0
                && plan.Saves.Single().TargetPath == savePath && plan.Issues.Count == 0,
                "fresh-install GitHub restore reads native metadata without a local cache and resolves saves under the configured directory");
        }

        var mainWindowSource = await File.ReadAllTextAsync(Path.Combine(repositoryRoot,
            "src", "AchievementSync.Desktop", "MainWindow.xaml.cs"));
        var mainViewModelSource = await File.ReadAllTextAsync(Path.Combine(repositoryRoot,
            "src", "AchievementSync.Desktop", "ViewModels", "MainViewModel.cs"));
        check(mainWindowSource.Contains("AutoBackupSavesAfterGameSessionAsync(game.Identity)", StringComparison.Ordinal)
            && mainViewModelSource.Contains("ObserveNativePlatformUnlocks()", StringComparison.Ordinal)
            && mainViewModelSource.Contains("_unlockTracker.ObserveMany(nativeProfiles)", StringComparison.Ordinal)
            && mainViewModelSource.Contains("RequestAutoSyncAfterUnlock(notification.AppId)", StringComparison.Ordinal)
            && mainViewModelSource.Contains("steamMappedNativeIdentities.Contains", StringComparison.Ordinal)
            && mainViewModelSource.Contains("PlatformSnapshotStore.MergeSnapshots", StringComparison.Ordinal)
            && mainViewModelSource.Contains("FileMode.CreateNew", StringComparison.Ordinal)
            && mainViewModelSource.Contains("if (File.Exists(save.TargetPath))", StringComparison.Ordinal),
            "native unlock sync and session backup use stable identity, while restore keeps existing user files");
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };
}
