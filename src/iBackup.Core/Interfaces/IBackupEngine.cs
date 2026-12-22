namespace iBackup.Core.Interfaces;

using iBackup.Core.Models;

/// <summary>
/// Scans a device and copies its media.
/// </summary>
public interface IBackupEngine
{
    /// <summary>Raised while a backup scans and copies.</summary>
    event EventHandler<BackupProgress>? ProgressChanged;

    /// <summary>Raised when a backup reaches its end, even if some files failed.</summary>
    event EventHandler<BackupSession>? BackupCompleted;

    /// <summary>Raised when a backup is cancelled or stops early.</summary>
    event EventHandler<Exception>? BackupFailed;

    /// <summary>Gets a value indicating whether a scan or backup is running.</summary>
    bool IsRunning { get; }

    /// <summary>Gets a value indicating whether the backup is paused.</summary>
    bool IsPaused { get; }

    /// <summary>Lists the media on a device without copying anything.</summary>
    Task<IReadOnlyList<PreviewItem>> PreviewAsync(DeviceInfo device, IProgress<int>? found = null, CancellationToken ct = default);

    /// <summary>Copies new media from the device.</summary>
    /// <param name="device">The connected device.</param>
    /// <param name="settings">The settings for this run.</param>
    /// <param name="selection">Exact files to copy, or null to scan and apply the media type choices.</param>
    /// <param name="ct">Cancels the backup.</param>
    Task<BackupSession> StartBackupAsync(
        DeviceInfo device,
        BackupSettings settings,
        IReadOnlyList<ScannedFile>? selection = null,
        CancellationToken ct = default);

    /// <summary>Pauses after the current file.</summary>
    void Pause();

    /// <summary>Continues a paused backup.</summary>
    void Resume();

    /// <summary>Stops the backup at the user's request.</summary>
    void Cancel();

    /// <summary>Stops the backup because of a problem, which is recorded as the reason.</summary>
    void Abort(Exception reason);
}
