namespace AchievementSync.Core.Settings;

using System.Text.Json.Serialization;
using AchievementSync.Core.Platforms;

public sealed class AppSettings
{
    public Dictionary<string, bool> EnabledLocations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<CustomLocationPreference> CustomLocations { get; set; } = [];
    public Dictionary<string, string> ManualGameNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // Empty until an authenticated GitHub identity is verified. Never default to a developer account.
    public string GitHubOwner { get; set; } = string.Empty;
    public string GitHubRepository { get; set; } = "achievement-viewer";
    // The viewer website stays on main; AchievementSync data always belongs on user.
    // A setter is retained so legacy settings JSON can be read without preserving its value.
    public string GitHubBranch { get => "user"; set { } }
    public string GitHubLogin { get; set; } = string.Empty;
    public Dictionary<string, GitHubRepositoryPreference> GitHubRepositoryPreferences { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string GitHubDisplayName { get; set; } = string.Empty;
    public string GitHubAvatarUrl { get; set; } = string.Empty;
    public bool AchievementNotificationsEnabled { get; set; } = true;
    public bool PlaytimeNotificationsEnabled { get; set; } = true;
    public bool AutoBackupSavesAfterPlaytime { get; set; }
    public bool StartWithWindows { get; set; }
    public bool CompactModeEnabled { get; set; } = false;
    public bool AutoDetectActiveGameScreen { get; set; } = true;

    // Notification presentation and behaviour.
    public string NotificationPosition { get; set; } = "TopCenter";
    public int NotificationOffsetX { get; set; }
    public int NotificationOffsetY { get; set; }
    public bool NotificationSoundEnabled { get; set; } = true;
    public int NotificationSoundVolume { get; set; } = 70;
    public string NotificationSoundKind { get; set; } = "AchievementSync";
    public string NotificationSoundPath { get; set; } = string.Empty;
    public bool AutoSyncAfterUnlock { get; set; }

    // Platform source folders (environment-tokenised paths are accepted).
    public Dictionary<string, string> PlatformSourceRoots { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ConfiguredPlatformGameSource> ConfiguredGameSources { get; set; } = [];
    // User-configured Steam AppID overrides and platform blacklist
    public Dictionary<string, string> SteamAppIdOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> PlatformBlacklist { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // User-configured Microsoft Entra public-client ID for Xbox sign-in.
    public string XboxClientId { get; set; } = string.Empty;
    public bool LumaPlayWatcherEnabled { get; set; }
    // Platform login secrets are held in Windows Credential Manager. Keep only the RA account name here.
    public string RetroAchievementsUser { get; set; } = string.Empty;
    [JsonPropertyName("RetroAchievementsApiKey")]
    public string LegacyRetroAchievementsApiKey { get; set; } = string.Empty;
    [JsonPropertyName("EpicAccessToken")]
    public string LegacyEpicAccessToken { get; set; } = string.Empty;
    [JsonPropertyName("GogAccessToken")]
    public string LegacyGogAccessToken { get; set; } = string.Empty;
    // Achievement Enabler adapter archive root.
    public string EnablerAdaptersRoot { get; set; } = string.Empty;
}

public sealed class GitHubRepositoryPreference
{
    public string Owner { get; set; } = string.Empty;
    public string Repository { get; set; } = "achievement-viewer";
    public string Branch { get => "user"; set { } }
}

public sealed class CustomLocationPreference
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Custom folder";
    public string Path { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
}
