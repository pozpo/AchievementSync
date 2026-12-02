using System.Net;
using System.Net.Http;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AchievementSync.Core.Settings;
using AchievementSync.Core.Synchronization;

static class GitHubMultiUserTests
{
    public static async Task RunAsync(string repositoryRoot, Action<bool, string> check)
    {
        await VerifyAccountDestinationsAsync(repositoryRoot, check);
        await VerifyRepositoryInitializationAsync(check);
        await VerifyAccountScopedOperationsAsync(check);
    }

    private static async Task VerifyAccountDestinationsAsync(string repositoryRoot, Action<bool, string> check)
    {
        var legacyJsonSettings = JsonSerializer.Deserialize<AppSettings>(
            "{\"githubBranch\":\"old-custom-branch\"}", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var newSettings = new AppSettings { GitHubBranch = "main" };
        check(newSettings.GitHubBranch == "user" && legacyJsonSettings.GitHubBranch == "user",
            "new and legacy settings normalize every requested data branch to user");
        var forcedTarget = new GitHubSyncTarget("PersonA", "achievement-viewer", "main");
        check(forcedTarget.Branch == "user",
            "GitHub sync targets ignore stale branch arguments and always resolve to user");
        using (var savedSettings = JsonDocument.Parse(JsonSerializer.Serialize(newSettings, new JsonSerializerOptions(JsonSerializerDefaults.Web))))
            check(savedSettings.RootElement.EnumerateObject().Single(property =>
                    string.Equals(property.Name, nameof(AppSettings.GitHubBranch), StringComparison.OrdinalIgnoreCase))
                    .Value.GetString() == "user",
                "settings serialization persists only the mandatory user data branch");

        using var http = new HttpClient(new TestHttpHandler((_, _) => throw new InvalidOperationException("Unexpected profile request.")));
        var client = new GitHubAchievementSyncClient(http);
        var userA = await client.GetCurrentUserAsync("gho_person_a");
        var userB = await client.GetCurrentUserAsync("gho_person_b");
        check(userA.Login == "PersonA" && userB.Login == "PersonB",
            "two synthetic OAuth credentials resolve to their own GitHub usernames");

        var settings = new AppSettings
        {
            GitHubLogin = "PersonA", GitHubOwner = "PersonA", GitHubRepository = "viewer-custom", GitHubBranch = "user"
        };
        GitHubAccountDestination.SaveCurrent(settings);
        var switched = GitHubAccountDestination.ApplyVerifiedAccount(settings, userB);
        check(switched && settings.GitHubOwner == "PersonB" && settings.GitHubRepository == "achievement-viewer",
            "Person B starts at PersonB/achievement-viewer and never inherits Person A's repository");
        _ = GitHubAccountDestination.ApplyVerifiedAccount(settings, userA);
        check(settings.GitHubOwner == "PersonA" && settings.GitHubRepository == "viewer-custom",
            "each authenticated account restores only its own saved repository preference");

        var savedLegacyPreference = new AppSettings
        {
            GitHubLogin = "PersonA",
            GitHubOwner = "PersonA",
            GitHubRepository = "person-a-viewer",
            GitHubRepositoryPreferences = new Dictionary<string, GitHubRepositoryPreference>(StringComparer.OrdinalIgnoreCase)
            {
                ["PersonB"] = new() { Owner = "PersonB", Repository = "person-b-viewer", Branch = "legacy-data" }
            }
        };
        _ = GitHubAccountDestination.ApplyVerifiedAccount(savedLegacyPreference, userB);
        check(savedLegacyPreference.GitHubRepository == "person-b-viewer"
            && savedLegacyPreference.GitHubBranch == "user"
            && savedLegacyPreference.GitHubRepositoryPreferences["PersonB"].Branch == "user",
            "a saved repository preference may retain its repository but cannot restore a non-user data branch");

        var migrated = new AppSettings
        {
            GitHubLogin = "PersonB", GitHubOwner = "pozpo", GitHubRepository = "achievement-viewer", GitHubBranch = "user"
        };
        _ = GitHubAccountDestination.ApplyVerifiedAccount(migrated, userB);
        check(migrated.GitHubOwner == "PersonB" && migrated.GitHubRepository == "achievement-viewer",
            "legacy developer-owned destination migrates to the actual signed-in personal account");

        var mainViewModel = File.ReadAllText(Path.Combine(repositoryRoot, "src", "AchievementSync.Desktop", "ViewModels", "MainViewModel.cs"));
        var accountBindingStart = mainViewModel.IndexOf("private void ApplyAuthenticatedGitHubAccount", StringComparison.Ordinal);
        var accountBindingEnd = mainViewModel.IndexOf("private void InvalidateGitHubAccountOperations", StringComparison.Ordinal);
        var accountBinding = accountBindingStart >= 0 && accountBindingEnd > accountBindingStart
            ? mainViewModel[accountBindingStart..accountBindingEnd]
            : string.Empty;
        check(accountBinding.Contains("InvalidateGitHubAccountOperations();", StringComparison.Ordinal)
            && mainViewModel.Contains("previous.Cancel();", StringComparison.Ordinal)
            && mainViewModel.Contains("_autoSyncPending.Clear();", StringComparison.Ordinal),
            "switching the verified account cancels pending GitHub work and clears queued auto-sync items");

        var mainWindow = File.ReadAllText(Path.Combine(repositoryRoot, "src", "AchievementSync.Desktop", "MainWindow.xaml"));
        check(mainViewModel.Contains("get => \"user\";", StringComparison.Ordinal)
            && !mainWindow.Contains("TextBox Text=\"{Binding GitHubBranch", StringComparison.Ordinal)
            && mainWindow.Contains("Text=\"user\"", StringComparison.Ordinal),
            "the GitHub UI displays user as a read-only data branch with no branch editor");
        check(mainViewModel.Split("new GitHubSyncTarget(GitHubOwner, GitHubRepository)", StringSplitOptions.None).Length - 1 == 5,
            "preview, push, bulk sync, auto-sync, save backup, and restore use targets with a mandatory user branch");
    }

    private static async Task VerifyRepositoryInitializationAsync(Action<bool, string> check)
    {
        var existing = new RepositoryState { RepositoryAvailable = true, UserBranchExists = true, PagesEnabled = true };
        using (var http = new HttpClient(new TestHttpHandler((request, cancellationToken) => HandleSetupRequestAsync(existing, request, cancellationToken))))
        {
            var service = new GitHubRepositorySetupService(http, (_, _) => Task.CompletedTask, availabilityAttempts: 4);
            var first = await service.SetupAsync("gho_person_a", "PersonA");
            var second = await service.SetupAsync("gho_person_a", "PersonA");
            check(first.RepositoryReady && first.DataBranch == "user" && second.DataBranch == "user"
                && first.DefaultBranch == "main" && first.PagesEnabled
                && first.ViewerUrl == "https://PersonA.github.io/achievement-viewer/"
                && first.Status.Contains("Existing user data branch was preserved", StringComparison.Ordinal),
                "a compatible existing repository is reused and its personal viewer URL is shown");
            check(!first.DataBranchCreated && !second.DataBranchCreated && existing.BranchCreateRequests == 0
                && existing.ForkRequests == 0 && existing.PageUpdateRequests == 0
                && existing.DefaultBranchMutationRequests == 0,
                "existing user branch history and data remain untouched across repeated setup");
        }

        var delayed = new RepositoryState { UserBranchExists = false, PagesEnabled = false, PagesAccessible = false, VisibleAfterPolls = 3 };
        using (var http = new HttpClient(new TestHttpHandler((request, cancellationToken) => HandleSetupRequestAsync(delayed, request, cancellationToken))))
        {
            var service = new GitHubRepositorySetupService(http, (_, _) => Task.CompletedTask, availabilityAttempts: 5);
            var setup = await service.SetupAsync("gho_person_a", "PersonA");
            check(setup.RepositoryReady && delayed.ForkRequests == 1 && delayed.RepositoryPolls >= 3,
                "accepted fork requests are polled until GitHub exposes the repository and files");
            check(setup.DataBranchCreated && setup.DataBranch == "user" && setup.DefaultBranch == "main"
                && delayed.BranchCreateRequests == 1 && delayed.CreatedBranchSha == "main-commit"
                && delayed.CreatedBranchReference == "refs/heads/user"
                && setup.Status.Contains("Created the user data branch from main", StringComparison.Ordinal)
                && delayed.DefaultBranchMutationRequests == 0,
                "a missing user branch is created from the valid default-branch commit");
            check(!setup.PagesEnabled && setup.PagesMessage.Contains("Settings", StringComparison.Ordinal)
                && setup.PagesMessage.Contains("user data branch", StringComparison.Ordinal)
                && setup.RepositoryReady,
                "missing Pages permission leaves sync ready and gives the manual Pages setup path");
        }

        var forkDenied = new RepositoryState { FailFork = true };
        using (var http = new HttpClient(new TestHttpHandler((request, cancellationToken) => HandleSetupRequestAsync(forkDenied, request, cancellationToken))))
        {
            var service = new GitHubRepositorySetupService(http, (_, _) => Task.CompletedTask, availabilityAttempts: 2);
            var setup = await service.SetupAsync("gho_person_a", "PersonA");
            check(!setup.RepositoryReady && setup.RequiresBrowserFork && setup.ForkPage?.Host == "github.com",
                "fork permission failure opens the official browser-assisted fork flow without claiming success");
        }

        using (var http = new HttpClient(new TestHttpHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/user")
                return Task.FromResult(Json(HttpStatusCode.OK, "{\"login\":\"PersonA\"}"));
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/repos/PersonA/achievement-viewer")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/repos/Roschach96/achievement-viewer/forks")
            {
                var limited = Json(HttpStatusCode.Forbidden, "{\"message\":\"API rate limit exceeded\"}");
                limited.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
                return Task.FromResult(limited);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        })))
        {
            var service = new GitHubRepositorySetupService(http, (_, _) => Task.CompletedTask, availabilityAttempts: 2);
            var rateLimited = false;
            try { _ = await service.SetupAsync("gho_person_a", "PersonA"); }
            catch (GitHubRateLimitException) { rateLimited = true; }
            check(rateLimited, "fork rate limits are surfaced for retry instead of being misreported as a permission fallback");
        }

