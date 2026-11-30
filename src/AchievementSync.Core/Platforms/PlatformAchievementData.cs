using System.Text.Json.Serialization;

namespace AchievementSync.Core.Platforms;

/// <summary>One achievement read from a platform source before it is converted to viewer JSON.</summary>
public sealed record PlatformAchievement(
    string Id,
    string? Name = null,
    string? Description = null,
    bool Earned = false,
    long EarnedTimeUnix = 0,
    string? IconPath = null,
    string? IconGrayPath = null,
    string? TrophyType = null,
    double? RarityPercent = null,
    bool Hidden = false,
    bool EarnedKnown = true);

/// <summary>A complete snapshot of one game's achievements on one platform.</summary>
public sealed record PlatformGameSnapshot(
    string Platform,
    string GameId,
    string? Title,
    string SourcePath,
    IReadOnlyList<PlatformAchievement> Achievements,
    string? Version = null)
{
    public string? InstallPath { get; init; }
    public string? SavePath { get; init; }
    public string? ResolvedSteamAppId { get; init; }
    public bool HasCompleteCatalog { get; init; }
    public string? DefinitionSourcePath { get; init; }
    public string? ProgressSourcePath { get; init; }
    public string? ConfiguredSourceId { get; init; }

    [JsonIgnore] public int UnlockedCount => Achievements.Count(item => item.EarnedKnown && item.Earned);

    [JsonIgnore] public bool HasKnownStates => Achievements.Count > 0;
}

/// <summary>Outcome of collecting one platform, including human-readable diagnostics.</summary>
public sealed record PlatformCollectResult(
    string Platform,
    IReadOnlyList<PlatformGameSnapshot> Games,
    IReadOnlyList<string> Messages)
{
    public bool Succeeded => Games.Count > 0;
}

/// <summary>Environment-tokenised paths and user-configured credentials a platform adapter may inspect.</summary>
public sealed class PlatformSourceOptions
{
    public string? SteamRoot { get; set; }
    public string? XblenRoot { get; set; }
    public string? XboxPcRoot { get; set; }
    public string? Xbox360Root { get; set; }
    public string? GfwlRoot { get; set; }
    public string? Rpcs3Root { get; set; }
    public string? Ps4Root { get; set; }
    public string? Ps5Root { get; set; }
    public string? XeniaRoot { get; set; }
    public string? EpicRoot { get; set; }
    public string? GogRoot { get; set; }
    public string? UplayRoot { get; set; }
    public string? UplayCacheRoot { get; set; }
    /// <summary>Opt-in RUNE Ubisoft Connect root (intentionally not populated by CreateDefault).</summary>
    public string? UplayRuneRoot { get; set; }
    public bool LumaPlayWatcherEnabled { get; set; }
    public string? EaRoot { get; set; }
    public string? RecompRoot { get; set; }
    public string? LadxhdRoot { get; set; }
    public string? LichiiRoot { get; set; }
    public string? EglantineRoot { get; set; }
    public string? Switch2RecompRoot { get; set; }
    public IReadOnlyList<ConfiguredPlatformGameSource> ConfiguredGameSources { get; set; } = [];

    public string? RetroAchievementsUser { get; set; }
    public string? RetroAchievementsApiKey { get; set; }

    // User-configured Microsoft Entra application & runtime Xbox Network token fields (held in Credential Manager).
    public string? XboxEntraClientId { get; set; }
    public string? XboxEntraTenantId { get; set; }
    public string? XboxXstsToken { get; set; }
    public string? XboxUhs { get; set; }
    public string? XboxXuid { get; set; }

    public PlatformSourceOptions ForConfiguredGameSource(ConfiguredPlatformGameSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var copy = (PlatformSourceOptions)MemberwiseClone();
        var path = Environment.ExpandEnvironmentVariables(source.SourcePath);
        switch (source.Platform.ToLowerInvariant())
        {
            case "steam": copy.SteamRoot = path; break;
            case "xbox": copy.XblenRoot = path; break;
            case "xboxpc": copy.XboxPcRoot = path; break;
            case "xbox360": copy.Xbox360Root = path; copy.XeniaRoot = path; break;
            case "gfwl": copy.GfwlRoot = path; break;
            case "playstation": copy.Rpcs3Root = path; copy.Ps4Root = path; copy.Ps5Root = path; break;
            case "gog": copy.GogRoot = path; break;
            case "epic": copy.EpicRoot = path; break;
            case "uplay": copy.UplayRoot = path; copy.UplayCacheRoot = path; copy.UplayRuneRoot = path; break;
            case "ea": copy.EaRoot = path; break;
            case "recomp": copy.RecompRoot = path; copy.LadxhdRoot = path; break;
            case "switch2": copy.LichiiRoot = path; copy.EglantineRoot = path; break;
            case "switch2recomp": copy.Switch2RecompRoot = path; break;
        }
        return copy;
    }

    /// <summary>Builds the defaults for this Windows user from well-known locations.</summary>
    public static PlatformSourceOptions CreateDefault()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        return new PlatformSourceOptions
        {
            SteamRoot = Path.Combine(programFilesX86, "Steam"),
            XblenRoot = Path.Combine(localAppData, "XLiveLessNess"),
            XboxPcRoot = Path.Combine(systemDrive, "XboxGames"),
            Xbox360Root = null,
            GfwlRoot = Path.Combine(localAppData, "Microsoft", "XLive"),
            Rpcs3Root = Path.Combine(roaming, "rpcs3"),
            Ps4Root = Path.Combine(roaming, "shadPS4"),
            Ps5Root = Path.Combine(localAppData, "kyty"),
            XeniaRoot = Path.Combine(localAppData, "Xenia"),
            EpicRoot = Path.Combine(roaming, "NemirtingasEpicEmu"),
            GogRoot = Path.Combine(localAppData, "GOG.com", "Galaxy", "Applications"),
            UplayRoot = Path.Combine(localAppData, "Ubisoft Game Launcher", "spool"),
            UplayCacheRoot = Path.Combine(localAppData, "Ubisoft Game Launcher", "cache", "achievements"),
            UplayRuneRoot = null,
            LumaPlayWatcherEnabled = false,
            EaRoot = Path.Combine(localAppData, "Electronic Arts", "EA Desktop", "Logs"),
            LadxhdRoot = Path.Combine(localAppData, "Zelda_LA", "achievements"),
            LichiiRoot = Path.Combine(roaming, "lichii"),
            EglantineRoot = Path.Combine(roaming, "eglantine"),
            Switch2RecompRoot = null,
            XboxEntraTenantId = "consumers"
        };
    }
}

/// <summary>A persisted, game-specific platform source. Paths are explicit user configuration.</summary>
public sealed record ConfiguredPlatformGameSource(
    string Id,
    string Platform,
    string SourcePath,
    string? NativeGameId = null,
    string? Title = null,
    string? InstallPath = null,
    string? SavePath = null);
