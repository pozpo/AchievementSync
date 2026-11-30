using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
using AchievementSync.Core.Models;
using AchievementSync.Core.Metadata;
using AchievementSync.Core.Scanning;
using AchievementSync.Core.Tracking;
using AchievementSync.Desktop.Services;

namespace AchievementSync.Desktop.ViewModels;

public sealed class GameCardViewModel(GameProfile profile) : INotifyPropertyChanged
{
    private GameProfile _profile = profile;
    private string? _metadataTitle;
    private string? _manualTitle;
    private BitmapImage? _artwork;
    private bool _includesViewerProgress;
    private GamePlaytimeSnapshot _playtime = new(profile.Identity, TimeSpan.Zero, null, null, [], 0);

    public GameProfile Profile => _profile;
    public string AppId => Profile.AppId;
    public string Identity => Profile.Identity;
    public string IdentityLabel => Profile.IsNativePlatformGame
        ? $"{Profile.Platform?.ToUpperInvariant()} · {Profile.NativeGameId}"
        : $"APPID {Profile.AppId}";
    public string Title => _manualTitle ?? _metadataTitle ?? Profile.Title ?? (Profile.IsNativePlatformGame ? Profile.NativeGameId! : $"AppID {Profile.AppId}");
    public string CoverMark => Profile.IsNativePlatformGame
        ? (Profile.Platform?.Length >= 3 ? Profile.Platform[..3].ToUpperInvariant() : Profile.Platform?.ToUpperInvariant() ?? "NAT")
        : Profile.AppId.Length >= 3 ? Profile.AppId[^3..] : Profile.AppId;
    public BitmapImage? Artwork => _artwork;
    public Visibility FallbackVisibility => _artwork is null ? Visibility.Visible : Visibility.Collapsed;
    public int UnlockedCount => Profile.UnlockedCount;
    public int? TotalCount => Profile.TotalCount;
    public double Progress => Profile.CompletionPercent ?? 0;
    public bool HasMeasurableProgress => Profile.CompletionPercent.HasValue;
    public string ProgressText => Profile.CompletionPercent is { } percentage
        ? $"{percentage:0.#}%"
        : Profile.TotalCount.HasValue
            ? $"{Profile.UnlockedCount} / {Profile.TotalCount} achievements unlocked"
            : Profile.UnlockedCount > 0
                ? $"{Profile.UnlockedCount} unlocked"
                : "No unlocks recorded · total unknown";
    public string AchievementCountText => Profile.TotalCount is { } total
        ? $"{Profile.UnlockedCount} / {total} achievements unlocked"
        : Profile.KnownStateCount > 0
            ? $"{Profile.UnlockedCount} unlocked · total unknown"
            : "No unlocks recorded · total unknown";
    public string RecentAchievementText => Profile.LatestUnlocked is { } latest
        ? $"Last unlocked: {latest.DisplayName ?? latest.ApiName}"
        : "No unlock time recorded";
    public string SourceCountText => Profile.SourceFiles.Count > 1
        ? _includesViewerProgress
            ? "Local profiles merged with public viewer progress"
            : $"Merged from {Profile.SourceFiles.Count} profiles"
        : _includesViewerProgress
            ? "Public viewer progress"
            : "Local achievement profile";
    public string PlaytimeText => _playtime.IsRunning
        ? $"Playing · {PlaytimeFormatter.Format(_playtime.TotalPlaytime)}"
        : $"Played {PlaytimeFormatter.Format(_playtime.TotalPlaytime)}";
    public Visibility PlaytimeVisibility => _playtime.ExecutablePaths.Count > 0 || _playtime.TotalPlaytime > TimeSpan.Zero || _playtime.IsRunning
        ? Visibility.Visible
        : Visibility.Collapsed;
    public string LastPlayedText => _playtime.LastPlayedUtc is { } lastPlayed
        ? $"Last played {lastPlayed.ToLocalTime():MMM d, h:mm tt}"
        : "Not played yet";
    public string CurrentSessionText => _playtime.IsRunning
        ? $"Current session {PlaytimeFormatter.Format(_playtime.CurrentSessionDuration(DateTimeOffset.UtcNow))}"
        : "Not currently running";
    public string ExecutableAssociationText => _playtime.ExecutablePaths.Count switch
    {
        0 => "No game executable linked",
        1 => Path.GetFileName(_playtime.ExecutablePaths[0]),
        _ => $"{_playtime.ExecutablePaths.Count} game executables linked"
    };
    public IReadOnlyList<string> ExecutablePaths => _playtime.ExecutablePaths;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void ApplyCatalog(ParsedProfile catalog)
    {
        _profile = ProfileMerger.EnrichWithCatalog(Profile, catalog);
        if (string.IsNullOrWhiteSpace(_metadataTitle) && !string.IsNullOrWhiteSpace(catalog.Title))
        {
            _metadataTitle = catalog.Title;
            OnPropertyChanged(nameof(Title));
        }
        OnPropertyChanged(nameof(Profile));
        OnPropertyChanged(nameof(UnlockedCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(HasMeasurableProgress));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(AchievementCountText));
        OnPropertyChanged(nameof(RecentAchievementText));
        OnPropertyChanged(nameof(SourceCountText));
    }