        var wrongPages = new RepositoryState { RepositoryAvailable = true, UserBranchExists = true, PagesEnabled = true, WrongPagesSource = true };
        using (var http = new HttpClient(new TestHttpHandler((request, cancellationToken) => HandleSetupRequestAsync(wrongPages, request, cancellationToken))))
        {
            var service = new GitHubRepositorySetupService(http, (_, _) => Task.CompletedTask, availabilityAttempts: 2);
            var setup = await service.SetupAsync("gho_person_a", "PersonA");
            check(setup.PagesEnabled && wrongPages.PageUpdateRequests == 1 && wrongPages.CustomDomainPreserved,
                "Pages source is repaired to main / when allowed while preserving the existing custom domain");
        }

        var unrelated = new RepositoryState { RepositoryAvailable = true, CompatibleViewer = false };
        using (var http = new HttpClient(new TestHttpHandler((request, cancellationToken) => HandleSetupRequestAsync(unrelated, request, cancellationToken))))
        {
            var service = new GitHubRepositorySetupService(http, (_, _) => Task.CompletedTask, availabilityAttempts: 2);
            var rejected = false;
            try { _ = await service.SetupAsync("gho_person_a", "PersonA"); }
            catch (GitHubApiException exception) { rejected = exception.Message.Contains("not a compatible", StringComparison.OrdinalIgnoreCase); }
            check(rejected && unrelated.BranchCreateRequests == 0 && unrelated.PageCreateRequests == 0,
                "an unrelated same-name repository is rejected before branch or Pages changes");
        }

