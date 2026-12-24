namespace iBackup.App.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using iBackup.App.Helpers;
using iBackup.Core.Services;

/// <summary>
/// One file of a group, with a button to keep it.
/// </summary>
public sealed partial class DuplicateChoice(DuplicateFile file, string groupName, bool isSuggested) : ObservableObject
{
    private readonly bool _isSuggested = isSuggested;

    [ObservableProperty]
    private bool _isKept = isSuggested;

    /// <summary>Gets the file.</summary>
    public DuplicateFile File { get; } = file;

    /// <summary>Gets a name that ties the buttons of one group together.</summary>
    public string GroupName { get; } = groupName;

    /// <summary>Gets the file name.</summary>
    public string Name => Path.GetFileName(File.Path);

    /// <summary>Gets the folder, the date, and whether this one is suggested.</summary>
    public string Details => $"{(_isSuggested ? "Suggested. " : string.Empty)}Saved: {Format.When(File.SavedAt)}. {Path.GetDirectoryName(File.Path)}";

    /// <summary>Gets the name for screen readers.</summary>
    public string KeepText => $"Keep {Name}";
}

/// <summary>
/// Identical files, of which one is kept.
/// </summary>
public sealed partial class DuplicateGroupItem : ObservableObject
{
    [ObservableProperty]
    private bool _isSelected;

    /// <summary>
    /// Initializes a new instance of the <see cref="DuplicateGroupItem"/> class.
    /// </summary>
    public DuplicateGroupItem(DuplicateGroup group)
    {
        Group = group;
        Files = group.Files.Select((file, index) => new DuplicateChoice(file, group.Sha256Hash, isSuggested: index == 0)).ToList();
    }

    /// <summary>Gets the group.</summary>
    public DuplicateGroup Group { get; }

    /// <summary>Gets the files.</summary>
    public IReadOnlyList<DuplicateChoice> Files { get; }

    /// <summary>Gets the number of files that would go away.</summary>
    public int Extras => Files.Count - 1;

    /// <summary>Gets the space that would be free.</summary>
    public long ExtraBytes => Extras * Group.FileSize;

    /// <summary>Gets the title.</summary>
    public string Title => $"{Files.Count} identical files, {Format.Size(Group.FileSize)} each";

    /// <summary>Gets the file the user wants to keep.</summary>
    public string? KeptPath => Files.FirstOrDefault(file => file.IsKept)?.File.Path;
}

/// <summary>
/// State of the page that reviews duplicates.
/// </summary>
public sealed partial class DuplicatesViewModel(DuplicateFinder finder) : ObservableObject
{
    private readonly CancellationTokenSource _cancellation = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRemove))]
    private bool _isBusy;

    [ObservableProperty]
    private string _busyText = string.Empty;

    [ObservableProperty]
    private double _percent;

    [ObservableProperty]
    private IReadOnlyList<DuplicateGroupItem> _groups = [];

    [ObservableProperty]
    private string _intro = string.Empty;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRemove))]
    private int _selectedFiles;

    [ObservableProperty]
    private string _error = string.Empty;

    [ObservableProperty]
    private string _resultTitle = string.Empty;

    [ObservableProperty]
    private string _resultText = string.Empty;

    /// <summary>Gets a value indicating whether anything is chosen.</summary>
    public bool CanRemove => !IsBusy && SelectedFiles > 0;

    /// <summary>Gets a value indicating whether files are on their way to the Recycle Bin.</summary>
    public bool IsRemoving { get; private set; }

    /// <summary>Gets a value indicating whether there are groups to choose from.</summary>
    public bool HasGroups => Groups.Count > 0;

    /// <summary>Compares the saved files.</summary>
    public async Task FindAsync()
    {
        IsBusy = true;
        Percent = 0;
        BusyText = "Looking for files of the same size";
        Error = string.Empty;
        try
        {
            var progress = new Progress<(int Checked, int Total)>(value =>
            {
                if (IsBusy)
                {
                    Percent = 100.0 * value.Checked / value.Total;
                    BusyText = $"Compared {value.Checked:N0} of {Format.Files(value.Total)}";
                }
            });
            var found = await Task.Run(() => finder.FindAsync(progress, _cancellation.Token));
            Groups = found.Select(group => new DuplicateGroupItem(group)).ToList();
            foreach (var group in Groups)
            {
                group.PropertyChanged += (_, _) => UpdateSummary();
            }

            Intro = Groups.Count == 0
                ? "There are no identical files in your backup."
                : "These files have exactly the same content. Select the groups to clean up, and the file to keep in each. " +
                  "The other files go to the Recycle Bin, and the next backup does not copy them again.";
        }
        catch (OperationCanceledException)
        {
            // The page was closed.
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Duplicates could not be listed.");
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(HasGroups));
            UpdateSummary();
        }
    }

    /// <summary>Selects every group, or none.</summary>
    public void SelectAll(bool isSelected)
    {
        foreach (var group in Groups)
        {
            group.IsSelected = isSelected;
        }
    }

    /// <summary>Recycles the extra files of the selected groups, then lists what is left.</summary>
    public async Task RemoveAsync()
    {
        var selected = Groups.Where(group => group.IsSelected && group.KeptPath != null).Select(group => (group.Group, Keep: group.KeptPath!)).ToList();
        int recycled = 0;
        var kept = new List<string>();
        IsBusy = IsRemoving = true;
        try
        {
            for (int i = 0; i < selected.Count && !_cancellation.IsCancellationRequested; i++)
            {
                Percent = 100.0 * i / selected.Count;
                BusyText = $"Checking group {i + 1:N0} of {selected.Count:N0} again before moving files";
                var (group, keep) = selected[i];
                var result = await Task.Run(() => finder.RemoveExtrasAsync(group, keep, _cancellation.Token));
                recycled += result.Recycled.Count;
                kept.AddRange(result.Kept.Select(file => $"{Path.GetFileName(file.Path)}: {file.Reason}"));
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Duplicates could not be removed.");
            kept.Add(ex.Message);
        }
        finally
        {
            IsBusy = IsRemoving = false;
        }

        ResultTitle = $"{Format.Files(recycled)} moved to the Recycle Bin";
        ResultText = kept.Count == 0 ? string.Empty : "Kept: " + string.Join("\n", kept.Take(5)) + (kept.Count > 5 ? $"\nand {kept.Count - 5:N0} more" : string.Empty);
        await FindAsync();
    }

    /// <summary>Stops the work when the page closes.</summary>
    public void Stop() => _cancellation.Cancel();

    private void UpdateSummary()
    {
        var selected = Groups.Where(group => group.IsSelected).ToList();
        SelectedFiles = selected.Sum(group => group.Extras);
        Summary = SelectedFiles == 0
            ? "Nothing selected"
            : $"{Format.Count(SelectedFiles, "extra file", "extra files")}, {Format.Size(selected.Sum(group => group.ExtraBytes))}";
    }
}
