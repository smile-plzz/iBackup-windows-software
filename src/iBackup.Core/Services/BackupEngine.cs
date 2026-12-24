namespace iBackup.Core.Services;

using System.Security.Cryptography;
using iBackup.Core.Exceptions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.Extensions.Logging;

/// <summary>
/// Scans a device, skips what is already saved, copies the rest, and records the result.
/// </summary>
public sealed class BackupEngine : IBackupEngine
{
    /// <summary>Space left free on the drive, so a backup never fills it completely.</summary>
    private const long ReservedBytes = 200L * 1024 * 1024;

    /// <summary>How many identical failures in a row end the second try for the files that failed that way.</summary>
    private const int MaxSameFailures = 10;

    private const string ShortCopy = "The file arrived incomplete.";

    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    private readonly IMediaScanner _mediaScanner;
    private readonly IFileTransferService _fileTransferService;
    private readonly IManifestRepository _manifestRepository;
    private readonly BackupStore _store;
    private readonly ILogger<BackupEngine> _logger;
    private readonly Func<string, long?> _getFreeSpace;
    private readonly ManualResetEventSlim _pauseEvent = new(initialState: true);
    private readonly object _syncRoot = new();

    private CancellationTokenSource? _engineCts;
    private Exception? _abortReason;
    private bool _isRunning;
    private bool _isPaused;
    private DateTime _lastProgress;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupEngine"/> class.
    /// </summary>
    public BackupEngine(
        IMediaScanner mediaScanner,
        IFileTransferService fileTransferService,
        IManifestRepository manifestRepository,
        BackupStore store,
        ILogger<BackupEngine> logger)
        : this(mediaScanner, fileTransferService, manifestRepository, store, logger, GetFreeSpace)
    {
    }

    internal BackupEngine(
        IMediaScanner mediaScanner,
        IFileTransferService fileTransferService,
        IManifestRepository manifestRepository,
        BackupStore store,
        ILogger<BackupEngine> logger,
        Func<string, long?> getFreeSpace)
    {
        _mediaScanner = mediaScanner ?? throw new ArgumentNullException(nameof(mediaScanner));
        _fileTransferService = fileTransferService ?? throw new ArgumentNullException(nameof(fileTransferService));
        _manifestRepository = manifestRepository ?? throw new ArgumentNullException(nameof(manifestRepository));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _getFreeSpace = getFreeSpace;
    }

    /// <inheritdoc/>
    public event EventHandler<BackupProgress>? ProgressChanged;

    /// <inheritdoc/>
    public event EventHandler<BackupSession>? BackupCompleted;

    /// <inheritdoc/>
    public event EventHandler<Exception>? BackupFailed;

    /// <inheritdoc/>
    public bool IsRunning
    {
        get
        {
            lock (_syncRoot)
            {
                return _isRunning;
            }
        }
    }