        var branchDenied = new RepositoryState { RepositoryAvailable = true, FailBranchCreation = true };
        using (var http = new HttpClient(new TestHttpHandler((request, cancellationToken) => HandleSetupRequestAsync(branchDenied, request, cancellationToken))))
        {
            var service = new GitHubRepositorySetupService(http, (_, _) => Task.CompletedTask, availabilityAttempts: 2);
            var rejected = false;
            try { _ = await service.SetupAsync("gho_person_a", "PersonA"); }
            catch (GitHubApiException exception) { rejected = exception.Message.Contains("could not create the user branch", StringComparison.OrdinalIgnoreCase); }
            check(rejected && branchDenied.BranchCreateRequests == 1,
                "branch creation failures are reported instead of returning a successful setup result");
        }
    }

    private static async Task VerifyAccountScopedOperationsAsync(Action<bool, string> check)
    {
        using (var cancellationHttp = new HttpClient(new TestHttpHandler((_, _) =>
            throw new InvalidOperationException("A canceled operation must not send a repository request."))))
        using (var accountSwitch = new CancellationTokenSource())
        {
            accountSwitch.Cancel();
            var cancelled = false;
            try
            {
                await new GitHubAchievementSyncClient(cancellationHttp).PushAsync("gho_person_a",
                    new GitHubSyncPreview(new GitHubSyncTarget("PersonA", "achievement-viewer", "user"), "base", "tree", []),
                    accountSwitch.Token);
            }
            catch (OperationCanceledException) { cancelled = true; }
            check(cancelled, "account switching cancellation prevents a pending achievement push from starting");
        }

        var writes = new List<(string Owner, string Path, string Branch)>();
        var repositoryRequests = new List<string>();
        using var http = new HttpClient(new TestHttpHandler(async (request, cancellationToken) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 3 && segments[0] == "repos") repositoryRequests.Add(segments[1]);
            if (request.Method == HttpMethod.Get && segments.Length == 3 && segments[0] == "repos")
                return Json(HttpStatusCode.OK, $"{{\"full_name\":\"{segments[1]}/{segments[2]}\",\"default_branch\":\"main\",\"private\":false,\"permissions\":{{\"push\":true}}}}");
            if (request.Method == HttpMethod.Get && path.EndsWith("/git/ref/heads/user", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, "{\"object\":{\"sha\":\"base-commit\"}}");
            if (request.Method == HttpMethod.Get && path.EndsWith("/git/commits/base-commit", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, "{\"tree\":{\"sha\":\"base-tree\"}}");
            if (request.Method == HttpMethod.Get && path.EndsWith("/contents/AppID/730/save/save.dat", StringComparison.Ordinal)
                && request.RequestUri.Query.Contains("head-", StringComparison.Ordinal))
            {
                var owner = segments[1];
                var bytes = Encoding.UTF8.GetBytes("save-" + owner);
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    type = "file", encoding = "base64", sha = "synthetic-save",
                    content = Convert.ToBase64String(bytes)
                }));
            }
            if (request.Method == HttpMethod.Get && path.Contains("/contents/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Put && path.Contains("/contents/", StringComparison.Ordinal))
            {
                var owner = segments[1];
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                writes.Add((owner, path, body.RootElement.GetProperty("branch").GetString() ?? string.Empty));
                return Json(HttpStatusCode.Created, $"{{\"commit\":{{\"sha\":\"commit-{owner}\",\"html_url\":\"https://github.com/{owner}/achievement-viewer/commit/commit\"}}}}");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var client = new GitHubAchievementSyncClient(http);
        foreach (var (token, login) in new[] { ("gho_person_a", "PersonA"), ("gho_person_b", "PersonB") })
        {
            var userSettings = new AppSettings
            {
                GitHubLogin = login,
                GitHubOwner = login,
                GitHubRepository = "achievement-viewer",
                GitHubBranch = "legacy-custom-branch"
            };
            var target = new GitHubSyncTarget(userSettings.GitHubOwner, userSettings.GitHubRepository, userSettings.GitHubBranch);
            var preview = await client.BuildPreviewAsync(token, target,
            [
                new AchievementExportFile("AppID/730/achievements.json", "730", 1,
                    "{\"ACH_" + login + "\":{\"earned\":true,\"earned_time\":1700000000}}")
            ]);
            _ = await client.PushAsync(token, preview);
            _ = await client.PushBulkAsync(token, target,
                [new AchievementExportFile("AppID/730/GOG.platform", "730", 0, string.Empty)]);

            var saveBytes = Encoding.UTF8.GetBytes("save-" + login);
            var saveSha = Convert.ToHexString(SHA256.HashData(saveBytes));
            var savePath = "AppID/730/save/save.dat";
            var manifest = RestorationManifest.Create("730", "json", null, null,
            [new ManifestSaveEntry("%APPDATA%", "save.dat", "%APPDATA%\\Test Game\\save.dat", savePath, saveBytes.Length, saveSha)]);
            var savePlan = new SaveBackupPlan("730",
            [new SaveBackupItem("730", savePath, "synthetic-source", saveSha, saveBytes, saveBytes.Length)], manifest);
            _ = await client.PushSaveBackupAsync(token, target, [savePlan]);

            var restored = await client.ReadRestoreFileAsync(token, target, "head-" + login, savePath);
            check(Encoding.UTF8.GetString(restored ?? []) == "save-" + login,
                $"{login} reads its own save backup from its own Achievement Viewer repository");
        }

        check(writes.Any(write => write.Owner == "PersonA" && write.Branch == "user")
            && writes.Any(write => write.Owner == "PersonB" && write.Branch == "user")
            && writes.All(write => write.Owner is "PersonA" or "PersonB" && write.Branch == "user"),
            "achievement sync, bulk sync, and save backup writes stay under each account's user branch");

        var beforeWrongOwner = repositoryRequests.Count;
        var rejectedWrongOwner = false;
        try
        {
            await client.PushSaveBackupAsync("gho_person_a",
                new GitHubSyncTarget("PersonB", "achievement-viewer", "user"), Array.Empty<SaveBackupPlan>());
        }
        catch (GitHubApiException exception)
        {
            rejectedWrongOwner = exception.Message.Contains("must match the authenticated GitHub account", StringComparison.OrdinalIgnoreCase);
        }
        check(rejectedWrongOwner && repositoryRequests.Count == beforeWrongOwner,
            "account A cannot write or even resolve account B's repository using A's token");

        var readOwners = new List<string>();
        using var restoreHttp = new HttpClient(new TestHttpHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 3 && segments[0] == "repos") readOwners.Add(segments[1]);
            if (request.Method == HttpMethod.Get && path.EndsWith("/git/ref/heads/user", StringComparison.Ordinal))
                return Task.FromResult(Json(HttpStatusCode.OK, "{\"object\":{\"sha\":\"head\"}}"));
            if (request.Method == HttpMethod.Get && path.EndsWith("/git/commits/head", StringComparison.Ordinal))
                return Task.FromResult(Json(HttpStatusCode.OK, "{\"tree\":{\"sha\":\"tree\"}}"));
            if (request.Method == HttpMethod.Get && path.EndsWith("/git/trees/tree", StringComparison.Ordinal))
                return Task.FromResult(Json(HttpStatusCode.OK, "{\"tree\":[],\"truncated\":false}"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }));
        var restoreClient = new GitHubAchievementSyncClient(restoreHttp);
        foreach (var (token, login) in new[] { ("gho_person_a", "PersonA"), ("gho_person_b", "PersonB") })
        {
            var legacySettings = new AppSettings
            {
                GitHubLogin = login,
                GitHubOwner = login,
                GitHubRepository = "achievement-viewer",
                GitHubBranch = "old-restore-branch"
            };
            _ = await restoreClient.PullSaveBackupAsync(token,
                new GitHubSyncTarget(legacySettings.GitHubOwner, legacySettings.GitHubRepository, legacySettings.GitHubBranch),
                Array.Empty<string>());
        }
        check(readOwners.Contains("PersonA") && readOwners.Contains("PersonB")
            && readOwners.All(owner => owner is "PersonA" or "PersonB"),
            "fresh-PC restore enumeration reads each signed-in user's own repository");
    }

    private static async Task<HttpResponseMessage> HandleSetupRequestAsync(RepositoryState state, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get && path == "/repos/PersonA/achievement-viewer")
        {
            state.RepositoryPolls++;
            var visible = state.RepositoryAvailable || (state.ForkAccepted && state.RepositoryPolls > state.VisibleAfterPolls);
            if (!visible) return new HttpResponseMessage(HttpStatusCode.NotFound);
            return Json(HttpStatusCode.OK, """{"full_name":"PersonA/achievement-viewer","default_branch":"main","private":false,"fork":true,"parent":{"full_name":"Roschach96/achievement-viewer"},"permissions":{"push":true}}""");
        }
        if (request.Method == HttpMethod.Patch && path == "/repos/PersonA/achievement-viewer")
            state.DefaultBranchMutationRequests++;
        if (request.Method == HttpMethod.Post && path == "/repos/Roschach96/achievement-viewer/forks")
        {
            state.ForkRequests++;
            if (state.FailFork) return Json(HttpStatusCode.Forbidden, "{\"message\":\"Resource not accessible by integration\"}");
            state.ForkAccepted = true;
            state.RepositoryPolls = 0;
            return Json(HttpStatusCode.Accepted, "{}");
        }
        if (request.Method == HttpMethod.Get && path.StartsWith("/repos/PersonA/achievement-viewer/contents/", StringComparison.Ordinal))
        {
            var file = path["/repos/PersonA/achievement-viewer/contents/".Length..];
            if (state.CompatibleViewer || file != "js/GameRenderer.js")
                return Json(HttpStatusCode.OK, "{\"type\":\"file\",\"name\":\"file\"}");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        if (request.Method == HttpMethod.Get && path == "/repos/PersonA/achievement-viewer/git/ref/heads/main")
            return Json(HttpStatusCode.OK, "{\"object\":{\"sha\":\"main-commit\"}}");
        if (request.Method == HttpMethod.Get && path == "/repos/PersonA/achievement-viewer/git/ref/heads/user")
            return state.UserBranchExists
                ? Json(HttpStatusCode.OK, "{\"object\":{\"sha\":\"existing-user-commit\"}}")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        if (request.Method == HttpMethod.Post && path == "/repos/PersonA/achievement-viewer/git/refs")
        {
            state.BranchCreateRequests++;
            if (state.FailBranchCreation) return Json(HttpStatusCode.Forbidden, "{\"message\":\"permission denied\"}");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            state.CreatedBranchSha = body.RootElement.GetProperty("sha").GetString();
            state.CreatedBranchReference = body.RootElement.GetProperty("ref").GetString();
            state.UserBranchExists = true;
            return Json(HttpStatusCode.Created, "{\"ref\":\"refs/heads/user\"}");
        }
        if (request.Method == HttpMethod.Get && path == "/repos/PersonA/achievement-viewer/pages")
        {
            if (!state.PagesAccessible) return new HttpResponseMessage(HttpStatusCode.Forbidden);
            return state.PagesEnabled
                ? Json(HttpStatusCode.OK, state.WrongPagesSource
                    ? "{\"html_url\":\"https://PersonA.github.io/achievement-viewer/\",\"cname\":\"viewer.example.com\",\"build_type\":\"legacy\",\"source\":{\"branch\":\"docs\",\"path\":\"/docs\"}}"
                    : "{\"html_url\":\"https://PersonA.github.io/achievement-viewer/\",\"source\":{\"branch\":\"main\",\"path\":\"/\"}}")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        if (request.Method == HttpMethod.Put && path == "/repos/PersonA/achievement-viewer/pages")
        {
            state.PageUpdateRequests++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var source = body.RootElement.GetProperty("source");
            state.CustomDomainPreserved = body.RootElement.GetProperty("cname").GetString() == "viewer.example.com"
                && source.GetProperty("branch").GetString() == "main" && source.GetProperty("path").GetString() == "/";
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (request.Method == HttpMethod.Post && path == "/repos/PersonA/achievement-viewer/pages")
        {
            state.PageCreateRequests++;
            if (!state.PagesAccessible) return Json(HttpStatusCode.Forbidden, "{\"message\":\"Pages requires additional permission\"}");
            state.PagesEnabled = true;
            return Json(HttpStatusCode.Created, "{\"html_url\":\"https://PersonA.github.io/achievement-viewer/\"}");
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string content) => new(status)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private sealed class RepositoryState
    {
        public bool RepositoryAvailable { get; init; }
        public bool ForkAccepted { get; set; }
        public int VisibleAfterPolls { get; init; }
        public int RepositoryPolls { get; set; }
        public bool UserBranchExists { get; set; }
        public bool PagesEnabled { get; set; }
        public bool WrongPagesSource { get; init; }
        public bool PagesAccessible { get; init; } = true;
        public bool CompatibleViewer { get; init; } = true;
        public bool FailFork { get; init; }
        public bool FailBranchCreation { get; init; }
        public int ForkRequests { get; set; }
        public int BranchCreateRequests { get; set; }
        public int DefaultBranchMutationRequests { get; set; }
        public int PageCreateRequests { get; set; }
        public int PageUpdateRequests { get; set; }
        public bool CustomDomainPreserved { get; set; }
        public string? CreatedBranchSha { get; set; }
        public string? CreatedBranchReference { get; set; }
    }
}
