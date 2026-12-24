namespace iBackup.App.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using iBackup.App.Helpers;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;

/// <summary>
/// One media type in the preview, with a check box.
/// </summary>
public sealed partial class PreviewGroup(string name, Func<ScannedFile, bool> contains, bool isIncluded) : ObservableObject
{
    [ObservableProperty]
    private bool _isIncluded = isIncluded;

    [ObservableProperty]
    private string _summary = string.Empty;

    /// <summary>Gets the name of the type.</summary>
    public string Name { get; } = name;

    /// <summary>Checks whether a file belongs to the group.</summary>
    public bool Contains(ScannedFile file) => contains(file);
}

/// <summary>
/// A file in the preview list.
/// </summary>
/// <param name="File">The file.</param>
public sealed record PreviewRow(ScannedFile File)
{
    /// <summary>Gets the type and the capture date.</summary>
    public string Details => $"{Format.Type(File.MediaType)}, {(File.HasKnownDate ? File.CreationDate.ToString("g") : "unknown date")}";

    /// <summary>Gets the size.</summary>
    public string Size => Format.Size(File.FileSize);

    /// <summary>Gets the text for screen readers.</summary>
    public string AccessibleName => $"{File.FileName}, {Details}, {Size}";
}

/// <summary>
/// State of the page that chooses what to copy.
/// </summary>
public sealed partial class PreviewViewModel : ObservableObject
{
    private readonly IBackupEngine _engine;
    private readonly MainViewModel _main;
    private readonly BackupSettings _settings;
    private IReadOnlyList<PreviewItem> _items = [];
    private IReadOnlyList<ScannedFile> _selection = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    private bool _isScanning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    private string _error = string.Empty;

    [ObservableProperty]
    private string _scanText = "Looking for photos and videos";

    [ObservableProperty]
    private int _rangeIndex;

    [ObservableProperty]
    private DateTimeOffset? _firstDay;

    [ObservableProperty]
    private DateTimeOffset? _lastDay;

    [ObservableProperty]
    private IReadOnlyList<PreviewRow> _rows = [];

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _note = string.Empty;

    [ObservableProperty]
    private bool _canCopy;

    /// <summary>
    /// Initializes a new instance of the <see cref="PreviewViewModel"/> class.
    /// </summary>
    public PreviewViewModel(IBackupEngine engine, ISettingsStore settings, MainViewModel main)
    {
        _engine = engine;
        _main = main;
        _settings = settings.Resolve(main.Device?.Udid);
        var rules = _settings.Rules;
        Groups =
        [
            new("Photos", file => file.MediaType is MediaType.Photo || (file.MediaType == MediaType.LivePhoto && !file.IsLivePhotoClip), rules.IncludePhotos),
            new("Live Photo clips", file => file.IsLivePhotoClip, rules.IncludePhotos && rules.IncludeLivePhotoVideos),
            new("Videos", file => file.MediaType is MediaType.Video or MediaType.SlowMo or MediaType.TimeLapse, rules.IncludeVideos),
            new("RAW photos", file => file.MediaType == MediaType.Raw, rules.IncludeRaw),
            new("Screenshots and PNG", file => file.MediaType == MediaType.Screenshot, rules.IncludeScreenshots)
        ];
        foreach (var group in Groups)
        {
            group.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(PreviewGroup.IsIncluded))
                {
                    Update();
                }
            };
        }
    }

    /// <summary>Gets the media types.</summary>
    public IReadOnlyList<PreviewGroup> Groups { get; }

    /// <summary>Gets a value indicating whether results can be shown.</summary>
    public bool IsReady => !IsScanning && Error.Length == 0;

    /// <summary>Gets a value indicating whether the user picks the days.</summary>
    public bool IsCustomRange => RangeIndex == 4;

    /// <summary>Scans the device.</summary>
    public async Task ScanAsync()
    {
        if (_main.Device is not { } device || _engine.IsRunning)
        {
            Error = _engine.IsRunning ? "Wait for the current backup to finish, then try again." : "Connect your iPhone or iPad first.";
            return;
        }

        IsScanning = true;
        Error = string.Empty;
        try
        {
            var found = new Progress<int>(count => ScanText = $"Found {Format.Files(count)} so far");
            _items = await Task.Run(() => _engine.PreviewAsync(device, found));
            Update();
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>Stops the scan when the page closes.</summary>
    public void CancelScan()
    {
        if (IsScanning)
        {
            _engine.Cancel();
        }
    }

    /// <summary>Copies the chosen files.</summary>
    public Task CopyAsync() => _main.StartSelectionAsync(_selection);

    partial void OnRangeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsCustomRange));
        Update();
    }

    partial void OnFirstDayChanged(DateTimeOffset? value) => Update();

    partial void OnLastDayChanged(DateTimeOffset? value) => Update();

    private void Update()
    {
        var (first, last) = RangeIndex switch
        {
            1 => (DateTime.Today.AddDays(-6), (DateTime?)null),
            2 => (DateTime.Today.AddDays(-29), null),
            3 => (new DateTime(DateTime.Today.Year, 1, 1), null),
            4 => (FirstDay?.Date, LastDay?.Date),
            _ => ((DateTime?)null, (DateTime?)null)
        };

        var available = _items.Where(item => !item.AlreadyBackedUp && MediaSelection.IsInRange(item.File, first, last)).Select(item => item.File).ToList();
        foreach (var group in Groups)
        {
            var files = available.Where(group.Contains).ToList();
            group.Summary = files.Count == 0 ? "None" : $"{files.Count:N0}, {Format.Size(files.Sum(file => file.FileSize))}";
        }

        _selection = available.Where(file => Groups.Any(group => group.IsIncluded && group.Contains(file))).OrderByDescending(file => file.CreationDate).ToList();
        long size = _selection.Sum(file => file.FileSize);
        Rows = _selection.Select(file => new PreviewRow(file)).ToList();
        CanCopy = _selection.Count > 0;
        int saved = _items.Count(item => item.AlreadyBackedUp);
        Summary = _selection.Count > 0 ? $"{Format.Files(_selection.Count)}, {Format.Size(size)}"
            : saved > 0 && saved == _items.Count ? "Nothing new to copy"
            : "Nothing selected";
        string space = BackupEngine.GetFreeSpace(_settings.DestinationPath) is { } free ? $" {Format.Size(free)} free on the backup drive." : string.Empty;
        Note = (saved > 0 ? $"{Format.Files(saved)} backed up before and not listed.{space}" : space).Trim();
    }
}
