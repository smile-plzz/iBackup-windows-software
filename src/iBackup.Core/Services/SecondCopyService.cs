namespace iBackup.Core.Services;

using System.Text.Json;
using iBackup.Core.Exceptions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.Extensions.Logging;

/// <summary>What the second copy is doing.</summary>
public enum SecondCopyState
{
    /// <summary>No second folder is chosen.</summary>
    Off,

    /// <summary>The folder was chosen, but nothing was copied to it yet.</summary>
    NotStarted,

    /// <summary>Files are being compared or copied.</summary>
    Running,

    /// <summary>Everything is copied.</summary>
    UpToDate,

    /// <summary>Some files could not be copied.</summary>
    Incomplete,

    /// <summary>The user stopped it. The next backup continues.</summary>
    Stopped,

    /// <summary>The drive or folder is not there. Copying continues by itself when it is back.</summary>
    Waiting,

    /// <summary>The drive is full.</summary>
    DriveFull,

    /// <summary>Something else needs attention, such as a folder that overlaps with the backup folder.</summary>
    Problem
}

/// <summary>
/// The state of the second copy at one moment.
/// </summary>
public sealed record SecondCopyStatus
{
    /// <summary>Gets the state.</summary>
    public SecondCopyState State { get; init; }

    /// <summary>Gets the second folder.</summary>
    public string? Folder { get; init; }

    /// <summary>Gets the progress while there are files to copy.</summary>
    public SecondCopyProgress? Progress { get; init; }

    /// <summary>Gets what went wrong, or what the last update left out.</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>Gets when the last update ended.</summary>
    public DateTime? EndedAt { get; init; }
}