    public void ApplyViewerProgress(ParsedProfile progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (!string.Equals(progress.AppId, AppId, StringComparison.Ordinal)) return;

        var local = new ParsedProfile(
            Profile.AppId,
            "Merged local profiles",
            Profile.SourceFiles.FirstOrDefault() ?? $"local://AppID/{Profile.AppId}",
            DateTimeOffset.UtcNow,
            Profile.Achievements,
            Profile.HasCompleteCatalog,
            Profile.Title,
            Profile.UnlistedAchievementsAreLocked,
            Profile.DeclaredAchievementTotal);
        var viewerProgress = progress with { HasCompleteCatalog = false, UnlistedAchievementsAreLocked = true };
        var merged = ProfileMerger.Merge([local, viewerProgress]).Single();
        _profile = merged with
        {
            SourceFiles = Profile.SourceFiles
                .Append(progress.FilePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
        _includesViewerProgress = true;
        OnPropertyChanged(nameof(Profile));
        OnPropertyChanged(nameof(UnlockedCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(HasMeasurableProgress));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(AchievementCountText));
        OnPropertyChanged(nameof(RecentAchievementText));
        OnPropertyChanged(nameof(SourceCountText));
    }

    public void ApplyLocalProfileUpdate(GameProfile localProfile)
    {
        if (!string.Equals(localProfile.AppId, AppId, StringComparison.Ordinal)) return;
        var existing = new ParsedProfile(
            Profile.AppId,
            "Current library profile",
            Profile.SourceFiles.FirstOrDefault() ?? $"local://AppID/{Profile.AppId}",
            DateTimeOffset.UtcNow,
            Profile.Achievements,
            Profile.HasCompleteCatalog,
            Profile.Title,
            Profile.UnlistedAchievementsAreLocked,
            Profile.DeclaredAchievementTotal);
        var local = new ParsedProfile(
            localProfile.AppId,
            "Updated local profiles",
            string.Join(";", localProfile.SourceFiles),
            DateTimeOffset.UtcNow,
            localProfile.Achievements,
            localProfile.HasCompleteCatalog,
            localProfile.Title,
            localProfile.UnlistedAchievementsAreLocked,
            localProfile.DeclaredAchievementTotal);
        _profile = ProfileMerger.Merge([existing, local]).Single() with
        {
            SourceFiles = Profile.SourceFiles
                .Union(localProfile.SourceFiles, StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
        OnPropertyChanged(nameof(Profile));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(UnlockedCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(HasMeasurableProgress));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(AchievementCountText));
        OnPropertyChanged(nameof(RecentAchievementText));
        OnPropertyChanged(nameof(SourceCountText));
    }

    public void ApplyIdentifiedMetadata(SteamGameMetadata metadata)
    {
        if (!string.Equals(metadata.AppId, AppId, StringComparison.Ordinal)) return;
        if (string.IsNullOrWhiteSpace(_metadataTitle) && !string.IsNullOrWhiteSpace(metadata.Name))
        {
            _metadataTitle = metadata.Name;
            OnPropertyChanged(nameof(Title));
        }
    }

    public void ApplyManualTitle(string? title)
    {
        _manualTitle = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        OnPropertyChanged(nameof(Title));
    }

    public void ApplyPlaytime(GamePlaytimeSnapshot playtime)
    {
        if (!string.Equals(playtime.AppId, Identity, StringComparison.Ordinal)) return;
        var previous = _playtime;
        var nowUtc = DateTimeOffset.UtcNow;
        var sameExecutablePaths = previous.ExecutablePaths.SequenceEqual(
            playtime.ExecutablePaths, StringComparer.OrdinalIgnoreCase);
        _playtime = playtime;

        if (previous.IsRunning != playtime.IsRunning
            || DisplayMinutes(previous.TotalPlaytime) != DisplayMinutes(playtime.TotalPlaytime))
            OnPropertyChanged(nameof(PlaytimeText));
        if (IsPlaytimeVisible(previous) != IsPlaytimeVisible(playtime))
            OnPropertyChanged(nameof(PlaytimeVisibility));
        if (previous.LastPlayedUtc != playtime.LastPlayedUtc)
            OnPropertyChanged(nameof(LastPlayedText));
        if (previous.IsRunning != playtime.IsRunning
            || CurrentSessionMinutes(previous, nowUtc) != CurrentSessionMinutes(playtime, nowUtc))
            OnPropertyChanged(nameof(CurrentSessionText));
        if (!sameExecutablePaths)
        {
            OnPropertyChanged(nameof(ExecutableAssociationText));
            OnPropertyChanged(nameof(ExecutablePaths));
        }
    }

    public void ApplyPlatformProfileUpdate(GameProfile profile)
    {
        if (!Profile.IsNativePlatformGame || !string.Equals(profile.Identity, Identity, StringComparison.Ordinal)) return;
        _profile = profile;
        OnPropertyChanged(nameof(Profile));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(IdentityLabel));
        OnPropertyChanged(nameof(CoverMark));
        OnPropertyChanged(nameof(UnlockedCount));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(HasMeasurableProgress));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(AchievementCountText));
        OnPropertyChanged(nameof(RecentAchievementText));
        OnPropertyChanged(nameof(SourceCountText));
    }

