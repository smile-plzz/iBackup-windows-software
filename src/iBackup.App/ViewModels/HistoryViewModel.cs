namespace iBackup.App.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using iBackup.App.Helpers;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;

/// <summary>
/// A backup session, ready for display.
/// </summary>
/// <param name="Session">The session.</param>
public sealed record SessionItem(BackupSession Session)
{
    /// <summary>Gets when it started and how long it took.</summary>
    public string When => Session.CompletedAt is { } end && end > Session.StartedAt
        ? $"{Format.When(Session.StartedAt)}, took {MediaTypeHelper.FormatDuration(end - Session.StartedAt)}"
        : Format.When(Session.StartedAt);

    /// <summary>Gets the status text.</summary>
    public string Status => Format.Status(Session.Status);

    /// <summary>Gets a one-line summary.</summary>
    public string Summary
    {
        get
        {
            string replaced = Session.ReplacedFiles > 0 ? $", {Session.ReplacedFiles:N0} replaced" : string.Empty;
            string identical = Session.IdenticalFiles > 0 ? $" ({Session.IdenticalFiles:N0} identical)" : string.Empty;
            string text = $"{Session.NewFiles:N0} copied ({Format.Size(Session.TotalBytes)}{replaced}), {Session.SkippedFiles - Session.UnreachableFiles:N0} already saved{identical}";
            text += Session.UnreachableFiles > 0 ? $", {Session.UnreachableFiles:N0} saved before but not reachable" : string.Empty;
            return Session.FailedFiles > 0 ? $"{text}, {Session.FailedFiles:N0} failed" : text;
        }
    }

    /// <summary>Gets text for screen readers.</summary>
    public string AccessibleName => $"{Session.DeviceName}, {When}, {Status}, {Summary}";
}

/// <summary>
/// History page state.
/// </summary>
public sealed partial class HistoryViewModel(IManifestRepository repository) : ObservableObject
{
    [ObservableProperty]
    private bool _isEmpty;

    /// <summary>Gets sessions, newest first.</summary>
    public ObservableCollection<SessionItem> Sessions { get; } = [];

    /// <summary>Loads recent sessions.</summary>
    public async Task LoadAsync()
    {
        var sessions = await repository.GetBackupHistoryAsync();
        Sessions.Clear();
        foreach (var session in sessions)
        {
            Sessions.Add(new SessionItem(session));
        }

        IsEmpty = Sessions.Count == 0;
    }

    /// <summary>Creates a CSV of every session.</summary>
    public async Task<string> CreateCsvAsync() => CsvReport.FromSessions(await repository.GetBackupHistoryAsync(limit: int.MaxValue));
}

/// <summary>
/// State of the page for one session.
/// </summary>
public sealed partial class SessionViewModel(IManifestRepository repository, MainViewModel main) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    private SessionItem? _item;

    [ObservableProperty]
    private IReadOnlyList<SessionFailure> _failures = [];

    [ObservableProperty]
    private IReadOnlyList<BackupFileRecord> _files = [];

    /// <summary>Gets a value indicating whether the session stopped early.</summary>
    public bool HasProblem => !string.IsNullOrEmpty(Item?.Session.ErrorMessage);

    /// <summary>Gets a value indicating whether files failed.</summary>
    public bool HasFailures => Failures.Count > 0;

    /// <summary>Gets a value indicating whether the copied files are known.</summary>
    public bool HasFiles => Files.Count > 0;

    /// <summary>Gets the heading above copied files.</summary>
    public string FilesTitle => Files.Count < (Item?.Session.NewFiles ?? 0) ? $"Copied files (first {Files.Count:N0})" : "Copied files";

    /// <summary>Gets a value indicating whether the failed files can be copied now.</summary>
    public bool CanRetry => HasFailures && main.IsIdleAndConnected && main.Device?.Udid == Item?.Session.DeviceUdid;

    /// <summary>Gets why retrying is not possible.</summary>
    public string RetryHint => CanRetry || !HasFailures
        ? string.Empty
        : Item!.Session.DeviceUdid.StartsWith("wifi:", StringComparison.Ordinal)
            ? "Send these files again from the iPhone."
            : main.IsBusy ? "Wait for the current backup to finish, then try these files again."
            : $"Connect {Item.Session.DeviceName} to try these files again.";

    /// <summary>Loads one session, and follows whether the device is ready for another try.</summary>
    public async Task LoadAsync(int sessionId)
    {
        main.PropertyChanged += OnMainChanged;
        var sessions = await repository.GetBackupHistoryAsync(limit: int.MaxValue);
        Failures = await repository.GetFailuresAsync(sessionId);
        Files = await repository.GetSessionFilesAsync(sessionId);
        Item = sessions.Find(session => session.Id == sessionId) is { } session ? new SessionItem(session) : null;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Stops following the device when the page closes.</summary>
    public void Close() => main.PropertyChanged -= OnMainChanged;

    /// <summary>Copies the failed files again.</summary>
    public Task RetryAsync() => main.StartSelectionAsync(Failures.Select(failure => failure.File).ToList());

    /// <summary>Creates a CSV of the files.</summary>
    public async Task<string> CreateCsvAsync() =>
        CsvReport.FromSessionFiles(await repository.GetSessionFilesAsync(Item!.Session.Id, int.MaxValue), Failures);

    private void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.Device) or nameof(MainViewModel.IsBusy))
        {
            OnPropertyChanged(nameof(CanRetry));
            OnPropertyChanged(nameof(RetryHint));
        }
    }
}