/// <summary>
/// Keeps the second copy up to date in the background: after each backup, on request, and when its drive is back.
/// </summary>
public sealed class SecondCopyService(
    SecondCopier copier, ISettingsStore settings, IManifestRepository repository, ILogger<SecondCopyService> logger) : IDisposable
{
    private const string StateKey = "second-copy";
    private static readonly TimeSpan DriveCheckInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(150);

    private readonly object _sync = new();
    private SecondCopyStatus _status = new();
    private CancellationTokenSource? _cancellation;
    private Task _run = Task.CompletedTask;
    private Timer? _driveTimer;
    private bool _runAgain;
    private bool _isRunning;
    private bool _isClosing;

    /// <summary>Raised when <see cref="Status"/> changes, on any thread.</summary>
    public event EventHandler? StatusChanged;

    /// <summary>Gets the current state.</summary>
    public SecondCopyStatus Status
    {
        get
        {
            lock (_sync)
            {
                return _status;
            }
        }
    }

    /// <summary>
    /// Loads the last state, follows backups and settings, and continues an update that did not finish.
    /// </summary>
    public async Task StartAsync(IBackupEngine engine, ILocalWirelessServer wireless)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(wireless);
        var last = await LoadAsync();
        SetStatus(last);

        // A backup that stopped early can still have copied files.
        engine.BackupCompleted += (_, _) => Update();
        engine.BackupFailed += (_, _) => Update();
        wireless.TransferCompleted += (_, _) => Update();
        settings.Changed += (_, _) => OnSettingsChanged();
        _driveTimer = new Timer(_ => ContinueWhenDriveIsBack(), null, DriveCheckInterval, DriveCheckInterval);

        // The state is still Running when iBackup was closed during an update.
        if (last.State is SecondCopyState.Running or SecondCopyState.Waiting)
        {
            Update();
        }
    }

    /// <summary>
    /// Updates the second copy in the background. If an update is running, it looks again when it is done.
    /// </summary>
    public void Update()
    {
        lock (_sync)
        {
            if (_isClosing || settings.Preferences.SecondCopyPath is not { } folder)
            {
                return;
            }

            _runAgain = true;
            if (_isRunning)
            {
                return;
            }

            _isRunning = true;
            _cancellation = new CancellationTokenSource();
            var token = _cancellation.Token;
            _run = Task.Run(() => RunAsync(folder, token), CancellationToken.None);
        }
    }

    /// <summary>
    /// Stops the current update. Files copied so far are kept, and the next update continues.
    /// </summary>
    public void Cancel()
    {
        lock (_sync)
        {
            _runAgain = false;
            _cancellation?.Cancel();
        }
    }

    /// <summary>
    /// Waits until no update is running.
    /// </summary>
    public Task WaitAsync()
    {
        lock (_sync)
        {
            return _run;
        }
    }

    /// <summary>
    /// Stops for good, because the app closes. The update continues at the next start.
    /// </summary>
    public async Task StopAsync()
    {
        lock (_sync)
        {
            _isClosing = true;
        }

        _driveTimer?.Dispose();
        Cancel();
        await Task.WhenAny(WaitAsync(), Task.Delay(TimeSpan.FromSeconds(5)));
    }

    /// <summary>
    /// Continues when the drive was missing and is back. Runs on a timer.
    /// </summary>
    internal void ContinueWhenDriveIsBack()
    {
        var status = Status;
        if (status.State == SecondCopyState.Waiting && Directory.Exists(status.Folder))
        {
            Update();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _driveTimer?.Dispose();
        _cancellation?.Dispose();
    }

    private async Task RunAsync(string folder, CancellationToken token)
    {
        while (true)
        {
            lock (_sync)
            {
                _runAgain = false;
            }

            var end = await RunOnceAsync(folder, token);
            bool startOver = false;
            lock (_sync)
            {
                string? wanted = settings.Preferences.SecondCopyPath;
                bool sameFolder = folder.Equals(wanted, StringComparison.OrdinalIgnoreCase);
                if (_runAgain && sameFolder && !token.IsCancellationRequested && end.State is SecondCopyState.UpToDate or SecondCopyState.Incomplete)
                {
                    continue;
                }

                _isRunning = false;
                _cancellation?.Dispose();
                _cancellation = null;
                if (!sameFolder)
                {
                    // The folder was changed or turned off during the update.
                    end = Fresh(wanted);
                    startOver = _runAgain;
                }
            }

            if (!_isClosing || end.State != SecondCopyState.Stopped)
            {
                await SaveAsync(end);
                SetStatus(end);
            }

            if (startOver)
            {
                Update();
            }

            return;
        }
    }

    private async Task<SecondCopyStatus> RunOnceAsync(string folder, CancellationToken token)
    {
        var running = new SecondCopyStatus { State = SecondCopyState.Running, Folder = folder };
        SetStatus(running);
        SecondCopyStatus End(SecondCopyState state, string message) =>
            new() { State = state, Folder = folder, Message = message, EndedAt = DateTime.Now };
        try
        {
            await SaveAsync(running);
            using var awake = settings.Preferences.KeepAwake ? new KeepAwakeRequest("iBackup is updating the second copy.") : null;
            var result = await copier.RunAsync(folder, GetMainFolders(settings), new Throttle(progress => SetStatus(running with { Progress = progress })), token);
            return End(result.Failed > 0 ? SecondCopyState.Incomplete : SecondCopyState.UpToDate, Describe(result));
        }
        catch (OperationCanceledException)
        {
            return End(SecondCopyState.Stopped, string.Empty);
        }
        catch (DirectoryNotFoundException ex)
        {
            logger.LogInformation("The second copy waits: {Reason}", ex.Message);
            return End(SecondCopyState.Waiting, ex.Message);
        }
        catch (InsufficientSpaceException ex)
        {
            logger.LogWarning("The second copy stopped: {Reason}", ex.Message);
            return End(SecondCopyState.DriveFull, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The second copy could not be updated.");
            return End(SecondCopyState.Problem, ex.Message);
        }
    }

    /// <summary>
    /// Lists every backup folder in use: the general one, and those of single devices.
    /// </summary>
    public static IReadOnlyList<string> GetMainFolders(ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Devices.Select(device => device.DestinationPath).OfType<string>()
            .Append(settings.Preferences.DestinationPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string Describe(SecondCopyResult result)
    {
        var notes = new List<string>();
        void Add(int count, string one, string many)
        {
            if (count > 0)
            {
                notes.Add($"{count:N0} {(count == 1 ? "file" : "files")} {(count == 1 ? one : many)}");
            }
        }

        Add(result.Failed, "could not be copied. " + result.FirstError, "could not be copied. First problem: " + result.FirstError);
        Add(result.MissingInMain, "is missing from the backup folder, or empty. A second copy made before is kept.", "are missing from the backup folder, or empty. Second copies made before are kept.");
        Add(result.ChangedInMain, "was changed on this PC, and its second copy is the version from before.", "were changed on this PC, and their second copies are the versions from before.");
        Add(result.ChangedCopied, "was changed on this PC before it had a second copy. The changed version was copied.", "were changed on this PC before they had a second copy. The changed versions were copied.");
        Add(result.Outside, "is outside the backup folder and has no second copy.", "are outside the backup folder and have no second copy.");
        return string.Join(' ', notes);
    }

    private void OnSettingsChanged()
    {
        string? folder = settings.Preferences.SecondCopyPath;
        lock (_sync)
        {
            if (string.Equals(folder, _status.Folder, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (_isRunning)
            {
                _cancellation?.Cancel();
                return;
            }
        }

        SetStatus(Fresh(folder));
    }

    private static SecondCopyStatus Fresh(string? folder) =>
        new() { State = folder == null ? SecondCopyState.Off : SecondCopyState.NotStarted, Folder = folder };

    private void SetStatus(SecondCopyStatus status)
    {
        lock (_sync)
        {
            _status = status;
        }

        try
        {
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "A status listener failed.");
        }
    }

    private async Task<SecondCopyStatus> LoadAsync()
    {
        string? folder = settings.Preferences.SecondCopyPath;
        if (folder != null && (await repository.GetStateAsync(StateKey)).TryGetValue(StateKey, out string? json))
        {
            try
            {
                // Another folder may have been imported since then.
                if (JsonSerializer.Deserialize<SecondCopyStatus>(json) is { } saved && folder.Equals(saved.Folder, StringComparison.OrdinalIgnoreCase))
                {
                    return saved;
                }
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "The last state of the second copy could not be read.");
            }
        }

        return Fresh(folder);
    }

    private async Task SaveAsync(SecondCopyStatus status)
    {
        try
        {
            await repository.SetStateAsync(StateKey, JsonSerializer.Serialize(status));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The state of the second copy could not be saved.");
        }
    }

    /// <summary>
    /// Passes on progress a few times per second, and always the first and last value.
    /// </summary>
    private sealed class Throttle(Action<SecondCopyProgress> report) : IProgress<SecondCopyProgress>
    {
        private DateTime _last;

        public void Report(SecondCopyProgress value)
        {
            var now = DateTime.UtcNow;
            if (now - _last >= ProgressInterval || value.FilesDone == value.FilesTotal)
            {
                _last = now;
                report(value);
            }
        }
    }
}
