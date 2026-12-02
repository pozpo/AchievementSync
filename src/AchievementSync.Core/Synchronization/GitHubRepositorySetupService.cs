using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AchievementSync.Core.Synchronization;

/// <summary>Creates or validates a user's public Achievement Viewer fork and its data branch.</summary>
public sealed class GitHubRepositorySetupService
{
    public const string UpstreamOwner = "Roschach96";
    public const string UpstreamRepository = "achievement-viewer";
    public const string DataBranch = "user";
    private static readonly Uri ApiBase = new("https://api.github.com/");
    private static readonly Uri ForkPage = new("https://github.com/Roschach96/achievement-viewer/fork");
    private static readonly string[] RequiredViewerFiles = ["index.html", "js/GameLoader.js", "js/GameRenderer.js", "js/utils.js"];
    private readonly HttpClient _httpClient;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly int _availabilityAttempts;

    public GitHubRepositorySetupService(
        HttpClient httpClient,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        int availabilityAttempts = 20)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _delay = delay ?? Task.Delay;
        _availabilityAttempts = Math.Clamp(availabilityAttempts, 1, 60);
    }

    public async Task<GitHubRepositorySetupResult> SetupAsync(
        string token,
        string expectedLogin,
        string repositoryName = UpstreamRepository,
        string dataBranch = DataBranch,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ValidateName(expectedLogin, nameof(expectedLogin));
        ValidateName(repositoryName, nameof(repositoryName));
        ValidateBranch(dataBranch);
        var identity = await GetAsync("user", token, cancellationToken).ConfigureAwait(false);
        var actualLogin = GitHubDeviceFlowClient.RequiredString(identity.RootElement, "login");
        if (!string.Equals(actualLogin, expectedLogin, StringComparison.OrdinalIgnoreCase))
            throw new GitHubApiException("The saved GitHub login no longer matches the authenticated account. Reconnect before setting up a repository.");

        var target = $"{actualLogin}/{repositoryName}";
        progress?.Report($"Checking {target}…");
        var repository = await TryGetRepositoryAsync(actualLogin, repositoryName, token, cancellationToken).ConfigureAwait(false);
        var forkWasRequested = false;
        if (repository is null)
        {
            progress?.Report("Requesting your personal Achievement Viewer fork…");
            using var forkResponse = await SendAsync(HttpMethod.Post,
                $"repos/{Escape(UpstreamOwner)}/{Escape(UpstreamRepository)}/forks", token,
                new { name = repositoryName, default_branch_only = false }, cancellationToken).ConfigureAwait(false);
            if (!forkResponse.IsSuccessStatusCode)
            {
                var forkFailure = await CreateApiExceptionAsync(forkResponse, "GitHub could not start the fork request", cancellationToken).ConfigureAwait(false);
                if (forkFailure is GitHubRateLimitException)
                    throw forkFailure;
                if (forkResponse.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
                {
                    // A same-name conflict must never silently be treated as a successful fork.
                    repository = await TryGetRepositoryAsync(actualLogin, repositoryName, token, cancellationToken).ConfigureAwait(false);
                    if (repository is null)
                        return BrowserForkRequired(actualLogin, repositoryName,
                            "GitHub did not allow automatic fork creation. Open the official fork page, create the fork in your account, then choose Set up or repair repository again.");
                }
                else
                {
                    throw forkFailure;
                }
            }
            else
            {
                forkWasRequested = true;
            }
        }

        if (forkWasRequested)
        {
            for (var attempt = 1; attempt <= _availabilityAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report($"Waiting for GitHub to finish preparing your fork ({attempt}/{_availabilityAttempts})…");
                repository = await TryGetRepositoryAsync(actualLogin, repositoryName, token, cancellationToken).ConfigureAwait(false);
                if (repository is not null && IsExpectedRepository(repository, target))
                {
                    if (repository.IsPrivate)
                        throw new GitHubApiException("The Achievement Viewer repository must be public for GitHub Pages and public progress data.");
                    if (!repository.CanPush)
                        throw new GitHubApiException("GitHub created the repository, but the authenticated account does not have write access to it.");
                    if (await HasCompatibleViewerFilesAsync(actualLogin, repositoryName, repository.DefaultBranch, token, cancellationToken).ConfigureAwait(false))
                        break;
                }
                if (attempt < _availabilityAttempts)
                    await _delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            if (repository is null || !await HasCompatibleViewerFilesAsync(actualLogin, repositoryName, repository.DefaultBranch, token, cancellationToken).ConfigureAwait(false))
                throw new GitHubApiException("GitHub accepted the fork request, but its files are not available yet. Setup did not report success; retry in a minute.");
        }

        repository ??= await TryGetRepositoryAsync(actualLogin, repositoryName, token, cancellationToken).ConfigureAwait(false)
            ?? throw new GitHubApiException($"GitHub could not find {target} after setup.");
        ValidateRepositoryOwnerAndAccess(repository, target);
        if (!await HasCompatibleViewerFilesAsync(actualLogin, repositoryName, repository.DefaultBranch, token, cancellationToken).ConfigureAwait(false))
            throw new GitHubApiException($"{target} already exists but is not a compatible Achievement Viewer repository. It was left unchanged.");

        var userBranchCreated = await EnsureDataBranchAsync(actualLogin, repositoryName, repository.DefaultBranch, DataBranch, token, progress, cancellationToken).ConfigureAwait(false);
        var selectedBranchCreated = string.Equals(dataBranch, DataBranch, StringComparison.Ordinal)
            ? false
            : await EnsureDataBranchAsync(actualLogin, repositoryName, repository.DefaultBranch, dataBranch, token, progress, cancellationToken).ConfigureAwait(false);
        var branchCreated = userBranchCreated || selectedBranchCreated;
        (bool Enabled, string? Url, string Message) pages;
        try
        {
            pages = await EnsurePagesAsync(actualLogin, repositoryName, token, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is GitHubApiException or HttpRequestException or TaskCanceledException)
        {
            pages = (false, null,
                $"GitHub Pages could not be checked: {exception.Message} The repository and data branch are ready; achievement sync and save backup remain available.");
        }
        var viewerUrl = pages.Enabled
            ? pages.Url ?? $"https://{actualLogin}.github.io/{repositoryName}/"
            : null;
        var summary = branchCreated
            ? $"{target} is ready. Created the required data branch from {repository.DefaultBranch}."
            : $"{target} is ready. Existing user data branch was preserved.";
        summary += pages.Enabled
            ? $" Viewer: {viewerUrl}"
            : $" {pages.Message}";

        return new GitHubRepositorySetupResult(
            true, false, null, actualLogin, repositoryName, repository.DefaultBranch, DataBranch,
            branchCreated, pages.Enabled, viewerUrl, pages.Message,
            string.Equals(dataBranch, DataBranch, StringComparison.Ordinal)
                ? summary : summary + $" Sync branch: {dataBranch}.");
    }

    private async Task<bool> EnsureDataBranchAsync(
        string owner,
        string repository,
        string defaultBranch,
        string branchName,
        string token,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var target = $"{owner}/{repository}";
        progress?.Report("Checking the user data branch…");
        if (await TryGetRefShaAsync(owner, repository, branchName, token, cancellationToken).ConfigureAwait(false) is not null)
            return false;

        var sourceSha = await TryGetRefShaAsync(owner, repository, defaultBranch, token, cancellationToken).ConfigureAwait(false);
        if (sourceSha is null)
            throw new GitHubApiException($"The repository's default branch '{defaultBranch}' has no readable commit, so the user branch could not be created.");

        progress?.Report($"Creating the {branchName} data branch from the viewer website branch…");
        using var response = await SendAsync(HttpMethod.Post, $"repos/{Escape(owner)}/{Escape(repository)}/git/refs", token,
            new { @ref = $"refs/heads/{branchName}", sha = sourceSha }, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return true;
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity
            && await TryGetRefShaAsync(owner, repository, branchName, token, cancellationToken).ConfigureAwait(false) is not null)
            return false; // Another setup instance created it. Never replace it.
        throw await CreateApiExceptionAsync(response, $"GitHub could not create the {branchName} branch in {target}", cancellationToken).ConfigureAwait(false);
    }

    private async Task<(bool Enabled, string? Url, string Message)> EnsurePagesAsync(
        string owner,
        string repository,
        string token,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var path = $"repos/{Escape(owner)}/{Escape(repository)}/pages";
        progress?.Report("Checking GitHub Pages…");
        using var current = await SendAsync(HttpMethod.Get, path, token, null, cancellationToken).ConfigureAwait(false);
        if (current.IsSuccessStatusCode)
        {
            using var json = await GitHubDeviceFlowClient.ReadJsonAsync(current, cancellationToken).ConfigureAwait(false);
            var root = json.RootElement;
            var url = GitHubDeviceFlowClient.OptionalString(root, "html_url");
            var source = root.TryGetProperty("source", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
            var branch = source.ValueKind == JsonValueKind.Object ? GitHubDeviceFlowClient.OptionalString(source, "branch") : null;
            var folder = source.ValueKind == JsonValueKind.Object ? GitHubDeviceFlowClient.OptionalString(source, "path") : null;
            if (string.Equals(branch, "main", StringComparison.OrdinalIgnoreCase) && folder is "/" or "")
                return (true, url, "GitHub Pages is enabled from main /.");

            var buildType = GitHubDeviceFlowClient.OptionalString(root, "build_type");
            if (string.Equals(buildType, "workflow", StringComparison.OrdinalIgnoreCase))
                return (false, null, "GitHub Pages uses a custom Actions workflow. Existing settings were preserved; choose main and / in Settings → Pages if you want the viewer's branch deployment.");

            progress?.Report("Updating GitHub Pages to deploy from main /…");
            var updateBody = new Dictionary<string, object?>
            {
                ["source"] = new { branch = "main", path = "/" }
            };
            if (!string.IsNullOrWhiteSpace(GitHubDeviceFlowClient.OptionalString(root, "cname")))
                updateBody["cname"] = GitHubDeviceFlowClient.OptionalString(root, "cname");
            if (string.Equals(buildType, "legacy", StringComparison.OrdinalIgnoreCase))
                updateBody["build_type"] = "legacy";
            using var update = await SendAsync(HttpMethod.Put, path, token, updateBody, cancellationToken).ConfigureAwait(false);
            if (update.IsSuccessStatusCode)
                return (true, url ?? $"https://{owner}.github.io/{repository}/", "GitHub Pages source was updated to main /.");
            var updateFailure = await CreateApiExceptionAsync(update, "GitHub Pages source could not be updated", cancellationToken).ConfigureAwait(false);
            if (update.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
                return (false, null, "The repository and data branch are ready, but GitHub did not grant permission to change the Pages source. Select main and / in Settings → Pages. Sync and backups remain available.");
            return (false, null, $"The repository and data branch are ready, but Pages configuration failed: {updateFailure.Message}");
        }

        if (current.StatusCode == HttpStatusCode.NotFound)
        {
            progress?.Report("Enabling the viewer website from main /…");
            using var create = await SendAsync(HttpMethod.Post, path, token,
                new { source = new { branch = "main", path = "/" } }, cancellationToken).ConfigureAwait(false);
            if (create.IsSuccessStatusCode)
            {
                using var json = await GitHubDeviceFlowClient.ReadJsonAsync(create, cancellationToken).ConfigureAwait(false);
                var url = GitHubDeviceFlowClient.OptionalString(json.RootElement, "html_url")
                    ?? $"https://{owner}.github.io/{repository}/";
                return (true, url, "GitHub Pages was enabled from main /.");
            }
            var failure = await CreateApiExceptionAsync(create, "GitHub Pages could not be enabled automatically", cancellationToken).ConfigureAwait(false);
            if (create.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
                return (false, null, "The repository and data branch are ready, but GitHub did not grant Pages setup permission. Enable Pages from main / in repository Settings → Pages. Sync and backups remain available.");
            return (false, null, $"The repository and data branch are ready, but Pages setup failed: {failure.Message}");
        }

        if (current.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            return (false, null, "The repository and data branch are ready, but GitHub Pages settings are not readable with this credential. Enable Pages from main / in repository Settings → Pages. Sync and backups remain available.");
        throw await CreateApiExceptionAsync(current, "GitHub Pages status could not be checked", cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> TryGetRefShaAsync(
        string owner,
        string repository,
        string branch,
        string token,
        CancellationToken cancellationToken)
    {
        var path = $"repos/{Escape(owner)}/{Escape(repository)}/git/ref/heads/{EscapePath(branch)}";
        using var response = await SendAsync(HttpMethod.Get, path, token, null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        using var json = await ReadApiJsonAsync(response, "GitHub could not read the data branch", cancellationToken).ConfigureAwait(false);
        return GitHubDeviceFlowClient.RequiredString(json.RootElement.GetProperty("object"), "sha");
    }

    private async Task<bool> HasCompatibleViewerFilesAsync(
        string owner,
        string repository,
        string branch,
        string token,
        CancellationToken cancellationToken)
    {
        foreach (var file in RequiredViewerFiles)
        {
            using var response = await SendAsync(HttpMethod.Get,
                $"repos/{Escape(owner)}/{Escape(repository)}/contents/{EscapePath(file)}?ref={Uri.EscapeDataString(branch)}",
                token, null, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return false;
            using var json = await ReadApiJsonAsync(response, $"GitHub could not check {file}", cancellationToken).ConfigureAwait(false);
            if (!string.Equals(GitHubDeviceFlowClient.OptionalString(json.RootElement, "type"), "file", StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private async Task<RepositoryInfo?> TryGetRepositoryAsync(
        string owner,
        string repository,
        string token,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get,
            $"repos/{Escape(owner)}/{Escape(repository)}", token, null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        using var json = await ReadApiJsonAsync(response, $"GitHub could not check {owner}/{repository}", cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        var canPush = root.TryGetProperty("permissions", out var permissions)
            && permissions.TryGetProperty("push", out var push) && push.ValueKind == JsonValueKind.True;
        var parentName = root.TryGetProperty("parent", out var parent) ? GitHubDeviceFlowClient.OptionalString(parent, "full_name") : null;
        return new RepositoryInfo(
            GitHubDeviceFlowClient.RequiredString(root, "full_name"),
            GitHubDeviceFlowClient.RequiredString(root, "default_branch"),
            canPush,
            root.TryGetProperty("private", out var isPrivate) && isPrivate.ValueKind == JsonValueKind.True,
            root.TryGetProperty("fork", out var fork) && fork.ValueKind == JsonValueKind.True,
            parentName);
    }

    private static void ValidateRepositoryOwnerAndAccess(RepositoryInfo repository, string target)
    {
        if (!string.Equals(repository.FullName, target, StringComparison.OrdinalIgnoreCase))
            throw new GitHubApiException("GitHub returned a repository owned by a different account. No data was changed.");
        if (repository.IsPrivate)
            throw new GitHubApiException("The Achievement Viewer repository must be public. The existing repository was left unchanged.");
        if (!repository.CanPush)
            throw new GitHubApiException("The authenticated account cannot write to its Achievement Viewer repository.");
    }

    private static bool IsExpectedRepository(RepositoryInfo repository, string target) =>
        string.Equals(repository.FullName, target, StringComparison.OrdinalIgnoreCase);

    private async Task<JsonDocument> GetAsync(string path, string token, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, path, token, null, cancellationToken).ConfigureAwait(false);
        return await ReadApiJsonAsync(response, $"GitHub could not read {path}", cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ReadApiJsonAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
            throw await CreateApiExceptionAsync(response, operation, cancellationToken).ConfigureAwait(false);
        return await GitHubDeviceFlowClient.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        string token,
        object? body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(ApiBase, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd("AchievementSync/1.4.0");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<GitHubApiException> CreateApiExceptionAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var suffix = $" (HTTP {(int)response.StatusCode}).";
        string? message = null;
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var json = JsonDocument.Parse(body);
            message = GitHubDeviceFlowClient.OptionalString(json.RootElement, "message");
            if (!string.IsNullOrWhiteSpace(message)) suffix += $" {message}";
        }
        catch (Exception exception) when (exception is JsonException or IOException or TaskCanceledException) { }
        var remaining = response.Headers.TryGetValues("X-RateLimit-Remaining", out var values)
            ? values.FirstOrDefault()
            : null;
        var rateLimited = response.StatusCode == HttpStatusCode.TooManyRequests
            || string.Equals(remaining, "0", StringComparison.Ordinal)
            || (message?.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ?? false)
            || (message?.Contains("secondary rate", StringComparison.OrdinalIgnoreCase) ?? false)
            || (message?.Contains("abuse detection", StringComparison.OrdinalIgnoreCase) ?? false);
        if (rateLimited)
        {
            var retryAfter = response.Headers.RetryAfter?.Delta;
            if (retryAfter is null && response.Headers.RetryAfter?.Date is { } retryDate)
                retryAfter = retryDate - DateTimeOffset.UtcNow;
            return new GitHubRateLimitException("GitHub is rate limiting repository setup. Wait a minute, then retry.", retryAfter);
        }
        return new GitHubApiException(operation + suffix);
    }

    private static GitHubRepositorySetupResult BrowserForkRequired(string login, string repository, string status) =>
        new(false, true, ForkPage, login, repository, string.Empty, DataBranch, false, false, null, status, status);

    private static void ValidateName(string name, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')))
            throw new ArgumentException("Use a GitHub owner or repository name, not a URL.", parameterName);
    }

    private static void ValidateBranch(string branch)
    {
        if (string.IsNullOrWhiteSpace(branch) || branch.StartsWith('/') || branch.EndsWith('/')
            || branch.Contains("..", StringComparison.Ordinal) || branch.Contains("//", StringComparison.Ordinal)
            || branch.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or '/')))
            throw new ArgumentException("The GitHub data branch name is invalid.", nameof(branch));
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
    private sealed record RepositoryInfo(string FullName, string DefaultBranch, bool CanPush, bool IsPrivate, bool IsFork, string? ParentFullName);
}

public sealed record GitHubRepositorySetupResult(
    bool RepositoryReady,
    bool RequiresBrowserFork,
    Uri? ForkPage,
    string Owner,
    string Repository,
    string DefaultBranch,
    string DataBranch,
    bool DataBranchCreated,
    bool PagesEnabled,
    string? ViewerUrl,
    string PagesMessage,
    string Status);