    private static long DisplayMinutes(TimeSpan duration) => Math.Max(0, (long)Math.Floor(duration.TotalMinutes));

    private static long CurrentSessionMinutes(GamePlaytimeSnapshot playtime, DateTimeOffset nowUtc) =>
        playtime.CurrentSessionStartedAtUtc is { } started && nowUtc > started
            ? DisplayMinutes(nowUtc - started)
            : 0;

    private static bool IsPlaytimeVisible(GamePlaytimeSnapshot playtime) =>
        playtime.ExecutablePaths.Count > 0 || playtime.TotalPlaytime > TimeSpan.Zero || playtime.IsRunning;

    public void ApplyMetadata(CachedSteamMetadata metadata)
    {
        if (string.IsNullOrWhiteSpace(_metadataTitle) && !string.IsNullOrWhiteSpace(metadata.Name))
        {
            _metadataTitle = metadata.Name;
            OnPropertyChanged(nameof(Title));
        }

        // The public Store listing gives the full denominator, even when a local save contains
        // only a partial set of achievement definitions. This keeps progress measurable while
        // online catalog details are still being loaded.
        if (metadata.AchievementsTotal is { } steamTotal && steamTotal > 0)
        {
            var isComplete = Profile.HasCompleteCatalog || Profile.Achievements.Count == steamTotal;
            _profile = Profile with
            {
                HasCompleteCatalog = isComplete,
                DeclaredAchievementTotal = steamTotal
            };
            OnPropertyChanged(nameof(Profile));
            OnPropertyChanged(nameof(UnlockedCount));
            OnPropertyChanged(nameof(TotalCount));
            OnPropertyChanged(nameof(Progress));
            OnPropertyChanged(nameof(HasMeasurableProgress));
            OnPropertyChanged(nameof(ProgressText));
            OnPropertyChanged(nameof(AchievementCountText));
        }

        if (!string.IsNullOrWhiteSpace(metadata.ArtworkPath) && File.Exists(metadata.ArtworkPath))
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 460;
                image.UriSource = new Uri(metadata.ArtworkPath, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
                _artwork = image;
                OnPropertyChanged(nameof(Artwork));
                OnPropertyChanged(nameof(FallbackVisibility));
            }
            catch (Exception exception) when (exception is IOException or UriFormatException or NotSupportedException)
            {
                // The title can still be used when a cached image is incomplete or unsupported.
            }
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
