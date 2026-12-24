namespace iBackup.App.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using iBackup.App.Helpers;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;

/// <summary>
/// A file waiting for the phone.
/// </summary>
public sealed partial class SendItem(OutgoingFile file) : ObservableObject
{
    private bool _isThumbnailRequested;

    [ObservableProperty]
    private BitmapImage? _thumbnail;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status))]
    private string _problem = file.Rejection ?? string.Empty;

    /// <summary>Gets the queued file.</summary>
    public OutgoingFile File { get; } = file;

    /// <summary>Gets the size.</summary>
    public string Size => Format.Size(File.Size);

    /// <summary>Gets how far the file got, or an empty text when a problem is shown instead.</summary>
    public string Status => Problem.Length > 0 ? string.Empty : File.State switch
    {
        OutgoingState.Opened => "Opened on the iPhone",
        OutgoingState.Downloaded => "Downloaded to the iPhone",
        _ => "Waiting for the iPhone"
    };

    /// <summary>Gets the name of the remove button for screen readers.</summary>
    public string RemoveText => $"Remove {File.Name}";

    /// <summary>Loads the picture that File Explorer would show.</summary>
    public async Task LoadThumbnailAsync()
    {
        if (_isThumbnailRequested || File.Rejection != null || await Task.Run(File.FindProblem) != null)
        {
            return;
        }

        _isThumbnailRequested = true;
        try
        {
            if (await Task.Run(() => FileThumbnail.ReadAsync(File.Path)) is { } picture)
            {
                Thumbnail = await Picture.FromBytesAsync(picture.Data);
            }
        }
        catch (Exception ex)
        {
            // The file name is still shown.
            Serilog.Log.Debug(ex, "A thumbnail could not be shown.");
        }
    }

    /// <summary>Looks at the file again, because it can change or disappear after it was added.</summary>
    public async Task CheckAsync()
    {
        Problem = await Task.Run(File.FindProblem) ?? string.Empty;
        OnPropertyChanged(nameof(Status));
    }
}

/// <summary>
/// Files on their way to the phone. One instance is shared, so any page can add files and the list survives navigation.
/// </summary>
public sealed partial class SendViewModel : ObservableObject
{
    private readonly ILocalWirelessServer _server;
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();

    [ObservableProperty]
    private bool _isAdding;

    [ObservableProperty]
    private string _message = string.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="SendViewModel"/> class.
    /// </summary>
    public SendViewModel(ILocalWirelessServer server, WirelessViewModel wireless)
    {
        _server = server;
        Wireless = wireless;
        _server.Outgoing.StateChanged += (_, file) => _dispatcher.TryEnqueue(() => OnStateChanged(file));
    }

    /// <summary>Gets the state of the Wi-Fi server, which also holds the direction.</summary>
    public WirelessViewModel Wireless { get; }

    /// <summary>Gets the queue.</summary>
    public ObservableCollection<SendItem> Items { get; } = [];

    /// <summary>Gets a value indicating whether the queue has files.</summary>
    public bool HasItems => Items.Count > 0;

    /// <summary>Gets the totals.</summary>
    public string Summary
    {
        get
        {
            var ready = Items.Where(item => item.File.Rejection == null).ToList();
            int downloaded = ready.Count(item => item.File.State == OutgoingState.Downloaded);
            int refused = Items.Count - ready.Count;
            return $"{Format.Files(ready.Count)}, {Format.Size(ready.Sum(item => item.File.Size))}"
                + (downloaded > 0 ? $", {downloaded:N0} downloaded" : string.Empty)
                + (refused > 0 ? $", {refused:N0} cannot be sent" : string.Empty);
        }
    }

    /// <summary>
    /// Offers files, and the media inside folders, to the phone. Turns Wi-Fi on when it is off. Originals are only read.
    /// </summary>
    public async Task AddAsync(IEnumerable<string> paths)
    {
        var list = paths.Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
        if (list.Count == 0)
        {
            return;
        }

        IsAdding = true;
        try
        {
            bool isComplete = await Task.Run(() => _server.Outgoing.Add(list));
            Sync();
            Message = !isComplete ? $"The list holds {OutgoingFiles.Limit:N0} files. Send these, clear the list, then add the rest."
                : Items.Count == 0 ? "No photos or videos were found there."
                : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Sync();
            Message = ex.Message;
        }
        finally
        {
            IsAdding = false;
        }

        if (!_server.IsRunning && Items.Any(item => item.File.Rejection == null))
        {
            await Wireless.StartAsync();
        }
    }

    /// <summary>Adds what was dropped or pasted.</summary>
    public async Task AddAsync(DataPackageView data)
    {
        if (!data.Contains(StandardDataFormats.StorageItems))
        {
            Message = "There are no copied files to paste. Copy photos or videos in File Explorer first.";
            return;
        }

        List<string> paths = [];
        try
        {
            paths = (await data.GetStorageItemsAsync()).Select(item => item.Path).Where(path => path.Length > 0).ToList();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Windows did not hand over dropped or pasted files.");
        }

        // Items inside a ZIP file or on a phone have no path that iBackup could read later.
        if (paths.Count == 0)
        {
            Message = "These files cannot be sent from where they are. Copy them to a folder on this PC first.";
            return;
        }

        await AddAsync(paths);
    }

    /// <summary>Takes a file off the list. The file itself stays.</summary>
    public void Remove(SendItem item)
    {
        _server.Outgoing.Remove(item.File.Id);
        Sync();
    }

    /// <summary>Checks whether the files are still there.</summary>
    public async Task CheckAsync()
    {
        foreach (var item in Items.ToList())
        {
            await item.CheckAsync();
        }
    }

    [RelayCommand]
    private void Clear()
    {
        _server.Outgoing.Clear();
        Message = string.Empty;
        Sync();
    }

    private void Sync()
    {
        var files = _server.Outgoing.Files;
        var offered = files.ToHashSet();
        foreach (var gone in Items.Where(item => !offered.Contains(item.File)).ToList())
        {
            Items.Remove(gone);
        }

        for (int i = 0; i < files.Count; i++)
        {
            if (i == Items.Count || Items[i].File != files[i])
            {
                Items.Insert(i, new SendItem(files[i]));
            }
        }

        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(Summary));
    }

    private void OnStateChanged(OutgoingFile file)
    {
        if (Items.FirstOrDefault(item => item.File == file) is { } item)
        {
            _ = item.CheckAsync();
            OnPropertyChanged(nameof(Summary));
        }
    }
}