    /// <inheritdoc/>
    public bool IsPaused
    {
        get
        {
            lock (_syncRoot)
            {
                return _isPaused;
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<PreviewItem>> PreviewAsync(DeviceInfo device, IProgress<int>? found = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        var token = Begin(ct);
        try
        {
            var items = new List<PreviewItem>();
            var seen = new HashSet<object>();
            var savedCheck = new SavedCheck(_manifestRepository);
            await foreach (var file in _mediaScanner.ScanMediaFilesAsync(device, token))
            {
                if (!seen.Add(file.Identity))
                {
                    continue;
                }

                bool saved = await savedCheck.CheckAsync(device.Udid, file) != SavedState.NotSaved;
                items.Add(new PreviewItem(file, saved));
                if (items.Count % 25 == 0)
                {
                    found?.Report(items.Count);
                }
            }

            found?.Report(items.Count);
            return items;
        }
        catch (OperationCanceledException) when (_abortReason != null)
        {
            throw _abortReason;
        }
        finally
        {
            End();
        }
    }

    /// <inheritdoc/>
    public async Task<BackupSession> StartBackupAsync(
        DeviceInfo device,
        BackupSettings settings,
        IReadOnlyList<ScannedFile>? selection = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.DestinationPath);

        var token = Begin(ct);
        BackupSession? session = null;
        try
        {
            _logger.LogInformation("Starting backup for {DeviceName}.", device.Name);
            await _manifestRepository.CleanupPartialRecordsAsync(device.Udid);
            session = await _manifestRepository.CreateSessionAsync(device.Udid, device.Name);
            BackupFolder.Prepare(settings.DestinationPath);

            // One connection serves the scan and all transfers. Opening it for every file is slow and unsettles the phone.
            using var connection = _fileTransferService.KeepConnected(device.Udid);
            var candidates = selection ?? await ScanAsync(device, settings.Rules, token);
            await CopyAsync(device, settings, candidates, session, token);

            session.Status = session.FailedFiles == 0
                ? BackupStatus.Complete
                : session.NewFiles + session.SkippedFiles > 0 ? BackupStatus.Partial : BackupStatus.Failed;
            session.CompletedAt = DateTime.UtcNow;
            await _manifestRepository.CompleteSessionAsync(session);
            _logger.LogInformation(
                "Backup session {SessionId} ended as {Status}: {New} new ({Replaced} replaced), {Skipped} skipped ({Identical} identical, {Unreachable} out of reach), {Failed} failed.",
                session.Id, session.Status, session.NewFiles, session.ReplacedFiles, session.SkippedFiles, session.IdenticalFiles, session.UnreachableFiles, session.FailedFiles);
        }
        catch (Exception ex)
        {
            var reason = ex is OperationCanceledException && _abortReason != null ? _abortReason : ex;
            await RecordEarlyStopAsync(session, reason);
            End();
            BackupFailed?.Invoke(this, reason);
            if (ReferenceEquals(reason, ex))
            {
                throw;
            }

            throw reason;
        }

        // Listeners may start another backup, so the engine must be free before they are told.
        End();
        BackupCompleted?.Invoke(this, session);
        return session;
    }

    /// <inheritdoc/>
    public void Pause()
    {
        lock (_syncRoot)
        {
            if (_isRunning && !_isPaused)
            {
                _pauseEvent.Reset();
                _isPaused = true;
            }
        }
    }

    /// <inheritdoc/>
    public void Resume()
    {
        lock (_syncRoot)
        {
            _isPaused = false;
            _pauseEvent.Set();
        }
    }

    /// <inheritdoc/>
    public void Cancel()
    {
        lock (_syncRoot)
        {
            _engineCts?.Cancel();
        }
    }

    /// <inheritdoc/>
    public void Abort(Exception reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        lock (_syncRoot)
        {
            if (_isRunning)
            {
                _abortReason ??= reason;
                _engineCts?.Cancel();
            }
        }
    }

    /// <summary>
    /// Gets the free space on the drive that holds a folder, or null when Windows cannot report it.
    /// </summary>
    public static long? GetFreeSpace(string folder)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(folder));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Network shares and some virtual drives do not report free space.
            return null;
        }
    }

    /// <summary>
    /// Computes the SHA-256 of a file as lowercase hexadecimal.
    /// </summary>
    public static async Task<string> ComputeFileHashAsync(string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

    private CancellationToken Begin(CancellationToken ct)
    {
        lock (_syncRoot)
        {
            if (_isRunning)
            {
                throw new InvalidOperationException("A backup operation is already running.");
            }

            _isRunning = true;
            _isPaused = false;
            _abortReason = null;
            _lastProgress = default;
            _pauseEvent.Set();
            _engineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            return _engineCts.Token;
        }
    }

    private void End()
    {
        lock (_syncRoot)
        {
            _isRunning = false;
            _isPaused = false;
            _pauseEvent.Set();
            _engineCts?.Dispose();
            _engineCts = null;
        }
    }

    private async Task<List<ScannedFile>> ScanAsync(DeviceInfo device, BackupRules rules, CancellationToken token)
    {
        int seen = 0;
        var included = new List<ScannedFile>();
        await foreach (var file in _mediaScanner.ScanMediaFilesAsync(device, token))
        {
            WaitWhilePaused(token);
            seen++;
            if (MediaSelection.Includes(rules, file))
            {
                included.Add(file);
                Report(new BackupProgress(file.FileName, included.Count, 0, 0, 0, 0, null, BackupStatus.InProgress) { IsScanning = true }, force: included.Count == 1);
            }
        }

        if (seen == 0)
        {
            throw new InvalidOperationException("iBackup found no supported photos or videos. Unlock the iPhone, open the Photos app once, and try again.");
        }

        return included;
    }

    private async Task CopyAsync(DeviceInfo device, BackupSettings settings, IReadOnlyList<ScannedFile> candidates, BackupSession session, CancellationToken token)
    {
        // An edit file follows its photo directly, because it takes the name that the photo got.
        var items = candidates
            .SelectMany(file => file.EditFiles.Select(edit => new CopyItem(edit, file)).Prepend(new CopyItem(file, null)))
            .ToList();
        session.TotalFiles = items.Count;
        var pending = new List<CopyItem>();
        var savedCheck = new SavedCheck(_manifestRepository);
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            var state = await savedCheck.CheckAsync(device.Udid, item.File);
            if (state == SavedState.NotSaved)
            {
                pending.Add(item);
                continue;
            }

            session.SkippedFiles++;
            if (state == SavedState.Unreachable)
            {
                session.UnreachableFiles++;
            }
        }

        long totalBytes = pending.DistinctBy(item => item.File.Identity).Sum(item => item.File.FileSize);
        EnsureSpace(settings.DestinationPath, totalBytes);

        var run = new CopyRun(device, settings, session, totalBytes);
        ReportCopy(run, string.Empty, force: true);
        try
        {
            foreach (var item in pending)
            {
                WaitWhilePaused(token);
                token.ThrowIfCancellationRequested();

                // The device can list one photo in two folders. The second listing matters only when the first failed.
                if (run.Saved.Contains(item.File.Identity))
                {
                    session.SkippedFiles++;
                    session.IdenticalFiles++;
                }
                else
                {
                    await TryCopyAsync(run, item, token);
                }
            }

            if (run.Failed.Count > 0)
            {
                await RetryAsync(run, token);
            }
        }
        finally
        {
            // Failures are final only now. A run that stops early still has to say what is missing.
            foreach (var item in run.Failed)
            {
                await _manifestRepository.RecordFailureAsync(new SessionFailure(session.Id, item.File, item.Failure!.Reason));
            }
        }

        run.IsFinished = true;
        run.FinishedBytes = totalBytes;
        ReportCopy(run, string.Empty, force: true);
    }

    /// <summary>
    /// Tries every failed file once more on a new connection. Files that fail for the same reason are given up together
    /// after a while, so hundreds of hopeless files do not double the length of a backup.
    /// </summary>
    private async Task RetryAsync(CopyRun run, CancellationToken token)
    {
        WaitWhilePaused(token);
        _logger.LogInformation("Reconnecting to try {Count} failed files again.", run.Failed.Count);
        run.IsRetrying = true;
        ReportCopy(run, string.Empty, force: true);
        if (!await _fileTransferService.ReconnectAsync(run.Device.Udid, token))
        {
            throw new DeviceMediaAccessException(DeviceErrors.Disconnected);
        }

        // An empty file keeps the phone busy for seconds, and the next file can fail because of it. Files that failed in
        // another way go first, so they get a fair chance.
        int before = run.Failed.Count;
        var groups = run.Failed.GroupBy(item => item.Failure!.Kind).OrderBy(group => group.Key == DeviceErrors.EmptyFile).ToList();
        foreach (var group in groups)
        {
            var remaining = new Queue<CopyItem>(group);
            string? lastKind = null;
            int sameInARow = 0;
            while (remaining.Count > 0 && sameInARow < MaxSameFailures)
            {
                WaitWhilePaused(token);
                token.ThrowIfCancellationRequested();
                var item = remaining.Dequeue();
                if (run.Saved.Contains(item.File.Identity))
                {
                    continue;
                }

                if (await TryCopyAsync(run, item, token))
                {
                    sameInARow = 0;
                    lastKind = null;
                }
                else
                {
                    sameInARow = item.Failure!.Kind == lastKind ? sameInARow + 1 : 1;
                    lastKind = item.Failure.Kind;
                }
            }

            if (remaining.Count > 0)
            {
                _logger.LogWarning(
                    "Stopped trying again after {Limit} identical failures in a row. {Count} files were not tried a second time. Reason: {Reason}",
                    MaxSameFailures, remaining.Count, group.Key);
            }
        }

        _logger.LogInformation("Trying again copied {Count} of {Total} files.", before - run.Failed.Count, before);
    }

    /// <summary>
    /// Copies one file and counts the result. A failed file stays in the list of failures.
    /// </summary>
    private async Task<bool> TryCopyAsync(CopyRun run, CopyItem item, CancellationToken token)
    {
        ReportCopy(run, item.File.FileName, force: true);
        long previous = 0;
        var progress = new InlineProgress(written =>
        {
            run.Speed.Add(written - previous);
            previous = written;
            ReportCopy(run, item.File.FileName, force: false, written);
        });

        var failure = await CopyFileAsync(run, item, progress, token);
        if (failure == null)
        {
            run.FinishedBytes += item.File.FileSize;
            run.Saved.Add(item.File.Identity);

            // The same photo in another folder may have failed before. It is saved now too.
            foreach (var solved in run.Failed.Where(failed => failed.File.Identity.Equals(item.File.Identity)).ToList())
            {
                run.Failed.Remove(solved);
                run.Session.FailedFiles--;
                if (solved != item)
                {
                    run.Session.SkippedFiles++;
                    run.Session.IdenticalFiles++;
                }
            }

            return true;
        }

        if (item.Failure == null)
        {
            run.Failed.Add(item);
            run.Session.FailedFiles++;
        }

        item.Failure = failure;
        _logger.LogWarning("Could not copy {File}: {Error}", item.File.FileName, failure.Reason);
        EnsureDestinationStillWorks(run.Settings.DestinationPath, item.File.FileSize);
        return false;
    }

    /// <summary>
    /// Copies one file under a temporary name and stores it. Returns the reason when it could not be copied.
    /// </summary>
    private async Task<CopyFailure?> CopyFileAsync(CopyRun run, CopyItem item, IProgress<long> progress, CancellationToken token)
    {
        var (device, settings, session) = (run.Device, run.Settings, run.Session);
        var file = item.File;
        string? received = null;
        try
        {
            var rules = settings.Rules;
            string destination = await GetDestinationAsync(device, settings, item);
            received = BackupStore.GetReceivePath(destination);

            var result = await _fileTransferService.TransferFileAsync(device.Udid, file.SourcePath, received, progress, token);
            if (result.DeviceLost)
            {
                throw new DeviceMediaAccessException(DeviceErrors.Disconnected);
            }

            if (!result.Success)
            {
                return new CopyFailure(result.ErrorMessage ?? DeviceErrors.NotSent);
            }

            var check = result.BytesTransferred == file.FileSize || result.BytesTransferred == 0
                ? FileCheck.Unknown
                : MediaFileCheck.Check(received, file.FileName);
            if (FindProblem(item, result.BytesTransferred, check) is { } problem)
            {
                return problem;
            }

            if (rules.KeepOriginalDates && file.HasKnownDate)
            {
                ApplyDates(received, file);
            }

            var record = new BackupFileRecord
            {
                DeviceUdid = device.Udid,
                SourcePath = file.SourcePath,
                FileName = file.FileName,
                FileSize = result.BytesTransferred,
                SourceSize = file.FileSize,
                CreationDate = file.CreationDate,
                ModificationDate = file.ModificationDate,
                MediaType = file.MediaType,
                BackupDate = DateTime.UtcNow,
                Status = BackupStatus.Complete,
                SessionId = session.Id,
                IsChecked = check == FileCheck.Complete
            };
            var outcome = await _store.SaveAsync(received, destination, record, rules.VerifyIntegrity, token);
            session.Count(outcome, record.FileSize);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return new CopyFailure(ex.Message);
        }
        finally
        {
            // Only a file that was not stored still has its temporary name.
            if (File.Exists(received))
            {
                DeleteReceivedFile(received);
            }
        }
    }

    /// <summary>
    /// Compares what arrived with the listed size, and returns why the file cannot be kept. Another size is normal when iOS
    /// converts a file, but then its own structure must be intact.
    /// </summary>
    private CopyFailure? FindProblem(CopyItem item, long bytes, FileCheck check)
    {
        long listed = item.File.FileSize;
        if (bytes == 0)
        {
            return new CopyFailure(DeviceErrors.EmptyFile);
        }

        if (bytes == listed)
        {
            return null;
        }

        // A smaller file must also arrive twice with the same length.
        if (bytes < listed && (check != FileCheck.Complete || item.Failure?.Received != bytes))
        {
            return new CopyFailure(DeviceErrors.DescribeShortCopy(bytes, listed)) { Kind = ShortCopy, Received = bytes };
        }

        // Without a listed size, a file that cannot be judged must arrive twice with the same length too.
        if (check == FileCheck.Incomplete || (listed <= 0 && check == FileCheck.Unknown && item.Failure?.Received != bytes))
        {
            return new CopyFailure(DeviceErrors.Damaged) { Received = bytes };
        }

        _logger.LogInformation(
            "Kept {File}: {Bytes} bytes arrived instead of the listed {Listed}. Structure: {Check}.", item.File.FileName, bytes, listed, check);
        return null;
    }

    /// <summary>
    /// Gets the wanted path of a file. An edit file goes beside its photo and shares its name, even if that is a "-1" name.
    /// </summary>
    private async Task<string> GetDestinationAsync(DeviceInfo device, BackupSettings settings, CopyItem item)
    {
        var file = item.File;
        if (file.MediaType == MediaType.EditFile)
        {
            // Another photo can have had the same path before, so the capture date must match. When only an edit file
            // is tried again from the history, its photo is not known and its own date has to do.
            string stem = file.SourcePath[..^file.FileName.Length] + EditFiles.GetPhotoStem(file.FileName);
            var taken = (item.Photo ?? file).CreationDate;
            var records = (await _manifestRepository.FindByStemAsync(device.Udid, stem)).Where(record => record.CreationDate == taken).ToList();
            if (item.Photo != null)
            {
                // This also finds a photo that was saved under another device id.
                records.AddRange(await _manifestRepository.FindCopiesAsync(device.Udid, item.Photo));
            }

            // The clip of a Live Photo has the same name, but the edits belong to the still.
            var photo = records.Where(record => Directory.Exists(Path.GetDirectoryName(record.DestPath)))
                .OrderBy(record => MediaTypeHelper.IsVideoFile(record.FileName)).FirstOrDefault();
            if (photo != null)
            {
                return GetPathBeside(photo.DestPath, photo.FileName, file.FileName);
            }

            if (item.Photo != null)
            {
                // The photo failed, or its drive is not connected. Use the name it would get now, not that of another photo.
                string free = BackupStore.NumberedNames(BuildPath(item.Photo)).First(path => !File.Exists(path));
                return GetPathBeside(free, item.Photo.FileName, file.FileName);
            }
        }

        return BuildPath(file);

        string BuildPath(ScannedFile wanted) => PathPattern.Build(
            settings.DestinationPath, settings.Rules.EffectiveFolderPattern, settings.Rules.FileNamePattern, device.Name, wanted);
    }

    /// <summary>
    /// Gives an edit file the name that its photo has on the PC, which can contain a date or a number.
    /// </summary>
    private static string GetPathBeside(string photoPath, string photoName, string editName)
    {
        string name = Path.GetFileNameWithoutExtension(photoPath).Replace(
            Path.GetFileNameWithoutExtension(photoName), Path.GetFileNameWithoutExtension(editName), StringComparison.OrdinalIgnoreCase);
        return Path.Combine(Path.GetDirectoryName(photoPath)!, name + Path.GetExtension(editName));
    }

    private void ReportCopy(CopyRun run, string name, bool force, long written = 0)
    {
        // Files that wait for a second try are not finished yet, so neither the count nor the bar runs ahead.
        var session = run.Session;
        int waiting = run.IsFinished ? 0 : run.Failed.Count;
        long bytes = Math.Min(run.FinishedBytes + written, run.TotalBytes);
        double speed = run.Speed.BytesPerSecond;
        Report(
            new BackupProgress(
                name,
                session.SkippedFiles + session.NewFiles + session.FailedFiles - waiting,
                session.TotalFiles,
                bytes,
                run.TotalBytes,
                speed,
                speed > 1 ? (run.TotalBytes - bytes) / speed : null,
                BackupStatus.InProgress)
            {
                IsRetrying = run.IsRetrying && !run.IsFinished
            },
            force);
    }

    private void EnsureSpace(string destination, long requiredBytes)
    {
        if (requiredBytes > 0 && _getFreeSpace(destination) is { } free && free - ReservedBytes < requiredBytes)
        {
            throw new InsufficientSpaceException(
                $"This backup needs {MediaTypeHelper.FormatFileSize(requiredBytes)}, but the drive has {MediaTypeHelper.FormatFileSize(free)} free. " +
                "Free up space, choose another folder, or copy a smaller selection.");
        }
    }

    private void EnsureDestinationStillWorks(string destination, long nextBytes)
    {
        if (!Directory.Exists(destination))
        {
            throw new DirectoryNotFoundException("The backup folder is no longer available. Reconnect the drive and start again.");
        }

        if (_getFreeSpace(destination) is { } free && free <= nextBytes)
        {
            throw new InsufficientSpaceException("The backup drive is full. Free up space or choose another folder, then start again.");
        }
    }

    private async Task RecordEarlyStopAsync(BackupSession? session, Exception reason)
    {
        bool cancelled = reason is OperationCanceledException;
        if (cancelled)
        {
            _logger.LogInformation("Backup cancelled by the user.");
        }
        else
        {
            _logger.LogError(reason, "Backup stopped early.");
        }

        if (session == null)
        {
            return;
        }

        session.Status = cancelled ? BackupStatus.Cancelled : session.NewFiles > 0 ? BackupStatus.Partial : BackupStatus.Failed;
        session.ErrorMessage = cancelled ? null : reason.Message;
        session.CompletedAt = DateTime.UtcNow;
        try
        {
            await _manifestRepository.CompleteSessionAsync(session);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save the outcome of session {SessionId}.", session.Id);
        }
    }

    private void WaitWhilePaused(CancellationToken token) => _pauseEvent.Wait(token);

    private void ApplyDates(string path, ScannedFile file)
    {
        try
        {
            File.SetCreationTime(path, file.CreationDate);
            File.SetLastWriteTime(path, file.ModificationDate is { Year: > 1980 } modified ? modified : file.CreationDate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogDebug(ex, "Could not set the dates of {File}.", file.FileName);
        }
    }

    private void DeleteReceivedFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not remove an incomplete copy at {Path}.", path);
        }
    }

    private void Report(BackupProgress progress, bool force)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _lastProgress < ProgressInterval)
        {
            return;
        }

        _lastProgress = now;
        try
        {
            ProgressChanged?.Invoke(this, progress);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A progress listener failed.");
        }
    }

    /// <summary>
    /// One file to copy.
    /// </summary>
    /// <param name="file">The file on the device.</param>
    /// <param name="photo">The photo that an edit file belongs to, if known.</param>
    private sealed class CopyItem(ScannedFile file, ScannedFile? photo)
    {
        public ScannedFile File => file;

        public ScannedFile? Photo => photo;

        /// <summary>Gets or sets why the last try failed, or null when the file was not tried yet.</summary>
        public CopyFailure? Failure { get; set; }
    }

    /// <summary>
    /// Why a file was not copied.
    /// </summary>
    /// <param name="Reason">The text for the history.</param>
    private sealed record CopyFailure(string Reason)
    {
        /// <summary>Gets what makes two failures the same. The reason itself can contain file sizes.</summary>
        public string Kind { get; init; } = Reason;

        /// <summary>Gets how much of an incomplete file arrived.</summary>
        public long? Received { get; init; }
    }

    /// <summary>
    /// The state of one copy run.
    /// </summary>
    private sealed class CopyRun(DeviceInfo device, BackupSettings settings, BackupSession session, long totalBytes)
    {
        public DeviceInfo Device => device;

        public BackupSettings Settings => settings;

        public BackupSession Session => session;

        public long TotalBytes => totalBytes;

        public long FinishedBytes { get; set; }

        public bool IsRetrying { get; set; }

        public bool IsFinished { get; set; }

        public List<CopyItem> Failed { get; } = [];

        /// <summary>Gets the <see cref="ScannedFile.Identity"/> of each file that this run stored.</summary>
        public HashSet<object> Saved { get; } = [];

        public SpeedMeter Speed { get; } = new();
    }

    private sealed class InlineProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    /// <summary>
    /// Averages speed over the last few seconds.
    /// </summary>
    private sealed class SpeedMeter
    {
        private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);
        private readonly Queue<(DateTime Time, long Bytes)> _samples = new();
        private long _sum;

        public double BytesPerSecond
        {
            get
            {
                if (_samples.Count < 2)
                {
                    return 0;
                }

                double seconds = (DateTime.UtcNow - _samples.Peek().Time).TotalSeconds;
                return seconds > 0.05 ? _sum / seconds : 0;
            }
        }

        public void Add(long bytes)
        {
            var now = DateTime.UtcNow;
            _samples.Enqueue((now, bytes));
            _sum += bytes;
            while (now - _samples.Peek().Time > Window)
            {
                _sum -= _samples.Dequeue().Bytes;
            }
        }
    }
}
