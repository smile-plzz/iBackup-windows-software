namespace iBackup.App.ViewModels;

using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using CommunityToolkit.Mvvm.ComponentModel;
using iBackup.App.Helpers;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.FileProperties;

/// <summary>
/// A backed up file in the library grid.
/// </summary>
public sealed partial class LibraryItem(BackupFileRecord record) : ObservableObject
{
    [ObservableProperty]
    private BitmapImage? _thumbnail;

    [ObservableProperty]
    private bool _isMissing;

    /// <summary>Gets the record.</summary>
    public BackupFileRecord Record { get; } = record;

    /// <summary>Gets the capture date.</summary>
    public string Date => Record.CreationDate.Year > 1980 ? Record.CreationDate.ToString("d") : "Unknown date";

    /// <summary>Gets a value indicating whether to show the video mark.</summary>
    public bool IsVideo => Path.GetExtension(Record.FileName).ToLowerInvariant() is ".mov" or ".mp4" or ".m4v";

    /// <summary>Gets text for tooltips and screen readers.</summary>
    public string Details => $"{Record.FileName}, {Format.Type(Record.MediaType)}, {Format.Size(Record.FileSize)}, {Date}";

    /// <summary>Loads the thumbnail that File Explorer would show.</summary>
    public async Task LoadThumbnailAsync()
    {
        if (Thumbnail != null || IsMissing)
        {
            return;
        }

        string path = Record.DestPath;
        if (!await Task.Run(() => File.Exists(path)))
        {
            IsMissing = true;
            return;
        }

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var source = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 240);
            if (source is { Size: > 0 })
            {
                var image = new BitmapImage();
                await image.SetSourceAsync(source);
                Thumbnail = image;
            }
        }
        catch (Exception ex)
        {
            // Without a codec Windows has no picture. The file name is still shown.
            Serilog.Log.Debug(ex, "No thumbnail is available.");
        }
    }
}

/// <summary>
/// Loads library items as the grid is scrolled.
/// </summary>
public sealed partial class LibraryItems(IManifestRepository repository, LibraryQuery query, int total)
    : ObservableCollection<LibraryItem>, ISupportIncrementalLoading
{
    private const int PageSize = 60;
    private bool _isLoading;

    /// <inheritdoc/>
    public bool HasMoreItems => Count < total;

    /// <inheritdoc/>
    public IAsyncOperation<LoadMoreItemsResult> LoadMoreItemsAsync(uint count) => AsyncInfo.Run(async _ =>
    {
        if (_isLoading)
        {
            return new LoadMoreItemsResult(0);
        }

        _isLoading = true;
        try
        {
            var page = await repository.GetFilesAsync(query, Count, PageSize);
            foreach (var record in page)
            {
                Add(new LibraryItem(record));
            }

            if (page.Count == 0)
            {
                total = Count;
            }

            return new LoadMoreItemsResult((uint)page.Count);
        }
        finally
        {
            _isLoading = false;
        }
    });
}

/// <summary>
/// Library page state.
/// </summary>
public sealed partial class LibraryViewModel(IManifestRepository repository, BackupVerifier verifier) : ObservableObject
{
    private static readonly KnownDevice AllDevices = new(string.Empty, "All devices");

    private static readonly MediaType[][] TypeFilters =
    [
        [],
        [MediaType.Photo],
        [MediaType.LivePhoto],
        [MediaType.Video, MediaType.SlowMo, MediaType.TimeLapse],
        [MediaType.Raw],
        [MediaType.Screenshot]
    ];

    private bool _isLoaded;
    private int _version;
    private LibrarySummary? _shown;

    [ObservableProperty]
    private LibraryItems? _items;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private string _emptyText = string.Empty;

    /// <summary>The devices to filter by. The first entry means all.</summary>
    [ObservableProperty]
    private IReadOnlyList<KnownDevice> _devices = [AllDevices];

    [ObservableProperty]
    private int _deviceIndex;

    [ObservableProperty]
    private int _typeIndex;

    [ObservableProperty]
    private int _periodIndex;

    [ObservableProperty]
    private int _orderIndex;

    [ObservableProperty]
    private string _search = string.Empty;

    /// <summary>Gets the verifier.</summary>
    public BackupVerifier Verifier { get; } = verifier;

    /// <summary>
    /// Loads the filters and the first results. When the page is shown again, results that are still right stay, with the scroll position.
    /// </summary>
    public async Task LoadAsync()
    {
        KnownDevice[] devices = [AllDevices, .. await repository.GetKnownDevicesAsync()];
        if (!devices.SequenceEqual(Devices))
        {
            // A new list clears the selection of its box.
            string selected = DeviceIndex > 0 && DeviceIndex < Devices.Count ? Devices[DeviceIndex].Udid : string.Empty;
            _isLoaded = false;
            Devices = devices;
            DeviceIndex = Math.Max(0, Array.FindIndex(devices, device => device.Udid == selected));
        }

        bool isCurrent = _isLoaded && _shown == await repository.GetLibrarySummaryAsync(CreateQuery());
        _isLoaded = true;
        if (!isCurrent)
        {
            await ReloadAsync();
        }
    }

    /// <summary>Applies the filters.</summary>
    public async Task ReloadAsync()
    {
        if (!_isLoaded)
        {
            return;
        }

        int version = ++_version;
        var query = CreateQuery();
        var summary = await repository.GetLibrarySummaryAsync(query);
        var items = new LibraryItems(repository, query, summary.Files);
        await items.LoadMoreItemsAsync(1);
        if (version != _version)
        {
            // A newer filter change is already loading.
            return;
        }

        Items = items;
        _shown = summary;
        Summary = $"{Format.Files(summary.Files)}, {Format.Size(summary.Bytes)}";
        IsEmpty = summary.Files == 0;
        bool isFiltered = DeviceIndex > 0 || TypeIndex > 0 || PeriodIndex > 0 || !string.IsNullOrWhiteSpace(Search);
        EmptyText = isFiltered ? "No files match these filters." : "Your backed up photos and videos appear here after the first backup.";
    }

    private LibraryQuery CreateQuery()
    {
        var today = DateTime.Today;
        var (from, before) = PeriodIndex switch
        {
            1 => (today.AddDays(-29), (DateTime?)null),
            2 => (new DateTime(today.Year, 1, 1), null),
            3 => (new DateTime(today.Year - 1, 1, 1), new DateTime(today.Year, 1, 1)),
            4 => ((DateTime?)null, new DateTime(today.Year - 1, 1, 1)),
            _ => ((DateTime?)null, (DateTime?)null)
        };
        return new LibraryQuery
        {
            DeviceUdid = DeviceIndex > 0 && DeviceIndex < Devices.Count ? Devices[DeviceIndex].Udid : null,
            MediaTypes = TypeFilters[Math.Max(0, TypeIndex)],
            From = from,
            Before = before,
            Search = Search,
            OldestFirst = OrderIndex == 1
        };
    }

    partial void OnDeviceIndexChanged(int value) => _ = ReloadAsync();

    partial void OnTypeIndexChanged(int value) => _ = ReloadAsync();

    partial void OnPeriodIndexChanged(int value) => _ = ReloadAsync();

    partial void OnOrderIndexChanged(int value) => _ = ReloadAsync();

    partial void OnSearchChanged(string value) => _ = ReloadAsync();
}
