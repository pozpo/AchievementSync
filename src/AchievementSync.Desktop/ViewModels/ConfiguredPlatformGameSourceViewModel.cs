using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AchievementSync.Core.Platforms;
using Microsoft.Win32;

namespace AchievementSync.Desktop.ViewModels;

public sealed class ConfiguredPlatformGameSourceViewModel : INotifyPropertyChanged
{
    private readonly Action<ConfiguredPlatformGameSourceViewModel> _changed;
    private string _platform;
    private string _sourcePath;
    private string _nativeGameId;
    private string _title;
    private string _installPath;
    private string _savePath;

    public ConfiguredPlatformGameSourceViewModel(
        ConfiguredPlatformGameSource source,
        IReadOnlyList<string> platforms,
        Action<ConfiguredPlatformGameSourceViewModel> changed)
    {
        Id = string.IsNullOrWhiteSpace(source.Id) ? Guid.NewGuid().ToString("N") : source.Id;
        Platforms = platforms;
        _platform = source.Platform;
        _sourcePath = source.SourcePath;
        _nativeGameId = source.NativeGameId ?? string.Empty;
        _title = source.Title ?? string.Empty;
        _installPath = source.InstallPath ?? string.Empty;
        _savePath = source.SavePath ?? string.Empty;
        _changed = changed;
        BrowseSourceCommand = new BrowseCommand("Select achievement source folder", () => SourcePath, value => SourcePath = value);
        BrowseInstallCommand = new BrowseCommand("Select game installation folder", () => InstallPath, value => InstallPath = value);
        BrowseSaveCommand = new BrowseCommand("Select game save folder", () => SavePath, value => SavePath = value);
    }

    public string Id { get; }
    public IReadOnlyList<string> Platforms { get; }
    public string Platform { get => _platform; set => Set(ref _platform, value); }
    public string SourcePath { get => _sourcePath; set => Set(ref _sourcePath, value); }
    public string NativeGameId { get => _nativeGameId; set => Set(ref _nativeGameId, value); }
    public string Title { get => _title; set => Set(ref _title, value); }
    public string InstallPath { get => _installPath; set => Set(ref _installPath, value); }
    public string SavePath { get => _savePath; set => Set(ref _savePath, value); }
    public ICommand BrowseSourceCommand { get; }
    public ICommand BrowseInstallCommand { get; }
    public ICommand BrowseSaveCommand { get; }

    public ConfiguredPlatformGameSource ToModel() => new(
        Id,
        Platform?.Trim() ?? string.Empty,
        SourcePath?.Trim() ?? string.Empty,
        EmptyToNull(NativeGameId),
        EmptyToNull(Title),
        EmptyToNull(InstallPath),
        EmptyToNull(SavePath));

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set(ref string field, string? value, [CallerMemberName] string? propertyName = null)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (string.Equals(field, normalized, StringComparison.Ordinal)) return;
        field = normalized;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        _changed(this);
    }

    private static string? EmptyToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class BrowseCommand(
        string title,
        Func<string> getPath,
        Action<string> setPath) : ICommand
    {
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter)
        {
            var dialog = new OpenFolderDialog
            {
                Title = title,
                InitialDirectory = Directory.Exists(getPath()) ? getPath() : null,
                Multiselect = false
            };
            if (dialog.ShowDialog() == true) setPath(dialog.FolderName);
        }
        public event EventHandler? CanExecuteChanged { add { } remove { } }
    }
}
