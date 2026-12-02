using AchievementSync.Core.Synchronization;

namespace AchievementSync.Core.Settings;

/// <summary>Associates repository settings with the verified GitHub login that owns them.</summary>
public static class GitHubAccountDestination
{
    public static bool ApplyVerifiedAccount(AppSettings settings, GitHubAccount account)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(account);
        settings.GitHubRepositoryPreferences ??= new Dictionary<string, GitHubRepositoryPreference>(StringComparer.OrdinalIgnoreCase);
        var previousLogin = settings.GitHubLogin?.Trim() ?? string.Empty;
        var changed = !string.Equals(previousLogin, account.Login, StringComparison.OrdinalIgnoreCase);
        if (changed)
        {
            SaveCurrent(settings);
            if (TryGetPreference(settings.GitHubRepositoryPreferences, account.Login, out var preference)
                && string.Equals(preference.Owner, account.Login, StringComparison.OrdinalIgnoreCase))
            {
                settings.GitHubOwner = preference.Owner;
                settings.GitHubRepository = preference.Repository;
                settings.GitHubBranch = preference.Branch;
            }
            else
            {
                settings.GitHubOwner = account.Login;
                settings.GitHubRepository = "achievement-viewer";
                settings.GitHubBranch = "user";
            }
        }
        else if (!string.Equals(settings.GitHubOwner, account.Login, StringComparison.OrdinalIgnoreCase))
        {
            // Migrate stale/developer-owned destinations. Preserve only the repo name as an
            // advanced preference; every operation still validates that repo under this user.
            settings.GitHubOwner = account.Login;
        }

        settings.GitHubRepository = string.IsNullOrWhiteSpace(settings.GitHubRepository)
            ? "achievement-viewer" : settings.GitHubRepository.Trim();
        settings.GitHubBranch = string.IsNullOrWhiteSpace(settings.GitHubBranch)
            ? "user" : settings.GitHubBranch.Trim();
        settings.GitHubLogin = account.Login;
        SaveCurrent(settings);
        return changed;
    }

    public static void SaveCurrent(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.GitHubLogin)
            || string.IsNullOrWhiteSpace(settings.GitHubOwner)
            || !string.Equals(settings.GitHubLogin, settings.GitHubOwner, StringComparison.OrdinalIgnoreCase))
            return;

        settings.GitHubRepositoryPreferences ??= new Dictionary<string, GitHubRepositoryPreference>(StringComparer.OrdinalIgnoreCase);
        var key = settings.GitHubRepositoryPreferences.Keys.FirstOrDefault(value =>
            string.Equals(value, settings.GitHubLogin, StringComparison.OrdinalIgnoreCase)) ?? settings.GitHubLogin;
        settings.GitHubRepositoryPreferences[key] = new GitHubRepositoryPreference
        {
            Owner = settings.GitHubOwner,
            Repository = settings.GitHubRepository,
            Branch = settings.GitHubBranch
        };
    }

    private static bool TryGetPreference(
        IReadOnlyDictionary<string, GitHubRepositoryPreference> preferences,
        string login,
        out GitHubRepositoryPreference preference)
    {
        var pair = preferences.FirstOrDefault(pair => string.Equals(pair.Key, login, StringComparison.OrdinalIgnoreCase));
        preference = pair.Value!;
        return pair.Value is not null;
    }
}
