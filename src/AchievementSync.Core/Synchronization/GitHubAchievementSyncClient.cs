using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AchievementSync.Core.Metadata;
using AchievementSync.Core.Models;
using AchievementSync.Core.Platforms;

namespace AchievementSync.Core.Synchronization;

/// <summary>Previews and commits viewer achievement JSON plus supported empty marker files through the GitHub API.</summary>
public sealed class GitHubAchievementSyncClient
{
    private static readonly Uri ApiBase = new("https://api.github.com/");
    public const string GitHubWriteCredentialRequirement = "GitHub writes require OAuth with public_repo access or a fine-grained personal access token with Contents: read and write. Connect an account in Sync Activity.";
    private readonly HttpClient _httpClient;

    public GitHubAchievementSyncClient(HttpClient httpClient) => _httpClient = httpClient;

    public static bool IsFineGrainedPersonalAccessToken(string token) =>
        token?.StartsWith("github_pat_", StringComparison.Ordinal) == true;

    public static bool IsOAuthAccessToken(string token) =>
        token?.StartsWith("gho_", StringComparison.Ordinal) == true;

    private static bool UsesContentsApi(string token) =>
        IsOAuthAccessToken(token) || token.StartsWith("ghp_", StringComparison.Ordinal);

    public async Task<GitHubAccount> GetCurrentUserAsync(string token, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "user", token, null, cancellationToken);
        using var json = await GitHubDeviceFlowClient.ReadJsonAsync(response, cancellationToken);
        var scopes = response.Headers.TryGetValues("X-OAuth-Scopes", out var scopeHeader)
            ? scopeHeader.SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new GitHubAccount(
            GitHubDeviceFlowClient.RequiredString(json.RootElement, "login"),
            GitHubDeviceFlowClient.OptionalString(json.RootElement, "name"),
            GitHubDeviceFlowClient.OptionalString(json.RootElement, "avatar_url"),
            scopes);
    }

    /// <summary>Verifies the credential identity before a repository can be used as personal data.</summary>
    public async Task<GitHubAccount> VerifyTargetOwnerAsync(
        string token,
        GitHubSyncTarget target,
        CancellationToken cancellationToken = default)
    {
        ValidateTarget(target);
        var account = await GetCurrentUserAsync(token, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(target.Owner, account.Login, StringComparison.OrdinalIgnoreCase))
            throw new GitHubApiException("The repository owner must match the authenticated GitHub account. Select your own repository before continuing.");
        return account;
    }

    public async Task<GitHubRepository> GetRepositoryAsync(
        string token,
        string owner,
        string repository,
        CancellationToken cancellationToken = default)
    {
        ValidateRepositoryName(owner, nameof(owner));
        ValidateRepositoryName(repository, nameof(repository));
        using var response = await SendAsync(HttpMethod.Get, $"repos/{Escape(owner)}/{Escape(repository)}", token, null, cancellationToken);
        using var json = await GitHubDeviceFlowClient.ReadJsonAsync(response, cancellationToken);
        var root = json.RootElement;
        var canPush = root.TryGetProperty("permissions", out var permissions)
            && permissions.TryGetProperty("push", out var push)
            && push.ValueKind == JsonValueKind.True;
        return new GitHubRepository(
            GitHubDeviceFlowClient.RequiredString(root, "full_name"),
            GitHubDeviceFlowClient.RequiredString(root, "default_branch"),
            canPush,
            root.TryGetProperty("private", out var isPrivate) && isPrivate.ValueKind == JsonValueKind.True);
    }

    public async Task<GitHubSyncPreview> BuildPreviewAsync(
        string token,
        GitHubSyncTarget target,
        IEnumerable<AchievementExportFile> localFiles,
        CancellationToken cancellationToken = default)
    {
        ValidateTarget(target);
        await VerifyTargetOwnerAsync(token, target, cancellationToken).ConfigureAwait(false);
        var repository = await GetRepositoryAsync(token, target.Owner, target.Repository, cancellationToken);
        if (!string.Equals(repository.FullName, $"{target.Owner}/{target.Repository}", StringComparison.OrdinalIgnoreCase))
            throw new GitHubApiException("GitHub redirected the repository name. Verify the owner and repository again.");
        if (!repository.CanPush) throw new GitHubApiException("The connected GitHub account does not have push access to this repository.");
        if (repository.IsPrivate) throw new GitHubApiException("AchievementSync requests access to public repositories only. Choose a public fork.");

        using var referenceResponse = await SendAsync(HttpMethod.Get, RefPath(target), token, null, cancellationToken);
        using var reference = await GitHubDeviceFlowClient.ReadJsonAsync(referenceResponse, cancellationToken);
        var baseCommit = GitHubDeviceFlowClient.RequiredString(reference.RootElement.GetProperty("object"), "sha");
        using var commitResponse = await SendAsync(HttpMethod.Get, $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/commits/{Escape(baseCommit)}", token, null, cancellationToken);
        using var commit = await GitHubDeviceFlowClient.ReadJsonAsync(commitResponse, cancellationToken);
        var baseTree = GitHubDeviceFlowClient.RequiredString(commit.RootElement.GetProperty("tree"), "sha");

        var exportedFiles = localFiles.ToArray();
        if (exportedFiles.GroupBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new InvalidDataException("A sync preview contained duplicate files for the same path.");

        var changes = new List<GitHubSyncChange>();
        foreach (var file in exportedFiles.OrderBy(file => file.RelativePath, StringComparer.Ordinal))
        {
            ValidateExportFilePath(file.RelativePath, file.AppId);

            if (file.BinaryContent is { } binaryContent)
            {
                var remoteBytes = await ReadRemoteBinaryAsync(token, target, baseCommit, file.RelativePath, cancellationToken);
                if (remoteBytes is not null && remoteBytes.AsSpan().SequenceEqual(binaryContent)) continue;
                changes.Add(new GitHubSyncChange(file.RelativePath, file.AppId, null,
                    $"<binary artwork: {binaryContent.Length:N0} bytes>", 0, 0, binaryContent));
                continue;
            }

            if (file.RelativePath.EndsWith("achievements.json", StringComparison.Ordinal))
            {
                var remoteContent = PlatformGameIdentity.IsValidKey(file.AppId)
                    ? await ReadRemoteTextAsync(token, target, baseCommit, file.RelativePath, cancellationToken)
                    : await ReadAchievementFileAsync(token, target, baseCommit, file.AppId, cancellationToken);
                var merged = AchievementJsonMerge.Merge(file.Json, remoteContent);
                var isChanged = remoteContent is null || !AchievementJsonMerge.SemanticallyEqual(remoteContent, merged);
                if (!isChanged) continue;
                changes.Add(new GitHubSyncChange(
                    file.RelativePath,
                    file.AppId,
                    remoteContent,
                    merged,
                    CountAchievements(merged),
                    AchievementJsonMerge.CountNewUnlocks(remoteContent, merged)));
            }
            else
            {
                var remoteContent = await ReadRemoteTextAsync(token, target, baseCommit, file.RelativePath, cancellationToken);
                var isChanged = remoteContent is null || !string.Equals(remoteContent, file.Json, StringComparison.Ordinal);
                if (!isChanged) continue;
                changes.Add(new GitHubSyncChange(
                    file.RelativePath,
                    file.AppId,
                    remoteContent,
                    file.Json,
                    0,
                    0));
            }
        }

        return new GitHubSyncPreview(target, baseCommit, baseTree, changes);
    }

    public async Task<GitHubPushResult> PushAsync(
        string token,
        GitHubSyncPreview preview,
        CancellationToken cancellationToken = default)
    {
        ValidateTarget(preview.Target);
        await VerifyTargetOwnerAsync(token, preview.Target, cancellationToken).ConfigureAwait(false);
        if (preview.Changes.Count == 0) return new GitHubPushResult(false, null, 0, 0);
        if (UsesContentsApi(token))
            return await PushWithContentsApiAsync(token, preview, cancellationToken).ConfigureAwait(false);
        EnsureGitBlobWriteToken(token);

        using var referenceResponse = await SendAsync(HttpMethod.Get, RefPath(preview.Target), token, null, cancellationToken);
        using var reference = await GitHubDeviceFlowClient.ReadJsonAsync(referenceResponse, cancellationToken);
        var currentCommit = GitHubDeviceFlowClient.RequiredString(reference.RootElement.GetProperty("object"), "sha");
        if (!string.Equals(currentCommit, preview.BaseCommitSha, StringComparison.Ordinal))
            throw new GitHubConcurrentUpdateException("The repository changed after this preview. Build a new preview before pushing.");

        var treeEntries = new List<object>();
        foreach (var change in preview.Changes)
        {
            ValidateChange(change);
            var blobContent = new Dictionary<string, string>
            {
                ["content"] = change.ProposedBytes is { } bytes ? Convert.ToBase64String(bytes) : change.ProposedJson,
                ["encoding"] = change.ProposedBytes is null ? "utf-8" : "base64"
            };
            using var blobResponse = await SendAsync(HttpMethod.Post,
                $"repos/{Escape(preview.Target.Owner)}/{Escape(preview.Target.Repository)}/git/blobs",
                token,
                blobContent,
                cancellationToken);
            using var blob = await GitHubDeviceFlowClient.ReadJsonAsync(blobResponse, cancellationToken);
            treeEntries.Add(new
            {
                path = change.RelativePath,
                mode = "100644",
                type = "blob",
                sha = GitHubDeviceFlowClient.RequiredString(blob.RootElement, "sha")
            });
        }

        foreach (var appId in preview.Changes
                     .Where(change => string.Equals(change.RelativePath, $"AppID/{change.AppId}/achievements.json", StringComparison.Ordinal))
                     .Select(change => change.AppId)
                     .Distinct(StringComparer.Ordinal))
        {
            var manifestPath = $"AppID/{appId}/restoration-manifest.json";
            var existingManifestJson = await ReadRemoteTextAsync(token, preview.Target, preview.BaseCommitSha,
                manifestPath, cancellationToken).ConfigureAwait(false);
            var manifestJson = BuildAchievementRestorationManifest(appId, existingManifestJson).ToJson();
            if (string.Equals(existingManifestJson, manifestJson, StringComparison.Ordinal)) continue;
            using var manifestBlobResponse = await SendAsync(HttpMethod.Post,
                $"repos/{Escape(preview.Target.Owner)}/{Escape(preview.Target.Repository)}/git/blobs",
                token,
                new { content = manifestJson, encoding = "utf-8" },
                cancellationToken);
            using var manifestBlob = await GitHubDeviceFlowClient.ReadJsonAsync(manifestBlobResponse, cancellationToken);
            treeEntries.Add(new
            {
                path = manifestPath,
                mode = "100644",
                type = "blob",
                sha = GitHubDeviceFlowClient.RequiredString(manifestBlob.RootElement, "sha")
            });
        }

        using var treeResponse = await SendAsync(HttpMethod.Post,
            $"repos/{Escape(preview.Target.Owner)}/{Escape(preview.Target.Repository)}/git/trees",
            token,
            new { base_tree = preview.BaseTreeSha, tree = treeEntries },
            cancellationToken);
        using var tree = await GitHubDeviceFlowClient.ReadJsonAsync(treeResponse, cancellationToken);
        var treeSha = GitHubDeviceFlowClient.RequiredString(tree.RootElement, "sha");

        using var commitResponse = await SendAsync(HttpMethod.Post,
            $"repos/{Escape(preview.Target.Owner)}/{Escape(preview.Target.Repository)}/git/commits",
            token,
            new { message = "AchievementSync: sync achievement data", tree = treeSha, parents = new[] { preview.BaseCommitSha } },
            cancellationToken);
        using var newCommit = await GitHubDeviceFlowClient.ReadJsonAsync(commitResponse, cancellationToken);
        var newCommitSha = GitHubDeviceFlowClient.RequiredString(newCommit.RootElement, "sha");

        using var updateResponse = await SendAsync(new HttpMethod("PATCH"), UpdateRefPath(preview.Target), token,
            new { sha = newCommitSha, force = false }, cancellationToken);
        using var updatedReference = await GitHubDeviceFlowClient.ReadJsonAsync(updateResponse, cancellationToken);

        return new GitHubPushResult(
            true,
            $"https://github.com/{preview.Target.Owner}/{preview.Target.Repository}/commit/{newCommitSha}",
            preview.Changes.Count,
            preview.Changes.Sum(change => change.NewUnlockCount));
    }

    private async Task<GitHubPushResult> PushWithContentsApiAsync(
        string token,
        GitHubSyncPreview preview,
        CancellationToken cancellationToken)
    {
        var target = preview.Target;
        var repository = await GetRepositoryAsync(token, target.Owner, target.Repository, cancellationToken).ConfigureAwait(false);
        ValidateWritablePublicRepository(repository, target);
        var currentHead = await GetBranchHeadAsync(token, target, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(currentHead, preview.BaseCommitSha, StringComparison.Ordinal))
            throw new GitHubConcurrentUpdateException("The repository changed after this preview. Build a new preview before syncing.");

        var pushedChanges = 0;
        var newUnlocks = 0;
        string? commitUrl = null;
        var achievementAppIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in preview.Changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateChange(change);
            var remote = await ReadContentsFileAsync(token, target, change.RelativePath, cancellationToken).ConfigureAwait(false);
            if (string.Equals(change.RelativePath, $"AppID/{change.AppId}/achievements.json", StringComparison.Ordinal))
            {
                achievementAppIds.Add(change.AppId);
                if (remote is { Content: null })
                    throw new GitHubApiException("The remote achievement file is too large to merge safely through GitHub OAuth. Use a fine-grained token or reduce the file size.");

                var remoteJson = remote is null ? null : Encoding.UTF8.GetString(remote.Content!);
                var merged = remoteJson is null ? change.ProposedJson : AchievementJsonMerge.Merge(change.ProposedJson, remoteJson);
                if (remoteJson is not null && AchievementJsonMerge.SemanticallyEqual(remoteJson, merged)) continue;
                newUnlocks += AchievementJsonMerge.CountNewUnlocks(remoteJson, merged);
                var result = await PutContentsApiFileAsync(token, target, change.RelativePath,
                    Encoding.UTF8.GetBytes(merged), "AchievementSync: sync achievement data", remote, cancellationToken).ConfigureAwait(false);
                commitUrl = result.CommitUrl;
                pushedChanges++;
            }
            else
            {
                var content = change.ProposedBytes ?? Encoding.UTF8.GetBytes(change.ProposedJson);
                if (remote?.Content is { } remoteBytes && remoteBytes.AsSpan().SequenceEqual(content)) continue;
                var result = await PutContentsApiFileAsync(token, target, change.RelativePath,
                    content, "AchievementSync: sync achievement data", remote, cancellationToken).ConfigureAwait(false);
                commitUrl = result.CommitUrl;
                pushedChanges++;
            }
        }

        foreach (var appId in achievementAppIds.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifestPath = $"AppID/{appId}/restoration-manifest.json";
            var remote = await ReadContentsFileAsync(token, target, manifestPath, cancellationToken).ConfigureAwait(false);
            if (remote is { Content: null })
                throw new GitHubApiException("The remote restoration manifest is too large to merge safely through GitHub OAuth.");
            var existingJson = remote is null ? null : Encoding.UTF8.GetString(remote.Content!);
            var manifestJson = BuildAchievementRestorationManifest(appId, existingJson).ToJson();
            if (string.Equals(existingJson, manifestJson, StringComparison.Ordinal)) continue;
            var result = await PutContentsApiFileAsync(token, target, manifestPath,
                Encoding.UTF8.GetBytes(manifestJson), "AchievementSync: update restoration manifest", remote, cancellationToken).ConfigureAwait(false);
            commitUrl = result.CommitUrl;
        }

        return new GitHubPushResult(pushedChanges > 0 || commitUrl is not null, commitUrl,
            pushedChanges, newUnlocks);
    }

    private async Task<string> GetBranchHeadAsync(
        string token,
        GitHubSyncTarget target,
        CancellationToken cancellationToken)
    {
        using var referenceResponse = await SendAsync(HttpMethod.Get, RefPath(target), token, null, cancellationToken).ConfigureAwait(false);
        using var reference = await GitHubDeviceFlowClient.ReadJsonAsync(referenceResponse, cancellationToken).ConfigureAwait(false);
        return GitHubDeviceFlowClient.RequiredString(reference.RootElement.GetProperty("object"), "sha");
    }

    private static void ValidateWritablePublicRepository(GitHubRepository repository, GitHubSyncTarget target)
    {
        if (!string.Equals(repository.FullName, $"{target.Owner}/{target.Repository}", StringComparison.OrdinalIgnoreCase))
            throw new GitHubApiException("GitHub redirected the repository name. Verify the owner and repository again.");
        if (!repository.CanPush) throw new GitHubApiException("The connected GitHub account does not have push access to this repository.");
        if (repository.IsPrivate) throw new GitHubApiException("AchievementSync writes only to public repositories. Choose a public fork.");
    }

    private async Task<RemoteContentsFile?> ReadContentsFileAsync(
        string token,
        GitHubSyncTarget target,
        string repositoryPath,
        CancellationToken cancellationToken)
    {
        ValidateContentsApiPath(repositoryPath);
        var path = $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/contents/{EscapePath(repositoryPath)}?ref={Uri.EscapeDataString(target.Branch)}";
        using var response = await SendAsync(HttpMethod.Get, path, token, null, cancellationToken, allowNotFound: true).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        using var json = await GitHubDeviceFlowClient.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        if (GitHubDeviceFlowClient.OptionalString(root, "type") != "file")
            throw new GitHubApiException("The requested repository path is not a regular file.");

        var sha = GitHubDeviceFlowClient.RequiredString(root, "sha");
        var encoding = GitHubDeviceFlowClient.OptionalString(root, "encoding");
        if (encoding == "none") return new RemoteContentsFile(sha, null);
        if (encoding != "base64") throw new GitHubApiException("GitHub returned an unsupported file encoding.");
        var encoded = GitHubDeviceFlowClient.RequiredString(root, "content").Replace("\n", "").Replace("\r", "");
        try { return new RemoteContentsFile(sha, Convert.FromBase64String(encoded)); }
        catch (FormatException exception) { throw new GitHubApiException("GitHub returned invalid Base64 file content.", exception); }
    }

    private async Task<GitHubContentsWriteResult> PutContentsApiFileAsync(
        string token,
        GitHubSyncTarget target,
        string repositoryPath,
        byte[] content,
        string message,
        RemoteContentsFile? remote,
        CancellationToken cancellationToken)
    {
        ValidateContentsApiPath(repositoryPath);
        if (content.LongLength > 100L * 1024 * 1024)
            throw new GitHubApiException("GitHub's repository contents API does not support files larger than 100 MB.");

        var body = new Dictionary<string, object?>
        {
            ["message"] = message,
            ["content"] = Convert.ToBase64String(content),
            ["branch"] = target.Branch
        };
        if (remote is not null) body["sha"] = remote.Sha;
        var path = $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/contents/{EscapePath(repositoryPath)}";

        // Every Contents API write is its own commit on the branch. Many quick writes (a bulk sync or a backup of
        // hundreds of files) can collide with each other, with a push-triggered workflow, or with GitHub's burst
        // rate limit. Retry those cases a few times instead of reporting the file as failed straight away.
        const int maxAttempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await SendAsync(HttpMethod.Put, path, token, body, cancellationToken).ConfigureAwait(false);
                using var json = await GitHubDeviceFlowClient.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
                var commit = json.RootElement.GetProperty("commit");
                var commitSha = GitHubDeviceFlowClient.RequiredString(commit, "sha");
                var commitUrl = GitHubDeviceFlowClient.OptionalString(commit, "html_url")
                    ?? $"https://github.com/{target.Owner}/{target.Repository}/commit/{commitSha}";
                return new GitHubContentsWriteResult(commitSha, commitUrl);
            }
            catch (GitHubRateLimitException exception) when (attempt < maxAttempts)
            {
                var wait = exception.RetryAfter ?? TimeSpan.FromSeconds(15 * attempt);
                if (wait < TimeSpan.FromSeconds(2)) wait = TimeSpan.FromSeconds(2);
                if (wait > TimeSpan.FromSeconds(90)) wait = TimeSpan.FromSeconds(90);
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
            catch (GitHubConcurrentUpdateException) when (attempt < maxAttempts)
            {
                // HTTP 409/422: either the branch tip moved because of some other commit, or this very file changed.
                // Retrying is only safe in the first case; if the file itself changed, the caller must re-merge.
                var current = await ReadContentsFileAsync(token, target, repositoryPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(current?.Sha, remote?.Sha, StringComparison.Ordinal)) throw;
                await Task.Delay(TimeSpan.FromMilliseconds(750 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Escape));

    private static void ValidateContentsApiPath(string repositoryPath)
    {
        if (!IsSafeRepositoryRelativePath(repositoryPath))
            throw new InvalidDataException("The GitHub Contents API path is invalid.");

        var segments = repositoryPath.Split('/');
        var nativePlatformMetadataPath = IsNativePlatformGamePath(segments)
            && (segments.Length == 5 && segments[4] is "game-info.json" or "achievement-definitions.json" or "achievements.json" or "platform-restoration.json" or "restoration-manifest.json"
                || segments.Length >= 6 && segments[4] == "artwork" && segments.Skip(5).All(IsSafeRepositoryFileSegment));
        var nativePlatformSavePath = IsNativePlatformGamePath(segments)
            && segments.Length >= 6 && segments[4] == "save"
            && segments.Skip(5).All(IsSafeRepositoryFileSegment);
        var validAppIdPath = segments.Length >= 3
            && segments[0] == "AppID"
            && AppIdValidator.IsValid(segments[1]);
        var validUnmappedPlatformSavePath = segments.Length >= 7
            && segments[0] == "AppID"
            && segments[1] == "_platforms"
            && segments[5] == "save"
            && segments.Skip(2).Take(3).All(IsSafeRepositorySegment);
        var validUnmappedPlatformManifestPath = segments.Length == 6
            && segments[0] == "AppID"
            && segments[1] == "_platforms"
            && segments[5] == "restoration-manifest.json"
            && segments.Skip(2).Take(3).All(IsSafeRepositorySegment);
        var validPlatformSavePath = segments.Length >= 6
            && segments[0] == "PlatformSave"
            && segments[4] == "save"
            && segments.Skip(1).Take(3).All(IsSafeRepositorySegment);
        var validPlatformManifestPath = segments.Length == 5
            && segments[0] == "PlatformSave"
            && segments[4] == "restoration-manifest.json"
            && segments.Skip(1).Take(3).All(IsSafeRepositorySegment);
        if (!nativePlatformMetadataPath && !nativePlatformSavePath
            && !validAppIdPath && !validUnmappedPlatformSavePath && !validUnmappedPlatformManifestPath
            && !validPlatformSavePath && !validPlatformManifestPath)
            throw new InvalidDataException("The GitHub Contents API path must remain inside an AppID or platform-save folder.");
    }

    private sealed record RemoteContentsFile(string Sha, byte[]? Content);
    private sealed record GitHubContentsWriteResult(string CommitSha, string CommitUrl);

    /// <summary>
    /// Pushes viewer-compatible achievement JSON and empty marker files. Fine-grained PATs use a single
    /// non-forced Git database commit; OAuth writes files serially through the Contents API. Achievement
    /// JSON is merged with remote data and per-file failures are reported without aborting the full sync.
    /// </summary>
    public async Task<BulkSyncResult> PushBulkAsync(
        string token,
        GitHubSyncTarget target,
        IEnumerable<AchievementExportFile> achievementFiles,
        CancellationToken cancellationToken = default)
    {
        ValidateTarget(target);
        await VerifyTargetOwnerAsync(token, target, cancellationToken).ConfigureAwait(false);
        if (UsesContentsApi(token))
            return await PushBulkWithContentsApiAsync(token, target, achievementFiles, cancellationToken).ConfigureAwait(false);
        EnsureGitBlobWriteToken(token);
        var files = achievementFiles.ToArray();
        var repository = await GetRepositoryAsync(token, target.Owner, target.Repository, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(repository.FullName, $"{target.Owner}/{target.Repository}", StringComparison.OrdinalIgnoreCase))
            throw new GitHubApiException("GitHub redirected the repository name. Verify the owner and repository again.");
        if (!repository.CanPush) throw new GitHubApiException("The connected GitHub account does not have push access to this repository.");
        if (repository.IsPrivate) throw new GitHubApiException("AchievementSync requests access to public repositories only. Choose a public fork.");

        using var referenceResponse = await SendAsync(HttpMethod.Get, RefPath(target), token, null, cancellationToken).ConfigureAwait(false);
        using var reference = await GitHubDeviceFlowClient.ReadJsonAsync(referenceResponse, cancellationToken).ConfigureAwait(false);
        var baseCommit = GitHubDeviceFlowClient.RequiredString(reference.RootElement.GetProperty("object"), "sha");
        using var commitResponse = await SendAsync(HttpMethod.Get, $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/commits/{Escape(baseCommit)}", token, null, cancellationToken).ConfigureAwait(false);
        using var commit = await GitHubDeviceFlowClient.ReadJsonAsync(commitResponse, cancellationToken).ConfigureAwait(false);
        var baseTree = GitHubDeviceFlowClient.RequiredString(commit.RootElement.GetProperty("tree"), "sha");

        var entries = new List<BulkSyncEntry>();
        var treeEntries = new List<object>();
        var achievementFilesPushed = 0;
        var achievementFilesUnchanged = 0;
        var achievementFilesFailed = 0;

        foreach (var file in files.OrderBy(file => file.AppId, StringComparer.Ordinal))
        {
            try
            {
                ValidateExportFilePath(file.RelativePath, file.AppId);

                if (file.BinaryContent is { } binaryContent)
                {
                    var remoteBytes = await ReadRemoteBinaryAsync(token, target, baseCommit, file.RelativePath, cancellationToken).ConfigureAwait(false);
                    if (remoteBytes is not null && remoteBytes.AsSpan().SequenceEqual(binaryContent))
                    {
                        achievementFilesUnchanged++;
                        entries.Add(new BulkSyncEntry(file.AppId, "unchanged", $"{Path.GetFileName(file.RelativePath)} is up to date"));
                        continue;
                    }
                    var sha = await CreateBlobAsync(token, target, Convert.ToBase64String(binaryContent), "base64", cancellationToken).ConfigureAwait(false);
                    treeEntries.Add(new { path = file.RelativePath, mode = "100644", type = "blob", sha });
                    achievementFilesPushed++;
                    entries.Add(new BulkSyncEntry(file.AppId, "pushed", $"{Path.GetFileName(file.RelativePath)} committed"));
                    continue;
                }

                if (file.RelativePath.EndsWith("achievements.json", StringComparison.Ordinal))
                {
                    var remoteContent = PlatformGameIdentity.IsValidKey(file.AppId)
                        ? await ReadRemoteTextAsync(token, target, baseCommit, file.RelativePath, cancellationToken).ConfigureAwait(false)
                        : await ReadAchievementFileAsync(token, target, baseCommit, file.AppId, cancellationToken).ConfigureAwait(false);
                    var merged = AchievementJsonMerge.Merge(file.Json, remoteContent);
                    var isChanged = remoteContent is null || !AchievementJsonMerge.SemanticallyEqual(remoteContent, merged);
                    if (!isChanged)
                    {
                        achievementFilesUnchanged++;
                        entries.Add(new BulkSyncEntry(file.AppId, "unchanged", "achievements.json is up to date"));
                        continue;
                    }

                    var sha = await CreateBlobAsync(token, target, merged, encoding: "utf-8", cancellationToken).ConfigureAwait(false);
                    treeEntries.Add(new { path = file.RelativePath, mode = "100644", type = "blob", sha });
                    achievementFilesPushed++;
                    entries.Add(new BulkSyncEntry(file.AppId, "pushed", $"achievements.json committed ({AchievementJsonMerge.CountNewUnlocks(remoteContent, merged):N0} new unlock(s) merged with remote)"));
                }
                else
                {
                    var remoteContent = await ReadRemoteTextAsync(token, target, baseCommit, file.RelativePath, cancellationToken).ConfigureAwait(false);
                    var isChanged = remoteContent is null || !string.Equals(remoteContent, file.Json, StringComparison.Ordinal);
                    if (!isChanged)
                    {
                        achievementFilesUnchanged++;
                        entries.Add(new BulkSyncEntry(file.AppId, "unchanged", $"{Path.GetFileName(file.RelativePath)} is up to date"));
                        continue;
                    }

                    var sha = await CreateBlobAsync(token, target, file.Json, encoding: "utf-8", cancellationToken).ConfigureAwait(false);
                    treeEntries.Add(new { path = file.RelativePath, mode = "100644", type = "blob", sha });
                    achievementFilesPushed++;
                    entries.Add(new BulkSyncEntry(file.AppId, "pushed", $"{Path.GetFileName(file.RelativePath)} committed"));
                }
            }
            catch (Exception exception) when (exception is GitHubApiException or InvalidDataException or IOException or ArgumentException)
            {
                achievementFilesFailed++;
                entries.Add(new BulkSyncEntry(file.AppId, "failed", $"{Path.GetFileName(file.RelativePath)}: {exception.Message}"));
            }
        }

        var achievementAppIds = files
            .Where(file => AppIdValidator.IsValid(file.AppId)
                && string.Equals(file.RelativePath, $"AppID/{file.AppId}/achievements.json", StringComparison.Ordinal))
            .Select(file => file.AppId)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        foreach (var appId in achievementAppIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifestPath = $"AppID/{appId}/restoration-manifest.json";
            try
            {
                var existingManifestJson = await ReadRemoteTextAsync(token, target, baseCommit, manifestPath,
                    cancellationToken).ConfigureAwait(false);
                var manifestJson = BuildAchievementRestorationManifest(appId, existingManifestJson).ToJson();
                if (string.Equals(existingManifestJson, manifestJson, StringComparison.Ordinal))
                {
                    entries.Add(new BulkSyncEntry(appId, "unchanged", "restoration-manifest.json is up to date"));
                    continue;
                }

                var manifestSha = await CreateBlobAsync(token, target, manifestJson, encoding: "utf-8", cancellationToken)
                    .ConfigureAwait(false);
                treeEntries.Add(new { path = manifestPath, mode = "100644", type = "blob", sha = manifestSha });
                entries.Add(new BulkSyncEntry(appId, "pushed", "restoration-manifest.json committed"));
            }
            catch (Exception exception) when (exception is GitHubApiException or IOException or ArgumentException)
            {
                achievementFilesFailed++;
                entries.Add(new BulkSyncEntry(appId, "failed", $"restoration-manifest.json: {exception.Message}"));
            }
        }

        if (treeEntries.Count == 0)
        {
            return new BulkSyncResult(false, null, achievementFilesPushed, achievementFilesUnchanged,
                achievementFilesFailed, entries);
        }

        using var treeResponse = await SendAsync(HttpMethod.Post,
            $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/trees",
            token,
            new { base_tree = baseTree, tree = treeEntries },
            cancellationToken).ConfigureAwait(false);
        using var tree = await GitHubDeviceFlowClient.ReadJsonAsync(treeResponse, cancellationToken).ConfigureAwait(false);
        var treeSha = GitHubDeviceFlowClient.RequiredString(tree.RootElement, "sha");

        using var bulkCommitResponse = await SendAsync(HttpMethod.Post,
            $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/commits",
            token,
            new { message = "AchievementSync: sync achievement data", tree = treeSha, parents = new[] { baseCommit } },
            cancellationToken).ConfigureAwait(false);
        using var bulkNewCommit = await GitHubDeviceFlowClient.ReadJsonAsync(bulkCommitResponse, cancellationToken).ConfigureAwait(false);
        var newCommitSha = GitHubDeviceFlowClient.RequiredString(bulkNewCommit.RootElement, "sha");

        using var updateResponse = await SendAsync(new HttpMethod("PATCH"), UpdateRefPath(target), token,
            new { sha = newCommitSha, force = false }, cancellationToken).ConfigureAwait(false);
        _ = await GitHubDeviceFlowClient.ReadJsonAsync(updateResponse, cancellationToken).ConfigureAwait(false);

        return new BulkSyncResult(true,
            $"https://github.com/{target.Owner}/{target.Repository}/commit/{newCommitSha}",
            achievementFilesPushed, achievementFilesUnchanged, achievementFilesFailed, entries);
    }

    private async Task<BulkSyncResult> PushBulkWithContentsApiAsync(
        string token,
        GitHubSyncTarget target,
        IEnumerable<AchievementExportFile> achievementFiles,
        CancellationToken cancellationToken)
    {
        var files = achievementFiles.ToArray();
        var repository = await GetRepositoryAsync(token, target.Owner, target.Repository, cancellationToken).ConfigureAwait(false);
        ValidateWritablePublicRepository(repository, target);

        var entries = new List<BulkSyncEntry>();
        var pushed = 0;
        var unchanged = 0;
        var failed = 0;
        string? commitUrl = null;
        foreach (var file in files.OrderBy(file => file.AppId, StringComparer.Ordinal).ThenBy(file => file.RelativePath, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                ValidateExportFilePath(file.RelativePath, file.AppId);
                var remote = await ReadContentsFileAsync(token, target, file.RelativePath, cancellationToken).ConfigureAwait(false);
                if (file.BinaryContent is { } binaryContent)
                {
                    if (remote is { Content: null })
                        throw new GitHubApiException("The remote artwork is too large to compare safely through OAuth.");
                    if (remote?.Content is { } remoteBytes && remoteBytes.AsSpan().SequenceEqual(binaryContent))
                    {
                        unchanged++;
                        entries.Add(new BulkSyncEntry(file.AppId, "unchanged", $"{Path.GetFileName(file.RelativePath)} is up to date"));
                        continue;
                    }
                    var result = await PutContentsApiFileAsync(token, target, file.RelativePath,
                        binaryContent, "AchievementSync: sync platform artwork", remote, cancellationToken).ConfigureAwait(false);
                    commitUrl = result.CommitUrl;
                    pushed++;
                    entries.Add(new BulkSyncEntry(file.AppId, "pushed", $"{Path.GetFileName(file.RelativePath)} committed"));
                    continue;
                }
                if (file.RelativePath.EndsWith("achievements.json", StringComparison.Ordinal))
                {
                    if (remote is { Content: null })
                        throw new GitHubApiException("The remote achievement file is too large to merge safely through OAuth.");
                    var remoteJson = remote is null ? null : Encoding.UTF8.GetString(remote.Content!);
                    var merged = remoteJson is null ? file.Json : AchievementJsonMerge.Merge(file.Json, remoteJson);
                    if (remoteJson is not null && AchievementJsonMerge.SemanticallyEqual(remoteJson, merged))
                    {
                        unchanged++;
                        entries.Add(new BulkSyncEntry(file.AppId, "unchanged", "achievements.json is up to date"));
                        continue;
                    }

                    var result = await PutContentsApiFileAsync(token, target, file.RelativePath,
                        Encoding.UTF8.GetBytes(merged), "AchievementSync: sync achievement data", remote, cancellationToken).ConfigureAwait(false);
                    commitUrl = result.CommitUrl;
                    pushed++;
                    entries.Add(new BulkSyncEntry(file.AppId, "pushed",
                        $"achievements.json committed ({AchievementJsonMerge.CountNewUnlocks(remoteJson, merged):N0} new unlock(s) merged with remote)"));
                }
                else
                {
                    var content = Encoding.UTF8.GetBytes(file.Json);
                    if (remote?.Content is { } remoteBytes && remoteBytes.AsSpan().SequenceEqual(content))
                    {
                        unchanged++;
                        entries.Add(new BulkSyncEntry(file.AppId, "unchanged", $"{Path.GetFileName(file.RelativePath)} is up to date"));
                        continue;
                    }

                    var result = await PutContentsApiFileAsync(token, target, file.RelativePath,
                        content, "AchievementSync: sync achievement data", remote, cancellationToken).ConfigureAwait(false);
                    commitUrl = result.CommitUrl;
                    pushed++;
                    entries.Add(new BulkSyncEntry(file.AppId, "pushed", $"{Path.GetFileName(file.RelativePath)} committed"));
                }
            }
            catch (Exception exception) when (exception is GitHubApiException or InvalidDataException or IOException or ArgumentException)
            {
                failed++;
                entries.Add(new BulkSyncEntry(file.AppId, "failed", $"{Path.GetFileName(file.RelativePath)}: {exception.Message}"));
            }
        }

        var appIds = files
            .Where(file => AppIdValidator.IsValid(file.AppId)
                && string.Equals(file.RelativePath, $"AppID/{file.AppId}/achievements.json", StringComparison.Ordinal))
            .Select(file => file.AppId)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        foreach (var appId in appIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifestPath = $"AppID/{appId}/restoration-manifest.json";
            try
            {
                var remote = await ReadContentsFileAsync(token, target, manifestPath, cancellationToken).ConfigureAwait(false);
                if (remote is { Content: null })
                    throw new GitHubApiException("The remote restoration manifest is too large to merge safely through OAuth.");
                var existingJson = remote is null ? null : Encoding.UTF8.GetString(remote.Content!);
                var manifestJson = BuildAchievementRestorationManifest(appId, existingJson).ToJson();
                if (string.Equals(existingJson, manifestJson, StringComparison.Ordinal))
                {
                    entries.Add(new BulkSyncEntry(appId, "unchanged", "restoration-manifest.json is up to date"));
                    continue;
                }

                var result = await PutContentsApiFileAsync(token, target, manifestPath,
                    Encoding.UTF8.GetBytes(manifestJson), "AchievementSync: update restoration manifest", remote, cancellationToken).ConfigureAwait(false);
                commitUrl = result.CommitUrl;
                entries.Add(new BulkSyncEntry(appId, "pushed", "restoration-manifest.json committed"));
            }
            catch (Exception exception) when (exception is GitHubApiException or IOException or ArgumentException)
            {
                failed++;
                entries.Add(new BulkSyncEntry(appId, "failed", $"restoration-manifest.json: {exception.Message}"));
            }
        }

        return new BulkSyncResult(commitUrl is not null, commitUrl, pushed, unchanged, failed, entries);
    }

    /// <summary>
    /// Pushes achievements.json, discovered saves, and restoration manifests. Fine-grained PATs use one
    /// Git database commit; OAuth writes files serially through the Contents API. Files already recorded
    /// with the same SHA-256 are skipped, and achievement unlocks are merged without downgrades.
    /// </summary>
    public async Task<SaveBackupResult> PushSaveBackupAsync(
        string token,
        GitHubSyncTarget target,
        IReadOnlyList<SaveBackupPlan> plans,
        IProgress<SaveBackupProgress>? progress = null,
        CancellationToken cancellationToken = default,
        Func<string, CancellationToken, Task<string?>>? nativeTitleLookupAsync = null)
    {
        ValidateTarget(target);
        await VerifyTargetOwnerAsync(token, target, cancellationToken).ConfigureAwait(false);
        if (UsesContentsApi(token))
            return await PushSaveBackupWithContentsApiAsync(token, target, plans, progress, cancellationToken, nativeTitleLookupAsync).ConfigureAwait(false);
        EnsureGitBlobWriteToken(token);

        var totalFiles = plans.Sum(plan => plan.Items.Count + 1); // one extra slot per plan for the manifest
        var totalBytes = plans.Sum(plan => plan.Manifest.Saves.Sum(s => s.Size)); // Content is lazy now
        var filesProcessed = 0;
        long bytesProcessed = 0;
        progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes, "Preparing backup plan…"));

        var repository = await GetRepositoryAsync(token, target.Owner, target.Repository, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(repository.FullName, $"{target.Owner}/{target.Repository}", StringComparison.OrdinalIgnoreCase))
            throw new GitHubApiException("GitHub redirected the repository name. Verify the owner and repository again.");
        if (!repository.CanPush) throw new GitHubApiException("The connected GitHub account does not have push access to this repository.");
        if (repository.IsPrivate) throw new GitHubApiException("AchievementSync requests access to public repositories only. Choose a public fork.");

        using var referenceResponse = await SendAsync(HttpMethod.Get, RefPath(target), token, null, cancellationToken).ConfigureAwait(false);
        using var reference = await GitHubDeviceFlowClient.ReadJsonAsync(referenceResponse, cancellationToken).ConfigureAwait(false);
        var baseCommit = GitHubDeviceFlowClient.RequiredString(reference.RootElement.GetProperty("object"), "sha");
        using var commitResponse = await SendAsync(HttpMethod.Get, $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/commits/{Escape(baseCommit)}", token, null, cancellationToken).ConfigureAwait(false);
        using var commit = await GitHubDeviceFlowClient.ReadJsonAsync(commitResponse, cancellationToken).ConfigureAwait(false);
        var baseTree = GitHubDeviceFlowClient.RequiredString(commit.RootElement.GetProperty("tree"), "sha");

        // Parallel manifest prefetch: one GET per backup folder, all at once. Previously sequential per AppID,
        // which dominated startup time when there are many games.
        var remoteManifests = new System.Collections.Concurrent.ConcurrentDictionary<string, RestorationManifest>(StringComparer.OrdinalIgnoreCase);
        await Task.WhenAll(plans.Select(async plan =>
        {
            var folder = plan.EffectiveRepositoryFolder;
            try
            {
                ValidateBackupFolder(folder);
                var json = await ReadRemoteTextAsync(token, target, baseCommit, $"{folder}/restoration-manifest.json", cancellationToken).ConfigureAwait(false);
                var manifest = RestorationManifest.FromJson(json);
                if (manifest is not null) remoteManifests[folder] = manifest;
            }
            catch (Exception ex) when (ex is GitHubApiException or IOException or ArgumentException)
            {
                remoteManifests[folder] = RestorationManifest.Create(plan.AppId, "json", null, null, [], folder);
            }
        })).ConfigureAwait(false);

        var report = new List<string>();
        var treeEntries = new List<object>();
        var pushed = 0;
        var unchanged = 0;
        var failed = 0;
        var successfullyMappedSaves = new List<ManifestSaveEntry>();

        foreach (var plan in plans.OrderBy(plan => plan.AppId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var repositoryFolder = plan.EffectiveRepositoryFolder;
            ValidateBackupFolder(repositoryFolder);
            var manifestPath = $"{repositoryFolder}/restoration-manifest.json";
            progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes, $"Reading {plan.AppId} manifest…"));

            var remoteManifest = remoteManifests.GetValueOrDefault(repositoryFolder);
            var remoteSaves = remoteManifest?.Saves
                .GroupBy(entry => entry.RepoPath, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Sha256, StringComparer.Ordinal)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);

            // Phase B: classify items and detect no-ops. SHA-256 comes from discovery (stored on the item),
            // so no re-hashing or byte loading happens here. Items needing upload are queued for Phase C.
            var toUpload = new List<SaveBackupItem>();
            var successfullyStoredPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in plan.Items.OrderBy(item => item.RepoPath, StringComparer.Ordinal))
            {
                try
                {
                    var expectedPrefix = repositoryFolder + "/";
                    if (string.IsNullOrEmpty(item.RepoPath)
                        || !item.RepoPath.StartsWith(expectedPrefix, StringComparison.Ordinal)
                        || !IsSafeRepositoryRelativePath(item.RepoPath))
                        throw new InvalidDataException("A backup item contained a path outside its backup folder.");

                    if (string.Equals(item.RepoPath, $"AppID/{plan.AppId}/achievements.json", StringComparison.Ordinal))
                    {
                        var remoteContent = await ReadAchievementFileAsync(token, target, baseCommit, plan.AppId, cancellationToken).ConfigureAwait(false);
                        var merged = AchievementJsonMerge.Merge(
                            item.Content is not null ? System.Text.Encoding.UTF8.GetString(item.Content) : string.Empty, remoteContent);
                        if (remoteContent is not null && AchievementJsonMerge.SemanticallyEqual(remoteContent, merged))
                        {
                            unchanged++;
                            report.Add($"{plan.AppId} — achievements.json unchanged");
                            filesProcessed++;
                            bytesProcessed += item.Content?.Length ?? 0;
                            progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes, $"{filesProcessed}/{totalFiles} files: {plan.AppId}"));
                            continue;
                        }
                        var sha = await CreateBlobAsync(token, target, merged, encoding: "utf-8", cancellationToken).ConfigureAwait(false);
                        treeEntries.Add(new { path = item.RepoPath, mode = "100644", type = "blob", sha });
                        pushed++;
                        report.Add($"{plan.AppId} — achievements.json pushed");
                        filesProcessed++;
                        bytesProcessed += item.Content?.Length ?? 0;
                        progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes, $"{filesProcessed}/{totalFiles} files: {plan.AppId}"));
                        continue;
                    }

                    if (!item.RepoPath.StartsWith(repositoryFolder + "/save/", StringComparison.Ordinal))
                        throw new InvalidDataException("A backup item contained an unexpected path.");

                    var sha256 = item.Sha256;
                    if (remoteSaves.TryGetValue(item.RepoPath, out var recorded) && string.Equals(recorded, sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        successfullyStoredPaths.Add(item.RepoPath);
                        unchanged++;
                        report.Add($"{plan.AppId} — {item.RepoPath} unchanged");
                        filesProcessed++;
                        bytesProcessed += item.SizeBytes;
                        progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes, $"{filesProcessed}/{totalFiles} files: {plan.AppId}"));
                        continue;
                    }

                    toUpload.Add(item);
                }
                catch (Exception exception) when (exception is GitHubApiException or InvalidDataException or IOException or ArgumentException)
                {
                    failed++;
                    report.Add($"{plan.AppId} — {item.RepoPath} failed: {exception.Message}");
                    filesProcessed++;
                    bytesProcessed += item.SizeBytes;
                }
            }

            // Phase C (parallel): upload blobs that need creating. Throttled to 2 concurrent
            // requests — any higher risks GitHub closing the connection (HttpRequestException,
            // socket forcibly closed). The inner CreateBlobAsync also retries transient failures.
            if (toUpload.Count > 0)
            {
                var blobShaOf = new ConcurrentDictionary<SaveBackupItem, string?>(ReferenceEqualityComparer.Instance);
                var failMessages = new ConcurrentDictionary<SaveBackupItem, string>(ReferenceEqualityComparer.Instance);
                await Parallel.ForEachAsync(
                    toUpload,
                    new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken },
                    async (item, ct) =>
                    {
                        try
                        {
                            progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes,
                                $"Uploading save file {Path.GetFileName(item.SourcePath)}…"));
                            byte[] content;
                            try
                            {
                                content = await ReadSaveFileBytesAsync(item.SourcePath, ct).ConfigureAwait(false);
                            }
                            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                            {
                                blobShaOf[item] = null;
                                failMessages[item] = exception.Message;
                                return;
                            }
                            var saveSha = await CreateBlobAsync(token, target, Convert.ToBase64String(content), encoding: "base64", ct).ConfigureAwait(false);
                            blobShaOf[item] = saveSha;
                        }
                        catch (Exception exception) when (exception is GitHubApiException or InvalidDataException or IOException or ArgumentException)
                        {
                            blobShaOf[item] = null;
                            failMessages[item] = exception.Message;
                        }
                    }).ConfigureAwait(false);

                // Drain results in deterministic order
                foreach (var item in toUpload)
                {
                    if (blobShaOf.TryGetValue(item, out var saveSha) && saveSha is not null)
                    {
                        successfullyStoredPaths.Add(item.RepoPath);
                        treeEntries.Add(new { path = item.RepoPath, mode = "100644", type = "blob", sha = saveSha });
                        pushed++;
                        report.Add($"{plan.AppId} — {item.RepoPath} pushed");
                    }
                    else
                    {
                        failed++;
                        var msg = failMessages.TryGetValue(item, out var m) ? m : "unknown error";
                        report.Add($"{plan.AppId} — {item.RepoPath} failed: {msg}");
                    }
                    filesProcessed++;
                    bytesProcessed += item.SizeBytes;
                    progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes, $"{filesProcessed}/{totalFiles} files: {plan.AppId}"));
                }
            }

            try
            {
                var mergedSaves = (remoteManifest?.Saves ?? [])
                    .Concat(plan.Manifest.Saves.Where(entry => successfullyStoredPaths.Contains(entry.RepoPath)))
                    .GroupBy(entry => entry.RepoPath, StringComparer.Ordinal)
                    .Select(group => group.Last())
                    .OrderBy(entry => entry.RepoPath, StringComparer.Ordinal)
                    .ToArray();
                var mergedManifest = plan.Manifest with
                {
                    AchievementSourcePath = plan.Manifest.AchievementSourcePath ?? remoteManifest?.AchievementSourcePath,
                    AchievementSourceName = plan.Manifest.AchievementSourceName ?? remoteManifest?.AchievementSourceName,
                    Saves = mergedSaves,
                    RepositoryFolder = repositoryFolder
                };
                var manifestText = mergedManifest.ToJson();
                var currentManifest = await ReadRemoteTextAsync(token, target, baseCommit, manifestPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(currentManifest, manifestText, StringComparison.Ordinal))
                {
                    var manifestSha = await CreateBlobAsync(token, target, manifestText, encoding: "utf-8", cancellationToken).ConfigureAwait(false);
                    treeEntries.Add(new { path = manifestPath, mode = "100644", type = "blob", sha = manifestSha });
                    pushed++;
                    report.Add($"{plan.AppId} — restoration-manifest.json pushed");
                }
                else
                {
                    unchanged++;
                    report.Add($"{plan.AppId} — restoration-manifest.json unchanged");
                }

                if (AppIdValidator.IsValid(plan.AppId)
                    && string.Equals(repositoryFolder, $"AppID/{plan.AppId}", StringComparison.Ordinal))
                {
                    successfullyMappedSaves.AddRange(plan.Manifest.Saves
                        .Where(entry => successfullyStoredPaths.Contains(entry.RepoPath)));
                }
            }
            catch (Exception exception) when (exception is GitHubApiException or IOException or ArgumentException)
            {
                failed++;
                report.Add($"{plan.AppId} — restoration-manifest.json failed: {exception.Message}");
            }

            // Account for the per-plan manifest as a virtual file slot so totals match.
            filesProcessed++;
            progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes, $"{filesProcessed}/{totalFiles} files: {plan.AppId} manifest done"));
        }

        if (treeEntries.Count == 0)
        {
            var migration = await MigrateLegacyNativeBackupFoldersAsync(
                token, target, successfullyMappedSaves, nativeTitleLookupAsync, cancellationToken).ConfigureAwait(false);
            report.AddRange(migration.Report);
            progress?.Report(new SaveBackupProgress(totalFiles, totalFiles, totalBytes, totalBytes,
                migration.CommitUrl is null ? "Nothing to upload" : "Legacy Native backups migrated"));
            var migrationChanged = migration.CommitUrl is not null || migration.FilesCopied > 0
                || migration.FilesRemoved > 0 || migration.ManifestsRemoved > 0;
            return new SaveBackupResult(migrationChanged, migration.CommitUrl,
                pushed + migration.FilesCopied, unchanged, failed + migration.Failures, report);
        }

        using var treeResponse = await SendAsync(HttpMethod.Post,
            $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/trees",
            token,
            new { base_tree = baseTree, tree = treeEntries },
            cancellationToken).ConfigureAwait(false);
        using var tree = await GitHubDeviceFlowClient.ReadJsonAsync(treeResponse, cancellationToken).ConfigureAwait(false);
        var treeSha = GitHubDeviceFlowClient.RequiredString(tree.RootElement, "sha");

        using var backupCommitResponse = await SendAsync(HttpMethod.Post,
            $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/commits",
            token,
            new { message = "AchievementSync: back up game saves and achievements", tree = treeSha, parents = new[] { baseCommit } },
            cancellationToken).ConfigureAwait(false);
        progress?.Report(new SaveBackupProgress(totalFiles, totalFiles, totalBytes, totalBytes, "Pushed commit to branch"));
        using var backupNewCommit = await GitHubDeviceFlowClient.ReadJsonAsync(backupCommitResponse, cancellationToken).ConfigureAwait(false);
        var newCommitSha = GitHubDeviceFlowClient.RequiredString(backupNewCommit.RootElement, "sha");

        using var updateResponse = await SendAsync(new HttpMethod("PATCH"), UpdateRefPath(target), token,
            new { sha = newCommitSha, force = false }, cancellationToken).ConfigureAwait(false);
        _ = await GitHubDeviceFlowClient.ReadJsonAsync(updateResponse, cancellationToken).ConfigureAwait(false);

        var commitUrl = $"https://github.com/{target.Owner}/{target.Repository}/commit/{newCommitSha}";
        var migrationAfterPush = await MigrateLegacyNativeBackupFoldersAsync(
            token, target, successfullyMappedSaves, nativeTitleLookupAsync, cancellationToken).ConfigureAwait(false);
        report.AddRange(migrationAfterPush.Report);
        progress?.Report(new SaveBackupProgress(totalFiles, totalFiles, totalBytes, totalBytes,
            migrationAfterPush.CommitUrl is null ? "Backup pushed" : "Backup pushed; legacy Native backups migrated"));
        return new SaveBackupResult(true,
            migrationAfterPush.CommitUrl ?? commitUrl,
            pushed + migrationAfterPush.FilesCopied, unchanged, failed + migrationAfterPush.Failures, report);
    }

    private async Task<SaveBackupResult> PushSaveBackupWithContentsApiAsync(
        string token,
        GitHubSyncTarget target,
        IReadOnlyList<SaveBackupPlan> plans,
        IProgress<SaveBackupProgress>? progress,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<string?>>? nativeTitleLookupAsync)
    {
        var totalFiles = plans.Sum(plan => plan.Items.Count + 1);
        var totalBytes = plans.Sum(plan => plan.Manifest.Saves.Sum(save => save.Size));
        var filesProcessed = 0;
        long bytesProcessed = 0;
        progress?.Report(new SaveBackupProgress(0, totalFiles, 0, totalBytes, "Preparing OAuth backup plan…"));

        var repository = await GetRepositoryAsync(token, target.Owner, target.Repository, cancellationToken).ConfigureAwait(false);
        ValidateWritablePublicRepository(repository, target);
        var remoteManifests = new ConcurrentDictionary<string, RestorationManifest>(StringComparer.OrdinalIgnoreCase);
        await Task.WhenAll(plans.Select(async plan =>
        {
            var folder = plan.EffectiveRepositoryFolder;
            try
            {
                ValidateBackupFolder(folder);
                var remoteFile = await ReadContentsFileAsync(token, target, $"{folder}/restoration-manifest.json", cancellationToken).ConfigureAwait(false);
                if (remoteFile?.Content is { } content)
                {
                    var manifest = RestorationManifest.FromJson(Encoding.UTF8.GetString(content));
                    if (manifest is not null) remoteManifests[folder] = manifest;
                }
                else if (remoteFile is not null)
                {
                    remoteManifests[folder] = RestorationManifest.Create(plan.AppId, "json", null, null, [], folder);
                }
            }
            catch (Exception exception) when (exception is GitHubApiException or IOException or ArgumentException or InvalidDataException)
            {
                remoteManifests[folder] = RestorationManifest.Create(plan.AppId, "json", null, null, [], folder);
            }
        })).ConfigureAwait(false);

        var report = new List<string>();
        var pushed = 0;
        var unchanged = 0;
        var failed = 0;
        string? commitUrl = null;
        var successfullyMappedSaves = new List<ManifestSaveEntry>();
        foreach (var plan in plans.OrderBy(plan => plan.AppId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = plan.EffectiveRepositoryFolder;
            ValidateBackupFolder(folder);
            var remoteManifest = remoteManifests.GetValueOrDefault(folder);
            var remoteSaves = remoteManifest?.Saves
                .GroupBy(save => save.RepoPath, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Sha256, StringComparer.Ordinal)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
            var successfullyStoredPaths = new HashSet<string>(StringComparer.Ordinal);

            foreach (var item in plan.Items.OrderBy(item => item.RepoPath, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes,
                    $"Uploading {Path.GetFileName(item.SourcePath)} for {plan.AppId}…"));
                try
                {
                    if (string.IsNullOrEmpty(item.RepoPath)
                        || !item.RepoPath.StartsWith(folder + "/", StringComparison.Ordinal)
                        || !IsSafeRepositoryRelativePath(item.RepoPath))
                        throw new InvalidDataException("A backup item contained a path outside its backup folder.");

                    if (string.Equals(item.RepoPath, $"AppID/{plan.AppId}/achievements.json", StringComparison.Ordinal))
                    {
                        var remote = await ReadContentsFileAsync(token, target, item.RepoPath, cancellationToken).ConfigureAwait(false);
                        if (remote is { Content: null })
                            throw new GitHubApiException("The remote achievement file is too large to merge safely through OAuth.");
                    var remoteJson = remote is null ? null : Encoding.UTF8.GetString(remote.Content!);
                        var localJson = item.Content is not null
                            ? Encoding.UTF8.GetString(item.Content)
                            : await File.ReadAllTextAsync(item.SourcePath, cancellationToken).ConfigureAwait(false);
                        var merged = remoteJson is null ? localJson : AchievementJsonMerge.Merge(localJson, remoteJson);
                        if (remoteJson is not null && AchievementJsonMerge.SemanticallyEqual(remoteJson, merged))
                        {
                            unchanged++;
                            report.Add($"{plan.AppId} — achievements.json unchanged");
                        }
                        else
                        {
                            var result = await PutContentsApiFileAsync(token, target, item.RepoPath, Encoding.UTF8.GetBytes(merged),
                                "AchievementSync: back up achievement data", remote, cancellationToken).ConfigureAwait(false);
                            commitUrl = result.CommitUrl;
                            pushed++;
                            report.Add($"{plan.AppId} — achievements.json pushed");
                        }

                        filesProcessed++;
                        bytesProcessed += item.Content?.Length ?? 0;
                        progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes,
                            $"{filesProcessed}/{totalFiles} files: {plan.AppId}"));
                        continue;
                    }

                    if (!item.RepoPath.StartsWith(folder + "/save/", StringComparison.Ordinal))
                        throw new InvalidDataException("A backup item contained an unexpected path.");

                    if (remoteSaves.TryGetValue(item.RepoPath, out var recorded)
                        && string.Equals(recorded, item.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        successfullyStoredPaths.Add(item.RepoPath);
                        unchanged++;
                        report.Add($"{plan.AppId} — {item.RepoPath} unchanged");
                        filesProcessed++;
                        bytesProcessed += item.SizeBytes;
                        progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes,
                            $"{filesProcessed}/{totalFiles} files: {plan.AppId}"));
                        continue;
                    }

                    var remoteSave = await ReadContentsFileAsync(token, target, item.RepoPath, cancellationToken).ConfigureAwait(false);
                    var content = item.Content ?? await ReadSaveFileBytesAsync(item.SourcePath, cancellationToken).ConfigureAwait(false);
                    var actualSha = Convert.ToHexString(SHA256.HashData(content));
                    if (!string.Equals(actualSha, item.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("The save changed during backup. Retry after the game finishes writing it.");
                    var upload = await PutContentsApiFileAsync(token, target, item.RepoPath, content,
                        "AchievementSync: back up game saves", remoteSave, cancellationToken).ConfigureAwait(false);
                    commitUrl = upload.CommitUrl;
                    successfullyStoredPaths.Add(item.RepoPath);
                    pushed++;
                    report.Add($"{plan.AppId} — {item.RepoPath} pushed");
                    filesProcessed++;
                    bytesProcessed += item.SizeBytes;
                    progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes,
                        $"{filesProcessed}/{totalFiles} files: {plan.AppId}"));
                }
                catch (Exception exception) when (exception is GitHubApiException or InvalidDataException or IOException or ArgumentException)
                {
                    failed++;
                    report.Add($"{plan.AppId} — {item.RepoPath} failed: {exception.Message}");
                    filesProcessed++;
                    bytesProcessed += item.SizeBytes;
                    progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes,
                        $"{filesProcessed}/{totalFiles} files: {plan.AppId}"));
                }
            }

            try
            {
                var mergedSaves = (remoteManifest?.Saves ?? [])
                    .Concat(plan.Manifest.Saves.Where(save => successfullyStoredPaths.Contains(save.RepoPath)))
                    .GroupBy(save => save.RepoPath, StringComparer.Ordinal)
                    .Select(group => group.Last())
                    .OrderBy(save => save.RepoPath, StringComparer.Ordinal)
                    .ToArray();
                var mergedManifest = plan.Manifest with
                {
                    AchievementSourcePath = plan.Manifest.AchievementSourcePath ?? remoteManifest?.AchievementSourcePath,
                    AchievementSourceName = plan.Manifest.AchievementSourceName ?? remoteManifest?.AchievementSourceName,
                    Saves = mergedSaves,
                    RepositoryFolder = folder
                };
                var manifestPath = $"{folder}/restoration-manifest.json";
                var currentRemoteManifest = await ReadContentsFileAsync(token, target, manifestPath, cancellationToken).ConfigureAwait(false);
                if (currentRemoteManifest is { Content: null })
                    throw new GitHubApiException("The remote restoration manifest is too large to merge safely through OAuth.");
                var currentManifestText = currentRemoteManifest is null ? null : Encoding.UTF8.GetString(currentRemoteManifest.Content!);
                var manifestText = mergedManifest.ToJson();
                if (string.Equals(currentManifestText, manifestText, StringComparison.Ordinal))
                {
                    unchanged++;
                    report.Add($"{plan.AppId} — restoration-manifest.json unchanged");
                }
                else
                {
                    var result = await PutContentsApiFileAsync(token, target, manifestPath, Encoding.UTF8.GetBytes(manifestText),
                        "AchievementSync: update restoration manifest", currentRemoteManifest, cancellationToken).ConfigureAwait(false);
                    commitUrl = result.CommitUrl;
                    pushed++;
                    report.Add($"{plan.AppId} — restoration-manifest.json pushed");
                }

                if (AppIdValidator.IsValid(plan.AppId)
                    && string.Equals(folder, $"AppID/{plan.AppId}", StringComparison.Ordinal))
                {
                    successfullyMappedSaves.AddRange(plan.Manifest.Saves
                        .Where(save => successfullyStoredPaths.Contains(save.RepoPath)));
                }
            }
            catch (Exception exception) when (exception is GitHubApiException or IOException or ArgumentException or InvalidDataException)
            {
                failed++;
                report.Add($"{plan.AppId} — restoration-manifest.json failed: {exception.Message}");
            }

            filesProcessed++;
            progress?.Report(new SaveBackupProgress(filesProcessed, totalFiles, bytesProcessed, totalBytes,
                $"{filesProcessed}/{totalFiles} files: {plan.AppId} manifest done"));
        }

        var migrationAfterPush = await MigrateLegacyNativeBackupFoldersAsync(
            token, target, successfullyMappedSaves, nativeTitleLookupAsync, cancellationToken).ConfigureAwait(false);
        report.AddRange(migrationAfterPush.Report);
        progress?.Report(new SaveBackupProgress(totalFiles, totalFiles, totalBytes, totalBytes,
            migrationAfterPush.CommitUrl is not null ? "OAuth backup pushed; legacy Native backups migrated"
                : commitUrl is null ? "Nothing to upload" : "OAuth backup pushed"));
        var migrationChanged = migrationAfterPush.CommitUrl is not null || migrationAfterPush.FilesCopied > 0
            || migrationAfterPush.FilesRemoved > 0 || migrationAfterPush.ManifestsRemoved > 0;
        return new SaveBackupResult(commitUrl is not null || migrationChanged,
            migrationAfterPush.CommitUrl ?? commitUrl,
            pushed + migrationAfterPush.FilesCopied, unchanged, failed + migrationAfterPush.Failures, report);
    }


    private sealed record NativeSaveBackupMigrationResult(
        string? CommitUrl,
        int FilesCopied,
        int FilesRemoved,
        int ManifestsRemoved,
        int Failures,
        IReadOnlyList<string> Report)
    {
        public static NativeSaveBackupMigrationResult Empty { get; } = new(null, 0, 0, 0, 0, []);
    }

    /// <summary>
    /// Migrates older Native save backups after Steam has verified the game title. Files are copied into the
    /// numeric AppID folder, their SHA-256 is checked, the destination manifest is committed, and only then
    /// are the legacy copies removed. Unknown/non-Steam games are retained.
    /// </summary>
    private async Task<NativeSaveBackupMigrationResult> MigrateLegacyNativeBackupFoldersAsync(
        string token,
        GitHubSyncTarget target,
        IReadOnlyList<ManifestSaveEntry> successfullyMappedSaves,
        Func<string, CancellationToken, Task<string?>>? titleLookupAsync,
        CancellationToken cancellationToken)
    {
        if (titleLookupAsync is null) return NativeSaveBackupMigrationResult.Empty;

        var report = new List<string>();
        var filesCopied = 0;
        var filesRemoved = 0;
        var manifestsRemoved = 0;
        var failures = 0;

        try
        {
            var headSha = await GetBranchHeadAsync(token, target, cancellationToken).ConfigureAwait(false);
            using var commitResponse = await SendAsync(HttpMethod.Get,
                $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/commits/{Escape(headSha)}",
                token, null, cancellationToken).ConfigureAwait(false);
            using var commit = await GitHubDeviceFlowClient.ReadJsonAsync(commitResponse, cancellationToken).ConfigureAwait(false);
            var treeSha = GitHubDeviceFlowClient.RequiredString(commit.RootElement.GetProperty("tree"), "sha");
            using var treeResponse = await SendAsync(HttpMethod.Get,
                $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/trees/{Escape(treeSha)}?recursive=1",
                token, null, cancellationToken).ConfigureAwait(false);
            using var tree = await GitHubDeviceFlowClient.ReadJsonAsync(treeResponse, cancellationToken).ConfigureAwait(false);

            if (tree.RootElement.TryGetProperty("truncated", out var truncated)
                && truncated.ValueKind == JsonValueKind.True)
            {
                report.Add("Legacy Native backup migration was skipped because the repository tree was too large to enumerate safely.");
                return new NativeSaveBackupMigrationResult(null, 0, 0, 0, 1, report);
            }

            var treePaths = tree.RootElement.TryGetProperty("tree", out var treeEntries)
                && treeEntries.ValueKind == JsonValueKind.Array
                ? treeEntries.EnumerateArray()
                    .Where(entry => entry.TryGetProperty("type", out var type)
                        && type.ValueKind == JsonValueKind.String
                        && string.Equals(type.GetString(), "blob", StringComparison.Ordinal))
                    .Select(entry => entry.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
                        ? path.GetString()
                        : null)
                    .Where(path => path is not null)
                    .Select(path => path!)
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);

            var legacyManifests = new List<(string Path, string Folder, string GameTitle, RestorationManifest Manifest)>();
            foreach (var manifestPath in treePaths
                .Where(path => path.StartsWith("AppID/_platforms/Native/", StringComparison.Ordinal)
                    && path.EndsWith("/restoration-manifest.json", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folder = manifestPath[..^"/restoration-manifest.json".Length];
                var segments = folder.Split('/');
                if (segments.Length != 5
                    || segments[0] != "AppID" || segments[1] != "_platforms" || segments[2] != "Native"
                    || !IsSafeRepositorySegment(segments[3]) || !IsSafeRepositorySegment(segments[4]))
                    continue;

                var remoteManifest = await ReadContentsFileWithBlobFallbackAsync(token, target, manifestPath, cancellationToken).ConfigureAwait(false);
                if (remoteManifest is null) continue;
                if (remoteManifest.Content is not { } manifestBytes)
                {
                    failures++;
                    continue;
                }
                var manifest = RestorationManifest.FromJson(Encoding.UTF8.GetString(manifestBytes));
                if (manifest is null) continue;

                if ((manifest.Saves ?? []).Count == 0)
                {
                    // Remove an empty folder manifest only when it is the only tracked file in that folder.
                    var folderHasOtherFiles = treePaths.Any(path =>
                        path.StartsWith(folder + "/", StringComparison.Ordinal)
                        && !string.Equals(path, manifestPath, StringComparison.Ordinal));
                    if (!folderHasOtherFiles)
                    {
                        try
                        {
                            await DeleteContentsApiFileAsync(token, target, manifestPath, remoteManifest,
                                "AchievementSync: remove empty Native save manifest", cancellationToken).ConfigureAwait(false);
                            manifestsRemoved++;
                        }
                        catch (Exception exception) when (exception is GitHubApiException or IOException or InvalidDataException or ArgumentException)
                        {
                            failures++;
                        }
                    }
                    continue;
                }

                legacyManifests.Add((manifestPath, folder, segments[4], manifest with { RepositoryFolder = folder }));
            }

            var appIdsByTitle = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var titles = legacyManifests.Select(item => item.GameTitle)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            await Parallel.ForEachAsync(titles,
                new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = cancellationToken },
                async (title, lookupToken) =>
                {
                    try
                    {
                        var appId = await titleLookupAsync(title, lookupToken).ConfigureAwait(false);
                        if (AppIdValidator.IsValid(appId)) appIdsByTitle[title] = appId!;
                    }
                    catch (OperationCanceledException) when (lookupToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Network failures and ambiguous/unverified Steam results keep the Native backup intact.
                    }
                }).ConfigureAwait(false);

            foreach (var legacy in legacyManifests)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!appIdsByTitle.TryGetValue(legacy.GameTitle, out var appId)) continue;

                var targetFolder = $"AppID/{appId}";
                var targetManifestPath = $"{targetFolder}/restoration-manifest.json";
                var targetManifestFile = await ReadContentsFileWithBlobFallbackAsync(token, target, targetManifestPath, cancellationToken).ConfigureAwait(false);
                if (targetManifestFile is { Content: null })
                {
                    failures++;
                    continue;
                }

                var targetManifest = targetManifestFile is null
                    ? RestorationManifest.Create(appId, legacy.Manifest.AchievementFormat,
                        legacy.Manifest.AchievementSourcePath, legacy.Manifest.AchievementSourceName, [], targetFolder)
                    : RestorationManifest.FromJson(Encoding.UTF8.GetString(targetManifestFile.Content!));
                if (targetManifest is null) { failures++; continue; }

                var targetSaves = (targetManifest.Saves ?? []).ToList();
                var entriesToAdd = new List<ManifestSaveEntry>();
                var nativePathsSafeToRemove = new HashSet<string>(StringComparer.Ordinal);
                var destinationPathsCreated = new List<string>();

                foreach (var oldEntry in legacy.Manifest.Saves ?? [])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var oldPrefix = legacy.Folder + "/save/";
                    if (string.IsNullOrWhiteSpace(oldEntry.RepoPath)
                        || !oldEntry.RepoPath.StartsWith(oldPrefix, StringComparison.Ordinal)
                        || !IsSafeRepositoryRelativePath(oldEntry.RepoPath)
                        || !IsSafeRepositorySegment(oldEntry.RootKey))
                        continue;

                    var relativePath = oldEntry.RelativePath.Replace('\\', '/').TrimStart('/');
                    if (string.IsNullOrWhiteSpace(relativePath)
                        || !IsSafeRepositoryRelativePath("relative/" + relativePath))
                        continue;

                    var currentMappedEntry = successfullyMappedSaves.FirstOrDefault(entry =>
                        SourcePathsMatch(entry.SourcePath, oldEntry.SourcePath)
                        && entry.RepoPath.StartsWith(targetFolder + "/save/", StringComparison.Ordinal));

                    var destinationPath = currentMappedEntry?.RepoPath
                        ?? $"{targetFolder}/save/{oldEntry.RootKey}/{relativePath}";
                    if (!destinationPath.StartsWith(targetFolder + "/save/", StringComparison.Ordinal)
                        || !IsSafeRepositoryRelativePath(destinationPath))
                        continue;

                    var existingTargetEntry = targetSaves.FirstOrDefault(entry =>
                        SourcePathsMatch(entry.SourcePath, oldEntry.SourcePath)
                        || (string.Equals(entry.RepoPath, destinationPath, StringComparison.Ordinal)
                            && string.Equals(entry.Sha256, oldEntry.Sha256, StringComparison.OrdinalIgnoreCase)));

                    if (existingTargetEntry is not null)
                    {
                        var existingTargetFile = await ReadContentsFileWithBlobFallbackAsync(
                            token, target, existingTargetEntry.RepoPath, cancellationToken).ConfigureAwait(false);
                        if (existingTargetFile is { Content: null })
                        {
                            failures++;
                        }
                        else if (existingTargetFile?.Content is { } targetBytes)
                        {
                            var actualTargetSha = Convert.ToHexString(SHA256.HashData(targetBytes));
                            var currentRunConfirmsTarget = currentMappedEntry is not null
                                && string.Equals(currentMappedEntry.RepoPath, existingTargetEntry.RepoPath, StringComparison.Ordinal)
                                && string.Equals(currentMappedEntry.Sha256, existingTargetEntry.Sha256, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(actualTargetSha, currentMappedEntry.Sha256, StringComparison.OrdinalIgnoreCase);
                            var identicalLegacyContent = string.Equals(actualTargetSha, oldEntry.Sha256, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(existingTargetEntry.Sha256, oldEntry.Sha256, StringComparison.OrdinalIgnoreCase);
                            if (currentRunConfirmsTarget || identicalLegacyContent)
                                nativePathsSafeToRemove.Add(oldEntry.RepoPath);
                        }
                        continue;
                    }

                    var destinationFile = await ReadContentsFileWithBlobFallbackAsync(token, target, destinationPath, cancellationToken).ConfigureAwait(false);
                    if (destinationFile is not null)
                    {
                        // Never overwrite a destination that is not represented by the target manifest.
                        continue;
                    }

                    var sourceFile = await ReadContentsFileWithBlobFallbackAsync(token, target, oldEntry.RepoPath, cancellationToken).ConfigureAwait(false);
                    if (sourceFile is null) continue;
                    if (sourceFile.Content is not { } sourceBytes)
                    {
                        failures++;
                        continue;
                    }

                    var sourceSha = Convert.ToHexString(SHA256.HashData(sourceBytes));
                    if (!string.Equals(sourceSha, oldEntry.Sha256, StringComparison.OrdinalIgnoreCase)
                        || (oldEntry.Size > 0 && sourceBytes.LongLength != oldEntry.Size))
                    {
                        failures++;
                        continue;
                    }

                    try
                    {
                        await PutContentsApiFileAsync(token, target, destinationPath, sourceBytes,
                            "AchievementSync: migrate verified Native save to Steam AppID", destinationFile, cancellationToken).ConfigureAwait(false);
                        entriesToAdd.Add(oldEntry with { RepoPath = destinationPath });
                        destinationPathsCreated.Add(destinationPath);
                    }
                    catch (Exception exception) when (exception is GitHubApiException or IOException or InvalidDataException or ArgumentException)
                    {
                        failures++;
                    }
                }

                if (entriesToAdd.Count > 0)
                {
                    var mergedTargetManifest = targetManifest with
                    {
                        AppId = appId,
                        Saves = targetSaves.Concat(entriesToAdd)
                            .GroupBy(entry => entry.RepoPath, StringComparer.Ordinal)
                            .Select(group => group.Last())
                            .OrderBy(entry => entry.RepoPath, StringComparer.Ordinal)
                            .ToArray(),
                        RepositoryFolder = targetFolder
                    };
                    try
                    {
                        var latestTargetManifest = await ReadContentsFileWithBlobFallbackAsync(
                            token, target, targetManifestPath, cancellationToken).ConfigureAwait(false);
                        if (latestTargetManifest is { Content: null })
                            throw new GitHubApiException("The AppID restoration manifest is too large to update safely.");
                        await PutContentsApiFileAsync(token, target, targetManifestPath,
                            Encoding.UTF8.GetBytes(mergedTargetManifest.ToJson()),
                            "AchievementSync: record migrated Native saves", latestTargetManifest, cancellationToken).ConfigureAwait(false);

                        foreach (var entry in entriesToAdd)
                        {
                            var oldEntry = legacy.Manifest.Saves.First(candidate =>
                                SourcePathsMatch(candidate.SourcePath, entry.SourcePath)
                                && string.Equals(candidate.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase));
                            nativePathsSafeToRemove.Add(oldEntry.RepoPath);
                        }
                        filesCopied += entriesToAdd.Count;
                    }
                    catch (Exception exception) when (exception is GitHubApiException or IOException or InvalidDataException or ArgumentException)
                    {
                        failures++;
                        // Roll back destination files if their manifest could not be committed; keep Native originals.
                        foreach (var path in destinationPathsCreated)
                        {
                            try
                            {
                                var orphan = await ReadContentsFileWithBlobFallbackAsync(token, target, path, cancellationToken).ConfigureAwait(false);
                                if (orphan is not null)
                                    await DeleteContentsApiFileAsync(token, target, path, orphan,
                                        "AchievementSync: roll back unreferenced Native migration file", cancellationToken).ConfigureAwait(false);
                            }
                            catch { }
                        }
                        entriesToAdd.Clear();
                    }
                }

                var removedPaths = new HashSet<string>(StringComparer.Ordinal);
                foreach (var oldPath in nativePathsSafeToRemove)
                {
                    try
                    {
                        var oldFile = await ReadContentsFileWithBlobFallbackAsync(token, target, oldPath, cancellationToken).ConfigureAwait(false);
                        if (oldFile is not null)
                            await DeleteContentsApiFileAsync(token, target, oldPath, oldFile,
                                "AchievementSync: remove verified Native save duplicate", cancellationToken).ConfigureAwait(false);
                        removedPaths.Add(oldPath);
                        filesRemoved++;
                    }
                    catch (Exception exception) when (exception is GitHubApiException or IOException or InvalidDataException or ArgumentException)
                    {
                        failures++;
                    }
                }

                if (removedPaths.Count > 0)
                {
                    var latestLegacyManifest = await ReadContentsFileWithBlobFallbackAsync(
                        token, target, legacy.Path, cancellationToken).ConfigureAwait(false);
                    if (latestLegacyManifest?.Content is { } latestManifestBytes)
                    {
                        var latestManifest = RestorationManifest.FromJson(Encoding.UTF8.GetString(latestManifestBytes));
                        if (latestManifest is not null)
                        {
                            var remaining = (latestManifest.Saves ?? [])
                                .Where(entry => !removedPaths.Contains(entry.RepoPath))
                                .ToArray();
                            var untrackedFilesRemain = treePaths.Any(path =>
                                path.StartsWith(legacy.Folder + "/", StringComparison.Ordinal)
                                && !string.Equals(path, legacy.Path, StringComparison.Ordinal)
                                && !(legacy.Manifest.Saves ?? []).Any(entry => string.Equals(entry.RepoPath, path, StringComparison.Ordinal)));

                            try
                            {
                                if (remaining.Length == 0 && !untrackedFilesRemain)
                                {
                                    await DeleteContentsApiFileAsync(token, target, legacy.Path, latestLegacyManifest,
                                        "AchievementSync: remove fully migrated Native manifest", cancellationToken).ConfigureAwait(false);
                                    manifestsRemoved++;
                                }
                                else if (remaining.Length != (latestManifest.Saves ?? []).Count)
                                {
                                    var updatedLegacy = latestManifest with { Saves = remaining, RepositoryFolder = legacy.Folder };
                                    await PutContentsApiFileAsync(token, target, legacy.Path,
                                        Encoding.UTF8.GetBytes(updatedLegacy.ToJson()),
                                        "AchievementSync: update remaining Native save manifest", latestLegacyManifest, cancellationToken).ConfigureAwait(false);
                                }
                            }
                            catch (Exception exception) when (exception is GitHubApiException or IOException or InvalidDataException or ArgumentException)
                            {
                                failures++;
                            }
                        }
                    }
                }
            }

            if (filesCopied > 0 || filesRemoved > 0)
                report.Add($"Migrated {filesCopied:N0} verified Steam save file(s) from old Native folders and removed {filesRemoved:N0} obsolete Native copies.");
            if (manifestsRemoved > 0)
                report.Add($"Removed {manifestsRemoved:N0} empty or fully migrated Native restoration manifest(s).");
            if (failures > 0)
                report.Add($"Legacy Native migration left {failures:N0} item(s) untouched because their content or repository state could not be verified.");

            string? latestCommitUrl = null;
            if (filesCopied > 0 || filesRemoved > 0 || manifestsRemoved > 0)
            {
                var latestHead = await GetBranchHeadAsync(token, target, cancellationToken).ConfigureAwait(false);
                latestCommitUrl = $"https://github.com/{target.Owner}/{target.Repository}/commit/{latestHead}";
            }
            return new NativeSaveBackupMigrationResult(latestCommitUrl, filesCopied, filesRemoved, manifestsRemoved, failures, report);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            failures++;
            report.Add("Legacy Native backup migration could not complete. Existing Native backups were retained where possible.");
            return new NativeSaveBackupMigrationResult(null, filesCopied, filesRemoved, manifestsRemoved, failures, report);
        }
    }

    private static bool SourcePathsMatch(string? left, string? right)
    {
        static string Normalize(string? value) => string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Trim().Replace('/', '\\').TrimEnd('\\');
        var normalizedLeft = Normalize(left);
        return normalizedLeft.Length > 0
            && string.Equals(normalizedLeft, Normalize(right), StringComparison.OrdinalIgnoreCase);
    }


    /// <summary>
    /// Reads a Contents API file and falls back to the Git Blobs API when GitHub returns encoding="none"
    /// for a larger file. This is required for native saves such as Elden Ring's multi-megabyte .co2 files.
    /// </summary>
    private async Task<RemoteContentsFile?> ReadContentsFileWithBlobFallbackAsync(
        string token,
        GitHubSyncTarget target,
        string repositoryPath,
        CancellationToken cancellationToken)
    {
        var remote = await ReadContentsFileAsync(token, target, repositoryPath, cancellationToken).ConfigureAwait(false);
        if (remote?.Content is not null) return remote;

        // null means either that the file does not exist or that the Contents API could not return its bytes.
        if (remote is null) return null;

        try
        {
            using var response = await SendAsync(HttpMethod.Get,
                $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/blobs/{Escape(remote.Sha)}",
                token, null, cancellationToken).ConfigureAwait(false);
            using var json = await GitHubDeviceFlowClient.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            var root = json.RootElement;
            if (!string.Equals(GitHubDeviceFlowClient.OptionalString(root, "encoding"), "base64", StringComparison.Ordinal))
                return remote;
            var blobSha = GitHubDeviceFlowClient.OptionalString(root, "sha");
            if (!string.Equals(blobSha, remote.Sha, StringComparison.OrdinalIgnoreCase))
                return remote;
            var encoded = GitHubDeviceFlowClient.RequiredString(root, "content").Replace("\n", "").Replace("\r", "");
            try { return new RemoteContentsFile(remote.Sha, Convert.FromBase64String(encoded)); }
            catch (FormatException) { return remote; }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is GitHubApiException or HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            // Preserve the original file and manifest when large content cannot be fetched safely.
            return remote;
        }
    }

    private async Task<GitHubContentsWriteResult> DeleteContentsApiFileAsync(
        string token,
        GitHubSyncTarget target,
        string repositoryPath,
        RemoteContentsFile remote,
        string message,
        CancellationToken cancellationToken)
    {
        ValidateContentsApiPath(repositoryPath);
        var body = new { message, sha = remote.Sha, branch = target.Branch };
        var path = $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/contents/{EscapePath(repositoryPath)}";
        using var response = await SendAsync(HttpMethod.Delete, path, token, body, cancellationToken).ConfigureAwait(false);
        using var json = await GitHubDeviceFlowClient.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        var commit = json.RootElement.GetProperty("commit");
        var commitSha = GitHubDeviceFlowClient.RequiredString(commit, "sha");
        var commitUrl = GitHubDeviceFlowClient.OptionalString(commit, "html_url")
            ?? $"https://github.com/{target.Owner}/{target.Repository}/commit/{commitSha}";
        return new GitHubContentsWriteResult(commitSha, commitUrl);
    }

    /// <summary>Reads one AppID's backup from the repository: the manifest, achievements.json, and every save file.</summary>
    public async Task<IReadOnlyList<RestorePlan>> PullSaveBackupAsync(
        string token,
        GitHubSyncTarget target,
        IReadOnlyCollection<string>? appIds = null,
        PlatformSourceOptions? localOptions = null,
        CancellationToken cancellationToken = default)
    {
        ValidateTarget(target);
        await VerifyTargetOwnerAsync(token, target, cancellationToken).ConfigureAwait(false);
        using var referenceResponse = await SendAsync(HttpMethod.Get, RefPath(target), token, null, cancellationToken).ConfigureAwait(false);
        using var reference = await GitHubDeviceFlowClient.ReadJsonAsync(referenceResponse, cancellationToken).ConfigureAwait(false);
        var headSha = GitHubDeviceFlowClient.RequiredString(reference.RootElement.GetProperty("object"), "sha");
        using var commitResponse = await SendAsync(HttpMethod.Get,
            $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/commits/{Escape(headSha)}",
            token, null, cancellationToken).ConfigureAwait(false);
        using var commit = await GitHubDeviceFlowClient.ReadJsonAsync(commitResponse, cancellationToken).ConfigureAwait(false);
        var treeSha = GitHubDeviceFlowClient.RequiredString(commit.RootElement.GetProperty("tree"), "sha");
        using var treeResponse = await SendAsync(HttpMethod.Get,
            $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/trees/{Escape(treeSha)}?recursive=1",
            token, null, cancellationToken).ConfigureAwait(false);
        using var tree = await GitHubDeviceFlowClient.ReadJsonAsync(treeResponse, cancellationToken).ConfigureAwait(false);
        if (tree.RootElement.TryGetProperty("truncated", out var truncated)
            && truncated.ValueKind == System.Text.Json.JsonValueKind.True)
            throw new GitHubApiException("The repository tree is too large to enumerate for restore. Restore specific games after they appear in the library.");

        var paths = tree.RootElement.TryGetProperty("tree", out var entries)
            && entries.ValueKind == System.Text.Json.JsonValueKind.Array
            ? entries.EnumerateArray()
                .Select(item => item.TryGetProperty("path", out var path) && path.ValueKind == System.Text.Json.JsonValueKind.String
                    ? path.GetString()
                    : null)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => path!)
                .ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        var requestedIds = appIds?.Where(PlatformGameIdentity.IsTrackableIdentity).ToHashSet(StringComparer.Ordinal);
        var manifestPaths = paths.Where(path => path.EndsWith("/restoration-manifest.json", StringComparison.Ordinal)
                && (path.StartsWith("AppID/", StringComparison.Ordinal)
                    || path.StartsWith("PlatformSave/", StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var plans = new List<RestorePlan>();
        var restoredAppIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var manifestPath in manifestPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var repositoryFolder = manifestPath[..^"/restoration-manifest.json".Length];
            ValidateBackupFolder(repositoryFolder);
            var segments = repositoryFolder.Split('/');
            var isAppIdFolder = segments.Length == 2 && segments[0] == "AppID" && AppIdValidator.IsValid(segments[1]);
            var isNativeGameFolder = IsNativePlatformGameFolder(segments, 4);
            var pathAppId = isAppIdFolder ? segments[1] : string.Empty;
            if (isAppIdFolder && requestedIds is { Count: > 0 } && !requestedIds.Contains(pathAppId)) continue;

            var manifest = RestorationManifest.FromJson(await ReadRemoteTextAsync(token, target, headSha,
                manifestPath, cancellationToken).ConfigureAwait(false));
            if (manifest is null) continue;
            var planId = isAppIdFolder ? pathAppId : manifest.AppId;
            if (string.IsNullOrWhiteSpace(planId)) continue;
            var effectiveManifest = manifest with { RepositoryFolder = repositoryFolder };
            string? achievementsJson = isAppIdFolder
                ? await ReadAchievementFileAsync(token, target, headSha, pathAppId, cancellationToken).ConfigureAwait(false)
                : null;
            var saves = new List<RestoreItem>();
            var issues = new List<string>();
            foreach (var entry in effectiveManifest.Saves)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!entry.RepoPath.StartsWith(repositoryFolder + "/save/", StringComparison.Ordinal)
                    || !IsSafeRepositoryRelativePath(entry.RepoPath)
                    || !paths.Contains(entry.RepoPath)) continue;
                var targetPath = isNativeGameFolder
                    ? SaveFileDiscoverer.ResolveNativeLocalPath(entry.RootKey, entry.RelativePath, localOptions)
                    : SaveFileDiscoverer.ResolveLocalPath(entry.RootKey, planId, entry.RelativePath,
                        entry.SourcePath, localOptions);
                if (targetPath is null)
                {
                    if (isNativeGameFolder)
                        issues.Add($"{entry.RepoPath}: configure this game's platform save folder before restoring.");
                    continue;
                }
                saves.Add(new RestoreItem(entry.RepoPath, targetPath, entry.Size, false));
            }

            plans.Add(new RestorePlan(planId, headSha, effectiveManifest, achievementsJson, saves, repositoryFolder)
            {
                Issues = issues
            });
            if (isAppIdFolder) restoredAppIds.Add(pathAppId);
        }

        // Native platform metadata is stored in its stable game folder independently of numeric AppIDs.
        foreach (var restorationPath in paths.Where(path => path.StartsWith("AppID/_platforms/", StringComparison.Ordinal)
                     && path.EndsWith("/platform-restoration.json", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = restorationPath[..^"/platform-restoration.json".Length];
            var folderSegments = folder.Split('/');
            if (!IsNativePlatformGameFolder(folderSegments, 4)) continue;
            var restorationJson = await ReadRemoteTextAsync(token, target, headSha, restorationPath, cancellationToken).ConfigureAwait(false);
            if (restorationJson is null) continue;
            string platform;
            string nativeGameId;
            string identity;
            string? configuredSourceId;
            try
            {
                using var restorationDocument = JsonDocument.Parse(restorationJson);
                var root = restorationDocument.RootElement;
                platform = root.GetProperty("platform").GetString() ?? string.Empty;
                nativeGameId = root.GetProperty("nativeGameId").GetString() ?? string.Empty;
                identity = root.GetProperty("identity").GetString() ?? string.Empty;
                configuredSourceId = root.TryGetProperty("configuredSourceId", out var configuredId)
                    ? configuredId.GetString()
                    : null;
                if (!PlatformGameIdentity.IsValidKey(identity)
                    || !string.Equals(identity, PlatformGameIdentity.CreateKey(platform, nativeGameId), StringComparison.Ordinal)
                    || !folderSegments[3].EndsWith("--" + identity.Split(':')[2][..16], StringComparison.Ordinal)) continue;
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
            {
                continue;
            }
            if (requestedIds is { Count: > 0 } && !requestedIds.Contains(identity)) continue;

            var infoPath = folder + "/game-info.json";
            var definitionsPath = folder + "/achievement-definitions.json";
            var progressPath = folder + "/achievements.json";
            var gameInfo = paths.Contains(infoPath)
                ? await ReadRemoteTextAsync(token, target, headSha, infoPath, cancellationToken).ConfigureAwait(false)
                : null;
            var definitions = paths.Contains(definitionsPath)
                ? await ReadRemoteTextAsync(token, target, headSha, definitionsPath, cancellationToken).ConfigureAwait(false)
                : null;
            var progress = paths.Contains(progressPath)
                ? await ReadRemoteTextAsync(token, target, headSha, progressPath, cancellationToken).ConfigureAwait(false)
                : "{}";
            if (string.IsNullOrWhiteSpace(definitions)) continue;

            var artwork = new List<RestoreItem>();

            var nativeIssues = new List<string>();
            var sourceAvailable = localOptions?.ConfiguredGameSources.Any(source =>
                string.Equals(source.Id, configuredSourceId, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(source.NativeGameId)
                    && string.Equals(source.Platform, platform, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(source.NativeGameId, nativeGameId, StringComparison.OrdinalIgnoreCase))) == true;
            var portableSourcePath = TryReadOptionalString(restorationJson, "sourcePath");
            var expandedSourcePath = PathSanitizer.Expand(portableSourcePath);
            if (!sourceAvailable || expandedSourcePath is null
                || (!File.Exists(expandedSourcePath) && !Directory.Exists(expandedSourcePath)))
                nativeIssues.Add("The achievement source folder is not configured or is unavailable; configure it on the Platforms page to read current native progress.");

            var planIndex = plans.FindIndex(plan => string.Equals(plan.RepositoryFolder, folder, StringComparison.Ordinal));
            var plan = planIndex >= 0
                ? plans[planIndex]
                : new RestorePlan(identity, headSha,
                    RestorationManifest.Create(identity, "json", null, null, [], folder), null, [], folder);
            plans.RemoveAll(existing => string.Equals(existing.RepositoryFolder, folder, StringComparison.Ordinal));
            plans.Add(plan with
            {
                AppId = identity,
                AchievementsJson = progress,
                NativePlatformRestorationJson = restorationJson,
                NativeGameInfoJson = gameInfo,
                NativeAchievementDefinitionsJson = definitions,
                NativeArtwork = artwork,
                Issues = plan.Issues.Concat(nativeIssues).Distinct(StringComparer.Ordinal).ToArray()
            });
        }

        // Steam AppID exports can restore into the AppID metadata folder; native exports stay session-only.
        foreach (var path in paths.Where(path => path.StartsWith("AppID/", StringComparison.Ordinal)
                     && path.EndsWith("/achievements.json", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var segments = path.Split('/');
            if (segments.Length != 3 || segments[0] != "AppID" || !AppIdValidator.IsValid(segments[1])) continue;
            var appId = segments[1];
            if (restoredAppIds.Contains(appId) || (requestedIds is { Count: > 0 } && !requestedIds.Contains(appId))) continue;
            var json = await ReadAchievementFileAsync(token, target, headSha, appId, cancellationToken).ConfigureAwait(false);
            if (json is null) continue;
            var manifest = RestorationManifest.Create(appId, "json", null, null, [], $"AppID/{appId}");
            plans.Add(new RestorePlan(appId, headSha, manifest, json, [], $"AppID/{appId}"));
        }

        return plans.OrderBy(plan => plan.RepositoryFolder, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Reads one file from the repository as raw bytes (streamed through a single base64 response).</summary>
    public async Task<byte[]?> ReadRestoreFileAsync(
        string token,
        GitHubSyncTarget target,
        string headSha,
        string repoPath,
        CancellationToken cancellationToken = default)
    {
        ValidateTarget(target);
        await VerifyTargetOwnerAsync(token, target, cancellationToken).ConfigureAwait(false);
        var path = $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/contents/{repoPath}?ref={Uri.EscapeDataString(headSha)}";
        using var response = await SendAsync(HttpMethod.Get, path, token, null, cancellationToken, allowNotFound: true).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        using var json = await GitHubDeviceFlowClient.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        if (GitHubDeviceFlowClient.OptionalString(root, "encoding") != "base64"
            || !root.TryGetProperty("content", out var content))
        {
            return null;
        }

        var encoded = GitHubDeviceFlowClient.RequiredString(root, "content").Replace("\n", "").Replace("\r", "");
        try { return Convert.FromBase64String(encoded); }
        catch (FormatException exception) { throw new GitHubApiException("A remote backup file is not valid Base64.", exception); }
    }

    private async Task<byte[]?> ReadRemoteBinaryAsync(
        string token,
        GitHubSyncTarget target,
        string commitSha,
        string relativePath,
        CancellationToken cancellationToken)
    {
        var path = $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/contents/{EscapePath(relativePath)}?ref={Uri.EscapeDataString(commitSha)}";
        using var response = await SendAsync(HttpMethod.Get, path, token, null, cancellationToken, allowNotFound: true).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        using var json = await GitHubDeviceFlowClient.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        var root = json.RootElement;
        if (GitHubDeviceFlowClient.OptionalString(root, "type") != "file")
            throw new GitHubApiException("A repository artwork path is not a regular file.");
        if (GitHubDeviceFlowClient.OptionalString(root, "encoding") != "base64")
            throw new GitHubApiException("GitHub returned unsupported artwork encoding or a file too large to compare safely.");
        var encoded = GitHubDeviceFlowClient.RequiredString(root, "content").Replace("\n", "").Replace("\r", "");
        try { return Convert.FromBase64String(encoded); }
        catch (FormatException exception) { throw new GitHubApiException("GitHub returned invalid Base64 artwork.", exception); }
    }

    private async Task<string?> ReadRemoteTextAsync(
        string token,
        GitHubSyncTarget target,
        string commitSha,
        string relativePath,
        CancellationToken cancellationToken)
    {
        var path = $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/contents/{relativePath}?ref={Uri.EscapeDataString(commitSha)}";
        using var response = await SendAsync(HttpMethod.Get, path, token, null, cancellationToken, allowNotFound: true);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        using var json = await GitHubDeviceFlowClient.ReadJsonAsync(response, cancellationToken);
        var root = json.RootElement;
        if (GitHubDeviceFlowClient.OptionalString(root, "encoding") != "base64"
            || !root.TryGetProperty("content", out var content))
        {
            return null;
        }

        var encoded = GitHubDeviceFlowClient.RequiredString(root, "content").Replace("\n", "").Replace("\r", "");
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(encoded)); }
        catch (FormatException exception) { throw new GitHubApiException("A remote backup file is not valid Base64.", exception); }
    }

    private static RestorationManifest BuildAchievementRestorationManifest(string appId, string? existingJson)
    {
        var repositoryFolder = $"AppID/{appId}";
        var metadataPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AchievementSync", "metadata", appId, "achievements.json");
        var existing = RestorationManifest.FromJson(existingJson);
        if (existing is null)
        {
            return RestorationManifest.Create(appId, "json", PathSanitizer.Sanitize(metadataPath),
                "achievements.json", [], repositoryFolder);
        }

        return existing with
        {
            AppId = appId,
            AchievementFormat = string.IsNullOrWhiteSpace(existing.AchievementFormat) ? "json" : existing.AchievementFormat,
            AchievementSourcePath = string.IsNullOrWhiteSpace(existing.AchievementSourcePath)
                ? PathSanitizer.Sanitize(metadataPath)
                : existing.AchievementSourcePath,
            AchievementSourceName = string.IsNullOrWhiteSpace(existing.AchievementSourceName)
                ? "achievements.json"
                : existing.AchievementSourceName,
            Saves = existing.Saves ?? [],
            RepositoryFolder = repositoryFolder
        };
    }

    private static string? TryReadOptionalString(string json, string propertyName)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty(propertyName, out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException) { return null; }
    }

    private static readonly HttpMethod GetMethod = HttpMethod.Get;
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(12)];

    /// <summary>
    /// Reads a save file for upload. A running game (or a cloud-sync client) often still has the file open for
    /// writing; the default share mode would make that a sharing violation, so allow other writers and deleters.
    /// </summary>
    private static async Task<byte[]> ReadSaveFileBytesAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    /// <summary>Classify an exception as transient (eligible for retry).</summary>
    private static bool IsTransient(Exception exception)
    {
        // HttpRequestException wraps IOException / SocketException; 5xx / 429 / 408 all surface as ApiException here handled inside SendAsync.
        return exception is HttpRequestException or IOException or InvalidOperationException
            or TaskCanceledException or TimeoutException or System.Net.Sockets.SocketException
            or GitHubRateLimitException;
    }

    private async Task<string> CreateBlobAsync(string token, GitHubSyncTarget target, string content, string encoding, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt <= RetryDelays.Length; attempt++)
        {
            try
            {
                using var blobResponse = await SendAsync(HttpMethod.Post,
                    $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/blobs",
                    token,
                    new { content, encoding },
                    cancellationToken).ConfigureAwait(false);
                using var blob = await GitHubDeviceFlowClient.ReadJsonAsync(blobResponse, cancellationToken).ConfigureAwait(false);
                return GitHubDeviceFlowClient.RequiredString(blob.RootElement, "sha");
            }
            catch (Exception exception) when (IsTransient(exception) && !cancellationToken.IsCancellationRequested)
            {
                lastError = exception;
                if (attempt >= RetryDelays.Length) break;
                await Task.Delay(RetryDelays[attempt], cancellationToken).ConfigureAwait(false);
            }
        }

        throw new GitHubApiException($"GitHub could not finish a file upload after retrying. Completed files remain backed up; retry the save backup. Last error: {lastError?.GetType().Name ?? "unknown"}.");
    }

    private async Task<string?> ReadAchievementFileAsync(
        string token,
        GitHubSyncTarget target,
        string commitSha,
        string appId,
        CancellationToken cancellationToken)
    {
        var path = $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/contents/AppID/{appId}/achievements.json?ref={Uri.EscapeDataString(commitSha)}";
        using var response = await SendAsync(HttpMethod.Get, path, token, null, cancellationToken, allowNotFound: true);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        using var json = await GitHubDeviceFlowClient.ReadJsonAsync(response, cancellationToken);
        var root = json.RootElement;
        if (GitHubDeviceFlowClient.OptionalString(root, "encoding") != "base64"
            || GitHubDeviceFlowClient.OptionalString(root, "type") != "file")
            throw new GitHubApiException("A remote achievement path is not a regular Base64 file.");
        var encoded = GitHubDeviceFlowClient.RequiredString(root, "content").Replace("\n", "").Replace("\r", "");
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(encoded)); }
        catch (FormatException exception) { throw new GitHubApiException("A remote achievement file is not valid Base64.", exception); }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string relativePath,
        string token,
        object? body,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("GitHub authorization is required.", nameof(token));
        using var request = new HttpRequestMessage(method, new Uri(ApiBase, relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.ParseAdd("AchievementSync/1.0.0");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode && !(allowNotFound && response.StatusCode == HttpStatusCode.NotFound))
        {
            var status = (int)response.StatusCode;
            var requestId = response.Headers.TryGetValues("X-GitHub-Request-Id", out var requestIds)
                ? requestIds.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                : null;
            requestId = SanitizeRequestId(requestId);
            TimeSpan? retryAfter = null;
            if (response.Headers.RetryAfter is { } retryHeader)
            {
                if (retryHeader.Delta is { } retryDelta) retryAfter = retryDelta;
                else if (retryHeader.Date is { } retryDate) retryAfter = retryDate - DateTimeOffset.UtcNow;
            }
            var isRateLimited = status == 429;
            if (status == 403)
            {
                // GitHub reports secondary (burst) rate limits as HTTP 403, so look at the body as well.
                try
                {
                    var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    isRateLimited = retryAfter is not null
                        || errorBody.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
                        || errorBody.Contains("abuse detection", StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException) { }
            }
            response.Dispose();
            if (isRateLimited)
                throw new GitHubRateLimitException(
                    "GitHub is temporarily rate limiting these requests. Wait a minute, then retry.", retryAfter);
            if (status == 409 || status == 422)
                throw new GitHubConcurrentUpdateException("GitHub rejected the update because the branch changed or the repository no longer matches the preview. Refresh and preview again.");
            if (status == 401)
            {
                var requestReference = requestId is null ? string.Empty : $" Request reference: {requestId}.";
                var endpoint = GetSafeEndpointName(relativePath);
                if (endpoint == "user profile access")
                    throw new GitHubAuthorizationException(
                        $"GitHub rejected the saved sign-in during {method.Method} {endpoint} (HTTP 401). Connect again and retry.{requestReference}");

                throw new GitHubApiException(
                    $"GitHub rejected repository access during {method.Method} {endpoint} (HTTP 401). The saved credential was kept. Confirm OAuth granted public_repo access or the fine-grained token has Contents: read and write access to the selected repository.{requestReference}");
            }
            if (status == 403)
                throw new GitHubApiException("GitHub denied this request. Check that your account can write public repositories and that the selected repository is public.");
            if (status == 404)
                throw new GitHubApiException("GitHub could not find the selected repository or branch. Check the owner, repository name, and branch.");
            throw new GitHubApiException($"GitHub returned HTTP {status}. Check repository access and try again.");
        }
        return response;
    }

    private static string GetSafeEndpointName(string relativePath)
    {
        if (relativePath.Contains("/git/blobs", StringComparison.OrdinalIgnoreCase)) return "git blob upload";
        if (relativePath.Contains("/git/trees", StringComparison.OrdinalIgnoreCase)) return "git tree update";
        if (relativePath.Contains("/git/commits", StringComparison.OrdinalIgnoreCase)) return "git commit update";
        if (relativePath.Contains("/git/refs", StringComparison.OrdinalIgnoreCase)
            || relativePath.Contains("/git/ref/", StringComparison.OrdinalIgnoreCase)) return "git reference update";
        if (relativePath.Contains("/contents/", StringComparison.OrdinalIgnoreCase)) return "repository content access";
        if (relativePath.Equals("user", StringComparison.OrdinalIgnoreCase)
            || relativePath.EndsWith("/user", StringComparison.OrdinalIgnoreCase)) return "user profile access";
        if (relativePath.StartsWith("repos/", StringComparison.OrdinalIgnoreCase)) return "repository access";
        return "GitHub API request";
    }

    private static string? SanitizeRequestId(string? requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return null;
        var safe = new string(requestId.Where(character => char.IsAsciiLetterOrDigit(character) || character == '-').Take(64).ToArray());
        return safe.Length == 0 ? null : safe;
    }

    private static void EnsureGitBlobWriteToken(string token)
    {
        if (!IsFineGrainedPersonalAccessToken(token))
            throw new GitHubApiException(GitHubWriteCredentialRequirement);
    }

    private static int CountAchievements(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().Count();
    }

    public static void ValidateExportFilePath(string relativePath, string appId)
    {
        if (PlatformGameIdentity.IsValidKey(appId))
        {
            if (!IsSafeRepositoryRelativePath(relativePath))
                throw new InvalidDataException("A native platform export contained an invalid repository path.");
            var identityParts = appId.Split(':');
            var segments = relativePath.Split('/');
            var expectedHashPrefix = "--" + identityParts[2][..16];
            var validIdentity = segments.Length >= 5
                && segments[0] == "AppID" && segments[1] == "_platforms"
                && string.Equals(segments[2], identityParts[1], StringComparison.Ordinal)
                && segments[3].EndsWith(expectedHashPrefix, StringComparison.Ordinal)
                && IsSafeRepositorySegment(segments[2]) && IsSafeRepositorySegment(segments[3]);
            var validMetadataFile = segments.Length == 5
                && segments[4] is "game-info.json" or "achievement-definitions.json" or "achievements.json" or "platform-restoration.json" or "restoration-manifest.json";
            var validArtworkFile = segments.Length >= 6 && segments[4] == "artwork"
                && segments.Skip(5).All(IsSafeRepositoryFileSegment);
            var validNativeSaveFile = segments.Length >= 6 && segments[4] == "save"
                && segments.Skip(5).All(IsSafeRepositoryFileSegment);
            if (validIdentity && (validMetadataFile || validArtworkFile || validNativeSaveFile)) return;
            throw new InvalidDataException("A native platform export must remain inside its platform-and-game-specific folder.");
        }

        if (string.IsNullOrEmpty(appId) || !appId.All(char.IsAsciiDigit))
            throw new InvalidDataException("A sync preview contained a path outside AppID/<numeric id>/achievements.json.");

        var prefix = $"AppID/{appId}/";
        if (!relativePath.StartsWith(prefix, StringComparison.Ordinal) || relativePath.Contains("..", StringComparison.Ordinal))
            throw new InvalidDataException("A sync preview contained a path outside AppID/<numeric id>/achievements.json.");

        var filename = relativePath[prefix.Length..];
        if (string.Equals(filename, "achievements.json", StringComparison.Ordinal))
            return;
        if (string.Equals(filename, "blacklist", StringComparison.OrdinalIgnoreCase))
            return;
        if (filename.EndsWith(".platform", StringComparison.OrdinalIgnoreCase)
            && filename.Length > ".platform".Length
            && filename[..^".platform".Length].All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
            return;

        throw new InvalidDataException($"A sync preview contained an unexpected file name: {filename}");
    }

    private static void ValidateChange(GitHubSyncChange change)
    {
        ValidateExportFilePath(change.RelativePath, change.AppId);
        if (change.ProposedBytes is null && change.RelativePath.EndsWith("achievements.json", StringComparison.Ordinal))
        {
            _ = AchievementJsonMerge.Merge(change.ProposedJson, change.ExistingJson);
        }
    }

    private static string RefPath(GitHubSyncTarget target) =>
        $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/ref/heads/{target.Branch}";

    private static string UpdateRefPath(GitHubSyncTarget target) =>
        $"repos/{Escape(target.Owner)}/{Escape(target.Repository)}/git/refs/heads/{target.Branch}";

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static void ValidateBackupFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !IsSafeRepositoryRelativePath(folder))
            throw new InvalidDataException("A backup folder contained an invalid repository path.");

        var segments = folder.Split('/');
        var validAppId = segments.Length == 2
            && segments[0] == "AppID"
            && AppIdValidator.IsValid(segments[1]);
        var validUnmappedPlatformSave = segments.Length == 5
            && segments[0] == "AppID"
            && segments[1] == "_platforms"
            && segments.Skip(2).All(IsSafeRepositorySegment);
        var validNativePlatformGame = IsNativePlatformGameFolder(segments, 4);
        var validPlatformSave = segments.Length == 4
            && segments[0] == "PlatformSave"
            && segments.Skip(1).All(IsSafeRepositorySegment);
        if (!validAppId && !validNativePlatformGame && !validUnmappedPlatformSave && !validPlatformSave)
            throw new InvalidDataException("A backup folder must be AppID/<id>, AppID/_platforms/<platform>/<game>, an older platform-save path, or a legacy PlatformSave folder.");
    }

    private static bool IsNativePlatformGameFolder(string[] segments, int expectedLength) =>
        segments.Length == expectedLength && segments[0] == "AppID" && segments[1] == "_platforms"
        && segments.Skip(2).All(IsSafeRepositorySegment);

    private static bool IsNativePlatformGamePath(string[] segments) =>
        segments.Length >= 5 && segments[0] == "AppID" && segments[1] == "_platforms"
        && segments.Skip(2).Take(2).All(IsSafeRepositorySegment);

    private static bool IsSafeRepositoryRelativePath(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && !path.StartsWith("/", StringComparison.Ordinal)
        && !path.Contains('\\')
        && path.Split('/').All(IsSafeRepositoryFileSegment);

    private static bool IsSafeRepositoryFileSegment(string segment) =>
        !string.IsNullOrWhiteSpace(segment)
        && segment is not "." and not ".."
        && segment.All(character => !char.IsControl(character) && "<>:\"|?*".IndexOf(character) < 0);

    private static bool IsSafeRepositorySegment(string segment) =>
        !string.IsNullOrWhiteSpace(segment)
        && segment is not "." and not ".."
        && !segment.Contains("..", StringComparison.Ordinal)
        && segment.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    private static void ValidateTarget(GitHubSyncTarget target)
    {
        ValidateRepositoryName(target.Owner, nameof(target.Owner));
        ValidateRepositoryName(target.Repository, nameof(target.Repository));
        if (string.IsNullOrWhiteSpace(target.Branch)
            || target.Branch.StartsWith('/') || target.Branch.EndsWith('/')
            || target.Branch.Contains("..", StringComparison.Ordinal)
            || target.Branch.Contains("//", StringComparison.Ordinal)
            || target.Branch.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or '/')))
            throw new ArgumentException("The branch name is invalid.", nameof(target));
    }

    private static void ValidateRepositoryName(string name, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(name)
            || name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')))
            throw new ArgumentException("Use a GitHub owner or repository name, not a URL.", parameterName);
    }
}

