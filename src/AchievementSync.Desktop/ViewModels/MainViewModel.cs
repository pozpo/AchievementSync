using System.IO;
using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows;
using System.Diagnostics;
using System.Reflection;
using System.Net.Http;
using System.Text.Json;
using AchievementSync.Core.Models;
using AchievementSync.Core.Metadata;
using AchievementSync.Core.Parsing;
using AchievementSync.Core.Scanning;
using AchievementSync.Core.Scanning.PlatformAdapters;
using AchievementSync.Core.Settings;
using AchievementSync.Core.Synchronization;
using AchievementSync.Core.Tracking;
using AchievementSync.Core.Platforms;
using AchievementSync.Core.Enabler;
using AchievementSync.Desktop.Services;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace AchievementSync.Desktop.ViewModels;

public sealed record GameSessionEventArgs(GameCardViewModel Game, bool Started, TimeSpan SessionDuration, TimeSpan TotalPlaytime);

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly AchievementScanner _scanner = new();
    private readonly LocalAchievementMetadataCache _localMetadataCache;
    private readonly LocalAchievementCatalogCache _localCatalogCache;
    private readonly LocalMetadataGameLibrary _metadataGameLibrary;
    private readonly JsonAchievementParser _metadataProgressParser = new();
    private readonly PlatformAdapterRegistry _platformAdapters = new();
    private readonly SteamMetadataCache _metadataCache;
    private readonly SteamDbScreenshotCache _screenshotCache = new();
    private readonly SemaphoreSlim _metadataSlots = new(5, 5);
    private readonly SemaphoreSlim _viewerDataSlots = new(4, 4);
    private readonly HttpClient _viewerCatalogHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly ViewerGameInfoClient _viewerGameInfoClient;
    private readonly ViewerAchievementProgressClient _viewerProgressClient;
    private readonly SteamCommunityCatalogClient _steamCommunityCatalogClient = new();
    private readonly SettingsStore _settingsStore = new();
    private readonly HttpClient _githubHttpClient = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly GitHubDeviceFlowClient _githubDeviceFlow;
    private readonly GitHubAchievementSyncClient _githubSyncClient;
    private readonly GitHubRepositorySetupService _githubRepositorySetup;
    private CancellationTokenSource _githubOperations = new();
    private readonly SemaphoreSlim _githubRepositorySetupGate = new(1, 1);
    private readonly SteamAppIdResolver _platformSaveAppIdResolver = new(
        (title, token) => SteamDbAppIdLookup.LookupExactAppIdAsync(title, token));
    private readonly SemaphoreSlim _platformSaveAppIdResolverGate = new(1, 1);
    private readonly GitHubReleaseUpdateService _releaseUpdateService = new();
    private readonly WindowsCredentialTokenStore _githubTokenStore = new();
    private readonly WindowsCredentialTokenStore _retroAchievementsKeyStore = new("AchievementSync/Platforms/RetroAchievementsApiKey");
    private readonly WindowsCredentialTokenStore _xboxCredentialStore = new("AchievementSync/Platforms/XboxCredential");
    private readonly WindowsCredentialTokenStore _epicCredentialStore = new("AchievementSync/Platforms/EpicCredential"); // retained so Clear saved tokens removes credentials from earlier builds
    private readonly GameplaySessionTracker _gameplayTracker;
    private readonly AchievementUnlockTracker _unlockTracker;
    private readonly IStartupRegistration _startupRegistration;
    private readonly SemaphoreSlim _changedSourceGate = new(1, 1);

    private static readonly HashSet<string> SaveBackupAdapterPlatforms = new(StringComparer.OrdinalIgnoreCase)
    {
        "xbox", "gfwl", "xbox360", "playstation", "gog", "epic", "uplay", "ea",
        "recomp", "switch2", "switch2recomp"
    };
    private readonly SemaphoreSlim _saveBackupGate = new(1, 1);
    private readonly SemaphoreSlim _platformScanGate = new(1, 1);
    private readonly Dictionary<string, bool> _gameRunningStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _gameSessionStartedAt = new(StringComparer.Ordinal);
    private bool _playtimeBaselineInitialized;
    private IReadOnlyList<DiscoveredAchievementFile> _sourceFiles = [];
    private readonly bool _enableDiagnostics;
    private AppSettings _settings;
    private string _searchText = string.Empty;
    private string _scanStatus = "Loading your local achievement library";
    private string _lastScanText = "Not scanned yet";
    private string _currentPage = "Games";
    private bool _isScanning;
    private bool _scanRequestedDuringRun;
    private bool _isLibraryEmpty = true;
    private bool _isGameResultsEmpty = true;
    private int _totalGames;
    private int _totalKnownAchievements;
    private int _totalUnlocked;
    private string _completionText = "—";
    private string _completionCoverageText = "No games have measurable completion yet";
    private string _achievementTotalText = "—";
    private string _measurableGamesText = "0 games with measurable progress";
    private int _completedGames;
    private string _issueText = string.Empty;
    private string _previewStatus = "Connect GitHub, then build a preview. Nothing has been uploaded.";
    private ExportPreviewFileViewModel? _selectedExport;
    private string _githubStatus = string.Empty;
    private string _githubSetupStatus = "Sign in to set up your personal Achievement Viewer repository.";
    private string _githubViewerUrl = string.Empty;
    private bool _isGitHubSignedIn;
    private bool _isGitHubIdentityVerified;
    private bool _isGitHubRepositoryReady;
    private GitHubSyncPreview? _githubPreview;
    private readonly object _autoSyncGate = new();
    private readonly HashSet<string> _autoSyncPending = new(StringComparer.Ordinal);
    private bool _autoSyncRunning;
    private bool _isSignInRunning;
    private bool _isPushPreviewRunning;
    private bool _isPushRunning;
    private bool _isSyncAllRunning;
    private bool _isBackupRunning;
    private bool _isRestoreRunning;
    private int _backupFilesProcessed;
    private int _backupFilesTotal;
    private long _backupBytesProcessed;
    private long _backupBytesTotal;
    private string _backupStage = string.Empty;
    private string _bulkSyncStatus = "Sync all exports AppID achievement JSON and platform markers from configured local sources.";
    private string _autoSyncStatus = "Auto-sync is off. Enable it to push AppID files on genuine unlocks only.";
    private string _backupStatus = "Manual save backups require confirmation. Automatic backups are off.";
    private string _restoreStatus = "Restore save files and achievements from your repository. This overwrites local files only after you confirm.";
    private string _selectedGameFilter = "All games";
    private string _selectedGameSort = "Name";
    private string _startupStatus = "Windows startup is off.";
    private string _updateStatus = "AchievementSync checks GitHub releases when it starts.";
    private GitHubAppReleaseUpdate? _availableUpdate;
    private bool _isCheckingForUpdates;
    private bool _isDownloadingUpdate;
    private RelayCommand? _browseNotificationSoundCommand;
    private System.Windows.Media.Imaging.BitmapImage? _githubAvatarImage;

    // Platforms
    private readonly PlatformScanService _platformScanService = new();
    private readonly AchievementEnablerService _enablerService;
    internal AchievementEnablerService EnablerService => _enablerService;
    private PlatformSourceOptions _platformSourceOptions = PlatformSourceOptions.CreateDefault();
    private bool _isPlatformScanRunning;
    private string _platformScanStatus = "Platform scan not started.";
    private IReadOnlyList<PlatformRunStatus> _platformStatuses = [];
    private IReadOnlyList<PlatformGameSnapshot> _platformSnapshots = [];
    private string _platformCredentialStatus = "No platform API credentials saved.";
    private static readonly (string Key, string Label, string Description)[] PlatformRootDefinitions =
    [
        ("steam", "Steam", "Steam appcache stats and local achievement schemas."),
        ("xblen", "XLiveLessNess", "Local XLiveLessNess profile and title achievement data."),
        ("xboxpc", "Xbox PC", "Installed XboxGames or packaged GDK titles; account access is configured below."),
        ("xenia", "Xenia", "Xenia profile Content folder containing local GPD achievement files."),
        ("xbox360", "Xbox 360 Recomp", "Installed X360 recomp ports and their save/profile data."),
        ("gfwl", "Games for Windows LIVE", "Local GFWL profile and achievement files."),
        ("rpcs3", "RPCS3", "RPCS3 dev_hdd0 home trophy folders."),
        ("ps4", "shadPS4", "Modern trophy/Xml and per-user progress, plus legacy game_data trophy files."),
        ("ps5", "Kyty PS5", "Kyty emulator folder with extracted-game or registered _Trophies data."),
        ("epic", "Epic Games Store", "Local Nemirtingas Epic Emu achievements.json data only. This does not import or synchronize account-wide Epic Games achievements: Epic's documented public APIs do not provide a supported consumer account import, so there is no Epic sign-in."),
        ("gog", "GOG Galaxy", "Galaxy installed-game manifests and UniverseLAN achievement data."),
        ("uplay", "Ubisoft Connect spool", "Ubisoft spool database and local achievement state."),
        ("uplaycache", "Ubisoft Connect cache", "Cached Ubisoft achievement definitions used when the spool has no schema."),
        ("uplayrune", "Ubisoft RUNE saves (opt-in)", "RUNE achievements folder; this source is intentionally not enabled by default."),
        ("ea", "EA Desktop logs", "EA Desktop EADesktopVerbose.log and rotated .bak files."),
        ("recomp", "PS3 / PS4 Recomp ports", "PS3Recomp JSON and PS4 TROPHY.TRP/npbind.dat or decrypted XML, plus local icons/logs. Static launcher game_dir paths are read without running scripts."),
        ("ladxhd", "LADXHD install / saves", "LADXHD Data\\Achievements plus portable or local achievement progress."),
        ("lichii", "Lichii Switch 2 profile", "Nintendo Switch 2 profile saves under nand\\user\\save; optional achievements.json files only."),
        ("eglantine", "Eglantine / playDB-CNT Switch 2 profile", "Eglantine stores the save profile used by playDB-CNT launches; optional achievements.json files only."),
        ("switch2recomp", "Nintendo Switch 2 Recomp ports", "Recomp install roots with perfil\\save; optional achievements.json files only.")
    ];

    public MainViewModel() : this(null, null, readStoredCredential: true, enableDiagnostics: true)
    {
    }

    public MainViewModel(
        SteamMetadataCache? metadataCache,
        AppSettings? settings,
        bool readStoredCredential,
        bool enableDiagnostics,
        GameplaySessionTracker? gameplayTracker = null,
        AchievementUnlockTracker? unlockTracker = null,
        IStartupRegistration? startupRegistration = null)
    {
        _enableDiagnostics = enableDiagnostics;
        _settings = settings ?? _settingsStore.Load();
        _settings.GitHubRepositoryPreferences ??= new Dictionary<string, GitHubRepositoryPreference>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(_settings.GitHubRepository)) _settings.GitHubRepository = "achievement-viewer";
        _settings.GitHubBranch = "user";
        _settings.ConfiguredGameSources ??= [];
        _settings.ConfiguredGameSources = _settings.ConfiguredGameSources.Where(HasConfiguredGameSourceData).ToList();
        if (_settings.AutoBackupSavesAfterPlaytime)
            _backupStatus = "Automatic save backup is enabled. Saves are uploaded only when a tracked play session ends.";
        MigrateLegacyPlatformCredentials();
        _platformSourceOptions = BuildPlatformSourceOptions();
        _enablerService = new AchievementEnablerService(
            string.IsNullOrWhiteSpace(_settings.EnablerAdaptersRoot) ? null : _settings.EnablerAdaptersRoot,
            MetadataRoot);
        _gameplayTracker = gameplayTracker ?? new GameplaySessionTracker();
        _unlockTracker = unlockTracker ?? new AchievementUnlockTracker();
        _startupRegistration = startupRegistration ?? new WindowsStartupRegistration();
        StartupStatus = _settings.StartWithWindows
            ? "AchievementSync will start minimized to the tray when you sign in."
            : "Windows startup is off.";
        if (_gameplayTracker.StorageIssue is { } playtimeStorageIssue && _enableDiagnostics)
        {
            AppLog.Warning($"Gameplay time data could not be loaded and will be kept untouched: {playtimeStorageIssue}.");
        }
        if (_unlockTracker.StorageIssue is { } unlockStorageIssue && _enableDiagnostics)
            AppLog.Warning($"Achievement notification history could not be loaded and will be kept untouched: {unlockStorageIssue}.");
        _metadataCache = metadataCache ?? new SteamMetadataCache();
        _localMetadataCache = new LocalAchievementMetadataCache(null, _platformAdapters);
        _localCatalogCache = new LocalAchievementCatalogCache(MetadataRoot, _settings.EnablerAdaptersRoot);
        _metadataGameLibrary = new LocalMetadataGameLibrary(MetadataRoot);

        _platformAdapters.Register(new SteamDataAdapter(_platformSourceOptions));

        // Register platform data adapters for the dedicated Platforms page
        _platformScanService.Register(new SteamDataAdapter(_platformSourceOptions));
        _platformScanService.Register(new XboxDataAdapter("xbox", "Xbox / Xbox PC (XBLessness)", includeGfwl: false));
        _platformScanService.Register(new XboxPcDataAdapter(_platformSourceOptions, _viewerCatalogHttp));
        _platformScanService.Register(new GfwlDataAdapter());
        _platformScanService.Register(new Xbox360DataAdapter());
        _platformScanService.Register(new PlayStationDataAdapter());
        _platformScanService.Register(new GogDataAdapter(_platformSourceOptions));
        _platformScanService.Register(new EpicDataAdapter(_platformSourceOptions));
        _platformScanService.Register(new UplayDataAdapter(_platformSourceOptions));
        _platformScanService.Register(new EaDesktopDataAdapter(_platformSourceOptions));
        _platformScanService.Register(new RecompDataAdapter(_platformSourceOptions));
        _platformScanService.Register(new Switch2EmulatorDataAdapter(_platformSourceOptions));
        _platformScanService.Register(new OcarinaRecompDataAdapter(_platformSourceOptions));
        _platformScanService.Register(new RetroAchievementsDataAdapter(_viewerCatalogHttp));

        PlatformStatuses = _platformScanService.Adapters.Select(adapter =>
        {
            var configuredSources = _settings.ConfiguredGameSources.Where(source =>
                string.Equals(source.Platform, adapter.Platform, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(source.SourcePath)).ToArray();
            var adapterAvailable = adapter.IsConfiguredFor(_platformSourceOptions);
            var configured = adapterAvailable || configuredSources.Length > 0;
            var available = adapterAvailable || configuredSources.Any(source =>
                Directory.Exists(Environment.ExpandEnvironmentVariables(source.SourcePath)));
            return new PlatformRunStatus(adapter.Platform, adapter.DisplayName, configured, adapter.ConfigurationHint,
                0, configured ? available ? "Ready to scan" : "Configured source is unavailable" : "Unavailable",
                IsAvailable: available);
        }).ToArray();

        PlatformSourceEntries = new ObservableCollection<PlatformSourceRootViewModel>(
            PlatformRootDefinitions.Select(definition => new PlatformSourceRootViewModel(
                definition.Key, definition.Label, definition.Description,
                GetPlatformRoot(_platformSourceOptions, definition.Key), UpdatePlatformSourceRoot)));
        ConfiguredGamePlatformNames = _platformScanService.Adapters.Select(adapter => adapter.Platform)
            .Where(platform => !string.Equals(platform, "steam", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        ConfiguredGameSources = new ObservableCollection<ConfiguredPlatformGameSourceViewModel>(
            _settings.ConfiguredGameSources.Select(source => new ConfiguredPlatformGameSourceViewModel(
                source, ConfiguredGamePlatformNames, OnConfiguredGameSourceChanged)));
        UpdatePlatformCredentialStatus();

        _viewerGameInfoClient = new ViewerGameInfoClient(_viewerCatalogHttp, cacheDirectory: Path.Combine(MetadataRoot, "ViewerCatalog"));
        _viewerProgressClient = new ViewerAchievementProgressClient(_viewerCatalogHttp, cacheDirectory: Path.Combine(MetadataRoot, "ViewerProgress"));
        _githubDeviceFlow = new GitHubDeviceFlowClient(_githubHttpClient);
        _githubSyncClient = new GitHubAchievementSyncClient(_githubHttpClient);
        _githubRepositorySetup = new GitHubRepositorySetupService(_githubHttpClient);
        Locations = new ObservableCollection<LocationOptionViewModel>(
            LocationCatalog.Build(_settings).Select(location => new LocationOptionViewModel(location, OnLocationChanged)));
        Games = new ObservableCollection<GameCardViewModel>();
        GamesView = CollectionViewSource.GetDefaultView(Games);
        GamesView.Filter = FilterGame;
        NavigationCommand = new RelayCommand(parameter => CurrentPage = parameter?.ToString() ?? "Games");
        AddConfiguredGameSourceCommand = new RelayCommand(_ => AddConfiguredGameSource());
        RemoveConfiguredGameSourceCommand = new RelayCommand(parameter => RemoveConfiguredGameSource(parameter as ConfiguredPlatformGameSourceViewModel));
        RemoveLocationCommand = new RelayCommand(parameter => RemoveLocation(parameter as LocationOptionViewModel));
        SignInToGitHubCommand = new AsyncCommand(SignInToGitHubAsync, () => CanStartGitHubSignIn);
        DisconnectGitHubCommand = new RelayCommand(_ => DisconnectGitHub());
        SetupGitHubRepositoryCommand = new AsyncCommand(SetupGitHubRepositoryAsync, () => CanSetupGitHubRepository);
        BuildGitHubPreviewCommand = new AsyncCommand(BuildGitHubPreviewAsync, () => CanBuildGitHubPreview);
        PushGitHubPreviewCommand = new AsyncCommand(() => PushGitHubPreviewAsync(), () => CanPushGitHubPreview);
        TestNotificationCommand = new RelayCommand(_ => TestNotificationRequested?.Invoke(this, EventArgs.Empty));
        PreviewNotificationSoundCommand = new RelayCommand(_ => UnlockSoundPlayer.TryPlay(true, _settings.NotificationSoundVolume, _settings.NotificationSoundKind, _settings.NotificationSoundPath));
        SyncAllMetadataCommand = new AsyncCommand(SyncAllMetadataAsync, () => CanSyncAll);
        BackupSavesCommand = new AsyncCommand(BackupSavesAsync, () => CanBackup);
        RestoreSavesCommand = new AsyncCommand(RestoreSavesAsync, () => CanRestore);
        CheckForUpdatesCommand = new AsyncCommand(CheckForUpdatesAsync, () => CanCheckForUpdates);
        InstallUpdateCommand = new AsyncCommand(DownloadAndInstallUpdateAsync, () => CanInstallUpdate);
        ScanPlatformCommand = new AsyncParameterCommand(
            parameter => ScanPlatformAsync(parameter?.ToString() ?? string.Empty),
            _ => CanScanPlatform);
        ClearBulkSyncReportCommand = new RelayCommand(_ => ClearBulkSyncReport());
        OpenMappingReviewCommand = new AsyncCommand(OpenMappingReviewAsync);
        OpenEnablerWizardCommand = new RelayCommand(_ => OpenEnablerWizard());
        OpenGameCommand = new RelayCommand(parameter =>
        {
            if (parameter is GameCardViewModel game)
            {
                GameRequested?.Invoke(this, game);
            }
        });

        try
        {
            _isGitHubSignedIn = readStoredCredential && GitHubStoredCredential.Parse(_githubTokenStore.Read()) is not null;
        }
        catch (Exception exception)
        {
            if (_enableDiagnostics) AppLog.Warning($"Could not read GitHub sign-in status from Windows Credential Manager: {exception.GetType().Name}.");
        }
        _githubStatus = _isGitHubSignedIn
            ? $"Connected as {_settings.GitHubLogin}. Preview changes before every push."
            : !HasGitHubOAuthClientId
                ? "OAuth sign-in is not configured in this build. Connect a fine-grained token with Contents read and write access."
                : "Connect your GitHub account and select your public achievement-viewer repository.";
        RefreshAutoSyncStatus();
        RefreshGitHubAvatar();
        if (_isGitHubSignedIn)
            _ = VerifySavedGitHubAccountAsync();
    }

    private void RefreshGitHubAvatar()
    {
        var url = IsGitHubSignedIn ? _settings.GitHubAvatarUrl : string.Empty;
        if (string.IsNullOrWhiteSpace(url)) { GitHubAvatarImage = null; return; }
        _ = LoadGitHubAvatarAsync(url);
    }

    private async Task LoadGitHubAvatarAsync(string url)
    {
        try
        {
            var image = await AchievementArtworkCache.GetAsync(url).ConfigureAwait(false);
            if (image is null || !IsGitHubSignedIn || !string.Equals(_settings.GitHubAvatarUrl, url, StringComparison.Ordinal)) return;
            await Application.Current!.Dispatcher.InvokeAsync(() => GitHubAvatarImage = image);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or NotSupportedException or ArgumentException or UnauthorizedAccessException)
        {
            AppLog.Warning($"The GitHub avatar could not be loaded: {exception.GetType().Name}.");
        }
    }

    private async Task VerifySavedGitHubAccountAsync()
    {
        var token = await ReadGitHubTokenAsync().ConfigureAwait(false);
        if (token is null) return;
        try
        {
            var account = await _githubSyncClient.GetCurrentUserAsync(token).ConfigureAwait(false);
            await Application.Current!.Dispatcher.InvokeAsync(() =>
            {
                ApplyAuthenticatedGitHubAccount(account);
                IsGitHubSignedIn = true;
                RefreshGitHubAvatar();
            });
            await RunGitHubRepositorySetupAsync(token, _githubOperations.Token).ConfigureAwait(false);
        }
        catch (GitHubAuthorizationException exception)
        {
            await Application.Current!.Dispatcher.InvokeAsync(() => HandleGitHubAuthorizationFailure(exception));
        }
        catch (Exception exception) when (exception is GitHubApiException or HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            AppLog.Warning($"The saved GitHub account could not be verified or set up: {exception.GetType().Name}.");
            await Application.Current!.Dispatcher.InvokeAsync(() =>
            {
                _isGitHubRepositoryReady = false;
                OnPropertyChanged(nameof(IsGitHubRepositoryReady));
                GitHubSetupStatus = "Could not verify the GitHub account or repository setup. Retry setup when the network is available.";
                GitHubStatus = GitHubSetupStatus;
                CommandManager.InvalidateRequerySuggested();
            });
        }
    }

    public ObservableCollection<LocationOptionViewModel> Locations { get; }
    public ObservableCollection<GameCardViewModel> Games { get; }
    public ObservableCollection<ExportPreviewFileViewModel> ExportFiles { get; } = [];
    public ICollectionView GamesView { get; }
    public ICommand NavigationCommand { get; }
    public ICommand RemoveLocationCommand { get; }
    public ICommand SignInToGitHubCommand { get; }
    public ICommand DisconnectGitHubCommand { get; }
    public ICommand SetupGitHubRepositoryCommand { get; }
    public ICommand BuildGitHubPreviewCommand { get; }
    public ICommand PushGitHubPreviewCommand { get; }
    public ICommand OpenGameCommand { get; }
    public ICommand TestNotificationCommand { get; }
    public ICommand PreviewNotificationSoundCommand { get; }
    public ICommand SyncAllMetadataCommand { get; }
    public ICommand BackupSavesCommand { get; }
    public ICommand RestoreSavesCommand { get; }
    public ICommand ScanPlatformCommand { get; }
    public ICommand CheckForUpdatesCommand { get; }
    public ICommand InstallUpdateCommand { get; }
    public ICommand ClearBulkSyncReportCommand { get; }
    public ICommand OpenMappingReviewCommand { get; }
    public string XboxClientId
    {
        get => _settings.XboxClientId;
        set
        {
            if (_settings.XboxClientId == value) return;
            _settings.XboxClientId = value ?? string.Empty;
            SaveSettings();
            OnPropertyChanged(nameof(XboxClientId));
            _platformSourceOptions = BuildPlatformSourceOptions();
        }
    }
    public ObservableCollection<string> BulkSyncResults { get; } = [];
    public ObservableCollection<string> BackupResults { get; } = [];
    public ObservableCollection<string> RestoreResults { get; } = [];
    public string BulkSyncStatus { get => _bulkSyncStatus; private set => Set(ref _bulkSyncStatus, value); }
    public string AutoSyncStatus { get => _autoSyncStatus; private set => Set(ref _autoSyncStatus, value); }
    public string BackupStatus { get => _backupStatus; private set => Set(ref _backupStatus, value); }
    public string RestoreStatus { get => _restoreStatus; private set => Set(ref _restoreStatus, value); }
    public string UpdateStatus { get => _updateStatus; private set => Set(ref _updateStatus, value); }
    public string AvailableUpdateVersion => _availableUpdate is null ? string.Empty : $"Download & install v{_availableUpdate.VersionText}";
    public bool HasAvailableUpdate => _availableUpdate is not null;
    public bool IsCheckingForUpdates
    {
        get => _isCheckingForUpdates;
        private set
        {
            if (!Set(ref _isCheckingForUpdates, value)) return;
            OnPropertyChanged(nameof(CanCheckForUpdates));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set
        {
            if (!Set(ref _isDownloadingUpdate, value)) return;
            OnPropertyChanged(nameof(CanCheckForUpdates));
            OnPropertyChanged(nameof(CanInstallUpdate));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public bool CanCheckForUpdates => !IsCheckingForUpdates && !IsDownloadingUpdate;
    public bool CanInstallUpdate => HasAvailableUpdate && !IsDownloadingUpdate && IsPackagedExecutable;
    public event EventHandler? UpdateRestartRequested;
    public event Action<string>? UpdateAvailable;

    private static bool IsPackagedExecutable => string.Equals(
        Path.GetFileName(Environment.ProcessPath), "AchievementSync.exe", StringComparison.OrdinalIgnoreCase);

    private static Version CurrentApplicationVersion
    {
        get
        {
            var informational = typeof(MainViewModel).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var versionText = informational?.Split('+', 2)[0].TrimStart('v', 'V');
            return Version.TryParse(versionText, out var parsed) ? parsed : new Version(1, 2, 0);
        }
    }
    public bool HasBackupReport => BackupResults.Count > 0;
    public bool HasRestoreReport => RestoreResults.Count > 0;
    public bool HasBulkSyncReport => BulkSyncResults.Count > 0;

    private void RefreshAutoSyncStatus()
    {
        if (!AutoSyncAfterUnlock)
            AutoSyncStatus = "Automatic sync is off.";
        else if (!IsGitHubSignedIn)
            AutoSyncStatus = "Automatic sync is saved, but GitHub must be connected before it can run.";
        else
            AutoSyncStatus = "New-unlock sync is on. It pushes AppID files after a genuine unlock.";
    }

    public bool CanSyncAll => IsGitHubSignedIn && _isGitHubRepositoryReady && !_isSyncAllRunning && !_isBackupRunning && !_isRestoreRunning && !_isPushRunning && !_isPushPreviewRunning;
    public bool CanBackup => IsGitHubSignedIn && _isGitHubRepositoryReady && !_isBackupRunning && !_isRestoreRunning && !_isSyncAllRunning && !_isPushRunning && !_isPushPreviewRunning;
    public bool CanRestore => IsGitHubSignedIn && _isGitHubRepositoryReady && !_isRestoreRunning && !_isBackupRunning && !_isSyncAllRunning && !_isPushRunning && !_isPushPreviewRunning;
    public GameplaySessionTracker GameplayTracker => _gameplayTracker;
    public IReadOnlyList<DiscoveredAchievementFile> WatchableSourceFiles => _sourceFiles;
    public IReadOnlyList<(string Key, string Path)> WatchablePlatformRoots => PlatformSourceEntries
        .Where(item => !string.IsNullOrWhiteSpace(item.Path))
        .Select(item => (item.Key, Path: Environment.ExpandEnvironmentVariables(item.Path)))
        .Concat(ConfiguredGameSources.Where(item => !string.IsNullOrWhiteSpace(item.SourcePath))
            .Select(item => ($"game:{item.Id}:{item.Platform}", Environment.ExpandEnvironmentVariables(item.SourcePath))))
        .ToArray();

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<object?, GameCardViewModel>? GameRequested;
    public event EventHandler? ProcessTrackingConfigurationChanged;
    public event Action<object?, AchievementUnlockNotification>? AchievementUnlocked;
    public event Action<object?, GameSessionEventArgs>? GameSessionStateChanged;
    public event Action<object?, IReadOnlyList<DiscoveredAchievementFile>>? WatchSourcesChanged;
    public event EventHandler? PlatformSourceRootsChanged;
    public event EventHandler? TestNotificationRequested;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText == value) return;
            _searchText = value;
            OnPropertyChanged();
            RefreshGamesView();
        }
    }

    public string ScanStatus { get => _scanStatus; private set => Set(ref _scanStatus, value); }
    public string LastScanText { get => _lastScanText; private set => Set(ref _lastScanText, value); }
    public string CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (!Set(ref _currentPage, value)) return;
            AppLog.Action($"Opened the {value} page.");
            OnPropertyChanged(nameof(IsGamesVisible));
            OnPropertyChanged(nameof(IsSettingsVisible));
            OnPropertyChanged(nameof(IsActivityVisible));
            OnPropertyChanged(nameof(IsPlatformsVisible));
            OnPropertyChanged(nameof(IsEnablerVisible));
        }
    }

    public bool IsEnablerVisible => CurrentPage == "Enabler";
    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (!Set(ref _isScanning, value)) return;
            CommandManager.InvalidateRequerySuggested();
            OnPropertyChanged(nameof(GameResultsEmptyText));
            OnPropertyChanged(nameof(GameResultsEmptyHint));
        }
    }
    public bool IsGamesVisible => CurrentPage == "Games";
    public bool IsSettingsVisible => CurrentPage == "Settings";
    public bool IsActivityVisible => CurrentPage == "Activity";
    public bool AchievementNotificationsEnabled
    {
        get => _settings.AchievementNotificationsEnabled;
        set
        {
            if (_settings.AchievementNotificationsEnabled == value) return;
            _settings.AchievementNotificationsEnabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool PlaytimeNotificationsEnabled
    {
        get => _settings.PlaytimeNotificationsEnabled;
        set
        {
            if (_settings.PlaytimeNotificationsEnabled == value) return;
            _settings.PlaytimeNotificationsEnabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool CompactModeEnabled
    {
        get => _settings.CompactModeEnabled;
        set
        {
            if (_settings.CompactModeEnabled == value) return;
            _settings.CompactModeEnabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public bool AutoDetectActiveGameScreen
    {
        get => _settings.AutoDetectActiveGameScreen;
        set
        {
            if (_settings.AutoDetectActiveGameScreen == value) return;
            _settings.AutoDetectActiveGameScreen = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }
    public IReadOnlyList<NotificationPositionPreset> NotificationPositionOptions => NotificationPlacement.Presets;
    public string NotificationPosition
    {
        get => _settings.NotificationPosition;
        set
        {
            if (string.Equals(_settings.NotificationPosition, value, StringComparison.OrdinalIgnoreCase)) return;
            if (!NotificationPositionOptions.Any(option => string.Equals(option.Code, value, StringComparison.OrdinalIgnoreCase))) return;
            _settings.NotificationPosition = NotificationPositionOptions.First(option => string.Equals(option.Code, value, StringComparison.OrdinalIgnoreCase)).Code;
            SaveSettings();
            OnPropertyChanged();
        }
    }
    public int NotificationOffsetX
    {
        get => _settings.NotificationOffsetX;
        set
        {
            var clamped = Math.Clamp(value, -400, 400);
            if (_settings.NotificationOffsetX == clamped) return;
            _settings.NotificationOffsetX = clamped;
            SaveSettings();
            OnPropertyChanged();
        }
    }
    public int NotificationOffsetY
    {
        get => _settings.NotificationOffsetY;
        set
        {
            var clamped = Math.Clamp(value, -400, 400);
            if (_settings.NotificationOffsetY == clamped) return;
            _settings.NotificationOffsetY = clamped;
            SaveSettings();
            OnPropertyChanged();
        }
    }
    public bool NotificationSoundEnabled
    {
        get => _settings.NotificationSoundEnabled;
        set
        {
            if (_settings.NotificationSoundEnabled == value) return;
            _settings.NotificationSoundEnabled = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }
    public int NotificationSoundVolume
    {
        get => _settings.NotificationSoundVolume;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (_settings.NotificationSoundVolume == clamped) return;
            _settings.NotificationSoundVolume = clamped;
            SaveSettings();
            OnPropertyChanged();
        }
    }
    public IReadOnlyList<NotificationSoundOption> NotificationSoundOptions { get; } =
    [
        new(Services.UnlockSoundPlayer.AchievementSync, "Achievement unlock chime"),
        new(Services.UnlockSoundPlayer.SoftTick, "Soft tick"),
        new(Services.UnlockSoundPlayer.VictoryArpeggio, "Victory arpeggio"),
        new(Services.UnlockSoundPlayer.EpicGames, "Epic Games achievement sound"),
        new(Services.UnlockSoundPlayer.Custom, "Custom .wav file…"),
    ];
    public string NotificationSound
    {
        get => _settings.NotificationSoundKind;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || !NotificationSoundOptions.Any(option => string.Equals(option.Code, value, StringComparison.OrdinalIgnoreCase))) return;
            var normalized = NotificationSoundOptions.First(option => string.Equals(option.Code, value, StringComparison.OrdinalIgnoreCase)).Code;
            if (string.Equals(_settings.NotificationSoundKind, normalized, StringComparison.OrdinalIgnoreCase)) return;
            _settings.NotificationSoundKind = normalized;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanBrowseNotificationSound));
            OnPropertyChanged(nameof(NotificationSoundPath));
            OnPropertyChanged(nameof(NotificationSoundCustomPath));
        }
    }
    public bool CanBrowseNotificationSound => string.Equals(_settings.NotificationSoundKind, Services.UnlockSoundPlayer.Custom, StringComparison.OrdinalIgnoreCase);
    public string NotificationSoundPath
    {
        get => _settings.NotificationSoundPath;
        set
        {
            var cleaned = value ?? string.Empty;
            if (string.Equals(_settings.NotificationSoundPath, cleaned, StringComparison.Ordinal)) return;
            _settings.NotificationSoundPath = cleaned;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(NotificationSoundCustomPath));
        }
    }
    public string NotificationSoundCustomPath => string.IsNullOrWhiteSpace(_settings.NotificationSoundPath) ? "No custom file selected" : _settings.NotificationSoundPath;
    public ICommand BrowseNotificationSoundCommand => _browseNotificationSoundCommand ??= new RelayCommand(_ => BrowseNotificationSound());

    private void BrowseNotificationSound()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose an achievement sound",
            Filter = "Wave audio (*.wav)|*.wav",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog() != true) return;
        NotificationSoundPath = dialog.FileName;
        NotificationSound = Services.UnlockSoundPlayer.Custom;
        if (!CanBrowseNotificationSound) OnPropertyChanged(nameof(CanBrowseNotificationSound));
    }

    public bool AutoSyncAfterUnlock
    {
        get => _settings.AutoSyncAfterUnlock;
        set
        {
            if (_settings.AutoSyncAfterUnlock == value) return;
            _settings.AutoSyncAfterUnlock = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoSyncStatusVisibility));
            RefreshAutoSyncStatus();
        }
    }
    public bool AutoBackupSavesAfterPlaytime
    {
        get => _settings.AutoBackupSavesAfterPlaytime;
        set
        {
            if (_settings.AutoBackupSavesAfterPlaytime == value) return;
            _settings.AutoBackupSavesAfterPlaytime = value;
            SaveSettings();
            OnPropertyChanged();
            BackupStatus = value
                ? "Automatic save backup is enabled. Saves are uploaded only when a tracked play session ends."
                : "Automatic save backups are off.";
        }
    }
    public Visibility AutoSyncStatusVisibility => AutoSyncAfterUnlock ? Visibility.Visible : Visibility.Collapsed;

    public bool IsPlatformsVisible => CurrentPage == "Platforms";

    public PlatformSourceOptions PlatformSourceOptions
    {
        get => _platformSourceOptions;
        private set
        {
            if (Set(ref _platformSourceOptions, value))
            {
                OnPropertyChanged(nameof(PlatformSourceOptions));
            }
        }
    }

    public ObservableCollection<PlatformSourceRootViewModel> PlatformSourceEntries { get; }
    public ObservableCollection<ConfiguredPlatformGameSourceViewModel> ConfiguredGameSources { get; }
    public IReadOnlyList<string> ConfiguredGamePlatformNames { get; }
    public ICommand AddConfiguredGameSourceCommand { get; }
    public ICommand RemoveConfiguredGameSourceCommand { get; }
    public string PlatformCredentialStatus { get => _platformCredentialStatus; private set => Set(ref _platformCredentialStatus, value); }
    public string RetroAchievementsUser
    {
        get => _settings.RetroAchievementsUser;
        set
        {
            var normalized = value?.Trim() ?? string.Empty;
            if (string.Equals(_settings.RetroAchievementsUser, normalized, StringComparison.Ordinal)) return;
            _settings.RetroAchievementsUser = normalized;
            SaveSettings();
            OnPropertyChanged();
        }
    }
    public bool LumaPlayWatcherEnabled
    {
        get => _settings.LumaPlayWatcherEnabled;
        set
        {
            if (_settings.LumaPlayWatcherEnabled == value) return;
            _settings.LumaPlayWatcherEnabled = value;
            SaveSettings();
            _platformSourceOptions = BuildPlatformSourceOptions();
            RefreshPlatformStatuses();
            OnPropertyChanged();
        }
    }

    public string PlatformScanStatus { get => _platformScanStatus; private set => Set(ref _platformScanStatus, value); }
    public bool IsPlatformScanRunning { get => _isPlatformScanRunning; private set { if (Set(ref _isPlatformScanRunning, value)) { OnPropertyChanged(nameof(CanScanPlatform)); CommandManager.InvalidateRequerySuggested(); } } }
    public bool CanScanPlatform => !IsPlatformScanRunning;
    public IReadOnlyList<PlatformRunStatus> PlatformStatuses { get => _platformStatuses; private set => Set(ref _platformStatuses, value); }

    public ICommand OpenEnablerWizardCommand { get; }

    public bool StartWithWindows
    {
        get => _settings.StartWithWindows;
        set
        {
            if (_settings.StartWithWindows == value) return;
            try
            {
                _startupRegistration.SetEnabled(value);
                _settings.StartWithWindows = value;
                StartupStatus = value
                    ? "AchievementSync will start minimized to the tray when you sign in."
                    : "Windows startup is off.";
                SaveSettings();
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException or IOException)
            {
                StartupStatus = "The Windows startup setting could not be changed. The existing startup entry was left unchanged.";
                if (_enableDiagnostics) AppLog.Warning($"Windows startup registration could not be changed: {exception.GetType().Name}.");
            }
            OnPropertyChanged();
        }
    }
    public string StartupStatus { get => _startupStatus; private set => Set(ref _startupStatus, value); }

    public void RepairStartupRegistration()
    {
        if (!_settings.StartWithWindows)
        {
            StartupStatus = "Windows startup is off.";
            return;
        }

        try
        {
            _startupRegistration.SetEnabled(true);
            StartupStatus = "Windows startup is enabled for this executable location.";
        }
        catch (Exception exception)
        {
            StartupStatus = "Windows could not refresh the startup entry. Open the app from this folder and enable startup again in Settings.";
            if (_enableDiagnostics)
                AppLog.Warning($"Could not refresh the Windows startup registration: {exception.GetType().Name}.");
        }
    }
    public bool HasGitHubOAuthClientId => !string.IsNullOrWhiteSpace(GitHubOAuthConfiguration.ClientId);
    public bool IsGitHubSignedIn { get => _isGitHubSignedIn; private set { if (Set(ref _isGitHubSignedIn, value)) { OnPropertyChanged(nameof(CanStartGitHubSignIn)); OnPropertyChanged(nameof(CanSetupGitHubRepository)); OnPropertyChanged(nameof(CanBuildGitHubPreview)); OnPropertyChanged(nameof(CanSyncAll)); OnPropertyChanged(nameof(CanBackup)); OnPropertyChanged(nameof(CanRestore)); OnPropertyChanged(nameof(GitHubAccountText)); OnPropertyChanged(nameof(GitHubLogin)); OnPropertyChanged(nameof(GitHubDisplayName)); OnPropertyChanged(nameof(GitHubAccountVisibility)); OnPropertyChanged(nameof(GitHubAccountHasAvatar)); OnPropertyChanged(nameof(AutoSyncStatusVisibility)); RefreshAutoSyncStatus(); CommandManager.InvalidateRequerySuggested(); } } }

    public bool IsSignInRunning { get => _isSignInRunning; private set { if (Set(ref _isSignInRunning, value)) { OnPropertyChanged(nameof(CanStartGitHubSignIn)); OnPropertyChanged(nameof(CanSetupGitHubRepository)); OnPropertyChanged(nameof(CanBuildGitHubPreview)); OnPropertyChanged(nameof(CanPushGitHubPreview)); CommandManager.InvalidateRequerySuggested(); } } }
    public bool IsPushPreviewRunning { get => _isPushPreviewRunning; private set { if (Set(ref _isPushPreviewRunning, value)) { OnPropertyChanged(nameof(CanSyncAll)); OnPropertyChanged(nameof(CanBackup)); OnPropertyChanged(nameof(CanRestore)); OnPropertyChanged(nameof(CanBuildGitHubPreview)); OnPropertyChanged(nameof(CanPushGitHubPreview)); OnPropertyChanged(nameof(CanStartGitHubSignIn)); CommandManager.InvalidateRequerySuggested(); } } }
    public bool IsPushRunning { get => _isPushRunning; private set { if (Set(ref _isPushRunning, value)) { OnPropertyChanged(nameof(CanSyncAll)); OnPropertyChanged(nameof(CanBackup)); OnPropertyChanged(nameof(CanRestore)); OnPropertyChanged(nameof(CanBuildGitHubPreview)); OnPropertyChanged(nameof(CanPushGitHubPreview)); CommandManager.InvalidateRequerySuggested(); } } }
    public bool IsSyncAllRunning { get => _isSyncAllRunning; private set { if (Set(ref _isSyncAllRunning, value)) { OnPropertyChanged(nameof(CanSyncAll)); OnPropertyChanged(nameof(CanBackup)); OnPropertyChanged(nameof(CanRestore)); OnPropertyChanged(nameof(CanBuildGitHubPreview)); OnPropertyChanged(nameof(CanPushGitHubPreview)); CommandManager.InvalidateRequerySuggested(); } } }
    public bool IsBackupRunning { get => _isBackupRunning; private set { if (Set(ref _isBackupRunning, value)) { OnPropertyChanged(nameof(CanBackup)); OnPropertyChanged(nameof(CanSyncAll)); OnPropertyChanged(nameof(CanRestore)); OnPropertyChanged(nameof(CanBuildGitHubPreview)); OnPropertyChanged(nameof(CanPushGitHubPreview)); OnPropertyChanged(nameof(IsBackupRunningReport)); CommandManager.InvalidateRequerySuggested(); } } }
    public bool IsRestoreRunning { get => _isRestoreRunning; private set { if (Set(ref _isRestoreRunning, value)) { OnPropertyChanged(nameof(CanRestore)); OnPropertyChanged(nameof(CanSyncAll)); OnPropertyChanged(nameof(CanBackup)); OnPropertyChanged(nameof(CanBuildGitHubPreview)); OnPropertyChanged(nameof(CanPushGitHubPreview)); CommandManager.InvalidateRequerySuggested(); } } }

    public bool IsBackupRunningReport => _isBackupRunning;
    public string BackupStage { get => _backupStage; private set => Set(ref _backupStage, value); }
    public int BackupFilesProcessed => _backupFilesProcessed;
    public int BackupFilesTotal => _backupFilesTotal;
    public long BackupBytesProcessed => _backupBytesProcessed;
    public long BackupBytesTotal => _backupBytesTotal;
    public int BackupProgressPercent
    {
        get
        {
            if (_backupFilesTotal <= 0 && _backupBytesTotal <= 0) return 0;
            if (_backupBytesTotal > 0) return (int)Math.Clamp((_backupBytesProcessed * 100) / _backupBytesTotal, 0, 100);
            return (int)Math.Clamp((_backupFilesProcessed * 100) / Math.Max(1, _backupFilesTotal), 0, 100);
        }
    }
    public double BackupRemainingBytesText => 0; // placeholder no-op for backward compat if bound

    public bool CanStartGitHubSignIn => HasGitHubOAuthClientId && !_isSignInRunning && !IsGitHubSignedIn;
    public bool CanBuildGitHubPreview => IsGitHubSignedIn && _isGitHubRepositoryReady && !_isSignInRunning && !_isPushPreviewRunning && !_isPushRunning && !_isSyncAllRunning && !_isBackupRunning && !_isRestoreRunning && string.Equals(GitHubOwner, _settings.GitHubLogin, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(GitHubRepository) && !string.IsNullOrWhiteSpace(GitHubBranch);
    public bool CanPushGitHubPreview => _githubPreview is { Changes.Count: > 0 } && IsGitHubSignedIn && !_isPushRunning && !_isPushPreviewRunning && !_isSyncAllRunning && !_isBackupRunning && !_isRestoreRunning;
    public bool CanSetupGitHubRepository => IsGitHubSignedIn && _isGitHubIdentityVerified && !_isSignInRunning && !_isPushRunning && !_isBackupRunning && !_isRestoreRunning;
    public string GitHubStatus { get => _githubStatus; private set => Set(ref _githubStatus, value); }
    public string GitHubSetupStatus { get => _githubSetupStatus; private set => Set(ref _githubSetupStatus, value); }
    public string GitHubViewerUrl { get => _githubViewerUrl; private set => Set(ref _githubViewerUrl, value); }
    public bool IsGitHubRepositoryReady => _isGitHubRepositoryReady;
    public string GitHubAccountText => IsGitHubSignedIn ? $"Connected as {_settings.GitHubLogin}" : "GitHub account not connected";
    public string GitHubLogin => IsGitHubSignedIn ? _settings.GitHubLogin : string.Empty;
    public string GitHubDisplayName => IsGitHubSignedIn
        ? (string.IsNullOrWhiteSpace(_settings.GitHubDisplayName) ? _settings.GitHubLogin : _settings.GitHubDisplayName)
        : string.Empty;
    public Visibility GitHubAccountVisibility => IsGitHubSignedIn ? Visibility.Visible : Visibility.Collapsed;
    public System.Windows.Media.Imaging.BitmapImage? GitHubAvatarImage
    {
        get => _githubAvatarImage;
        private set
        {
            if (ReferenceEquals(_githubAvatarImage, value)) return;
            _githubAvatarImage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GitHubAccountHasAvatar));
        }
    }
    public bool GitHubAccountHasAvatar => IsGitHubSignedIn && GitHubAvatarImage is not null;
    public string GitHubOwner
    {
        get => _settings.GitHubOwner;
        set { var cleaned = value?.Trim() ?? string.Empty; if (_settings.GitHubOwner == cleaned) return; InvalidateGitHubAccountOperations(); _settings.GitHubOwner = cleaned; _isGitHubRepositoryReady = false; GitHubAccountDestination.SaveCurrent(_settings); SaveSettings(); InvalidateGitHubPreview(); OnPropertyChanged(nameof(CanBuildGitHubPreview)); OnPropertyChanged(nameof(IsGitHubRepositoryReady)); CommandManager.InvalidateRequerySuggested(); }
    }
    public string GitHubRepository
    {
        get => _settings.GitHubRepository;
        set { var cleaned = value?.Trim() ?? string.Empty; if (_settings.GitHubRepository == cleaned) return; InvalidateGitHubAccountOperations(); _settings.GitHubRepository = cleaned; _isGitHubRepositoryReady = false; GitHubAccountDestination.SaveCurrent(_settings); SaveSettings(); InvalidateGitHubPreview(); OnPropertyChanged(nameof(CanBuildGitHubPreview)); OnPropertyChanged(nameof(IsGitHubRepositoryReady)); CommandManager.InvalidateRequerySuggested(); }
    }
    public string GitHubBranch
    {
        get => "user";
        set => _settings.GitHubBranch = "user";
    }
    public bool IsLibraryEmpty { get => _isLibraryEmpty; private set => Set(ref _isLibraryEmpty, value); }
    public bool IsGameResultsEmpty { get => _isGameResultsEmpty; private set => Set(ref _isGameResultsEmpty, value); }
    public int TotalGames { get => _totalGames; private set => Set(ref _totalGames, value); }
    public int TotalKnownAchievements { get => _totalKnownAchievements; private set => Set(ref _totalKnownAchievements, value); }
    public int TotalUnlocked { get => _totalUnlocked; private set => Set(ref _totalUnlocked, value); }
    public int CompletedGames { get => _completedGames; private set => Set(ref _completedGames, value); }
    public string CompletionText { get => _completionText; private set => Set(ref _completionText, value); }
    public string CompletionCoverageText { get => _completionCoverageText; private set => Set(ref _completionCoverageText, value); }
    public string AchievementTotalText { get => _achievementTotalText; private set => Set(ref _achievementTotalText, value); }
    public string MeasurableGamesText { get => _measurableGamesText; private set => Set(ref _measurableGamesText, value); }
    public IReadOnlyList<string> GameFilterOptions { get; } = ["All games", "Measurable progress", "Completed", "Needs information"];
    public IReadOnlyList<string> GameSortOptions { get; } = ["Name", "Progress", "Recent unlock"];
    public string SelectedGameFilter
    {
        get => _selectedGameFilter;
        set { if (Set(ref _selectedGameFilter, value)) RefreshGamesView(); }
    }
    public string SelectedGameSort
    {
        get => _selectedGameSort;
        set { if (Set(ref _selectedGameSort, value)) RefreshGamesView(); }
    }
    public string IssueText { get => _issueText; private set => Set(ref _issueText, value); }
    public string PreviewStatus { get => _previewStatus; private set => Set(ref _previewStatus, value); }
    public ExportPreviewFileViewModel? SelectedExport
    {
        get => _selectedExport;
        set
        {
            if (!Set(ref _selectedExport, value)) return;
            OnPropertyChanged(nameof(EmptyExportMessageVisibility));
            OnPropertyChanged(nameof(EmptyExportMessage));
        }
    }
    public bool HasPreviewFiles => ExportFiles.Count > 0;
    public Visibility EmptyExportMessageVisibility => SelectedExport is null || SelectedExport.IsEmptyMarker ? Visibility.Visible : Visibility.Collapsed;
    public string EmptyExportMessage => SelectedExport?.ContentHint
        ?? "Select a file from the list to inspect its exact JSON. Nothing is uploaded until you push.";

    public async Task CheckForUpdatesAsync()
    {
        if (IsCheckingForUpdates || IsDownloadingUpdate) return;
        IsCheckingForUpdates = true;
        UpdateStatus = "Checking GitHub for a newer release…";
        try
        {
            var update = await _releaseUpdateService.CheckForUpdateAsync(CurrentApplicationVersion);
            _availableUpdate = update;
            OnPropertyChanged(nameof(HasAvailableUpdate));
            OnPropertyChanged(nameof(AvailableUpdateVersion));
            OnPropertyChanged(nameof(CanInstallUpdate));
            CommandManager.InvalidateRequerySuggested();
            UpdateStatus = update is null
                ? $"No newer release than v{CurrentApplicationVersion.Major}.{CurrentApplicationVersion.Minor}.{Math.Max(0, CurrentApplicationVersion.Build)} is available."
                : IsPackagedExecutable
                    ? $"AchievementSync v{update.VersionText} is available. Choose whether to download and install it; the app will restart to finish."
                    : $"AchievementSync v{update.VersionText} is available. Open the packaged AchievementSync.exe to install it.";
            if (update is not null && IsPackagedExecutable)
                UpdateAvailable?.Invoke(update.VersionText);
        }
        catch (Exception exception)
        {
            UpdateStatus = "Could not check for updates. Check your connection and try again.";
            AppLog.Warning($"GitHub release update check failed: {exception.GetType().Name}.");
        }
        finally
        {
            IsCheckingForUpdates = false;
        }
    }

    private async Task DownloadAndInstallUpdateAsync()
    {
        var update = _availableUpdate;
        if (update is null) return;
        if (!IsPackagedExecutable)
        {
            UpdateStatus = "Run the packaged AchievementSync.exe to install updates.";
            return;
        }

        IsDownloadingUpdate = true;
        var downloadedPath = string.Empty;
        try
        {
            UpdateStatus = $"Downloading v{update.VersionText}… 0%";
            var progress = new Progress<UpdateDownloadProgress>(item =>
                UpdateStatus = $"Downloading v{update.VersionText}… {item.Percent}%");
            downloadedPath = await _releaseUpdateService.DownloadAndVerifyAsync(update, progress);
            var executablePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("The running application path could not be determined.");
            GitHubReleaseUpdateService.LaunchReplacement(executablePath, downloadedPath, update.VersionText);
            UpdateStatus = $"v{update.VersionText} is ready. Restarting AchievementSync to install it…";
            UpdateRestartRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception)
        {
            UpdateStatus = "The update could not be installed. Your current app is still available.";
            AppLog.Failure("GitHub release update installation", exception);
        }
        finally
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(downloadedPath) && File.Exists(downloadedPath))
                    File.Delete(downloadedPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Warning($"A downloaded update file could not be removed: {exception.GetType().Name}.");
            }
            IsDownloadingUpdate = false;
        }
    }

    public async Task LoadAsync()
    {
        await ScanAsync();
    }

    public void AddCustomLocation(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        if (Locations.Any(item => string.Equals(item.Path, folderPath, StringComparison.OrdinalIgnoreCase))) return;

        var name = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var preference = new CustomLocationPreference
        {
            Name = string.IsNullOrWhiteSpace(name) ? folderPath : name,
            Path = folderPath,
            Enabled = true
        };
        _settings.CustomLocations.Add(preference);
        Locations.Add(new LocationOptionViewModel(new ScanLocation(
            "custom-" + preference.Id,
            preference.Name,
            preference.Path,
            true,
            true,
            true), OnLocationChanged));
        SaveSettings();
        _ = ScanAsync();
    }

    public IReadOnlyList<GameExecutableAssociation> GetGameExecutables(GameCardViewModel game) =>
        Games.Contains(game) ? _gameplayTracker.GetAssociations(game.Identity) : [];

    public bool AddGameExecutable(GameCardViewModel game, string executablePath, out string? error)
    {
        error = null;
        if (!Games.Contains(game))
        {
            error = "This game is no longer in the current library. Restart AchievementSync and retry.";
            return false;
        }

        try
        {
            if (!_gameplayTracker.AddExecutable(game.Identity, executablePath))
            {
                error = "That executable is already linked, is invalid, or is linked to another library game.";
                return false;
            }
            RefreshPlaytimeSnapshots(DateTimeOffset.UtcNow);
            ProcessTrackingConfigurationChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Error("Could not save the game's executable association.", exception);
            error = "AchievementSync could not save this executable association. Check the local log.";
            return false;
        }
    }

    public void RefreshPlaytime(DateTimeOffset nowUtc) => RefreshPlaytimeSnapshots(nowUtc);

    public async Task ProcessChangedSourcesAsync(IReadOnlyList<DiscoveredAchievementFile> changedSources)
    {
        if (changedSources.Count == 0 || Application.Current?.Dispatcher is not { } dispatcher) return;
        await _changedSourceGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var appIds = changedSources.Select(item => item.AppId).Distinct(StringComparer.Ordinal).ToArray();
            foreach (var appId in appIds)
            {
                var knownSources = _sourceFiles.Where(item => string.Equals(item.AppId, appId, StringComparison.Ordinal)).ToArray();
                IReadOnlyList<GameProfile> parsed = [];
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    parsed = await _scanner.ParseKnownSourcesAsync(knownSources).ConfigureAwait(false);
                    if (parsed.Count > 0) break;
                    if (attempt < 3) await Task.Delay(TimeSpan.FromMilliseconds(150 * (attempt + 1))).ConfigureAwait(false);
                }

                var localProfile = parsed.FirstOrDefault(item => string.Equals(item.AppId, appId, StringComparison.Ordinal));
                if (localProfile is null) continue;
                IReadOnlyList<AchievementRecord>? viewerAchievements = null;
                await dispatcher.InvokeAsync(() =>
                {
                    var game = Games.FirstOrDefault(item => string.Equals(item.Identity, appId, StringComparison.Ordinal));
                    var title = game?.Title ?? localProfile.Title ?? $"AppID {appId}";
                    var notificationProfile = EnrichProfileWithCatalog(localProfile, game);
                    foreach (var notification in _unlockTracker.Observe(notificationProfile, title))
                    {
                        if (_settings.AchievementNotificationsEnabled)
                            AchievementUnlocked?.Invoke(this, notification);
                        RequestAutoSyncAfterUnlock(notification.AppId);
                    }

                    if (game is null) return;
                    game.ApplyLocalProfileUpdate(localProfile);
                    viewerAchievements = game.Profile.Achievements;
                    UpdateLibrarySummary();
                    RefreshGamesView();
                }, System.Windows.Threading.DispatcherPriority.DataBind);

                if (viewerAchievements is { Count: > 0 })
                {
                    try
                    {
                        await Task.Run(() => ViewerAchievementsWriter.WriteAchievementsJson(appId, viewerAchievements))
                            .ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        AppLog.Warning($"Could not update viewer achievements.json for AppID {appId}: {exception.GetType().Name}.");
                    }
                }
            }
        }
        catch (Exception exception)
        {
            AppLog.Warning($"A changed achievement profile could not be refreshed: {exception.GetType().Name}.");
        }
        finally
        {
            _changedSourceGate.Release();
        }
    }

    private GameProfile EnrichProfileWithCatalog(GameProfile profile, GameCardViewModel? game)
    {
        var catalogEntries = game?.Profile?.Achievements;
        var catalogComplete = game?.Profile?.HasCompleteCatalog == true;
        var catalogTitle = game?.Title;
        if (catalogEntries is null || catalogEntries.Count == 0)
        {
            var cached = _localCatalogCache.LoadCatalog(profile.AppId);
            catalogEntries = cached?.Achievements;
            catalogComplete = cached?.HasCompleteCatalog == true;
            catalogTitle = cached?.Title;
        }

        if (catalogEntries is null || catalogEntries.Count == 0) return profile;
        var catalog = new ParsedProfile(
            profile.AppId,
            "Cached achievement catalog",
            $"local://AppID/{profile.AppId}/catalog",
            DateTimeOffset.UtcNow,
            catalogEntries.Select(item => item with { IsUnlocked = null, UnlockTimeUnix = null }).ToArray(),
            catalogComplete,
            catalogTitle);
        return ProfileMerger.EnrichWithCatalog(profile, catalog);
    }

    private async Task ScanAsync()
    {
        if (IsScanning)
        {
            _scanRequestedDuringRun = true;
            return;
        }
        IsScanning = true;
        ScanStatus = "Discovering local achievement profiles…";
        IssueText = string.Empty;
        ExportFiles.Clear();
        SelectedExport = null;
        PreviewStatus = IsGitHubSignedIn
            ? "Refreshing the pending GitHub changes…"
            : "Connect GitHub, then build a preview. Nothing has been uploaded.";
        OnPropertyChanged(nameof(HasPreviewFiles));
        AppLog.Info("Startup library discovery started.");

        try
        {
            var scanLocations = Locations.Select(item => new ScanLocation(
                item.Id,
                item.Name,
                item.Path,
                item.IsEnabled,
                item.IsCustom,
                Directory.Exists(item.Path))).ToArray();
            var result = await _scanner.ScanAsync(scanLocations);

            // Refresh the registered local readers, including configured game folders, and load
            // the cache explicitly because generated metadata is excluded from recursive scans.
            await RefreshPlatformCredentialsAsync();
            PlatformScanReport startupPlatformReport;
            await _platformScanGate.WaitAsync();
            try
            {
                startupPlatformReport = await _platformScanService.ScanAsync(BuildPlatformSourceOptions());
            }
            finally
            {
                _platformScanGate.Release();
            }
            if (startupPlatformReport.Platforms.Count > 0)
            {
                var updatedStatuses = startupPlatformReport.Platforms.ToDictionary(item => item.Platform, StringComparer.OrdinalIgnoreCase);
                PlatformStatuses = PlatformStatuses.Select(item =>
                    updatedStatuses.TryGetValue(item.Platform, out var updated) ? updated : item).ToArray();
            }
            if (startupPlatformReport.Snapshots.Count > 0)
                AppLog.Info($"Platform startup scan read {startupPlatformReport.Snapshots.Count} snapshot(s); {startupPlatformReport.FilesWritten} verified Steam metadata file(s) were written.");
            if (startupPlatformReport.Snapshots.Count > 0)
            {
                PersistDiscoveredConfiguredGameIds(startupPlatformReport.Snapshots);
                await MergePlatformSnapshotsToCanonicalMetadataAsync(startupPlatformReport.Snapshots);
            }
            _platformSnapshots = PlatformSnapshotStore.MergeSnapshots(startupPlatformReport.Snapshots);

            var cacheUpdate = await Task.Run(() => _localMetadataCache.UpdateAsync(result.SourceFiles, _platformAdapters));
            if (cacheUpdate.UpdatedFiles > 0 || cacheUpdate.FailedFiles > 0)
            {
                AppLog.Info($"Local metadata cache update finished. Updated={cacheUpdate.UpdatedFiles}; unchanged={cacheUpdate.UnchangedFiles}; skipped={cacheUpdate.FailedFiles}.");
            }

            var catalogUpdate = await Task.Run(() => _localCatalogCache.UpdateAsync(result.SourceFiles));
            if (catalogUpdate.GamesUpdated > 0 || catalogUpdate.Failed > 0)
                AppLog.Info($"Local achievement catalog cache update finished. Games={catalogUpdate.GamesUpdated}; images={catalogUpdate.ImagesStored}; failed={catalogUpdate.Failed}.");

            var libraryGames = await Task.Run(() => _metadataGameLibrary.MergeProfiles(result.Games, _platformSnapshots).Select(game =>
            {
                if (game.IsNativePlatformGame || !AppIdValidator.IsValid(game.AppId)) return game;
                var catalog = _localCatalogCache.LoadCatalog(game.AppId);
                return catalog is null ? game : ProfileMerger.EnrichWithCatalog(game, catalog);
            }).ToArray());

            _sourceFiles = result.SourceFiles;
            WatchSourcesChanged?.Invoke(this, _sourceFiles);
            Games.Clear();
            var gamesToLoadMetadata = new List<GameCardViewModel>();
            var gamesToLoadViewerData = new List<GameCardViewModel>();
            foreach (var game in libraryGames)
            {
                var card = new GameCardViewModel(game);
                if (_settings.ManualGameNames.TryGetValue(game.Identity, out var manualName))
                {
                    card.ApplyManualTitle(manualName);
                }
                Games.Add(card);
                if (!game.IsNativePlatformGame && AppIdValidator.IsValid(game.AppId))
                {
                    gamesToLoadMetadata.Add(card);
                    if (!game.CompletionPercent.HasValue || NeedsCatalogMetadata(game)) gamesToLoadViewerData.Add(card);
                }
            }
            _ = CacheScreenshotsForGamesAsync(Games.Where(game => !game.Profile.IsNativePlatformGame)
                .Select(game => game.AppId).Where(AppIdValidator.IsValid)
                .Distinct(StringComparer.Ordinal).ToArray());
            // Load public metadata/viewer data per game, but only refresh the UI once
            // after each batch settles instead of per-game.
            _ = Task.Run(async () =>
            {
                await Task.WhenAll(gamesToLoadMetadata.Select(card => LoadMetadataAsync(card)));
                await Task.WhenAll(gamesToLoadViewerData.Select(card => LoadViewerDataAsync(card)));
                var viewerExports = await Application.Current!.Dispatcher.InvokeAsync(() =>
                    gamesToLoadMetadata
                        .Where(card => !card.Profile.IsNativePlatformGame && card.Profile.Achievements.Count > 0)
                        .Select(card => (card.AppId, card.Profile.Achievements))
                        .ToArray());
                foreach (var export in viewerExports)
                {
                    try
                    {
                        ViewerAchievementsWriter.WriteAchievementsJson(export.AppId, export.Achievements);
                    }
                    catch (Exception exception)
                    {
                        AppLog.Warning($"Could not write viewer achievements.json for AppID {export.AppId}: {exception.GetType().Name}.");
                    }
                }
                await Application.Current!.Dispatcher.InvokeAsync(() =>
                {
                    RefreshGamesView();
                    UpdateLibrarySummary();
                }, System.Windows.Threading.DispatcherPriority.Background);
            });
            var newUnlockNotifications = _unlockTracker.ObserveMany(Games.Select(game => (game.Profile, (string?)game.Title))).ToList();
            foreach (var notification in newUnlockNotifications)
            {
                if (_settings.AchievementNotificationsEnabled)
                    AchievementUnlocked?.Invoke(this, notification);
                if (_settings.AutoSyncAfterUnlock)
                    RequestAutoSyncAfterUnlock(notification.AppId);
            }
            var removedHelperAssociations = 0;
            foreach (var game in libraryGames)
            {
                foreach (var association in _gameplayTracker.GetAssociations(game.Identity))
                {
                    if (!SteamInstalledExecutableDiscovery.IsExcludedExecutablePath(association.ExecutablePath)) continue;
                    if (_gameplayTracker.RemoveExecutable(game.Identity, association.ExecutablePath))
                        removedHelperAssociations++;
                }
            }
            if (removedHelperAssociations > 0)
                AppLog.Warning($"Removed {removedHelperAssociations} helper executable association(s) that could not represent a game process.");

            var steamAppIdsNeedingAssociations = libraryGames
                .Where(game => !game.IsNativePlatformGame && AppIdValidator.IsValid(game.AppId)
                    && _gameplayTracker.GetAssociations(game.Identity).Count == 0)
                .Select(game => game.AppId)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var discoveredExecutables = await Task.Run(() => SteamInstalledExecutableDiscovery.Discover(
                steamAppIdsNeedingAssociations,
                _platformSourceOptions.SteamRoot));
            var autoLinkedExecutables = 0;
            foreach (var game in libraryGames)
            {
                if (game.IsNativePlatformGame || !discoveredExecutables.TryGetValue(game.AppId, out var executables)) continue;
                foreach (var executable in executables)
                {
                    if (_gameplayTracker.AddExecutable(game.Identity, executable)) autoLinkedExecutables++;
                }
            }
            if (autoLinkedExecutables > 0)
                AppLog.Info($"Steam install discovery linked {autoLinkedExecutables} game executable(s) for playtime tracking.");

            _gameplayTracker.SetLibraryGames(libraryGames.Select(game => game.Identity), DateTimeOffset.UtcNow);
            RefreshPlaytimeSnapshots(DateTimeOffset.UtcNow);
            ProcessTrackingConfigurationChanged?.Invoke(this, EventArgs.Empty);
            IsLibraryEmpty = libraryGames.Length == 0;

            foreach (var location in result.Locations)
            {
                Locations.FirstOrDefault(item => item.Id == location.Id)?.Update(location);
            }

            UpdateLibrarySummary();

            LastScanText = $"Library loaded {result.CompletedAt.ToLocalTime():MMM d, h:mm tt}";
            ScanStatus = libraryGames.Length == 0
                ? "No supported achievement profiles found yet"
                : $"Loaded {libraryGames.Length} game profile{(libraryGames.Length == 1 ? string.Empty : "s")}";
            IssueText = result.Issues.Count == 0
                ? ""
                : $"{result.Issues.Count} file or folder item(s) were skipped. Open the log for details.";
            RefreshGamesView();
            AppLog.Info($"Startup library discovery finished. Games={libraryGames.Length}; files={result.CandidateFiles}; issues={result.Issues.Count}.");
            AppLog.Action($"Finished library scan: games={libraryGames.Length}; sourceFiles={result.SourceFiles.Count}; issues={result.Issues.Count}.");
            foreach (var issue in result.Issues.Take(200)) AppLog.Warning(issue);

            // Keep the FILES IN PREVIEW list live: rebuild the GitHub preview in the background so it always reflects the library.
            if (CanBuildGitHubPreview)
                _ = BuildGitHubPreviewAsync();
        }
        catch (Exception exception)
        {
            ScanStatus = "The library could not be loaded. Check the local log for details.";
            AppLog.Error("Startup library discovery failed.", exception);
        }
        finally
        {
            IsScanning = false;
            if (_scanRequestedDuringRun)
            {
                _scanRequestedDuringRun = false;
                await ScanAsync();
            }
        }
    }

    private void ApplyAuthenticatedGitHubAccount(GitHubAccount account)
    {
        var oldLogin = _settings.GitHubLogin;
        var oldTarget = $"{_settings.GitHubOwner}/{_settings.GitHubRepository}/{_settings.GitHubBranch}";
        var accountChanged = GitHubAccountDestination.ApplyVerifiedAccount(_settings, account);
        var targetChanged = !string.Equals(oldTarget,
            $"{_settings.GitHubOwner}/{_settings.GitHubRepository}/{_settings.GitHubBranch}", StringComparison.OrdinalIgnoreCase);
        if (accountChanged || targetChanged)
        {
            InvalidateGitHubAccountOperations();
            InvalidateGitHubPreview("The connected GitHub account or destination changed. Build a new preview before reviewing files.");
            _isGitHubRepositoryReady = false;
            GitHubViewerUrl = string.Empty;
            if (accountChanged)
            {
                _settings.AutoSyncAfterUnlock = false;
                OnPropertyChanged(nameof(AutoSyncAfterUnlock));
            }
        }

        _settings.GitHubDisplayName = string.IsNullOrWhiteSpace(account.DisplayName) ? account.Login : account.DisplayName!;
        _settings.GitHubAvatarUrl = account.AvatarUrl ?? string.Empty;
        _isGitHubIdentityVerified = true;
        SaveSettings();
        OnPropertyChanged(nameof(GitHubOwner));
        OnPropertyChanged(nameof(GitHubRepository));
        OnPropertyChanged(nameof(GitHubBranch));
        OnPropertyChanged(nameof(GitHubLogin));
        OnPropertyChanged(nameof(GitHubDisplayName));
        OnPropertyChanged(nameof(GitHubAccountText));
        OnPropertyChanged(nameof(CanBuildGitHubPreview));
        OnPropertyChanged(nameof(IsGitHubRepositoryReady));
        CommandManager.InvalidateRequerySuggested();
        RefreshAutoSyncStatus();
        if (!string.Equals(oldLogin, account.Login, StringComparison.OrdinalIgnoreCase))
            AppLog.Info($"GitHub account identity verified as {account.Login}; destination is account-specific.");
    }

    private void InvalidateGitHubAccountOperations()
    {
        var previous = _githubOperations;
        _githubOperations = new CancellationTokenSource();
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        previous.Dispose();
        lock (_autoSyncGate) _autoSyncPending.Clear();
        _githubPreview = null;
        ExportFiles.Clear();
        SelectedExport = null;
        OnPropertyChanged(nameof(HasPreviewFiles));
        OnPropertyChanged(nameof(CanPushGitHubPreview));
        OnPropertyChanged(nameof(CanBuildGitHubPreview));
        OnPropertyChanged(nameof(CanSyncAll));
        OnPropertyChanged(nameof(CanBackup));
        OnPropertyChanged(nameof(CanRestore));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task SetupGitHubRepositoryAsync()
    {
        var token = await ReadGitHubTokenAsync();
        if (token is null) return;
        await RunGitHubRepositorySetupAsync(token, _githubOperations.Token);
    }

    private async Task RunGitHubRepositorySetupAsync(string token, CancellationToken cancellationToken)
    {
        var setupGateEntered = false;
        _isGitHubRepositoryReady = false;
        OnPropertyChanged(nameof(IsGitHubRepositoryReady));
        GitHubViewerUrl = string.Empty;
        GitHubSetupStatus = "Checking your personal Achievement Viewer repository…";
        CommandManager.InvalidateRequerySuggested();
        try
        {
            await _githubRepositorySetupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            setupGateEntered = true;
            var progress = new Progress<string>(message =>
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is null || dispatcher.CheckAccess()) GitHubSetupStatus = message;
                else _ = dispatcher.BeginInvoke(() => GitHubSetupStatus = message);
            });
            var result = await _githubRepositorySetup.SetupAsync(
                token,
                _settings.GitHubLogin,
                string.IsNullOrWhiteSpace(_settings.GitHubRepository) ? "achievement-viewer" : _settings.GitHubRepository,
                progress,
                cancellationToken).ConfigureAwait(false);
            await Application.Current!.Dispatcher.InvokeAsync(() =>
            {
                if (result.RequiresBrowserFork)
                {
                    if (result.ForkPage is { } forkPage)
                        Process.Start(new ProcessStartInfo(forkPage.ToString()) { UseShellExecute = true });
                    GitHubSetupStatus = result.Status;
                    GitHubStatus = "GitHub sign-in succeeded. Complete the fork in your browser, then choose Set up or repair repository.";
                    _isGitHubRepositoryReady = false;
                    return;
                }

                if (!result.RepositoryReady) return;
                _settings.GitHubOwner = result.Owner;
                _settings.GitHubRepository = result.Repository;
                _settings.GitHubBranch = result.DataBranch;
                GitHubAccountDestination.SaveCurrent(_settings);
                SaveSettings();
                _isGitHubRepositoryReady = true;
                GitHubViewerUrl = result.ViewerUrl ?? string.Empty;
                GitHubSetupStatus = result.Status;
                GitHubStatus = result.Status;
                OnPropertyChanged(nameof(GitHubOwner));
                OnPropertyChanged(nameof(GitHubRepository));
                OnPropertyChanged(nameof(GitHubBranch));
            });
            AppLog.Info($"GitHub repository setup finished; ready={result.RepositoryReady}; pages={result.PagesEnabled}; branchCreated={result.DataBranchCreated}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            GitHubSetupStatus = "Repository setup was cancelled because the GitHub account or destination changed.";
        }
        catch (GitHubAuthorizationException exception)
        {
            HandleGitHubAuthorizationFailure(exception);
        }
        catch (Exception exception) when (exception is GitHubApiException or ArgumentException or HttpRequestException or TaskCanceledException)
        {
            GitHubSetupStatus = exception is GitHubApiException or ArgumentException
                ? exception.Message
                : "Repository setup could not reach GitHub. Retry when the network is available.";
            GitHubStatus = GitHubSetupStatus;
            AppLog.Failure("GitHub repository setup", exception);
        }
        finally
        {
            if (setupGateEntered) _githubRepositorySetupGate.Release();
            OnPropertyChanged(nameof(IsGitHubRepositoryReady));
            OnPropertyChanged(nameof(CanBuildGitHubPreview));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private async Task SignInToGitHubAsync()
    {
        if (!HasGitHubOAuthClientId)
        {
            AppLog.Warning("GitHub OAuth sign-in unavailable: this build has no configured OAuth client ID.");
            GitHubStatus = "This build has no publisher-configured GitHub OAuth Client ID. Sign-in cannot start yet.";
            return;
        }

        IsSignInRunning = true;
        AppLog.Action("GitHub OAuth sign-in attempt started.");
        GitHubStatus = "Requesting a one-time GitHub device code…";
        try
        {
            var session = await _githubDeviceFlow.StartAsync(GitHubOAuthConfiguration.ClientId);
            if (!string.Equals(session.VerificationUri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                throw new GitHubAuthorizationException("GitHub returned an unexpected authorization address.");

            Process.Start(new ProcessStartInfo(session.VerificationUri.ToString()) { UseShellExecute = true });
            var choice = MessageBox.Show(
                $"Enter this one-time code on GitHub:\n\n{session.UserCode}\n\nAchievementSync requests public_repo access. This allows it to create and update public repositories but does not grant access to private repository contents. GitHub Pages setup may still need to be completed once in repository Settings → Pages.\n\nThe code expires in about {Math.Max(1, session.ExpiresInSeconds / 60)} minutes. Continue waiting for authorization?",
                "Connect AchievementSync to GitHub",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Information);
            if (choice != MessageBoxResult.OK)
            {
                GitHubStatus = "GitHub sign-in was cancelled. No data was sent.";
                AppLog.Info("GitHub OAuth sign-in cancelled by the user.");
                return;
            }

            GitHubStatus = "Waiting for approval in the browser…";
            var token = await _githubDeviceFlow.PollForTokenAsync(GitHubOAuthConfiguration.ClientId, session);
            var account = await _githubSyncClient.GetCurrentUserAsync(token.AccessToken);
            if (!account.HasRepositoryWriteAccess)
                throw new GitHubAuthorizationException("GitHub did not grant public_repo access required to write public achievement and save data. Review the authorization request and connect again.");
            _githubTokenStore.Write(token.ToStoredCredential().Serialize());
            ApplyAuthenticatedGitHubAccount(account);
            IsGitHubSignedIn = true;
            GitHubStatus = $"Connected as {account.Login}. Setting up your personal Achievement Viewer repository…";
            RefreshGitHubAvatar();
            await RunGitHubRepositorySetupAsync(token.AccessToken, _githubOperations.Token);
            AppLog.Info("GitHub OAuth sign-in succeeded; credential stored securely.");
        }
        catch (Exception exception)
        {
            IsGitHubSignedIn = false;
            GitHubStatus = exception is GitHubAuthorizationException or GitHubApiException
                ? exception.Message
                : "GitHub sign-in failed. Check your network and the local log.";
            AppLog.Failure("GitHub OAuth sign-in", exception);
        }
        finally
        {
            IsSignInRunning = false;
        }
    }

    public async Task ConnectGitHubWithTokenAsync(string token)
    {
        if (_isSignInRunning) return;
        if (IsGitHubSignedIn)
        {
            GitHubStatus = "Disconnect the current GitHub account before switching to another account.";
            return;
        }
        var cleaned = token?.Trim() ?? string.Empty;
        if (cleaned.Length is < 20 or > 5000)
        {
            AppLog.Warning("GitHub token sign-in failed: token input length was invalid.");
            GitHubStatus = "Paste a fine-grained GitHub personal access token, then choose Connect with token.";
            return;
        }
        if (!GitHubAchievementSyncClient.IsFineGrainedPersonalAccessToken(cleaned))
        {
            AppLog.Warning("GitHub token sign-in failed: token type was not a supported fine-grained PAT.");
            GitHubStatus = "Connect with token accepts a fine-grained PAT with Contents: read and write. Use Sign in with OAuth to authorize repository uploads through GitHub.";
            return;
        }

        IsSignInRunning = true;
        AppLog.Action("GitHub fine-grained token verification started.");
        GitHubStatus = "Checking the token with GitHub…";
        try
        {
            var account = await _githubSyncClient.GetCurrentUserAsync(cleaned);
            _githubTokenStore.Write(new GitHubStoredCredential(cleaned, "bearer", "contents:read,contents:write", null, null, null).Serialize());
            ApplyAuthenticatedGitHubAccount(account);
            IsGitHubSignedIn = true;
            GitHubStatus = $"Connected as {account.Login}. Checking or creating your public Achievement Viewer repository…";
            RefreshGitHubAvatar();
            await RunGitHubRepositorySetupAsync(cleaned, _githubOperations.Token);
            AppLog.Info("GitHub fine-grained token authentication succeeded; credential stored securely.");
        }
        catch (Exception exception)
        {
            IsGitHubSignedIn = false;
            GitHubStatus = exception is GitHubAuthorizationException or GitHubApiException
                ? exception.Message
                : "GitHub token verification failed. Check the token and local log.";
            AppLog.Failure("GitHub fine-grained token authentication", exception);
        }
        finally
        {
            IsSignInRunning = false;
        }
    }

    private void DisconnectGitHub()
    {
        AppLog.Action("GitHub disconnect requested.");
        try
        {
            GitHubAccountDestination.SaveCurrent(_settings);
            InvalidateGitHubAccountOperations();
            _githubTokenStore.Delete();
            _settings.GitHubLogin = string.Empty;
            _settings.GitHubDisplayName = string.Empty;
            _settings.GitHubAvatarUrl = string.Empty;
            SaveSettings();
            GitHubAvatarImage = null;
            IsGitHubSignedIn = false;
            _isGitHubIdentityVerified = false;
            _isGitHubRepositoryReady = false;
            OnPropertyChanged(nameof(IsGitHubRepositoryReady));
            GitHubViewerUrl = string.Empty;
            GitHubSetupStatus = "GitHub account disconnected.";
            InvalidateGitHubPreview("GitHub account disconnected. Connect again before previewing changes.");
            GitHubStatus = "GitHub account disconnected. The credential was removed from Windows Credential Manager.";
            AppLog.Info("GitHub credential disconnected and removed from secure storage.");
        }
        catch (Exception exception)
        {
            GitHubStatus = "Could not remove the GitHub credential. Check the local log.";
            AppLog.Failure("GitHub disconnect", exception);
        }
    }

    private async Task BuildGitHubPreviewAsync()
    {
        var operationToken = _githubOperations.Token;
        var token = await ReadGitHubTokenAsync(operationToken);
        if (token is null) return;
        IsPushPreviewRunning = true;
        AppLog.Action("GitHub achievement preview generation started.");
        GitHubStatus = "Checking your repository and merging achievement progress…";
        try
        {
            if (!string.Equals(GitHubOwner, _settings.GitHubLogin, StringComparison.OrdinalIgnoreCase))
                throw new GitHubApiException("Choose a repository owned by the connected GitHub account.");

            var target = new GitHubSyncTarget(GitHubOwner, GitHubRepository);
            var exportPlan = await BuildGitHubAchievementExportsAsync(operationToken);
            var planned = exportPlan.Files;
            var failures = exportPlan.Failures;
            if (planned.Count == 0)
            {
                _githubPreview = null;
                ExportFiles.Clear();
                SelectedExport = null;
                OnPropertyChanged(nameof(HasPreviewFiles));
                OnPropertyChanged(nameof(CanPushGitHubPreview));
                PreviewStatus = failures.Count == 0
                    ? "No games with an unlocked achievement are ready to preview. Scan configured sources and review Steam AppID mappings."
                    : "No usable local exports. " + string.Join(" ", failures.Take(3));
                GitHubStatus = "Nothing to preview.";
                AppLog.Warning($"GitHub achievement preview had no exportable files; localFailures={failures.Count}.");
                return;
            }
            if (failures.Count > 0)
                AppLog.Warning($"GitHub preview skipped {failures.Count} local source item(s).");
            var builtPreview = await _githubSyncClient.BuildPreviewAsync(token, target, planned, operationToken);
            operationToken.ThrowIfCancellationRequested();
            _githubPreview = builtPreview;
            AppLog.Info($"GitHub achievement preview completed; plannedFiles={planned.Count}; remoteChanges={_githubPreview.Changes.Count}; newUnlocks={_githubPreview.Changes.Sum(change => change.NewUnlockCount)}.");
            ExportFiles.Clear();
            foreach (var change in _githubPreview.Changes)
            {
                ExportFiles.Add(new ExportPreviewFileViewModel(new AchievementExportFile(
                    change.RelativePath, change.AppId, change.AchievementCount, change.ProposedJson), change.NewUnlockCount));
            }
            SelectedExport = ExportFiles.FirstOrDefault();
            OnPropertyChanged(nameof(HasPreviewFiles));
            OnPropertyChanged(nameof(CanPushGitHubPreview));
            PreviewStatus = _githubPreview.Changes.Count == 0
                ? "No remote changes are needed. Nothing will be uploaded."
                : $"{_githubPreview.Changes.Count:N0} AppID file(s) ready · {_githubPreview.Changes.Sum(change => change.NewUnlockCount):N0} new unlock(s). Review JSON and platform markers, then explicitly confirm Push.";
            GitHubStatus = _githubPreview.Changes.Count == 0
                ? $"{target.Owner}/{target.Repository} ({target.Branch}) is up to date."
                : $"Preview ready for {target.Owner}/{target.Repository} ({target.Branch}). Nothing has been uploaded.";
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
        {
            GitHubStatus = "The preview was cancelled because the GitHub account or destination changed.";
        }
        catch (Exception exception)
        {
            _githubPreview = null;
            ExportFiles.Clear();
            SelectedExport = null;
            OnPropertyChanged(nameof(HasPreviewFiles));
            OnPropertyChanged(nameof(CanPushGitHubPreview));
            if (exception is GitHubAuthorizationException authorizationFailure)
                HandleGitHubAuthorizationFailure(authorizationFailure);
            GitHubStatus = exception is GitHubAuthorizationException or GitHubApiException or ArgumentException or InvalidDataException
                ? exception.Message
                : "Could not build a GitHub preview. Check the local log.";
            AppLog.Failure("GitHub achievement preview", exception);
        }
        finally
        {
            IsPushPreviewRunning = false;
        }
    }

    private async Task PushGitHubPreviewAsync(bool requireConfirmation = true)
    {
        var operationToken = _githubOperations.Token;
        var token = await ReadGitHubTokenAsync(operationToken);
        if (token is null) return;

        var preview = _githubPreview;
        if (preview is null || preview.Changes.Count == 0)
        {
            // The library may have changed since the last preview; build a fresh one before pushing.
            await BuildGitHubPreviewAsync();
            preview = _githubPreview;
            if (preview is null) return;
            if (preview.Changes.Count == 0)
            {
                GitHubStatus = $"{GitHubOwner}/{GitHubRepository} ({GitHubBranch}) is already up to date.";
                PreviewStatus = "No remote changes are needed. Nothing will be uploaded.";
                return;
            }
        }

        if (requireConfirmation)
        {
            var paths = string.Join(Environment.NewLine, preview.Changes.Take(12).Select(change => "• " + change.RelativePath));
            if (preview.Changes.Count > 12) paths += $"{Environment.NewLine}• …and {preview.Changes.Count - 12:N0} more files (all listed in the preview).";
            var confirmation = MessageBox.Show(
                $"Push {preview.Changes.Count:N0} AppID file(s) to {preview.Target.Owner}/{preview.Target.Repository} on branch {preview.Target.Branch}?\n\n{paths}\n\nReviewed achievement JSON and empty platform/blacklist markers will be sent. Achievement IDs, earned states, and available unlock times will be visible in that repository. Original save files, local paths, and credentials are not included.",
                "Confirm GitHub achievement sync",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirmation != MessageBoxResult.Yes) return;
        }

        IsPushRunning = true;
        AppLog.Action($"Reviewed achievement push started; files={preview.Changes.Count}.");
        GitHubStatus = "Uploading the reviewed changes to GitHub…";
        try
        {
            var result = await _githubSyncClient.PushAsync(token, preview, operationToken);
            SaveSettings();
            RefreshAutoSyncStatus();
            _githubPreview = null;
            OnPropertyChanged(nameof(CanPushGitHubPreview));
            GitHubStatus = result.Pushed
                ? $"Pushed {result.UpdatedFiles:N0} file(s) with {result.NewUnlocks:N0} new unlock(s). Latest commit: {result.CommitUrl}"
                : "No changes were pushed.";
            PreviewStatus = "Push completed. Build a new preview to check for further changes.";
            AppLog.Info($"Reviewed achievement push finished; pushed={result.Pushed}; files={result.UpdatedFiles}; newUnlocks={result.NewUnlocks}.");
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
        {
            _githubPreview = null;
            GitHubStatus = "The push was cancelled because the GitHub account or destination changed.";
        }
        catch (Exception exception)
        {
            _githubPreview = null;
            OnPropertyChanged(nameof(CanPushGitHubPreview));
            if (exception is GitHubAuthorizationException authorizationFailure)
                HandleGitHubAuthorizationFailure(authorizationFailure);
            GitHubStatus = exception is GitHubAuthorizationException or GitHubApiException
                ? exception.Message
                : "GitHub push failed. Rebuild the preview before retrying.";
            AppLog.Failure("Reviewed achievement push", exception);
        }
        finally
        {
            IsPushRunning = false;
        }
    }

    private async Task<string?> ReadGitHubTokenAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var credential = GitHubStoredCredential.Parse(_githubTokenStore.Read());
            if (credential is null)
            {
                HandleGitHubAuthorizationFailure(new GitHubAuthorizationException("GitHub sign-in has expired or was removed. Connect again."));
                return null;
            }

            if (credential.NeedsRefresh())
            {
                if (string.IsNullOrWhiteSpace(credential.RefreshToken)
                    || credential.RefreshTokenExpiresAtUtc is { } refreshExpiry && refreshExpiry <= DateTimeOffset.UtcNow)
                {
                    HandleGitHubAuthorizationFailure(new GitHubAuthorizationException("GitHub sign-in expired. Connect your account again."));
                    return null;
                }

                try
                {
                    var rotated = await _githubDeviceFlow.RefreshAsync(GitHubOAuthConfiguration.ClientId, credential.RefreshToken, cancellationToken);
                    credential = rotated.ToStoredCredential();
                    _githubTokenStore.Write(credential.Serialize());
                    AppLog.Info("GitHub access token refreshed.");
                }
                catch (GitHubAuthorizationException exception)
                {
                    HandleGitHubAuthorizationFailure(exception);
                    return null;
                }
            }

            var actualAccount = await _githubSyncClient.GetCurrentUserAsync(credential.AccessToken, cancellationToken).ConfigureAwait(false);
            if (!_isGitHubIdentityVerified
                || !string.Equals(actualAccount.Login, _settings.GitHubLogin, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(actualAccount.Login, _settings.GitHubOwner, StringComparison.OrdinalIgnoreCase))
            {
                await Application.Current!.Dispatcher.InvokeAsync(() =>
                {
                    ApplyAuthenticatedGitHubAccount(actualAccount);
                    IsGitHubSignedIn = true;
                    GitHubSetupStatus = "The saved token belongs to a different GitHub identity. Updating and validating that account's repository…";
                    _ = RunGitHubRepositorySetupAsync(credential.AccessToken, _githubOperations.Token);
                });
                return null;
            }

            return credential.AccessToken;
        }
        catch (GitHubAuthorizationException)
        {
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception)
        {
            GitHubStatus = "Could not verify the secure GitHub credential with GitHub. Check the network, then retry; no sync was started.";
            AppLog.Failure("Reading or refreshing the secure GitHub credential", exception);
            return null;
        }
    }

    private void HandleGitHubAuthorizationFailure(GitHubAuthorizationException exception)
    {
        AppLog.Failure("GitHub authorization", exception);
        GitHubAccountDestination.SaveCurrent(_settings);
        InvalidateGitHubAccountOperations();
        try
        {
            _githubTokenStore.Delete();
        }
        catch (Exception storageException)
        {
            AppLog.Warning($"Could not remove rejected GitHub credential: {storageException.GetType().Name}.");
        }
        IsGitHubSignedIn = false;
        _isGitHubIdentityVerified = false;
        _isGitHubRepositoryReady = false;
        _settings.GitHubLogin = string.Empty;
        SaveSettings();
        _githubPreview = null;
        ExportFiles.Clear();
        SelectedExport = null;
        OnPropertyChanged(nameof(HasPreviewFiles));
        OnPropertyChanged(nameof(CanPushGitHubPreview));
        OnPropertyChanged(nameof(IsGitHubRepositoryReady));
        GitHubViewerUrl = string.Empty;
        GitHubSetupStatus = "GitHub authorization is no longer active. Connect again before setting up or syncing.";
        PreviewStatus = "GitHub authorization is no longer active. Connect again before previewing changes.";
        GitHubStatus = exception.Message;
    }

    private void InvalidateGitHubPreview(string? reason = null)
    {
        if (_githubPreview is null) return;
        _githubPreview = null;
        ExportFiles.Clear();
        SelectedExport = null;
        PreviewStatus = reason ?? "The repository target changed. Build a new preview before reviewing files.";
        OnPropertyChanged(nameof(HasPreviewFiles));
        OnPropertyChanged(nameof(CanPushGitHubPreview));
    }

    // Automatically pushes the affected AppID only when a genuinely new unlock is
    // observed by the running-game file monitor. Never runs on app start, launches, or
    // ordinary scans; the caller is the achievement-file watcher path only.
    public void RequestAutoSyncAfterUnlock(string appId)
    {
        if (!_settings.AutoSyncAfterUnlock) return;
        if (!PlatformGameIdentity.IsTrackableIdentity(appId)) return;
        lock (_autoSyncGate)
        {
            if (!_autoSyncPending.Add(appId)) return; // already queued; coalesce duplicates
        }
        _ = ProcessAutoSyncQueueAsync();
    }

    private async Task ProcessAutoSyncQueueAsync()
    {
        lock (_autoSyncGate)
        {
            if (_autoSyncRunning) return;
            _autoSyncRunning = true;
        }

        try
        {
            while (true)
            {
                string appId;
                lock (_autoSyncGate)
                {
                    if (_autoSyncPending.Count == 0) { _autoSyncRunning = false; return; }
                    appId = _autoSyncPending.First();
                    _autoSyncPending.Remove(appId);
                }
                await SyncUnlockedGameAsync(appId);
            }
        }
        catch (Exception exception)
        {
            AppLog.Warning($"The auto-sync queue stopped unexpectedly: {exception.GetType().Name}.");
            lock (_autoSyncGate) _autoSyncRunning = false;
        }
    }

    private async Task SyncUnlockedGameAsync(string appId)
    {
        if (!_isGitHubRepositoryReady)
        {
            AutoSyncStatus = "Auto-sync is paused until your Achievement Viewer repository setup is complete.";
            return;
        }
        var operationToken = _githubOperations.Token;
        var token = await ReadGitHubTokenAsync(operationToken);
        if (token is null) { AutoSyncStatus = "Auto-sync is paused until you connect GitHub again."; return; }

        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var exportTask = Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    var game = Games.FirstOrDefault(item => string.Equals(item.Identity, appId, StringComparison.Ordinal));
                    return game is null ? null : game.Profile;
                });
                var profile = exportTask is null ? null : await exportTask;
                if (profile is null) { AutoSyncStatus = $"Auto-sync skipped game {appId}: it is no longer in the library."; return; }
                // Same multi-platform exporter as the manual preview and bulk sync, restricted to this stable game identity:
                // registered platform adapters, <Platform>.platform markers, blacklist markers and
                // union/never-downgrade merging all apply.
                var exportPlan = await BuildGitHubAchievementExportsAsync(operationToken, onlyAppId: appId);
                var planned = exportPlan.Files.Where(file => string.Equals(file.AppId, appId, StringComparison.Ordinal)
                    || (AppIdValidator.IsValid(profile.AppId) && string.Equals(file.AppId, profile.AppId, StringComparison.Ordinal))).ToList();
                var failures = exportPlan.Failures;
                if (planned.Count == 0) { AutoSyncStatus = failures.Count == 0
                    ? $"Auto-sync skipped {profile.Title ?? appId}: no achievement changes to push."
                    : $"Auto-sync skipped {profile.Title ?? appId}: {string.Join("; ", failures.Take(3))}"; return; }
                if (!string.Equals(GitHubOwner, _settings.GitHubLogin, StringComparison.OrdinalIgnoreCase))
                    throw new GitHubApiException("Choose a repository owned by the connected GitHub account.");

                var target = new GitHubSyncTarget(GitHubOwner, GitHubRepository);
                var preview = await _githubSyncClient.BuildPreviewAsync(token, target, planned, operationToken);
                if (preview.Changes.Count == 0) { AutoSyncStatus = $"Auto-sync: {profile.Title ?? appId} is already up to date."; return; }
                var result = await _githubSyncClient.PushAsync(token, preview, operationToken);
                AutoSyncStatus = $"Auto-sync: pushed {profile.Title ?? appId} ({result.NewUnlocks:N0} new unlock(s)).";
                AppLog.Info($"Unlock-triggered achievement push succeeded; appId={appId}; files={result.UpdatedFiles}; newUnlocks={result.NewUnlocks}.");
                AppLog.Info(AutoSyncStatus);
                InvalidateGitHubPreview($"{profile.Title ?? appId} was just auto-synced, so the repository changed. Build a new preview before reviewing files.");
                return;
            }
            catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                var retryable = exception is GitHubApiException or HttpRequestException or TaskCanceledException;
                if (!retryable || attempt == maxAttempts)
                {
                    AutoSyncStatus = exception is GitHubApiException or GitHubAuthorizationException
                        ? $"Auto-sync failed for {appId}: {exception.Message}"
                        : $"Auto-sync failed for {appId}. Check the local log.";
                    AppLog.Failure($"Unlock-triggered achievement push for AppID {appId}", exception);
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), operationToken);
            }
        }
    }

    private async Task SyncAllMetadataAsync()
    {
        if (_isSyncAllRunning) return;
        var operationToken = _githubOperations.Token;
        IsSyncAllRunning = true;
        AppLog.Action("Bulk achievement sync started.");
        BulkSyncStatus = "Collecting local achievement sources…";
        try
        {
            var token = await ReadGitHubTokenAsync(operationToken);
            if (token is null) { BulkSyncStatus = "Connect your GitHub account before syncing."; return; }
            if (!string.Equals(GitHubOwner, _settings.GitHubLogin, StringComparison.OrdinalIgnoreCase))
                throw new GitHubApiException("Choose a repository owned by the connected GitHub account.");

            var target = new GitHubSyncTarget(GitHubOwner, GitHubRepository);
            BulkSyncStatus = "Waiting for Game Library achievement data…";
            var exportPlan = await BuildGitHubAchievementExportsAsync(operationToken);
            var planned = exportPlan.Files;
            var failures = exportPlan.Failures;
            var gameCount = planned.Count(file => file.RelativePath.EndsWith("/achievements.json", StringComparison.OrdinalIgnoreCase));
            if (planned.Count == 0)
            {
                BulkSyncResults.Clear();
                foreach (var failure in failures)
                    BulkSyncResults.Add($"Local export — skipped — {failure}");
                BulkSyncStatus = failures.Count == 0
                    ? "No games with an unlocked achievement are ready to sync. Scan a configured source and review its AppID mapping first."
                    : $"No files were ready to sync; {failures.Count:N0} file(s) need attention.";
                OnPropertyChanged(nameof(HasBulkSyncReport));
                return;
            }

            var paths = string.Join(Environment.NewLine, planned.Take(12).Select(file => "• " + file.RelativePath));
            if (planned.Count > 12) paths += $"{Environment.NewLine}• …and {planned.Count - 12:N0} more files.";
            var confirmation = MessageBox.Show(
                $"Sync achievements for {gameCount:N0} game(s) ({planned.Count:N0} total AppID files) to {GitHubOwner}/{GitHubRepository} on branch {GitHubBranch}?\n\n{paths}\n\nThis can include achievements.json, empty platform markers, and blacklist markers. Continue?",
                "Confirm achievement sync",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirmation != MessageBoxResult.Yes)
            {
                BulkSyncStatus = "Metadata sync cancelled. Nothing was uploaded.";
                return;
            }

            GitHubStatus = "Syncing achievement files…";
            var result = await _githubSyncClient.PushBulkAsync(token, target, planned, operationToken);
            BulkSyncResults.Clear();
            foreach (var failure in failures)
            {
                BulkSyncResults.Add($"Local export — skipped — {failure}");
                AppLog.Warning("Achievement export skipped: " + AppLog.SafeText(failure));
            }
            foreach (var entry in result.Entries)
            {
                BulkSyncResults.Add($"{entry.AppId} — {entry.Action} — {entry.Detail}");
                var detail = AppLog.SafeText(entry.Detail);
                if (entry.Action.Equals("failed", StringComparison.OrdinalIgnoreCase)
                    || entry.Action.Equals("error", StringComparison.OrdinalIgnoreCase))
                    AppLog.Warning($"Achievement push failed for AppID {entry.AppId}: {detail}");
                else
                    AppLog.Info($"Achievement push {entry.Action} for AppID {entry.AppId}: {detail}");
            }
            var gamesPushed = result.Entries.Count(entry => entry.Action == "pushed"
                && entry.Detail.StartsWith("achievements.json committed", StringComparison.OrdinalIgnoreCase));
            BulkSyncStatus = result.Pushed
                ? $"Sync complete: {gamesPushed:N0}/{gameCount:N0} game(s) updated · {result.Summary}"
                : $"Nothing to sync: {result.Summary}";
            if (result.Pushed)
            {
                SaveSettings();
            }
            if (failures.Count > 0 && result.Pushed)
                BulkSyncStatus += $" · {failures.Count:N0} source item(s) skipped";
            if (result.CommitUrl is not null) GitHubStatus = $"Achievement files synced to {target.Owner}/{target.Repository} ({target.Branch}). Latest commit: {result.CommitUrl}";
            OnPropertyChanged(nameof(HasBulkSyncReport));
            AppLog.Info($"Bulk achievement sync finished. plannedGames={gameCount}; plannedFiles={planned.Count}; pushed={result.Pushed}; filesPushed={result.AchievementFilesPushed}; unchanged={result.AchievementFilesUnchanged}; failed={result.AchievementFilesFailed + failures.Count}.");
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
        {
            BulkSyncStatus = "Bulk sync stopped because the GitHub account or repository destination changed.";
        }
        catch (Exception exception)
        {
            if (exception is GitHubAuthorizationException authorizationFailure) HandleGitHubAuthorizationFailure(authorizationFailure);
            BulkSyncStatus = exception is GitHubApiException or GitHubAuthorizationException or ArgumentException or InvalidDataException
                ? "Bulk sync failed: " + exception.Message
                : "Bulk sync failed. Check the local log.";
            GitHubStatus = BulkSyncStatus;
            AppLog.Failure("Bulk achievement sync", exception);
        }
        finally
        {
            IsSyncAllRunning = false;
        }
    }

    private async Task<(IReadOnlyList<AchievementExportFile> Files, IReadOnlyList<string> Failures,
        IReadOnlyList<SteamAppIdResolution> Resolutions)> BuildGitHubAchievementExportsAsync(
        CancellationToken cancellationToken = default,
        string? onlyAppId = null)
    {
        await RefreshPlatformCredentialsAsync(cancellationToken);

        // Sync Activity uses the profiles already discovered for Game Library. Wait for source discovery,
        // but don't wait for optional public metadata or artwork requests; they are not needed to export unlocks.
        while (IsScanning)
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);

        var libraryProfiles = await SnapshotLibraryProfilesAsync();
        var selectedProfile = onlyAppId is null
            ? null
            : libraryProfiles.FirstOrDefault(profile => string.Equals(profile.Identity, onlyAppId, StringComparison.Ordinal));
        var onlyAppIds = onlyAppId is null ? null : new HashSet<string>(StringComparer.Ordinal) { onlyAppId };
        if (selectedProfile is { IsNativePlatformGame: true } && AppIdValidator.IsValid(selectedProfile.AppId))
            onlyAppIds!.Add(selectedProfile.AppId);
        foreach (var profile in libraryProfiles.Where(profile => !profile.IsNativePlatformGame && profile.UnlockedCount > 0
                     && (onlyAppIds is null || onlyAppIds.Contains(profile.AppId))))
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteMetadataAchievementFile(profile.AppId, profile);
        }

        var (mergeMetadata, mergeFailures) = MetadataAchievementExportPlanner.Build(
            MetadataRoot, onlyAppIds, includeLockedOnly: true);
        var metadataFiles = mergeMetadata.Select(file => new AchievementExportFile(
            file.RelativePath, file.AppId, file.KnownStates, file.Json)).ToArray();
        var failures = mergeFailures
            .Select(failure => $"AppID {failure.AppId}: {failure.Reason}")
            .ToList();
        var snapshots = new List<PlatformGameSnapshot>();
        var options = BuildPlatformSourceOptions();

        try
        {
            var platformReport = await _platformScanService.ScanAsync(options, cancellationToken: cancellationToken).ConfigureAwait(false);
            snapshots.AddRange(_platformSnapshots);
            snapshots.AddRange(platformReport.Snapshots);
            if (platformReport.Messages.Count > 0)
                failures.AddRange(platformReport.Messages.Take(12));
            snapshots = PlatformSnapshotStore.MergeSnapshots(snapshots).ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            failures.Add($"Platform source scan: skipped ({exception.GetType().Name}).");
        }

        var resolver = new SteamAppIdResolver(
            SteamDbAppIdLookup.LookupAppIdAsync,
            appId => _localCatalogCache.LoadCatalog(appId)?.Achievements);
        var plan = await PlatformAchievementExportBuilder.BuildAsync(
            metadataFiles,
            snapshots,
            resolver,
            _settings.SteamAppIdOverrides,
            _settings.PlatformBlacklist,
            cancellationToken,
            onlyAppIds).ConfigureAwait(false);
        failures.AddRange(await PersistCanonicalAchievementFilesAsync(plan.CanonicalFiles, cancellationToken)
            .ConfigureAwait(false));

        // GitHub always uploads the same canonical files that are discoverable from the local metadata root.
        var (metadata, metadataFailures) = MetadataAchievementExportPlanner.Build(MetadataRoot, onlyAppIds);
        failures.AddRange(metadataFailures
            .Select(failure => $"AppID {failure.AppId}: {failure.Reason}")
            .Where(message => !failures.Contains(message, StringComparer.Ordinal)));
        var unlockedAppIds = metadata
            .Where(file => MetadataAchievementExportPlanner.ContainsUnlockedAchievement(file.Json))
            .Select(file => file.AppId)
            .ToHashSet(StringComparer.Ordinal);
        var steamMappedNativeIdentities = plan.Resolutions
            .Where(resolution => AppIdValidator.IsValid(resolution.ResolvedSteamAppId)
                && resolution.Confidence is SteamMappingConfidence.Exact or SteamMappingConfidence.High or SteamMappingConfidence.Override)
            .Select(resolution => PlatformGameIdentity.CreateKey(resolution.Platform, resolution.SourceGameId))
            .ToHashSet(StringComparer.Ordinal);
        var nativeSnapshots = snapshots.Where(snapshot => !snapshot.Platform.Equals("steam", StringComparison.OrdinalIgnoreCase)
                && !steamMappedNativeIdentities.Contains(PlatformGameIdentity.CreateKey(snapshot.Platform, snapshot.GameId))
                && (onlyAppId is null || string.Equals(
                    PlatformGameIdentity.CreateKey(snapshot.Platform, snapshot.GameId), onlyAppId, StringComparison.Ordinal)))
            .GroupBy(snapshot => PlatformGameIdentity.CreateKey(snapshot.Platform, snapshot.GameId), StringComparer.Ordinal)
            .Select(group => group.Last()).ToArray();
        var nativeFiles = nativeSnapshots.SelectMany(BuildNativePlatformExportFiles).ToArray();
        var finalFiles = metadata.Select(file => new AchievementExportFile(
                file.RelativePath, file.AppId, file.KnownStates, file.Json))
            .Concat(plan.Files.Where(file => !file.RelativePath.EndsWith("/achievements.json", StringComparison.OrdinalIgnoreCase)
                && unlockedAppIds.Contains(file.AppId)))
            .Concat(nativeFiles)
            .OrderBy(file => file.RelativePath, StringComparer.Ordinal)
            .ToArray();
        return (finalFiles, failures, plan.Resolutions);
    }

    private static IReadOnlyList<AchievementExportFile> BuildNativePlatformExportFiles(PlatformGameSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.Platform) || string.IsNullOrWhiteSpace(snapshot.GameId)
            || snapshot.Achievements.Count == 0) return [];

        var platform = PlatformGameIdentity.NormalizePlatform(snapshot.Platform);
        var identity = PlatformGameIdentity.CreateKey(platform, snapshot.GameId);
        var gameSegment = PlatformGameIdentity.CreateRepositorySegment(platform, snapshot.GameId);
        var folder = $"AppID/_platforms/{platform}/{gameSegment}";
        var files = new List<AchievementExportFile>();
        var artworkFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        string? CopyArtwork(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string localPath = path;
            if (Uri.TryCreate(path, UriKind.Absolute, out var uri))
            {
                if (!uri.IsFile) return uri.Scheme is "http" or "https" ? uri.AbsoluteUri : null;
                localPath = uri.LocalPath;
            }
            if (!Path.IsPathRooted(localPath) || !File.Exists(localPath)) return null;
            try
            {
                var info = new FileInfo(localPath);
                if (info.Length is <= 0 or > 16L * 1024 * 1024 || artworkFiles.Count >= 512) return null;
                var bytes = File.ReadAllBytes(localPath);
                var extension = GetArtworkExtension(bytes);
                if (extension is null) return null;
                var name = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..24].ToLowerInvariant() + extension;
                artworkFiles.TryAdd(name, bytes);
                return $"artwork/{name}";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return null;
            }
        }

        var definitions = snapshot.Achievements
            .Where(item => !string.IsNullOrWhiteSpace(item.Id))
            .OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(item => new
            {
                id = item.Id,
                name = item.Name,
                description = item.Description,
                iconPath = CopyArtwork(item.IconPath),
                iconGrayPath = CopyArtwork(item.IconGrayPath),
                trophyType = item.TrophyType,
                rarityPercent = item.RarityPercent,
                hidden = item.Hidden
            }).ToArray();
        if (definitions.Length == 0) return [];

        var progress = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var achievement in snapshot.Achievements.Where(item => item.EarnedKnown && !string.IsNullOrWhiteSpace(item.Id)))
        {
            progress[achievement.Id] = new
            {
                earned = achievement.Earned,
                earned_time = achievement.Earned && achievement.EarnedTimeUnix > 0 ? achievement.EarnedTimeUnix : 0
            };
        }

        var gameInfo = new
        {
            schemaVersion = 1,
            platform,
            nativeGameId = snapshot.GameId,
            title = snapshot.Title,
            installPath = Portable(snapshot.InstallPath),
            savePath = Portable(snapshot.SavePath),
            resolvedSteamAppId = AppIdValidator.IsValid(snapshot.ResolvedSteamAppId) ? snapshot.ResolvedSteamAppId : null,
            sourcePath = Portable(snapshot.SourcePath),
            definitionSourcePath = Portable(snapshot.DefinitionSourcePath ?? snapshot.SourcePath),
            progressSourcePath = Portable(snapshot.ProgressSourcePath ?? snapshot.SourcePath),
            configuredSourceId = snapshot.ConfiguredSourceId,
            hasCompleteCatalog = snapshot.HasCompleteCatalog,
            achievementCount = definitions.Length
        };
        var restoration = new
        {
            schemaVersion = 1,
            identity,
            platform,
            nativeGameId = snapshot.GameId,
            title = snapshot.Title,
            installPath = Portable(snapshot.InstallPath),
            savePath = Portable(snapshot.SavePath),
            sourcePath = Portable(snapshot.SourcePath),
            definitionSourcePath = Portable(snapshot.DefinitionSourcePath ?? snapshot.SourcePath),
            progressSourcePath = Portable(snapshot.ProgressSourcePath ?? snapshot.SourcePath),
            configuredSourceId = snapshot.ConfiguredSourceId,
            resolvedSteamAppId = AppIdValidator.IsValid(snapshot.ResolvedSteamAppId) ? snapshot.ResolvedSteamAppId : null,
            hasCompleteCatalog = snapshot.HasCompleteCatalog,
            definitionsPath = $"{folder}/achievement-definitions.json",
            progressPath = $"{folder}/achievements.json"
        };
        var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
        files.Add(new AchievementExportFile($"{folder}/game-info.json", identity, definitions.Length,
            JsonSerializer.Serialize(gameInfo, jsonOptions)));
        files.Add(new AchievementExportFile($"{folder}/achievement-definitions.json", identity, definitions.Length,
            JsonSerializer.Serialize(definitions, jsonOptions)));
        files.Add(new AchievementExportFile($"{folder}/achievements.json", identity, progress.Count,
            JsonSerializer.Serialize(progress, jsonOptions)));
        files.Add(new AchievementExportFile($"{folder}/platform-restoration.json", identity, definitions.Length,
            JsonSerializer.Serialize(restoration, jsonOptions)));
        foreach (var (name, bytes) in artworkFiles.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            files.Add(new AchievementExportFile($"{folder}/artwork/{name}", identity, 0, string.Empty, bytes));
        return files;

        static string? Portable(string? path) => string.IsNullOrWhiteSpace(path)
            ? null
            : PathSanitizer.Sanitize(path);

        static string? GetArtworkExtension(byte[] bytes)
        {
            if (bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })) return ".png";
            if (bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff) return ".jpg";
            if (bytes.AsSpan().StartsWith("GIF8"u8)) return ".gif";
            if (bytes.Length >= 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8)
                && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8)) return ".webp";
            return null;
        }
    }

    private async Task MergePlatformSnapshotsToCanonicalMetadataAsync(
        IReadOnlyList<PlatformGameSnapshot> snapshots,
        CancellationToken cancellationToken = default)
    {
        if (snapshots.Count == 0) return;
        var (existing, failures) = MetadataAchievementExportPlanner.Build(
            MetadataRoot, includeLockedOnly: true);
        var existingFiles = existing.Select(file => new AchievementExportFile(
            file.RelativePath, file.AppId, file.KnownStates, file.Json)).ToArray();
        var resolver = new SteamAppIdResolver(
            SteamDbAppIdLookup.LookupAppIdAsync,
            appId => _localCatalogCache.LoadCatalog(appId)?.Achievements);
        var plan = await PlatformAchievementExportBuilder.BuildAsync(
            existingFiles,
            snapshots,
            resolver,
            _settings.SteamAppIdOverrides,
            _settings.PlatformBlacklist,
            cancellationToken).ConfigureAwait(false);
        var writeFailures = await PersistCanonicalAchievementFilesAsync(plan.CanonicalFiles, cancellationToken)
            .ConfigureAwait(false);
        var issueCount = failures.Count + writeFailures.Count;
        if (issueCount > 0)
            AppLog.Warning($"Platform achievement conversion kept {issueCount} local item(s) out of the Steam metadata export.");
    }

    private static async Task<IReadOnlyList<string>> PersistCanonicalAchievementFilesAsync(
        IReadOnlyList<AchievementExportFile> files,
        CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        var metadataRoot = MetadataRoot;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!AppIdValidator.IsValid(file.AppId)
                || !string.Equals(file.RelativePath, $"AppID/{file.AppId}/achievements.json", StringComparison.Ordinal)) continue;

            var directory = Path.Combine(metadataRoot, file.AppId);
            var destination = Path.Combine(directory, "achievements.json");
            try
            {
                Directory.CreateDirectory(directory);
                var json = file.Json;
                if (File.Exists(destination))
                {
                    var existingJson = await File.ReadAllTextAsync(destination, cancellationToken).ConfigureAwait(false);
                    // A malformed or non-state file is left intact for review instead of being replaced by a
                    // smaller partial export. Valid files merge as a union and preserve every confirmed unlock.
                    json = AchievementJsonMerge.Merge(json, existingJson);
                    if (AchievementJsonMerge.SemanticallyEqual(existingJson, json)) continue;
                }

                var temporary = destination + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                     16 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
                    {
                        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                        stream.Flush(flushToDisk: true);
                    }
                    File.Move(temporary, destination, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
                                               or System.Text.Json.JsonException or NotSupportedException or System.Security.SecurityException)
            {
                failures.Add($"AppID {file.AppId}: local achievements.json was preserved because it could not be merged ({exception.GetType().Name}).");
            }
        }
        return failures;
    }

    private async Task<GameProfile[]> SnapshotLibraryProfilesAsync()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            return Games.Select(game => game.Profile).ToArray();
        return await dispatcher.InvokeAsync(() => Games.Select(game => game.Profile).ToArray());
    }

    private static string MetadataRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AchievementSync", "metadata");

    /// <summary>
    /// Writes the merged catalog and unlock states to the same viewer-compatible cache used by the library.
    /// Achievement IDs missing from a saved unlock list are represented as locked.
    /// </summary>
    private static void WriteMetadataAchievementFile(string appId, GameProfile profile)
    {
        try
        {
            ViewerAchievementsWriter.WriteAchievementsJson(appId, profile.Achievements);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            AppLog.Warning($"Could not refresh the metadata file for AppID {appId}: {exception.GetType().Name}.");
        }
    }

    private void ClearBulkSyncReport()
    {
        BulkSyncResults.Clear();
        BulkSyncStatus = "Report cleared.";
        OnPropertyChanged(nameof(HasBulkSyncReport));
    }

    public async Task AutoBackupSavesAfterGameSessionAsync(string gameIdentity)
    {
        if (!AutoBackupSavesAfterPlaytime || !PlatformGameIdentity.IsTrackableIdentity(gameIdentity)) return;

        try
        {
            var trackedGame = Games.FirstOrDefault(game => game.Identity == gameIdentity);
            BackupStatus = $"Waiting for {trackedGame?.Title ?? gameIdentity} save files to settle…";
            await Task.Delay(TimeSpan.FromSeconds(2));
            await _saveBackupGate.WaitAsync();
            try
            {
                if (!IsGitHubSignedIn)
                {
                    BackupStatus = "Automatic save backup needs a connected GitHub account.";
                    return;
                }

                while (_isRestoreRunning || _isSyncAllRunning || _isPushRunning || _isPushPreviewRunning)
                    await Task.Delay(TimeSpan.FromMilliseconds(500));

                var game = Games.FirstOrDefault(item => string.Equals(item.Identity, gameIdentity, StringComparison.Ordinal));
                if (game is null) return;
                var stableSaves = await DiscoverStableSaveFilesAsync(gameIdentity);
                if (stableSaves.Count == 0)
                {
                    BackupStatus = $"No save files were found for {game.Title} after the session.";
                    return;
                }
                await BackupSavesCoreAsync(gameIdentity, requireConfirmation: false, discoveredSaves: stableSaves);
            }
            finally
            {
                _saveBackupGate.Release();
            }
        }
        catch (Exception exception)
        {
            BackupStatus = "Automatic save backup failed. Check the local log.";
            AppLog.Warning($"Automatic save backup failed for {gameIdentity}: {exception.GetType().Name}.");
        }
    }

    /// <summary>
    /// Automatic post-session discovery: the same pipeline as manual Backup Saves (native AppData, Steam AppID
    /// resolution, uninstalled games, configured platform saves), narrowed to the finished game's resolved saves
    /// and required to be unchanged across consecutive snapshots before anything is uploaded.
    /// </summary>
    private async Task<IReadOnlyList<DiscoveredSaveFile>> DiscoverStableSaveFilesAsync(
        string gameIdentity, CancellationToken cancellationToken = default)
    {
        var sourceOptions = BuildPlatformSourceOptions();
        var titles = await BuildSaveDiscoveryTitlesAsync(sourceOptions);
        var platformSnapshots = await CollectSaveBackupPlatformSnapshotsAsync(sourceOptions, cancellationToken);
        // Memoize title lookups for this session so the repeated stability passes do not repeat network searches.
        var titleLookups = new System.Collections.Concurrent.ConcurrentDictionary<string, Task<string?>>(StringComparer.Ordinal);
        Task<string?> LookupTitle(string title, CancellationToken token) =>
            titleLookups.GetOrAdd(title, key => SteamDbAppIdLookup.LookupAppIdWithSearchFallbackAsync(key, token));

        return await SaveDiscoveryPipeline.DiscoverStableAsync(
            async token => SaveDiscoveryPipeline.SelectForGameSession(
                 await RunSaveDiscoveryPipelineAsync(titles, sourceOptions, platformSnapshots, LookupTitle, token), gameIdentity),
            TimeSpan.FromSeconds(1),
            maximumAttempts: 4,
            cancellationToken);
    }

    private async Task<IReadOnlyList<DiscoveredSaveFile>> DiscoverAllSaveFilesAsync(
        CancellationToken cancellationToken = default)
    {
        var sourceOptions = BuildPlatformSourceOptions();
        var titles = await BuildSaveDiscoveryTitlesAsync(sourceOptions);
        var platformSnapshots = await CollectSaveBackupPlatformSnapshotsAsync(sourceOptions, cancellationToken);
        return await RunSaveDiscoveryPipelineAsync(
            titles, sourceOptions, platformSnapshots,
            (title, token) => SteamDbAppIdLookup.LookupAppIdWithSearchFallbackAsync(title, token),
            cancellationToken);
    }

    private async Task<Dictionary<string, string>> BuildSaveDiscoveryTitlesAsync(PlatformSourceOptions sourceOptions)
    {
        var titles = await SnapshotGameTitlesAsync();
        foreach (var (appId, title) in SteamInstalledExecutableDiscovery.DiscoverInstalledGameTitles(sourceOptions.SteamRoot))
            titles.TryAdd(appId, title);
        return titles;
    }

    private async Task<IReadOnlyList<PlatformGameSnapshot>> CollectSaveBackupPlatformSnapshotsAsync(
        PlatformSourceOptions sourceOptions, CancellationToken cancellationToken)
    {
        var report = await _platformScanService.ScanAsync(sourceOptions, SaveBackupAdapterPlatforms, cancellationToken);
        return PlatformSnapshotStore.MergeSnapshots(report.Snapshots.Concat(_platformSnapshots))
            .Where(snapshot => SaveBackupAdapterPlatforms.Contains(snapshot.Platform))
            .ToArray();
    }

    private Task<IReadOnlyList<DiscoveredSaveFile>> RunSaveDiscoveryPipelineAsync(
        IReadOnlyDictionary<string, string> titles,
        PlatformSourceOptions sourceOptions,
        IReadOnlyList<PlatformGameSnapshot> platformSnapshots,
        Func<string, CancellationToken, Task<string?>> nativeTitleLookupAsync,
        CancellationToken cancellationToken) =>
        SaveDiscoveryPipeline.DiscoverAsync(
            titles, sourceOptions, platformSnapshots, nativeTitleLookupAsync,
            _platformSaveAppIdResolver, _settings.SteamAppIdOverrides, cancellationToken,
            _platformSaveAppIdResolverGate,
            nativeResolutionReported: (total, mapped) =>
                AppLog.Info($"Native AppData save title resolution finished; saves={total}; SteamMapped={mapped}; noSteamMapping={total - mapped}."));

    private async Task<Dictionary<string, string>> SnapshotGameTitlesAsync()
    {
        var dispatcher = Application.Current?.Dispatcher;
        var gameTitles = dispatcher is null || dispatcher.CheckAccess()
            ? Games.Select(game => (game.AppId, game.Title)).ToArray()
            : await dispatcher.InvokeAsync(() => Games.Select(game => (game.AppId, game.Title)).ToArray());
        return gameTitles.ToDictionary(item => item.AppId, item => item.Title ?? string.Empty,
            StringComparer.Ordinal);
    }

    /// <summary>Backs up discovered save files and the restoration manifest for every game.</summary>
    private async Task BackupSavesAsync()
    {
        await _saveBackupGate.WaitAsync();
        try { await BackupSavesCoreAsync(onlyAppId: null, requireConfirmation: true, discoveredSaves: null); }
        finally { _saveBackupGate.Release(); }
    }

    private async Task<bool> BackupSavesCoreAsync(
        string? onlyAppId,
        bool requireConfirmation,
        IReadOnlyList<DiscoveredSaveFile>? discoveredSaves)
    {
        if (_isBackupRunning) return false;
        if (!_isGitHubRepositoryReady)
        {
            BackupStatus = "Save backup is paused until your Achievement Viewer repository setup is complete.";
            return false;
        }
        var operationToken = _githubOperations.Token;
        IsBackupRunning = true;
        AppLog.Action(requireConfirmation ? "Manual save backup started." : "Automatic post-session save backup started.");
        _backupFilesProcessed = 0;
        _backupFilesTotal = 0;
        _backupBytesProcessed = 0;
        _backupBytesTotal = 0;
        _backupStage = string.Empty;
        OnPropertyChanged(nameof(BackupProgressPercent));
        OnPropertyChanged(nameof(BackupFilesProcessed));
        OnPropertyChanged(nameof(BackupFilesTotal));
        OnPropertyChanged(nameof(BackupBytesProcessed));
        OnPropertyChanged(nameof(BackupBytesTotal));
        BackupStatus = "Discovering save files…";
        try
        {
            var token = await ReadGitHubTokenAsync(operationToken);
            if (token is null) { BackupStatus = "Connect your GitHub account before backing up."; return false; }
            if (!string.Equals(GitHubOwner, _settings.GitHubLogin, StringComparison.OrdinalIgnoreCase))
                throw new GitHubApiException("Choose a repository owned by the connected GitHub account.");

            BackupStatus = "Scanning known save locations…";
            IReadOnlyList<DiscoveredSaveFile> saves = discoveredSaves ?? await DiscoverAllSaveFilesAsync();
            if (onlyAppId is not null)
                saves = saves.Where(save => string.Equals(save.NativeIdentity, onlyAppId, StringComparison.Ordinal)
                    || string.Equals(save.AppId, onlyAppId, StringComparison.Ordinal)).ToArray();
            var savesByApp = saves.GroupBy(save => save.AppId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<DiscoveredSaveFile>)group.ToArray(), StringComparer.Ordinal);
            if (saves.Count == 0)
            {
                if (requireConfirmation && onlyAppId is null)
                    return await MigrateLegacyNativeBackupsOnlyAsync(token, operationToken);
                AppLog.Warning("Save backup stopped: no eligible save files were discovered.");
                BackupStatus = "No save files were discovered under the known locations.";
                return false;
            }

            var plans = new List<SaveBackupPlan>();
            foreach (var (appId, appSaves) in savesByApp.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!AppIdValidator.IsValid(appId)) continue;
                var source = SaveBackupPlanner.ResolveAchievementSource(appId);
                var appScopedSaves = appSaves.Where(save => save.BackupFolder is null).ToArray();
                if (appScopedSaves.Length > 0)
                    plans.Add(await SaveBackupPlanner.BuildAsync(appId, appScopedSaves, source?.Path, source?.Format ?? "json"));
            }

            foreach (var group in saves.Where(save => !string.IsNullOrWhiteSpace(save.BackupFolder))
                         .GroupBy(save => save.BackupFolder!, StringComparer.OrdinalIgnoreCase))
            {
                var sourceSaves = group.ToArray();
                if (sourceSaves.Length == 0) continue;
                plans.Add(await SaveBackupPlanner.BuildAsync(sourceSaves[0].AppId, sourceSaves, null, "json",
                    repositoryFolder: group.Key));
            }

            AppLog.Info($"Save discovery finished; saves={saves.Count}; games={savesByApp.Count}; backupPlans={plans.Count}.");
            _backupFilesTotal = plans.Sum(p => p.Items.Count + 1); // items + 1 manifest per AppID
            _backupBytesTotal = plans.Sum(p => p.Manifest.Saves.Sum(s => s.Size));
            _backupFilesProcessed = 0;
            _backupBytesProcessed = 0;
            BackupStage = "Ready to back up";
            OnPropertyChanged(nameof(BackupFilesTotal));
            OnPropertyChanged(nameof(BackupBytesTotal));
            OnPropertyChanged(nameof(BackupFilesProcessed));
            OnPropertyChanged(nameof(BackupBytesProcessed));
            OnPropertyChanged(nameof(BackupProgressPercent));

            if (plans.Count == 0)
            {
                if (requireConfirmation && onlyAppId is null)
                    return await MigrateLegacyNativeBackupsOnlyAsync(token, operationToken);
                BackupStatus = "No games were found to back up.";
                return false;
            }

            if (requireConfirmation)
            {
                var confirmation = MessageBox.Show(
                    $"Back up {plans.Count:N0} game(s) with {saves.Count:N0} save file(s) to {GitHubOwner}/{GitHubRepository} on branch {GitHubBranch}?\n\n" +
                    "Save files and a restoration manifest will be committed. Achievement data (achievements.json) is backed up separately through the achievements sync. Your original files are not modified.",
                    "Confirm save backup",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirmation != MessageBoxResult.Yes) { BackupStatus = "Backup cancelled."; return false; }
            }

            var target = new GitHubSyncTarget(GitHubOwner, GitHubRepository);
            BackupStatus = $"Uploading backup… 0% ({saves.Count:N0} saves · {FormatBytes(_backupBytesTotal)})";
            var saveBackupProgress = new Progress<AchievementSync.Core.Synchronization.SaveBackupProgress>(update =>
            {
                _backupFilesProcessed = update.FilesProcessed;
                _backupBytesProcessed = update.BytesProcessed;
                _backupStage = update.Stage ?? _backupStage;
                BackupStatus = update.Stage ?? $"Uploading… {FormatBytes(update.BytesProcessed)} / {FormatBytes(_backupBytesTotal)} ({BackupProgressPercent}%)";
                OnPropertyChanged(nameof(BackupFilesProcessed));
                OnPropertyChanged(nameof(BackupBytesProcessed));
                OnPropertyChanged(nameof(BackupProgressPercent));
                OnPropertyChanged(nameof(BackupStage));
            });
            var result = await _githubSyncClient.PushSaveBackupAsync(
                token, target, plans, saveBackupProgress, operationToken,
                (title, lookupToken) => SteamDbAppIdLookup.LookupAppIdWithSearchFallbackAsync(title, lookupToken));
            BackupResults.Clear();
            foreach (var line in result.Report)
            {
                BackupResults.Add(line);
                var safeLine = AppLog.SafeText(line);
                if (line.Contains(" failed: ", StringComparison.OrdinalIgnoreCase))
                    AppLog.Warning("Save upload failed: " + safeLine);
                else if (line.Contains(" pushed", StringComparison.OrdinalIgnoreCase)
                    || line.Contains(" committed", StringComparison.OrdinalIgnoreCase))
                    AppLog.Info("Save upload succeeded: " + safeLine);
            }
            var operationName = requireConfirmation ? "Backup" : "Automatic save backup";
            BackupStatus = result.FilesFailed > 0
                ? $"{operationName} partially completed: {result.Summary}. Failed files will be retried."
                : result.Pushed ? $"{operationName} complete: {result.Summary}" : $"No save changes to upload: {result.Summary}";
            if (result.CommitUrl is not null)
                GitHubStatus = $"Backup pushed to {target.Owner}/{target.Repository} ({target.Branch}). Latest commit: {result.CommitUrl}";
            OnPropertyChanged(nameof(HasBackupReport));
            foreach (var failureGroup in result.Report
                         .Where(line => line.Contains(" failed: ", StringComparison.OrdinalIgnoreCase))
                         .Select(GetSafeSaveFailureCategory)
                         .GroupBy(category => category, StringComparer.OrdinalIgnoreCase))
            {
                AppLog.Warning($"Save backup item failures: {failureGroup.Count()} {failureGroup.Key}.");
            }
            AppLog.Info($"{operationName} finished; pushed={result.Pushed}; filesPushed={result.FilesPushed}; unchanged={result.FilesUnchanged}; failed={result.FilesFailed}.");
            return result.FilesFailed == 0;
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
        {
            BackupStatus = "Backup stopped because the GitHub account or repository destination changed.";
            return false;
        }
        catch (Exception exception)
        {
            if (exception is GitHubAuthorizationException authorizationFailure) HandleGitHubAuthorizationFailure(authorizationFailure);
            BackupStatus = exception is TaskCanceledException or TimeoutException
                ? "GitHub save upload timed out. Completed files remain backed up; retry the save backup."
                : exception is GitHubApiException or GitHubAuthorizationException or ArgumentException or InvalidDataException
                    ? "Backup failed: " + exception.Message
                    : "Backup failed due to a network or file access error. Retry the backup.";
            GitHubStatus = BackupStatus;
            AppLog.Failure(requireConfirmation ? "Manual save backup" : "Automatic post-session save backup", exception);
            return false;
        }
        finally
        {
            IsBackupRunning = false;
        }
    }


    /// <summary>
    /// Lets a manual Backup Saves run clean up or migrate existing remote Native backups even when
    /// this computer no longer has the original local save files (for example, after a game is uninstalled).
    /// The same verified Steam title resolver is used for every connected user's own viewer repository.
    /// </summary>
    private async Task<bool> MigrateLegacyNativeBackupsOnlyAsync(string token, CancellationToken cancellationToken)
    {
        AppLog.Action("Legacy Native save backup migration started.");
        var target = new GitHubSyncTarget(GitHubOwner, GitHubRepository);
        var result = await _githubSyncClient.PushSaveBackupAsync(
            token, target, [], null, cancellationToken,
            (title, lookupToken) => SteamDbAppIdLookup.LookupAppIdWithSearchFallbackAsync(title, lookupToken));

        BackupResults.Clear();
        foreach (var line in result.Report)
        {
            BackupResults.Add(line);
            var safeLine = AppLog.SafeText(line);
            if (line.Contains(" failed: ", StringComparison.OrdinalIgnoreCase))
                AppLog.Warning("Legacy Native migration failed: " + safeLine);
            else
                AppLog.Info("Legacy Native migration: " + safeLine);
        }

        BackupStatus = result.FilesFailed > 0
            ? $"Legacy Native migration partially completed: {result.Summary}. Unverified or failed backups were retained."
            : result.Pushed
                ? $"Legacy Native migration complete: {result.Summary}"
                : "No eligible Native backup migration was needed. Unverified Native backups were preserved.";
        if (result.CommitUrl is not null)
            GitHubStatus = $"Legacy save backups migrated in {target.Owner}/{target.Repository} ({target.Branch}). Latest commit: {result.CommitUrl}";
        OnPropertyChanged(nameof(HasBackupReport));
        AppLog.Info($"Legacy Native migration finished; pushed={result.Pushed}; filesPushed={result.FilesPushed}; unchanged={result.FilesUnchanged}; failed={result.FilesFailed}.");
        return result.Pushed && result.FilesFailed == 0;
    }

    private static string GetSafeSaveFailureCategory(string reportLine)
    {
        var separator = reportLine.LastIndexOf(" failed: ", StringComparison.OrdinalIgnoreCase);
        var reason = separator >= 0 ? reportLine[(separator + " failed: ".Length)..] : string.Empty;
        if (reason.Contains("changed during backup", StringComparison.OrdinalIgnoreCase)) return "source file changed during upload";
        if (reason.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase)) return "GitHub rejected the credential";
        if (reason.Contains("HTTP 403", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("denied this request", StringComparison.OrdinalIgnoreCase)) return "GitHub permission rejection";
        if (reason.Contains("HTTP 404", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("could not find the selected repository", StringComparison.OrdinalIgnoreCase)) return "GitHub repository or branch not found";
        if (reason.Contains("too large", StringComparison.OrdinalIgnoreCase)) return "GitHub file-size limit";
        if (reason.Contains("outside its backup folder", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("unexpected path", StringComparison.OrdinalIgnoreCase)) return "backup path validation";
        if (reason.Contains("access", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("another process", StringComparison.OrdinalIgnoreCase)) return "local file access or sharing violation";
        return "upload, file access, or network error";
    }

    /// <summary>Restores save files and achievements from the repository, writing only after explicit confirmation.</summary>
    private async Task RestoreSavesAsync()
    {
        if (_isRestoreRunning) return;
        var operationToken = _githubOperations.Token;
        IsRestoreRunning = true;
        RestoreStatus = "Fetching backups from the repository…";
        try
        {
            var token = await ReadGitHubTokenAsync(operationToken);
            if (token is null) { RestoreStatus = "Connect your GitHub account before restoring."; return; }
            if (!string.Equals(GitHubOwner, _settings.GitHubLogin, StringComparison.OrdinalIgnoreCase))
                throw new GitHubApiException("Choose a repository owned by the connected GitHub account.");

            var target = new GitHubSyncTarget(GitHubOwner, GitHubRepository);
            // A fresh install has no library AppIDs yet. An empty filter deliberately means “enumerate the branch”.
            var plans = await _githubSyncClient.PullSaveBackupAsync(
                token, target, Array.Empty<string>(), BuildPlatformSourceOptions(), operationToken);
            if (plans.Count == 0)
            {
                RestoreStatus = "No backups were found in the repository.";
                return;
            }

            var totalFiles = plans.Sum(plan => plan.Saves.Count)
                + plans.Count(plan => !string.IsNullOrWhiteSpace(plan.AchievementsJson))
                + plans.Sum(plan => new[]
                {
                    plan.NativePlatformRestorationJson,
                    plan.NativeGameInfoJson,
                    plan.NativeAchievementDefinitionsJson
                }.Count(value => !string.IsNullOrWhiteSpace(value)));
            var confirmation = MessageBox.Show(
                $"Restore {totalFiles:N0} file(s) for {plans.Count:N0} game(s) from {GitHubOwner}/{GitHubRepository} (branch {GitHubBranch})?\n\n" +
                "Native achievement metadata will be held in memory for this session; configured sources are read again on the next scan. Missing save files will be restored to configured locations. Missing Steam achievements will be restored to the local AppID metadata folder and, when recorded, their original source location. Existing files will be kept.",
                "Confirm restore",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirmation != MessageBoxResult.Yes) { RestoreStatus = "Restore cancelled."; return; }

            RestoreResults.Clear();
            RestoreStatus = "Restoring…";
            var restored = 0;
            var failedRestore = 0;
            var restoreIssues = 0;
            var restoredAchievementIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var plan in plans)
            {
                operationToken.ThrowIfCancellationRequested();
                foreach (var issue in plan.Issues)
                {
                    restoreIssues++;
                    RestoreResults.Add($"{plan.AppId} — {issue}");
                }
                foreach (var save in plan.Saves)
                {
                    try
                    {
                        operationToken.ThrowIfCancellationRequested();
                        if (File.Exists(save.TargetPath))
                        {
                            RestoreResults.Add($"{plan.AppId} — kept existing {save.RepoPath}");
                            continue;
                        }

                        var bytes = await _githubSyncClient.ReadRestoreFileAsync(token, target, plan.HeadSha, save.RepoPath, operationToken);
                        operationToken.ThrowIfCancellationRequested();
                        if (bytes is null) { failedRestore++; RestoreResults.Add($"{plan.AppId} — {save.RepoPath} missing in repository"); continue; }

                        if (save.IsAchievementJson)
                        {
                            continue; // achievements are restored explicitly below (remote or local source) and are not part of the save payload
                        }
                        else
                        {
                            if (await SaveFileDiscoverer.WriteRestoreFileIfMissingAsync(save.TargetPath, bytes))
                            {
                                restored++;
                                RestoreResults.Add($"{plan.AppId} — restored {save.RepoPath}");
                            }
                            else
                            {
                                RestoreResults.Add($"{plan.AppId} — kept existing {save.RepoPath}");
                            }
                        }
                    }
                    catch (IOException) when (File.Exists(save.TargetPath))
                    {
                        RestoreResults.Add($"{plan.AppId} — kept existing {save.RepoPath}");
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        failedRestore++;
                        RestoreResults.Add($"{plan.AppId} — {save.RepoPath} failed: {exception.Message}");
                    }
                }
            }

            // Native metadata is session-only. Do not create a local platform cache or modify its source files.
            var restoredNativeSnapshots = new List<PlatformGameSnapshot>();
            foreach (var plan in plans)
            {
                operationToken.ThrowIfCancellationRequested();
                if (PlatformGameIdentity.IsValidKey(plan.AppId)
                    && !string.IsNullOrWhiteSpace(plan.NativePlatformRestorationJson)
                    && !string.IsNullOrWhiteSpace(plan.NativeAchievementDefinitionsJson))
                {
                    try
                    {
                        var snapshot = BuildRestoredNativeSnapshot(plan);
                        restoredNativeSnapshots.Add(snapshot);
                        RestoreResults.Add($"{plan.AppId} — loaded native metadata for this session; scan the configured source to refresh it");
                        continue;
                    }
                    catch (Exception exception) when (exception is ArgumentException or JsonException or InvalidDataException)
                    {
                        failedRestore++;
                        RestoreResults.Add($"{plan.AppId} — native metadata restore failed: {exception.Message}");
                        continue;
                    }
                }

                try
                {
                    var achievementsJson = plan.AchievementsJson;
                    if (achievementsJson is null)
                    {
                        var localAchievement = Path.Combine(MetadataRoot, plan.AppId, "achievements.json");
                        if (File.Exists(localAchievement))
                        {
                            achievementsJson = await File.ReadAllTextAsync(localAchievement);
                            RestoreResults.Add($"{plan.AppId} — remote achievements.json not found; using the local cache instead");
                        }
                    }
                    if (achievementsJson is null) continue;

                    var metadataPath = Path.Combine(MetadataRoot, plan.AppId, "achievements.json");
                    if (!File.Exists(metadataPath))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(metadataPath)!);
                        await WriteMissingTextFileAsync(metadataPath, achievementsJson);
                        restored++;
                        restoredAchievementIds.Add(plan.AppId);
                        RestoreResults.Add($"{plan.AppId} — restored achievements to the local library cache");
                    }
                    else
                    {
                        RestoreResults.Add($"{plan.AppId} — kept existing local achievement cache");
                    }

                    var recordedTarget = PathSanitizer.Expand(plan.Manifest.AchievementSourcePath);
                    if (string.IsNullOrWhiteSpace(recordedTarget)) continue;
                    if (File.Exists(recordedTarget))
                    {
                        RestoreResults.Add($"{plan.AppId} — kept existing {Path.GetFileName(recordedTarget)}");
                        continue;
                    }

                    var sourceParent = Path.GetDirectoryName(recordedTarget);
                    if (string.IsNullOrWhiteSpace(sourceParent)) continue;
                    Directory.CreateDirectory(sourceParent);
                    if (string.Equals(plan.Manifest.AchievementFormat, "ini", StringComparison.OrdinalIgnoreCase))
                        await WriteMissingBytesFileAsync(recordedTarget, IniAchievementWriter.FromViewerJson(achievementsJson));
                    else
                        await WriteMissingTextFileAsync(recordedTarget, achievementsJson);
                    restored++;
                    RestoreResults.Add($"{plan.AppId} — restored source achievement file to {sourceParent}");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    failedRestore++;
                    RestoreResults.Add($"{plan.AppId} — achievements restore failed: {exception.Message}");
                }
            }

            RestoreStatus = $"Restore complete: {restored:N0} file(s) restored, {failedRestore:N0} failed"
                + (restoreIssues == 0 ? "." : $", {restoreIssues:N0} issue(s) need attention.");
            if (restoredNativeSnapshots.Count > 0)
                _platformSnapshots = PlatformSnapshotStore.MergeSnapshots(_platformSnapshots.Concat(restoredNativeSnapshots));
            if (plans.Any(plan => PlatformGameIdentity.IsValidKey(plan.AppId)))
            {
                await RefreshLibraryProgressFromMetadataAsync();
            }
            if (restoredAchievementIds.Count > 0)
                await RefreshLibraryProgressFromMetadataAsync();
            OnPropertyChanged(nameof(HasRestoreReport));
            AppLog.Info(RestoreStatus);
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
        {
            RestoreStatus = "Restore stopped because the GitHub account or repository destination changed. Files already written remain in place.";
        }
        catch (Exception exception)
        {
            if (exception is GitHubAuthorizationException authorizationFailure) HandleGitHubAuthorizationFailure(authorizationFailure);
            RestoreStatus = exception is GitHubApiException or GitHubAuthorizationException or ArgumentException or InvalidDataException
                ? "Restore failed: " + exception.Message
                : "Restore failed. Check the local log.";
            GitHubStatus = RestoreStatus;
            AppLog.Failure("Save restore", exception);
        }
        finally
        {
            IsRestoreRunning = false;
        }
    }

    private static async Task WriteMissingTextFileAsync(string path, string content)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(content);
    }

    private static async Task WriteMissingBytesFileAsync(string path, byte[] content)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await stream.WriteAsync(content);
    }

    private PlatformGameSnapshot BuildRestoredNativeSnapshot(RestorePlan plan)
    {
        using var restorationDocument = JsonDocument.Parse(plan.NativePlatformRestorationJson!);
        var restoration = restorationDocument.RootElement;
        var platform = restoration.GetProperty("platform").GetString() ?? string.Empty;
        var nativeGameId = restoration.GetProperty("nativeGameId").GetString() ?? string.Empty;
        var identity = restoration.GetProperty("identity").GetString() ?? string.Empty;
        if (!string.Equals(identity, plan.AppId, StringComparison.Ordinal)
            || !string.Equals(identity, PlatformGameIdentity.CreateKey(platform, nativeGameId), StringComparison.Ordinal))
            throw new InvalidDataException("The native game identity in this backup is inconsistent.");

        var definitions = JsonSerializer.Deserialize<PlatformAchievementDefinition[]>(
            plan.NativeAchievementDefinitionsJson!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        Dictionary<string, PlatformAchievementState> states;
        try
        {
            states = JsonSerializer.Deserialize<Dictionary<string, PlatformAchievementState>>(
                plan.AchievementsJson ?? "{}", new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? new Dictionary<string, PlatformAchievementState>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            states = new Dictionary<string, PlatformAchievementState>(StringComparer.OrdinalIgnoreCase);
        }

        string? LocalArtwork(string? path)
        {
            return Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
                ? uri.AbsoluteUri
                : null;
        }

        var achievements = definitions.Where(item => !string.IsNullOrWhiteSpace(item.Id))
            .Select(item =>
            {
                var hasState = states.TryGetValue(item.Id, out var state);
                return new PlatformAchievement(
                    item.Id,
                    item.Name,
                    item.Description,
                    hasState && state!.Earned,
                    hasState && state!.Earned ? state.EarnedTime : 0,
                    LocalArtwork(item.IconPath),
                    LocalArtwork(item.IconGrayPath),
                    item.TrophyType,
                    item.RarityPercent,
                    item.Hidden,
                    hasState);
            }).ToArray();

        var options = BuildPlatformSourceOptions();
        var configuredSourceId = restoration.TryGetProperty("configuredSourceId", out var sourceIdElement)
            && sourceIdElement.ValueKind == JsonValueKind.String ? sourceIdElement.GetString() : null;
        var configuredSource = options.ConfiguredGameSources.FirstOrDefault(source =>
            string.Equals(source.Id, configuredSourceId, StringComparison.Ordinal)
            || (!string.IsNullOrWhiteSpace(source.NativeGameId)
                && string.Equals(source.Platform, platform, StringComparison.OrdinalIgnoreCase)
                && string.Equals(source.NativeGameId, nativeGameId, StringComparison.OrdinalIgnoreCase)));
        var recordedSourcePath = ReadRestorePath(restoration, "sourcePath");
        var sourcePath = !string.IsNullOrWhiteSpace(recordedSourcePath)
            && (File.Exists(recordedSourcePath) || Directory.Exists(recordedSourcePath))
                ? recordedSourcePath
                : $"session://github-restored/{platform}/{PlatformGameIdentity.CreateRepositorySegment(platform, nativeGameId)}";
        var installPath = configuredSource?.InstallPath;
        if (string.IsNullOrWhiteSpace(installPath)) installPath = ReadRestorePath(restoration, "installPath");
        var savePath = configuredSource?.SavePath;
        if (string.IsNullOrWhiteSpace(savePath)) savePath = ReadRestorePath(restoration, "savePath");
        var steamAppId = restoration.TryGetProperty("resolvedSteamAppId", out var appIdElement)
            && appIdElement.ValueKind == JsonValueKind.String ? appIdElement.GetString() : null;
        var hasCompleteCatalog = restoration.TryGetProperty("hasCompleteCatalog", out var completeElement)
            && completeElement.ValueKind == JsonValueKind.True;
        var title = restoration.TryGetProperty("title", out var titleElement)
            && titleElement.ValueKind == JsonValueKind.String ? titleElement.GetString() : null;
        return new PlatformGameSnapshot(platform, nativeGameId, title, sourcePath, achievements, "github-restore")
        {
            InstallPath = installPath,
            SavePath = savePath,
            ResolvedSteamAppId = AppIdValidator.IsValid(steamAppId) ? steamAppId : null,
            HasCompleteCatalog = hasCompleteCatalog,
            DefinitionSourcePath = ReadRestorePath(restoration, "definitionSourcePath"),
            ProgressSourcePath = ReadRestorePath(restoration, "progressSourcePath"),
            ConfiguredSourceId = configuredSource?.Id
        };

        static string? ReadRestorePath(JsonElement root, string propertyName)
        {
            if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String) return null;
            return PathSanitizer.Expand(value.GetString());
        }
    }

    public void SetManualGameName(GameCardViewModel game, string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            _settings.ManualGameNames.Remove(game.Identity);
            game.ApplyManualTitle(null);
        }
        else
        {
            var cleaned = title.Trim();
            _settings.ManualGameNames[game.Identity] = cleaned;
            game.ApplyManualTitle(cleaned);
        }

        SaveSettings();
        AppLog.Action($"Changed the library name for {game.Identity}.");
        RefreshGamesView();
    }

    private async Task LoadMetadataAsync(GameCardViewModel game)
    {
        if (game.Profile.IsNativePlatformGame || !AppIdValidator.IsValid(game.AppId)) return;
        await _metadataSlots.WaitAsync();
        try
        {
            var metadata = await _metadataCache.GetAsync(game.AppId);
            if (metadata is null || Application.Current is null) return;

            if (metadata.AchievementsTotal is { } achievementTotal)
                AppLog.Info($"Loaded Steam metadata for AppID {game.AppId}; declaredAchievements={achievementTotal}.");

            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                game.ApplyMetadata(metadata);
            });
        }
        catch (Exception exception)
        {
            AppLog.Warning($"Could not load public metadata for AppID {game.AppId}: {exception.GetType().Name}.");
        }
        finally
        {
            _metadataSlots.Release();
        }
    }

    private async Task LoadViewerDataAsync(GameCardViewModel game)
    {
        if (game.Profile.IsNativePlatformGame || !AppIdValidator.IsValid(game.AppId)) return;
        await _viewerDataSlots.WaitAsync();
        try
        {
            if (NeedsCatalogMetadata(game.Profile))
            {
                var catalogResult = await _viewerGameInfoClient.GetCatalogAsync(
                    _settings.GitHubOwner,
                    _settings.GitHubRepository,
                    _settings.GitHubBranch,
                    game.AppId);

                if (catalogResult.Success && catalogResult.Catalog is not null)
                {
                    var cachedCatalog = await _localCatalogCache.CacheCatalogAsync(
                        game.AppId, catalogResult.Catalog, source: "viewer");
                    var catalog = cachedCatalog ?? catalogResult.Catalog;
                    await Application.Current!.Dispatcher.InvokeAsync(() => game.ApplyCatalog(catalog));
                    AppLog.Info($"Loaded public viewer catalog for AppID {game.AppId}; entries={catalogResult.Catalog.Achievements.Count}.");
                }
                else if (catalogResult.Status is not (ViewerCatalogStatus.NotConfigured or ViewerCatalogStatus.NotFound))
                {
                    AppLog.Warning($"Could not load viewer catalog for AppID {game.AppId}: {catalogResult.Status}.");
                }

                // The community page is a public source independent of GitHub viewer settings.
                // It can expose only part of a game's catalog, so keep the saved completeness flag.
                if (NeedsCatalogMetadata(game.Profile))
                {
                    var communityResult = await _steamCommunityCatalogClient.GetCatalogAsync(game.AppId, game.Title);
                    if (communityResult is not null)
                    {
                        var cachedCatalog = await _localCatalogCache.CacheCatalogAsync(
                            game.AppId,
                            communityResult.Catalog,
                            source: "steam-community",
                            declaredTotal: communityResult.DeclaredTotal);
                        var catalog = cachedCatalog ?? communityResult.Catalog;
                        await Application.Current!.Dispatcher.InvokeAsync(() => game.ApplyCatalog(catalog));
                        var cachedImages = CountCachedAchievementImages(game.AppId);
                        AppLog.Info($"Loaded Steam Community achievement details for AppID {game.AppId}; entries={catalog.Achievements.Count}; cachedImages={cachedImages}; complete={catalog.HasCompleteCatalog}.");
                    }
                    else
                    {
                        AppLog.Info($"No public Steam Community achievement catalog was available for AppID {game.AppId}.");
                    }
                }
            }

            var progressResult = await _viewerProgressClient.GetProgressAsync(
                _settings.GitHubOwner,
                _settings.GitHubRepository,
                _settings.GitHubBranch,
                game.AppId);
            if (progressResult.Success && progressResult.Progress is not null)
            {
                await Application.Current!.Dispatcher.InvokeAsync(() => game.ApplyViewerProgress(progressResult.Progress));
                AppLog.Info($"Loaded public viewer progress for AppID {game.AppId}; entries={progressResult.Progress.Achievements.Count}.");
            }
            else if (progressResult.Status is not (ViewerProgressStatus.NotConfigured or ViewerProgressStatus.NotFound))
            {
                AppLog.Warning($"Could not load public viewer progress for AppID {game.AppId}: {progressResult.Status}.");
            }

            if (game.Profile.HasCompleteCatalog || progressResult.Success)
            {
                // UI refresh is handled by the scan batcher after all per-game loads finish.
            }
        }
        catch (Exception exception)
        {
            AppLog.Error($"Unexpected error while loading public viewer data for AppID {game.AppId}.", exception);
        }
        finally
        {
            _viewerDataSlots.Release();
        }
    }

    public Task RefreshGameMetadataAsync(GameCardViewModel game) => LoadViewerDataAsync(game);

    private async Task CacheScreenshotsForGamesAsync(IReadOnlyList<string> appIds)
    {
        if (appIds.Count == 0) return;
        AppLog.Action($"Started background SteamDB screenshot caching for {appIds.Count} game(s).");
        using var parallelism = new SemaphoreSlim(3, 3);
        var tasks = appIds.Select(async appId =>
        {
            await parallelism.WaitAsync().ConfigureAwait(false);
            try
            {
                await _screenshotCache.PrecacheAsync(appId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                AppLog.Warning($"Background screenshot caching failed for AppID {appId}: {exception.GetType().Name}.");
            }
            finally
            {
                parallelism.Release();
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
        AppLog.Action($"Finished background SteamDB screenshot caching for {appIds.Count} game(s).");
    }

    private static bool NeedsCatalogMetadata(GameProfile profile) =>
        !profile.HasCompleteCatalog || profile.Achievements.Any(achievement =>
            string.IsNullOrWhiteSpace(achievement.DisplayName)
            || (!achievement.IsHidden && string.IsNullOrWhiteSpace(achievement.Description))
            || !IsCachedMetadataIcon(profile.AppId, achievement.IconUri));

    private static bool IsCachedMetadataIcon(string appId, string? iconUri)
    {
        if (!Uri.TryCreate(iconUri, UriKind.Absolute, out var uri) || !uri.IsFile) return false;
        try
        {
            var imagesDirectory = Path.GetFullPath(Path.Combine(MetadataRoot, appId, "images"));
            var iconPath = Path.GetFullPath(uri.LocalPath);
            var relative = Path.GetRelativePath(imagesDirectory, iconPath);
            return !Path.IsPathRooted(relative)
                && !relative.Equals("..", StringComparison.Ordinal)
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && File.Exists(iconPath);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException
                                           or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static int CountCachedAchievementImages(string appId)
    {
        var directory = Path.Combine(MetadataRoot, appId, "images");
        try { return Directory.Exists(directory) ? Directory.EnumerateFiles(directory).Count() : 0; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return 0; }
    }


    private void UpdateLibrarySummary()
    {
        var summary = GameLibrarySummary.Calculate(Games
            .Where(game => game.Profile.UnlockedCount > 0)
            .Select(game => game.Profile));
        TotalGames = summary.GameCount;
        TotalUnlocked = summary.TotalUnlocked;
        TotalKnownAchievements = summary.TotalKnownAchievements;
        CompletedGames = summary.CompletedGameCount;
        CompletionText = summary.CompletionPercent is { } completion ? $"{completion:0.#}%" : "—";
        CompletionCoverageText = summary.MeasurableGameCount == 0
            ? "No games have measurable completion yet"
            : $"Across {summary.MeasurableGameCount:N0} of {summary.GameCount:N0} games with known achievement totals; unlisted achievements count as locked";
        AchievementTotalText = summary.TotalCatalogAchievements is { } catalogTotal
            ? $"{catalogTotal:N0} total achievements · {summary.TotalKnownAchievements:N0} known states"
            : $"{summary.TotalKnownAchievements:N0} known player states · catalog totals unavailable";
        MeasurableGamesText = $"{summary.MeasurableGameCount:N0} games with measurable progress · {summary.GamesMissingCatalog:N0} missing a total · {summary.GamesWithUnknownPlayerState:N0} with saved states missing";
    }

    private void RefreshPlaytimeSnapshots(DateTimeOffset nowUtc)
    {
        var snapshots = _gameplayTracker.GetSnapshots(nowUtc).ToDictionary(snapshot => snapshot.AppId, StringComparer.Ordinal);
        foreach (var game in Games)
        {
            if (snapshots.TryGetValue(game.Identity, out var snapshot))
            {
                var wasRunning = _gameRunningStates.TryGetValue(game.Identity, out var r) && r;
                var isRunning = snapshot.IsRunning;

                game.ApplyPlaytime(snapshot);

                if (_playtimeBaselineInitialized)
                {
                    if (!wasRunning && isRunning)
                    {
                        _gameRunningStates[game.Identity] = true;
                        _gameSessionStartedAt[game.Identity] = snapshot.CurrentSessionStartedAtUtc ?? nowUtc;
                        GameSessionStateChanged?.Invoke(this, new GameSessionEventArgs(game, true, TimeSpan.Zero, snapshot.TotalPlaytime));
                    }
                    else if (wasRunning && !isRunning)
                    {
                        _gameRunningStates[game.Identity] = false;
                        var started = _gameSessionStartedAt.TryGetValue(game.Identity, out var s) ? s : nowUtc;
                        var duration = nowUtc > started ? nowUtc - started : TimeSpan.Zero;
                        _gameSessionStartedAt.Remove(game.Identity);
                        GameSessionStateChanged?.Invoke(this, new GameSessionEventArgs(game, false, duration, snapshot.TotalPlaytime));
                    }
                }
                else
                {
                    _gameRunningStates[game.Identity] = isRunning;
                    if (isRunning && snapshot.CurrentSessionStartedAtUtc.HasValue)
                    {
                        _gameSessionStartedAt[game.Identity] = snapshot.CurrentSessionStartedAtUtc.Value;
                    }
                }
            }
        }
        _playtimeBaselineInitialized = true;
    }

    private bool FilterGame(object item)
    {
        if (item is not GameCardViewModel game || game.Profile.UnlockedCount == 0) return false;
        var matchesFilter = SelectedGameFilter switch
        {
            "Measurable progress" => game.Profile.CompletionPercent.HasValue,
            "Completed" => game.Profile.CompletionPercent == 100,
            "Needs information" => !game.Profile.TotalCount.HasValue
                || game.Profile.Achievements.Any(achievement => !achievement.IsUnlocked.HasValue),
            _ => true
        };
        if (!matchesFilter) return false;
        return string.IsNullOrWhiteSpace(SearchText)
            || game.Title.Contains(SearchText, StringComparison.CurrentCultureIgnoreCase)
            || game.AppId.Contains(SearchText, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshGamesView()
    {
        if (GamesView is ListCollectionView listView)
        {
            listView.CustomSort = new GameCardComparer(SelectedGameSort);
        }
        GamesView.Refresh();
        IsGameResultsEmpty = GamesView.IsEmpty;
        OnPropertyChanged(nameof(HasUnlockedGames));
        OnPropertyChanged(nameof(GameResultsEmptyText));
        OnPropertyChanged(nameof(GameResultsEmptyHint));
    }

    public bool HasUnlockedGames => Games.Any(game => game.Profile.UnlockedCount > 0);

    public string GameResultsEmptyText => IsLibraryEmpty
        ? IsScanning
            ? "Scanning your enabled sources for achievement profiles…"
            : "No supported profiles have been discovered yet."
        : !HasUnlockedGames
            ? "No games with unlocked achievements yet."
            : "No games match this search and filter. Clear or change them to see the library.";

    public string GameResultsEmptyHint => IsLibraryEmpty
        ? IsScanning
            ? "AchievementSync is checking enabled local folders. Source files are read only."
            : "Add or enable a folder in Settings to load achievement profiles. Missing folders are safe to ignore."
        : !HasUnlockedGames
            ? "Only games with at least one confirmed unlock appear here. Newly unlocked games will show after their progress is detected."
            : "Clear or change the search and progress filter to see games.";

    private void OnLocationChanged(LocationOptionViewModel changed)
    {
        if (changed.IsCustom)
        {
            var id = changed.Id.StartsWith("custom-", StringComparison.Ordinal) ? changed.Id[7..] : changed.Id;
            var custom = _settings.CustomLocations.FirstOrDefault(item => item.Id == id);
            if (custom is not null) custom.Enabled = changed.IsEnabled;
        }
        else
        {
            _settings.EnabledLocations[changed.Id] = changed.IsEnabled;
        }

        SaveSettings();
        _ = ScanAsync();
    }

    private void RemoveLocation(LocationOptionViewModel? location)
    {
        if (location is null || !location.IsCustom) return;
        Locations.Remove(location);
        var id = location.Id.StartsWith("custom-", StringComparison.Ordinal) ? location.Id[7..] : location.Id;
        _settings.CustomLocations.RemoveAll(item => item.Id == id);
        SaveSettings();
        _ = ScanAsync();
    }

    private void SaveSettings()
    {
        try
        {
            _settingsStore.Save(_settings);
            AppLog.Action("Saved application settings.");
        }
        catch (Exception exception)
        {
            AppLog.Error("Could not save application settings.", exception);
            ScanStatus = "Settings could not be saved. Check the local log.";
        }
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.0} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.0} GB";
    }

    private void ObserveNativePlatformUnlocks()
    {
        var nativeProfiles = _metadataGameLibrary.MergeProfiles([], _platformSnapshots)
            .Where(profile => profile.IsNativePlatformGame)
            .Select(profile => (profile, (string?)profile.Title));
        foreach (var notification in _unlockTracker.ObserveMany(nativeProfiles))
        {
            if (_settings.AchievementNotificationsEnabled)
                AchievementUnlocked?.Invoke(this, notification);
            if (_settings.AutoSyncAfterUnlock)
                RequestAutoSyncAfterUnlock(notification.AppId);
        }
    }

    public async Task ScanPlatformAsync(string platform)
    {
        var selected = PlatformStatuses.FirstOrDefault(item =>
            string.Equals(item.Platform, platform, StringComparison.OrdinalIgnoreCase));
        if (selected is null) return;

        await _platformScanGate.WaitAsync();
        try
        {
            IsPlatformScanRunning = true;
            PlatformScanStatus = $"Scanning {selected.DisplayName}...";
            PlatformStatuses = PlatformStatuses.Select(item =>
                string.Equals(item.Platform, selected.Platform, StringComparison.OrdinalIgnoreCase)
                    ? item with { Status = "Scanning..." }
                    : item).ToArray();
            await RefreshPlatformCredentialsAsync();
            var options = BuildPlatformSourceOptions();
            var report = await _platformScanService.ScanAsync(options, [selected.Platform]);
            if (report.Snapshots.Count > 0)
            {
                PersistDiscoveredConfiguredGameIds(report.Snapshots);
                await MergePlatformSnapshotsToCanonicalMetadataAsync(report.Snapshots);
            }
            _platformSnapshots = PlatformSnapshotStore.MergeSnapshots(_platformSnapshots.Concat(report.Snapshots));
            if (report.Platforms.Count > 0)
            {
                var updated = report.Platforms.ToDictionary(item => item.Platform, StringComparer.OrdinalIgnoreCase);
                PlatformStatuses = PlatformStatuses.Select(item =>
                    updated.TryGetValue(item.Platform, out var replacement) ? replacement : item).ToArray();
            }
            PlatformScanStatus = report.GamesConverted > 0
                ? $"{selected.DisplayName}: converted {report.GamesConverted} game(s), wrote {report.FilesWritten} file(s)."
                : $"{selected.DisplayName}: no platform achievement data was found.";
            if (report.Messages.Count > 0)
                PlatformScanStatus += " Details: " + string.Join("; ", report.Messages.Take(5));
            await RefreshLibraryProgressFromMetadataAsync();
            ObserveNativePlatformUnlocks();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or HttpRequestException or TaskCanceledException)
        {
            PlatformScanStatus = $"Platform scan failed: {exception.GetType().Name}.";
            if (_enableDiagnostics) AppLog.Warning($"Platform scan failed: {exception.GetType().Name}.");
        }
        finally
        {
            IsPlatformScanRunning = false;
            _platformScanGate.Release();
        }
    }

    private async Task RefreshLibraryProgressFromMetadataAsync()
    {
        var games = Games.ToArray();
        var refresh = await Task.Run(() =>
        {
            var metadataProfiles = _metadataGameLibrary.MergeProfiles(games.Select(game => game.Profile), _platformSnapshots);
            var profilesByIdentity = metadataProfiles.ToDictionary(profile => profile.Identity, StringComparer.Ordinal);
            var existingGames = games.ToDictionary(game => game.Identity, StringComparer.Ordinal);
            var updates = new List<(GameCardViewModel Game, GameProfile? Profile, ParsedProfile? Catalog)>();
            foreach (var game in games)
            {
                if (game.Profile.IsNativePlatformGame)
                {
                    if (profilesByIdentity.TryGetValue(game.Identity, out var platformProfile))
                        updates.Add((game, platformProfile, null));
                    continue;
                }
                var path = Path.Combine(MetadataRoot, game.AppId, "achievements.json");
                var parsed = File.Exists(path) ? _metadataProgressParser.Parse(path, game.AppId).Profile : null;
                var catalog = _localCatalogCache.LoadCatalog(game.AppId);
                if (parsed is not null || catalog is not null)
                    updates.Add((game, parsed is null ? null : ProfileMerger.Merge([parsed]).Single(), catalog));
            }
            var additions = metadataProfiles
                .Where(profile => !existingGames.ContainsKey(profile.Identity))
                .Select(profile =>
                {
                    if (profile.IsNativePlatformGame || !AppIdValidator.IsValid(profile.AppId)) return profile;
                    var catalog = _localCatalogCache.LoadCatalog(profile.AppId);
                    return catalog is null ? profile : ProfileMerger.EnrichWithCatalog(profile, catalog);
                })
                .ToArray();
            return (Updates: updates.ToArray(), Additions: additions);
        });

        if ((refresh.Updates.Length == 0 && refresh.Additions.Length == 0)
            || Application.Current?.Dispatcher is not { } dispatcher) return;
        var addedCards = new List<GameCardViewModel>(refresh.Additions.Length);
        await dispatcher.InvokeAsync(() =>
        {
            foreach (var update in refresh.Updates)
            {
                if (update.Profile is not null)
                {
                    if (update.Profile.IsNativePlatformGame) update.Game.ApplyPlatformProfileUpdate(update.Profile);
                    else update.Game.ApplyLocalProfileUpdate(update.Profile);
                }
                if (update.Catalog is not null) update.Game.ApplyCatalog(update.Catalog);
            }
            foreach (var profile in refresh.Additions)
            {
                var card = new GameCardViewModel(profile);
                if (_settings.ManualGameNames.TryGetValue(profile.Identity, out var manualName))
                    card.ApplyManualTitle(manualName);
                Games.Add(card);
                addedCards.Add(card);
            }
            if (addedCards.Count > 0)
            {
                _gameplayTracker.SetLibraryGames(Games.Select(game => game.Identity), DateTimeOffset.UtcNow);
                RefreshPlaytimeSnapshots(DateTimeOffset.UtcNow);
                ProcessTrackingConfigurationChanged?.Invoke(this, EventArgs.Empty);
            }
            UpdateLibrarySummary();
            RefreshGamesView();
        });

        foreach (var game in refresh.Updates.Select(update => update.Game).Concat(addedCards))
        {
            if (game.Profile.IsNativePlatformGame || !AppIdValidator.IsValid(game.AppId)) continue;
            try
            {
                await Task.Run(() => ViewerAchievementsWriter.WriteAchievementsJson(
                    game.AppId, game.Profile.Achievements));
            }
            catch (Exception exception)
            {
                AppLog.Warning($"Could not update viewer progress after the platform scan for AppID {game.AppId}: {exception.GetType().Name}.");
            }
        }

        if (addedCards.Count > 0)
        {
            _ = CacheScreenshotsForGamesAsync(addedCards.Where(game => !game.Profile.IsNativePlatformGame)
                .Select(game => game.AppId).Where(AppIdValidator.IsValid).ToArray());
            _ = Task.Run(async () =>
            {
                var steamCards = addedCards.Where(game => !game.Profile.IsNativePlatformGame && AppIdValidator.IsValid(game.AppId)).ToArray();
                await Task.WhenAll(steamCards.Select(LoadMetadataAsync));
                await Task.WhenAll(steamCards.Select(LoadViewerDataAsync));
                await dispatcher.InvokeAsync(() =>
                {
                    RefreshGamesView();
                    UpdateLibrarySummary();
                }, System.Windows.Threading.DispatcherPriority.Background);
            });
        }
    }

    private PlatformSourceOptions BuildPlatformSourceOptions()
    {
        var options = PlatformSourceOptions.CreateDefault();
        options.ConfiguredGameSources = _settings.ConfiguredGameSources ?? [];
        foreach (var kv in _settings.PlatformSourceRoots)
        {
            var key = kv.Key.ToLowerInvariant();
            var value = kv.Value;
            if (string.IsNullOrWhiteSpace(value)) continue;
            var expanded = Environment.ExpandEnvironmentVariables(value);
            switch (key)
            {
                case "steam": options.SteamRoot = expanded; break;
                case "xblen": options.XblenRoot = expanded; break;
                case "xboxpc": options.XboxPcRoot = expanded; break;
                case "xbox360": options.Xbox360Root = expanded; break;
                case "xenia": options.XeniaRoot = expanded; break;
                case "gfwl": options.GfwlRoot = expanded; break;
                case "rpcs3": options.Rpcs3Root = expanded; break;
                case "ps4": options.Ps4Root = expanded; break;
                case "ps5": options.Ps5Root = expanded; break;
                case "epic": options.EpicRoot = expanded; break;
                case "gog": options.GogRoot = expanded; break;
                case "uplay": options.UplayRoot = expanded; break;
                case "uplaycache": options.UplayCacheRoot = expanded; break;
                case "uplayrune": options.UplayRuneRoot = expanded; break;
                case "ea": options.EaRoot = expanded; break;
                case "recomp": options.RecompRoot = expanded; break;
                case "ladxhd": options.LadxhdRoot = expanded; break;
                case "lichii": options.LichiiRoot = expanded; break;
                case "eglantine": options.EglantineRoot = expanded; break;
                case "switch2recomp": options.Switch2RecompRoot = expanded; break;
            }
        }
        options.RetroAchievementsUser = _settings.RetroAchievementsUser;
        options.RetroAchievementsApiKey = ReadPlatformCredential(_retroAchievementsKeyStore);

        options.XboxEntraClientId = _settings.XboxClientId;
        var xboxCred = XboxStoredCredential.Parse(ReadPlatformCredential(_xboxCredentialStore));
        if (xboxCred is not null)
        {
            options.XboxXstsToken = xboxCred.XstsToken;
            options.XboxUhs = xboxCred.Uhs;
            options.XboxXuid = xboxCred.Xuid;
        }

        options.LumaPlayWatcherEnabled = _settings.LumaPlayWatcherEnabled;
        return options;
    }

    private async Task RefreshPlatformCredentialsAsync(CancellationToken cancellationToken = default)
    {
        var changed = false;
        var xbox = XboxStoredCredential.Parse(ReadPlatformCredential(_xboxCredentialStore));
        if (xbox?.NeedsRefresh() == true && !string.IsNullOrWhiteSpace(xbox.RefreshToken)
            && !string.IsNullOrWhiteSpace(_settings.XboxClientId))
        {
            try
            {
                var refreshed = await new XboxAuthClient(_viewerCatalogHttp).RefreshAsync(
                    _settings.XboxClientId, xbox.RefreshToken!, xbox.TenantId, cancellationToken);
                StorePlatformCredential(_xboxCredentialStore, refreshed.Serialize());
                changed = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                AppLog.Warning($"Xbox platform token refresh failed: {exception.GetType().Name}.");
            }
        }

        if (changed)
        {
            _platformSourceOptions = BuildPlatformSourceOptions();
            UpdatePlatformCredentialStatus();
        }
    }

    private static string GetPlatformRoot(PlatformSourceOptions options, string key) => key switch
    {
        "steam" => options.SteamRoot ?? string.Empty,
        "xblen" => options.XblenRoot ?? string.Empty,
        "xboxpc" => options.XboxPcRoot ?? string.Empty,
        "xbox360" => options.Xbox360Root ?? string.Empty,
        "xenia" => options.XeniaRoot ?? string.Empty,
        "gfwl" => options.GfwlRoot ?? string.Empty,
        "rpcs3" => options.Rpcs3Root ?? string.Empty,
        "ps4" => options.Ps4Root ?? string.Empty,
        "ps5" => options.Ps5Root ?? string.Empty,
        "epic" => options.EpicRoot ?? string.Empty,
        "gog" => options.GogRoot ?? string.Empty,
        "uplay" => options.UplayRoot ?? string.Empty,
        "uplaycache" => options.UplayCacheRoot ?? string.Empty,
        "uplayrune" => options.UplayRuneRoot ?? string.Empty,
        "ea" => options.EaRoot ?? string.Empty,
        "recomp" => options.RecompRoot ?? string.Empty,
        "ladxhd" => options.LadxhdRoot ?? string.Empty,
        "lichii" => options.LichiiRoot ?? string.Empty,
        "eglantine" => options.EglantineRoot ?? string.Empty,
        "switch2recomp" => options.Switch2RecompRoot ?? string.Empty,
        _ => string.Empty
    };

    private void UpdatePlatformSourceRoot(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) _settings.PlatformSourceRoots.Remove(key);
        else _settings.PlatformSourceRoots[key] = value;
        SaveSettings();
        _platformSourceOptions = BuildPlatformSourceOptions();
        RefreshPlatformStatuses();
        OnPropertyChanged(nameof(PlatformSourceOptions));
        _platformAdapters.Register(new SteamDataAdapter(_platformSourceOptions));
        PlatformSourceRootsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void AddConfiguredGameSource()
    {
        var platform = ConfiguredGamePlatformNames.FirstOrDefault() ?? "gog";
        var source = new ConfiguredPlatformGameSource(Guid.NewGuid().ToString("N"), platform, string.Empty);
        var viewModel = new ConfiguredPlatformGameSourceViewModel(source, ConfiguredGamePlatformNames, OnConfiguredGameSourceChanged);
        ConfiguredGameSources.Add(viewModel);
        OnConfiguredGameSourceChanged(viewModel);
    }

    private void RemoveConfiguredGameSource(ConfiguredPlatformGameSourceViewModel? source)
    {
        if (source is null || !ConfiguredGameSources.Remove(source)) return;
        _settings.ConfiguredGameSources = ConfiguredGameSources.Select(item => item.ToModel())
            .Where(HasConfiguredGameSourceData).ToList();
        SaveSettings();
        _platformSourceOptions = BuildPlatformSourceOptions();
        RefreshPlatformStatuses();
        PlatformSourceRootsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnConfiguredGameSourceChanged(ConfiguredPlatformGameSourceViewModel source)
    {
        if (!ConfiguredGameSources.Contains(source)) return;
        var model = source.ToModel();
        if (string.IsNullOrWhiteSpace(model.Platform)) return;
        _settings.ConfiguredGameSources = ConfiguredGameSources.Select(item => item.ToModel())
            .Where(HasConfiguredGameSourceData)
            .ToList();
        SaveSettings();
        _platformSourceOptions = BuildPlatformSourceOptions();
        RefreshPlatformStatuses();
        PlatformSourceRootsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static bool HasConfiguredGameSourceData(ConfiguredPlatformGameSource source) =>
        !string.IsNullOrWhiteSpace(source.SourcePath)
        || !string.IsNullOrWhiteSpace(source.NativeGameId)
        || !string.IsNullOrWhiteSpace(source.Title)
        || !string.IsNullOrWhiteSpace(source.InstallPath)
        || !string.IsNullOrWhiteSpace(source.SavePath);

    private void PersistDiscoveredConfiguredGameIds(IEnumerable<PlatformGameSnapshot> snapshots)
    {
        foreach (var snapshot in snapshots.Where(item => !string.IsNullOrWhiteSpace(item.ConfiguredSourceId)
                     && !string.IsNullOrWhiteSpace(item.GameId)))
        {
            var source = ConfiguredGameSources.FirstOrDefault(item =>
                string.Equals(item.Id, snapshot.ConfiguredSourceId, StringComparison.Ordinal));
            if (source is not null && string.IsNullOrWhiteSpace(source.NativeGameId))
                source.NativeGameId = snapshot.GameId;
        }
    }

    private void RefreshPlatformStatuses()
    {
        PlatformStatuses = _platformScanService.Adapters.Select(adapter =>
        {
            var configuredSources = _settings.ConfiguredGameSources.Where(source =>
                string.Equals(source.Platform, adapter.Platform, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(source.SourcePath)).ToArray();
            var adapterAvailable = adapter.IsConfiguredFor(_platformSourceOptions);
            var configured = adapterAvailable || configuredSources.Length > 0;
            var available = adapterAvailable || configuredSources.Any(source =>
                Directory.Exists(Environment.ExpandEnvironmentVariables(source.SourcePath)));
            var previous = _platformStatuses.FirstOrDefault(item =>
                string.Equals(item.Platform, adapter.Platform, StringComparison.OrdinalIgnoreCase));
            var status = previous is null || previous.Status is "Not configured" or "Unavailable"
                ? !configured ? "Not configured" : available ? "Ready to scan" : "Configured source is unavailable"
                : previous.Status;
            return new PlatformRunStatus(adapter.Platform, adapter.DisplayName, configured,
                adapter.ConfigurationHint, previous?.GamesFound ?? 0, status, available, previous?.ImportDetails);
        }).ToArray();
    }

    public async Task ConnectXboxPlatformAsync()
    {
        var clientId = _settings.XboxClientId?.Trim();
        if (string.IsNullOrWhiteSpace(clientId))
        {
            PlatformCredentialStatus = "Enter your Microsoft Entra public-client Application ID before connecting Xbox PC.";
            return;
        }

        PlatformCredentialStatus = "Requesting Xbox device sign-in…";
        try
        {
            var auth = new XboxAuthClient(_viewerCatalogHttp);
            var session = await auth.StartDeviceCodeAsync(clientId, "consumers");
            Process.Start(new ProcessStartInfo(session.VerificationUri) { UseShellExecute = true });
            var response = MessageBox.Show(
                $"In the browser, sign in with the Microsoft account used by the Xbox app and enter this code:\n\n{session.UserCode}\n\nContinue after approving access?",
                "Connect Xbox PC",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Information);
            if (response != MessageBoxResult.OK)
            {
                PlatformCredentialStatus = "Xbox sign-in cancelled. No token was saved.";
                return;
            }

            PlatformCredentialStatus = "Waiting for Microsoft sign-in approval…";
            var credential = await auth.PollForXboxSessionAsync(clientId, session);
            StorePlatformCredential(_xboxCredentialStore, credential.Serialize());
            _platformSourceOptions = BuildPlatformSourceOptions();
            UpdatePlatformCredentialStatus();
        }
        catch (Exception exception)
        {
            PlatformCredentialStatus = $"Xbox sign-in failed ({exception.GetType().Name}). Check the Entra app and try again.";
            AppLog.Warning($"Xbox platform sign-in failed: {exception.GetType().Name}.");
        }
    }

    public void SavePlatformCredentials(string? retroAchievementsApiKey, string? xboxCredentialJson = null)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(retroAchievementsApiKey))
                StorePlatformCredential(_retroAchievementsKeyStore, retroAchievementsApiKey);
            if (!string.IsNullOrWhiteSpace(xboxCredentialJson))
                StorePlatformCredential(_xboxCredentialStore, xboxCredentialJson);
            _platformSourceOptions = BuildPlatformSourceOptions();
            UpdatePlatformCredentialStatus();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or PlatformNotSupportedException or ArgumentException or InvalidOperationException)
        {
            PlatformCredentialStatus = "Credentials could not be saved. Check Windows Credential Manager access and try again.";
            AppLog.Warning($"Platform API credentials could not be saved: {exception.GetType().Name}.");
        }
    }

    public void ClearPlatformCredentials()
    {
        try
        {
            _retroAchievementsKeyStore.Delete();
            _xboxCredentialStore.Delete();
            _epicCredentialStore.Delete();
            _platformSourceOptions = BuildPlatformSourceOptions();
            UpdatePlatformCredentialStatus();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or PlatformNotSupportedException or InvalidOperationException)
        {
            PlatformCredentialStatus = "Credentials could not be cleared. Check Windows Credential Manager access and try again.";
            AppLog.Warning($"Platform API credentials could not be cleared: {exception.GetType().Name}.");
        }
    }

    private async Task OpenMappingReviewAsync()
    {
        await RefreshPlatformCredentialsAsync();
        var options = BuildPlatformSourceOptions();
        var resolutions = new List<SteamAppIdResolution>();
        var resolver = new SteamAppIdResolver(
            SteamDbAppIdLookup.LookupAppIdAsync,
            appId => _localCatalogCache.LoadCatalog(appId)?.Achievements);

        foreach (var adapter in _platformScanService.Adapters)
        {
            try
            {
                if (!adapter.IsConfiguredFor(options)) continue;
                var report = await adapter.CollectAsync(options).ConfigureAwait(false);
                foreach (var game in report.Games)
                {
                    var resolution = await resolver.ResolveAsync(
                        game,
                        _settings.SteamAppIdOverrides,
                        _settings.PlatformBlacklist).ConfigureAwait(false);
                    resolutions.Add(resolution);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warning($"Mapping review collection failed ({adapter.Platform}): {ex.GetType().Name}.");
            }
        }

        foreach (var (key, targetAppId) in _settings.SteamAppIdOverrides)
        {
            var parts = key.Split(':', 2);
            var plat = parts.Length > 1 ? parts[0] : "custom";
            var srcId = parts.Length > 1 ? parts[1] : parts[0];
            if (!resolutions.Any(r => string.Equals(r.Platform, plat, StringComparison.OrdinalIgnoreCase) && string.Equals(r.SourceGameId, srcId, StringComparison.OrdinalIgnoreCase)))
            {
                resolutions.Add(new SteamAppIdResolution(
                    plat, srcId, srcId, targetAppId, SteamMappingConfidence.Override,
                    "Saved manual override", true, _settings.PlatformBlacklist.Contains(key), [], 0));
            }
        }

        await Application.Current!.Dispatcher.InvokeAsync(() =>
        {
            var vm = new MappingReviewViewModel(resolutions);
            var dialog = new Views.MappingReviewDialog(vm)
            {
                Owner = Application.Current.MainWindow
            };
            if (dialog.ShowDialog() == true)
            {
                var changed = false;
                foreach (var item in vm.Items)
                {
                    var key = item.OverrideKey;
                    if (!string.IsNullOrWhiteSpace(item.OverrideAppId))
                    {
                        if (!_settings.SteamAppIdOverrides.TryGetValue(key, out var cur) || !string.Equals(cur, item.OverrideAppId, StringComparison.Ordinal))
                        {
                            _settings.SteamAppIdOverrides[key] = item.OverrideAppId;
                            changed = true;
                        }
                    }
                    else if (_settings.SteamAppIdOverrides.Remove(key))
                    {
                        changed = true;
                    }

                    if (item.IsBlacklisted)
                    {
                        if (_settings.PlatformBlacklist.Add(key)) changed = true;
                    }
                    else
                    {
                        if (_settings.PlatformBlacklist.Remove(key)) changed = true;
                    }
                }

                if (changed)
                {
                    SaveSettings();
                    OnPropertyChanged(nameof(PlatformSourceOptions));
                }
            }
        });
    }

    private void MigrateLegacyPlatformCredentials()
    {
        var changed = false;
        var raKey = _settings.LegacyRetroAchievementsApiKey;
        Migrate(_retroAchievementsKeyStore, ref raKey);
        _settings.LegacyRetroAchievementsApiKey = raKey;
        changed |= !string.IsNullOrWhiteSpace(_settings.LegacyEpicAccessToken)
                   || !string.IsNullOrWhiteSpace(_settings.LegacyGogAccessToken);
        _settings.LegacyEpicAccessToken = string.Empty;
        _settings.LegacyGogAccessToken = string.Empty;
        if (changed) SaveSettings();

        void Migrate(WindowsCredentialTokenStore store, ref string legacy)
        {
            if (string.IsNullOrWhiteSpace(legacy)) return;
            try
            {
                if (string.IsNullOrWhiteSpace(store.Read())) store.Write(legacy);
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or PlatformNotSupportedException or ArgumentException or InvalidOperationException)
            {
                AppLog.Warning($"A legacy platform credential could not be migrated: {exception.GetType().Name}.");
            }
            finally
            {
                legacy = string.Empty;
                changed = true;
            }
        }
    }

    private static string? ReadPlatformCredential(WindowsCredentialTokenStore store)
    {
        try { return store.Read(); }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or PlatformNotSupportedException or InvalidOperationException)
        {
            AppLog.Warning($"A platform credential could not be read: {exception.GetType().Name}.");
            return null;
        }
    }

    private static void StorePlatformCredential(WindowsCredentialTokenStore store, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (value.Length > 5000) throw new ArgumentException("A platform credential is too long.");
        store.Write(value.Trim());
    }

    private void UpdatePlatformCredentialStatus()
    {
        var ra = !string.IsNullOrWhiteSpace(ReadPlatformCredential(_retroAchievementsKeyStore));
        var xbox = XboxStoredCredential.Parse(ReadPlatformCredential(_xboxCredentialStore)) is not null;
        var legacyEpicCredential = !string.IsNullOrWhiteSpace(ReadPlatformCredential(_epicCredentialStore));
        var parts = new List<string>();
        parts.Add($"RetroAchievements: {(ra ? "saved" : "not set")}");
        parts.Add($"Xbox PC: {(xbox ? "connected" : "not set")}");
        parts.Add("Epic Games: local emulator data only; no documented account-wide achievement API");
        if (legacyEpicCredential) parts.Add("unused Epic credential from an earlier build retained until cleared");
        PlatformCredentialStatus = string.Join(" | ", parts) + ". Secrets are stored in Windows Credential Manager.";
        OnPropertyChanged(nameof(PlatformCredentialStatus));
    }

    private void OpenEnablerWizard()
    {
        CurrentPage = "Enabler";
    }

    public void Dispose()
    {
        InvalidateGitHubAccountOperations();
        _githubOperations.Dispose();
        _githubRepositorySetupGate.Dispose();
        _viewerCatalogHttp.Dispose();
        _githubHttpClient.Dispose();
        _metadataSlots.Dispose();
        _viewerDataSlots.Dispose();
        _changedSourceGate.Dispose();
        GC.SuppressFinalize(this);
    }
}

internal sealed class AsyncCommand(Func<Task> execute, Func<bool>? canExecute = null) : ICommand
{
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public async void Execute(object? parameter)
    {
        try
        {
            await execute();
        }
        catch (Exception exception)
        {
            AppLog.Error("An asynchronous UI command failed.", exception);
            MessageBox.Show(
                "The requested operation could not be completed. Check the local log for details.",
                "AchievementSync operation failed",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}

public sealed record NotificationSoundOption(string Code, string Label)
{
    public override string ToString() => Label;
}

internal sealed class AsyncParameterCommand(Func<object?, Task> execute, Func<object?, bool>? canExecute = null) : ICommand
{
    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;

    public async void Execute(object? parameter)
    {
        try
        {
            await execute(parameter);
        }
        catch (Exception exception)
        {
            AppLog.Error("An asynchronous UI command failed.", exception);
            MessageBox.Show(
                "The requested operation could not be completed. Check the local log for details.",
                "AchievementSync operation failed",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}

internal sealed class RelayCommand(Action<object?> execute, Func<bool>? canExecute = null) : ICommand
{
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) => execute(parameter);
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}

internal sealed class GameCardComparer(string sort) : IComparer
{
    public int Compare(object? left, object? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is not GameCardViewModel a) return 1;
        if (right is not GameCardViewModel b) return -1;

        var comparison = sort switch
        {
            "Progress" => CompareProgress(a, b),
            "Recent unlock" => (b.Profile.LatestUnlocked?.UnlockTimeUnix ?? 0)
                .CompareTo(a.Profile.LatestUnlocked?.UnlockTimeUnix ?? 0),
            _ => StringComparer.CurrentCultureIgnoreCase.Compare(a.Title, b.Title)
        };
        return comparison != 0 ? comparison : StringComparer.CurrentCultureIgnoreCase.Compare(a.Title, b.Title);
    }

    private static int CompareProgress(GameCardViewModel a, GameCardViewModel b)
    {
        var known = b.Profile.CompletionPercent.HasValue.CompareTo(a.Profile.CompletionPercent.HasValue);
        return known != 0 ? known : (b.Profile.CompletionPercent ?? 0).CompareTo(a.Profile.CompletionPercent ?? 0);
    }
}
