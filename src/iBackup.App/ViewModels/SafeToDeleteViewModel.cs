namespace iBackup.App.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using iBackup.App.Helpers;
using iBackup.Core.Interfaces;
using iBackup.Core.Services;

/// <summary>
/// A file in the report.
/// </summary>
/// <param name="Item">The result.</param>
public sealed record SafeToDeleteRow(SafeToDeleteItem Item)
{
    /// <summary>Gets the name on the phone.</summary>
    public string Name => Item.File.FileName;

    /// <summary>Gets the capture date.</summary>
    public string Date => Item.File.HasKnownDate ? Item.File.CreationDate.ToString("g") : "Unknown date";

    /// <summary>Gets the size on the phone.</summary>
    public string Size => Format.Size(Item.File.FileSize);

    /// <summary>Gets where the copy is, or why the file is left out.</summary>
    public string Details => Item.IsSafe ? Item.Copy!.DestPath : SafeToDeleteViewModel.Describe(Item);

    /// <summary>Gets the text for screen readers.</summary>
    public string AccessibleName => $"{Name}, {Date}, {Size}, {Details}";
}

/// <summary>
/// State of the report that compares the phone with its copies. It cannot delete anything.
/// </summary>
public sealed partial class SafeToDeleteViewModel(IBackupEngine engine, SafeToDeleteChecker checker, MainViewModel main) : ObservableObject
{
    private readonly CancellationTokenSource _cancellation = new();
    private IReadOnlyList<SafeToDeleteItem> _items = [];
    private DateTime _checkedAt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    private bool _isBusy = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady))]
    private string _error = string.Empty;

    [ObservableProperty]
    private string _busyText = "Looking for photos and videos on your iPhone";

    [ObservableProperty]
    private bool _isScanning = true;

    [ObservableProperty]
    private double _percent;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private string _leftOut = string.Empty;

    [ObservableProperty]
    private int _listIndex;

    [ObservableProperty]
    private IReadOnlyList<SafeToDeleteRow> _rows = [];

    /// <summary>Gets a value indicating whether the report can be shown.</summary>
    public bool IsReady => !IsBusy && Error.Length == 0;

    /// <summary>
    /// Puts the reason for leaving a file out into words.
    /// </summary>
    public static string Describe(SafeToDeleteItem item) => item.Reason switch
    {
        NotSafeReason.PartNotSafe => $"Belongs to the same photo as {item.OtherFile}, which is left out",
        { } reason => Describe(reason),
        null => string.Empty
    };

    /// <summary>Reads the phone and checks every copy.</summary>
    public async Task RunAsync()
    {
        if (main.Device is not { } device || engine.IsRunning)
        {
            Error = engine.IsRunning ? "Wait for the current backup to finish, then try again." : "Connect your iPhone or iPad with a USB cable first.";
            IsBusy = false;
            return;
        }

        try
        {
            var found = new Progress<int>(count => BusyText = IsScanning ? $"Found {Format.Files(count)} so far" : BusyText);
            var listed = await Task.Run(() => engine.PreviewAsync(device, found, _cancellation.Token));
            IsScanning = false;
            var progress = new Progress<(int Checked, int Total)>(value =>
            {
                Percent = 100.0 * value.Checked / value.Total;
                BusyText = $"Checked the copies of {value.Checked:N0} of {Format.Files(value.Total)}";
            });
            _items = await Task.Run(() => checker.CheckAsync(device.Udid, listed.Select(item => item.File).ToList(), progress, _cancellation.Token));
            _checkedAt = DateTime.Now;
            Summarize(device.Name);
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "The safe to delete report could not be made.");
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Creates the CSV text.</summary>
    public string Export() => CsvReport.FromSafeToDelete(_items.OrderByDescending(item => item.IsSafe), Describe, _checkedAt);

    /// <summary>Stops the work when the page closes.</summary>
    public void Stop() => _cancellation.Cancel();

    private static string Describe(NotSafeReason reason) => reason switch
    {
        NotSafeReason.NotSaved => "Not backed up yet",
        NotSafeReason.CopyMissing => "The copy is missing on this PC",
        NotSafeReason.DriveNotConnected => "The copy is on a drive that is not connected",
        NotSafeReason.CopyUnreadable => "The copy could not be read",
        NotSafeReason.CopyChanged => "The copy has changed since the backup",
        NotSafeReason.CopySmaller => "The copy is smaller than the file on the iPhone",
        NotSafeReason.NoFingerprint => "The copy has no recorded fingerprint, so it cannot be checked",
        NotSafeReason.NoDate => "The iPhone reports no capture date, so the copy cannot be matched with certainty",
        NotSafeReason.SizeNotConfirmed => "The size does not show that the copy is complete",
        NotSafeReason.PartNotSafe => "Another file of the same photo is left out",
        _ => "The copy could not be confirmed"
    };

    private void Summarize(string deviceName)
    {
        var safe = _items.Where(item => item.IsSafe).ToList();
        Summary = _items.Count == 0
            ? $"No photos or videos were found on {deviceName}."
            : $"{safe.Count:N0} of {Format.Files(_items.Count)} on {deviceName}, {Format.Size(safe.Sum(item => item.File.FileSize))}, have a complete copy on this PC.";
        LeftOut = string.Join("\n", _items
            .Where(item => !item.IsSafe)
            .GroupBy(item => item.Reason!.Value)
            .OrderByDescending(group => group.Count())
            .Select(group => $"{Describe(group.Key)}: {Format.Files(group.Count())}"));
        ListIndex = safe.Count == 0 && _items.Count > 0 ? 1 : 0;
        UpdateRows();
    }

    private void UpdateRows() => Rows = _items
        .Where(item => item.IsSafe == (ListIndex == 0))
        .OrderByDescending(item => item.File.CreationDate)
        .Select(item => new SafeToDeleteRow(item))
        .ToList();

    partial void OnListIndexChanged(int value) => UpdateRows();
}
