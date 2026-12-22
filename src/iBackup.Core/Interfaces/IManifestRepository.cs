namespace iBackup.Core.Interfaces;

using iBackup.Core.Models;

/// <summary>
/// Stores what has been backed up, the history of backup runs, and saved app state.
/// </summary>
public interface IManifestRepository
{
    /// <summary>Creates or upgrades the manifest.</summary>
    Task InitializeAsync();

    /// <summary>Checks whether a device file already has a complete copy on record.</summary>
    Task<bool> IsFileBackedUpAsync(string deviceUdid, ScannedFile file);

    /// <summary>Adds or replaces the record for one copied file.</summary>
    Task RecordBackupAsync(BackupFileRecord record);

    /// <summary>Changes the status of one record.</summary>
    Task UpdateRecordStatusAsync(int recordId, BackupStatus status);

    /// <summary>Removes records that are not complete, so their files are copied again.</summary>
    Task CleanupPartialRecordsAsync(string deviceUdid);

    /// <summary>Finds complete records with the same name and size on any device.</summary>
    Task<List<BackupFileRecord>> FindByNameAndSizeAsync(string fileName, long fileSize);

    /// <summary>Finds a complete record with the same content on any device.</summary>
    Task<BackupFileRecord?> FindByHashAsync(string sha256Hash);

    /// <summary>Reads one page of backed up files.</summary>
    Task<List<BackupFileRecord>> GetFilesAsync(LibraryQuery query, int offset, int limit);

    /// <summary>Counts the files that match a query.</summary>
    Task<LibrarySummary> GetLibrarySummaryAsync(LibraryQuery query);

    /// <summary>Lists the devices that appear in the manifest.</summary>
    Task<List<KnownDevice>> GetKnownDevicesAsync();

    /// <summary>Starts a history entry.</summary>
    Task<BackupSession> CreateSessionAsync(string deviceUdid, string deviceName);

    /// <summary>Saves the final counts and status of a session.</summary>
    Task CompleteSessionAsync(BackupSession session);

    /// <summary>Marks sessions left open by a crash or shutdown as failed.</summary>
    Task CloseInterruptedSessionsAsync();

    /// <summary>Reads recent sessions, newest first.</summary>
    Task<List<BackupSession>> GetBackupHistoryAsync(string? deviceUdid = null, int limit = 200);

    /// <summary>Records a file that could not be copied.</summary>
    Task RecordFailureAsync(SessionFailure failure);

    /// <summary>Lists the files that could not be copied in a session.</summary>
    Task<List<SessionFailure>> GetFailuresAsync(int sessionId);

    /// <summary>Lists files copied in a session.</summary>
    Task<List<BackupFileRecord>> GetSessionFilesAsync(int sessionId, int limit = 500);

    /// <summary>Reads totals for one device, or for all devices.</summary>
    Task<BackupStats> GetStatsAsync(string? deviceUdid = null);

    /// <summary>Reads every saved value whose key starts with the prefix.</summary>
    Task<Dictionary<string, string>> GetStateAsync(string keyPrefix);

    /// <summary>Saves a value, or removes it when null.</summary>
    Task SetStateAsync(string key, string? value);
}
