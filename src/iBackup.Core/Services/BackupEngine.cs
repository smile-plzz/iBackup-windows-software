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

    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    private readonly IMediaScanner _mediaScanner;
    private readonly IFileTransferService _fileTransferService;
    private readonly IManifestRepository _manifestRepository;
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
        ILogger<BackupEngine> logger)
        : this(mediaScanner, fileTransferService, manifestRepository, logger, GetFreeSpace)
    {
    }

    internal BackupEngine(
        IMediaScanner mediaScanner,
        IFileTransferService fileTransferService,
        IManifestRepository manifestRepository,
        ILogger<BackupEngine> logger,
        Func<string, long?> getFreeSpace)
    {
        _mediaScanner = mediaScanner ?? throw new ArgumentNullException(nameof(mediaScanner));
        _fileTransferService = fileTransferService ?? throw new ArgumentNullException(nameof(fileTransferService));
        _manifestRepository = manifestRepository ?? throw new ArgumentNullException(nameof(manifestRepository));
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
            await foreach (var file in _mediaScanner.ScanMediaFilesAsync(device, token))
            {
                bool saved = await _manifestRepository.IsFileBackedUpAsync(device.Udid, file);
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

            var candidates = selection ?? await ScanAsync(device, settings.Rules, token);
            await CopyAsync(device, settings, candidates, session, token);

            session.Status = session.FailedFiles == 0
                ? BackupStatus.Complete
                : session.NewFiles + session.SkippedFiles > 0 ? BackupStatus.Partial : BackupStatus.Failed;
            session.CompletedAt = DateTime.UtcNow;
            await _manifestRepository.CompleteSessionAsync(session);
            _logger.LogInformation(
                "Backup session {SessionId} ended as {Status}: {New} new, {Skipped} skipped, {Failed} failed.",
                session.Id, session.Status, session.NewFiles, session.SkippedFiles, session.FailedFiles);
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
    /// Returns a path that does not exist yet, adding -1, -2, and so on when needed.
    /// </summary>
    public static string ResolveAvailableDestinationPath(string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (!File.Exists(destinationPath))
        {
            return destinationPath;
        }

        string directory = Path.GetDirectoryName(destinationPath) ?? string.Empty;
        string baseName = Path.GetFileNameWithoutExtension(destinationPath);
        string extension = Path.GetExtension(destinationPath);
        for (int suffix = 1; suffix < int.MaxValue; suffix++)
        {
            string candidate = Path.Combine(directory, $"{baseName}-{suffix}{extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new IOException($"Could not find an available destination name for '{destinationPath}'.");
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
        session.TotalFiles = candidates.Count;
        var pending = new List<ScannedFile>();
        foreach (var file in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (await _manifestRepository.IsFileBackedUpAsync(device.Udid, file))
            {
                session.SkippedFiles++;
            }
            else
            {
                pending.Add(file);
            }
        }

        long totalBytes = pending.Sum(file => file.FileSize);
        EnsureSpace(settings.DestinationPath, totalBytes);

        var speed = new SpeedMeter();
        long finishedBytes = 0;
        ReportCopy(string.Empty, finishedBytes, force: true);

        foreach (var file in pending)
        {
            WaitWhilePaused(token);
            token.ThrowIfCancellationRequested();
            ReportCopy(file.FileName, finishedBytes, force: true);

            long previous = 0;
            var progress = new InlineProgress(written =>
            {
                speed.Add(written - previous);
                previous = written;
                ReportCopy(file.FileName, finishedBytes + written, force: false);
            });

            string? error = await CopyFileAsync(device, settings, file, session, progress, token);
            if (error != null)
            {
                session.FailedFiles++;
                _logger.LogWarning("Could not copy {File}: {Error}", file.FileName, error);
                await _manifestRepository.RecordFailureAsync(new SessionFailure(session.Id, file, error));
                EnsureDestinationStillWorks(settings.DestinationPath, file.FileSize);
            }

            finishedBytes += file.FileSize;
        }

        ReportCopy(string.Empty, totalBytes, force: true);

        void ReportCopy(string name, long bytes, bool force)
        {
            double current = speed.BytesPerSecond;
            double? remaining = current > 1 ? Math.Max(0, totalBytes - bytes) / current : null;
            Report(
                new BackupProgress(
                    name,
                    session.SkippedFiles + session.NewFiles + session.FailedFiles,
                    session.TotalFiles,
                    Math.Min(bytes, totalBytes),
                    totalBytes,
                    current,
                    remaining,
                    BackupStatus.InProgress),
                force);
        }
    }

    /// <summary>
    /// Copies and records one file. Returns the reason when it could not be copied.
    /// </summary>
    private async Task<string?> CopyFileAsync(
        DeviceInfo device,
        BackupSettings settings,
        ScannedFile file,
        BackupSession session,
        IProgress<long> progress,
        CancellationToken token)
    {
        string? copiedPath = null;
        try
        {
            var rules = settings.Rules;
            string destination = ResolveAvailableDestinationPath(
                PathPattern.Build(settings.DestinationPath, rules.EffectiveFolderPattern, rules.FileNamePattern, device.Name, file));

            var result = await _fileTransferService.TransferFileAsync(device.Udid, file.SourcePath, destination, progress, token);
            if (result.DeviceLost)
            {
                throw new DeviceMediaAccessException("The iPhone was disconnected. Reconnect it and start again to copy the remaining files.");
            }

            if (!result.Success)
            {
                return result.ErrorMessage ?? "The file could not be read from the device.";
            }

            copiedPath = destination;
            if (result.BytesTransferred == 0 && file.FileSize > 0)
            {
                DeleteOwnCopy(copiedPath);
                return "The device returned an empty file. The original may still be in iCloud.";
            }

            string? hash = rules.VerifyIntegrity ? await ComputeFileHashAsync(destination, token) : null;
            if (rules.KeepOriginalDates && file.HasKnownDate)
            {
                ApplyDates(destination, file);
            }

            await _manifestRepository.RecordBackupAsync(new BackupFileRecord
            {
                DeviceUdid = device.Udid,
                SourcePath = file.SourcePath,
                DestPath = destination,
                FileName = file.FileName,
                FileSize = result.BytesTransferred,
                SourceSize = file.FileSize,
                CreationDate = file.CreationDate,
                ModificationDate = file.ModificationDate,
                Sha256Hash = hash,
                MediaType = file.MediaType,
                BackupDate = DateTime.UtcNow,
                Status = BackupStatus.Complete,
                SessionId = session.Id
            });

            session.NewFiles++;
            session.TotalBytes += result.BytesTransferred;
            return null;
        }
        catch (Exception ex)
        {
            // The copy is not on record, so keeping it would create a duplicate next time.
            if (copiedPath != null)
            {
                DeleteOwnCopy(copiedPath);
            }

            if (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return ex.Message;
            }

            throw;
        }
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

    private void DeleteOwnCopy(string path)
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
