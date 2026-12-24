namespace iBackup.App.ViewModels;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using iBackup.App.Helpers;
using iBackup.App.Services;
using iBackup.Core.Interfaces;
using iBackup.Core.Services;
using Microsoft.UI.Dispatching;

/// <summary>
/// State of the second copy for Settings and Library. One instance is shared, because copying continues between pages.
/// </summary>
public sealed partial class SecondCopyViewModel : ObservableObject
{
    private readonly SecondCopyService _service;
    private readonly ISettingsStore _settings;
    private readonly Notifier _notifier;
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private SecondCopyState _lastState;

    [ObservableProperty]
    private bool _isOnSameDrive;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecondCopyViewModel"/> class.
    /// </summary>
    public SecondCopyViewModel(SecondCopyService service, ISettingsStore settings, Notifier notifier)
    {
        _service = service;
        _settings = settings;
        _notifier = notifier;
        _service.StatusChanged += (_, _) => _dispatcher.TryEnqueue(OnStatusChanged);
        _settings.Changed += (_, _) => _dispatcher.TryEnqueue(OnSettingsChanged);
        OnSettingsChanged();
    }

    /// <summary>Gets a value indicating whether a second folder is chosen.</summary>
    public bool IsOn => _settings.Preferences.SecondCopyPath != null;

    /// <summary>Gets the second folder, or what it is for.</summary>
    public string FolderText => _settings.Preferences.SecondCopyPath ?? "Off. Choose a folder on another drive to keep a second copy of your backup there.";

    /// <summary>Gets the text of the button that chooses the folder.</summary>
    public string ChooseText => IsOn ? "Change folder" : "Choose folder";

    /// <summary>Gets a value indicating whether an update is running.</summary>
    public bool IsRunning => _service.Status.State == SecondCopyState.Running;

    /// <summary>Gets a value indicating whether an update can be started.</summary>
    public bool CanUpdate => IsOn && !IsRunning;

    /// <summary>Gets a value indicating whether the amount of work is not known yet.</summary>
    public bool IsComparing => _service.Status.Progress is not { FilesTotal: > 0 };

    /// <summary>Gets the progress from 0 to 100.</summary>
    public double Percent => _service.Status.Progress is { } progress ? 100.0 * progress.BytesDone / Math.Max(1, progress.BytesTotal) : 0;

    /// <summary>Gets the file being copied.</summary>
    public string CurrentFile => _service.Status.Progress?.FileName ?? string.Empty;

    /// <summary>Gets the state in words.</summary>
    public string StatusText
    {
        get
        {
            var status = _service.Status;
            return status.State switch
            {
                SecondCopyState.Running when IsComparing => "Checking what needs to be copied",
                SecondCopyState.Running => $"{status.Progress!.FilesDone:N0} of {Format.Files(status.Progress.FilesTotal)}, " +
                    $"{Format.Size(status.Progress.BytesDone)} of {Format.Size(status.Progress.BytesTotal)}",
                SecondCopyState.UpToDate => $"Last updated: {When(status)}. {status.Message}".Trim(),
                SecondCopyState.Incomplete => $"Not complete. Last tried: {When(status)}. {status.Message}",
                SecondCopyState.Stopped => "Stopped. The next backup continues with the rest.",
                SecondCopyState.Waiting => $"Waiting. {status.Message} Copying continues by itself when the folder is back.",
                SecondCopyState.DriveFull or SecondCopyState.Problem => $"Needs attention. {status.Message}",
                _ => "Nothing is copied yet. It starts after the next backup, or when you update it."
            };
        }
    }

    /// <summary>Gets one line for other pages. Settings has the details.</summary>
    public string Line => _service.Status switch
    {
        { State: SecondCopyState.Running } => "Second copy: copying now",
        { State: SecondCopyState.UpToDate, Message.Length: > 0 } status => $"Second copy: last updated {When(status)}. Settings has a note about it.",
        { State: SecondCopyState.UpToDate } status => $"Second copy: last updated {When(status)}",
        { State: SecondCopyState.Waiting } => "Second copy: waiting for its folder",
        { State: SecondCopyState.Stopped } => "Second copy: stopped before it was complete",
        { State: SecondCopyState.Incomplete or SecondCopyState.DriveFull or SecondCopyState.Problem } => "Second copy: needs attention. See Settings.",
        _ => "Second copy: nothing copied yet"
    };

    /// <summary>
    /// Uses a folder for the second copy. Returns the reason when it cannot be used.
    /// </summary>
    public async Task<string?> ChooseAsync(string folder)
    {
        var mainFolders = SecondCopyService.GetMainFolders(_settings);
        if (await Task.Run(() => SecondCopyFolder.FindProblem(folder, mainFolders)) is { } problem)
        {
            return problem;
        }

        await _settings.UpdateAsync(preferences => preferences.SecondCopyPath = folder);
        return null;
    }

    [RelayCommand]
    private Task TurnOffAsync() => _settings.UpdateAsync(preferences => preferences.SecondCopyPath = null);

    [RelayCommand]
    private void Update() => _service.Update();

    [RelayCommand]
    private void Cancel() => _service.Cancel();

    private static string When(SecondCopyStatus status) => status.EndedAt is { } ended ? Format.When(ended) : string.Empty;

    private async void OnSettingsChanged()
    {
        OnPropertyChanged(string.Empty);
        string? folder = _settings.Preferences.SecondCopyPath;
        var mainFolders = SecondCopyService.GetMainFolders(_settings);

        // A network drive can take a while to answer.
        bool isOnSameDrive = folder != null && await Task.Run(() => SecondCopyFolder.IsOnSameDrive(folder, mainFolders));
        if (folder == _settings.Preferences.SecondCopyPath)
        {
            IsOnSameDrive = isOnSameDrive;
        }
    }

    private void OnStatusChanged()
    {
        OnPropertyChanged(string.Empty);
        var status = _service.Status;
        bool isNew = status.State != _lastState;
        _lastState = status.State;

        // A drive that is away is normal, and the status line says so. These need someone to act.
        if (isNew && status.State is SecondCopyState.DriveFull or SecondCopyState.Problem or SecondCopyState.Incomplete)
        {
            _notifier.Problem("The second copy needs attention", status.Message);
        }
    }
}