public sealed record GitHubAccount(string Login, string? DisplayName, string? AvatarUrl, IReadOnlySet<string> OAuthScopes)
{
    public bool HasPublicRepositoryAccess => OAuthScopes.Contains("public_repo") || OAuthScopes.Contains("repo");
    public bool HasRepositoryWriteAccess => HasPublicRepositoryAccess;
}
public sealed record GitHubRepository(string FullName, string DefaultBranch, bool CanPush, bool IsPrivate);
public sealed record GitHubSyncTarget(string Owner, string Repository)
{
    // Retain the old constructor for source compatibility, but ignore any stale branch value.
    public GitHubSyncTarget(string Owner, string Repository, string Branch) : this(Owner, Repository) { }

    public string Branch => GitHubRepositorySetupService.DataBranch;
}
public sealed record GitHubSyncChange(
    string RelativePath,
    string AppId,
    string? ExistingJson,
    string ProposedJson,
    int AchievementCount,
    int NewUnlockCount,
    byte[]? ProposedBytes = null);
public sealed record GitHubSyncPreview(GitHubSyncTarget Target, string BaseCommitSha, string BaseTreeSha, IReadOnlyList<GitHubSyncChange> Changes);
public sealed record GitHubPushResult(bool Pushed, string? CommitUrl, int UpdatedFiles, int NewUnlocks);
public class GitHubApiException(string message, Exception? innerException = null) : Exception(message, innerException);
public sealed class GitHubConcurrentUpdateException(string message) : GitHubApiException(message);
public sealed class GitHubRateLimitException(string message, TimeSpan? retryAfter = null) : GitHubApiException(message)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
