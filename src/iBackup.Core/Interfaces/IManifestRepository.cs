namespace iBackup.Core.Interfaces;

using iBackup.Core.Models;

/// <summary>
/// Stores what has been backed up, the history of backup runs, and saved app state.
/// </summary>
public interface IManifestRepository
{
    /// <summary>Creates or upgrades the manifest.</summary>
    Task InitializeAsync();

    /// <summary>
    /// Finds the complete records of a device file, whether or not their PC files still exist. The same name, capture date,
    /// and size count on any device id. A file without a known date is recognized only by its path on the same device, together
    /// with its size, or with a record that has no known date either when the device reports no size. An edit file must also have the same modification date when both are known.
    /// </summary>
    Task<List<BackupFileRecord>> FindCopiesAsync(string deviceUdid, ScannedFile file);

    /// <summary>
    /// Adds the record for one file, or updates the one with the same device, path, capture date, and listed size. Records of
    /// missing copies of the same photo are removed.
    /// </summary>
    Task RecordBackupAsync(BackupFileRecord record);

    /// <summary>Records a new version, and removes the records of the same photo that point to the replaced file, in one step.</summary>
    Task RecordReplacementAsync(BackupFileRecord record, string replacedPath);

    /// <summary>Remembers that a stored file is complete although its size differs from the listed one.</summary>
    Task MarkCheckedAsync(int recordId);

    /// <summary>Marks every record of a PC file as missing, so the file is copied again.</summary>
    Task MarkMissingAsync(string destPath);

    /// <summary>
    /// Points records to other PC files, and marks them complete. Either every record changes, or none does. A record
    /// that changed in the meantime is left alone.
    /// </summary>
    /// <param name="moves">The records as they were read, with their new paths.</param>
    /// <param name="filesMoved">True when the files themselves moved, so what is known about their second copies moves along.</param>
    /// <param name="ct">Cancels the change, and undoes it.</param>
    Task MoveRecordsAsync(IReadOnlyCollection<RecordMove> moves, bool filesMoved, CancellationToken ct = default);

    /// <summary>Removes records of unfinished copies. Records marked as missing stay, because the file can be found again.</summary>
    Task CleanupPartialRecordsAsync(string deviceUdid);

    /// <summary>Finds complete records with the same name and size on any device.</summary>
    Task<List<BackupFileRecord>> FindByNameAndSizeAsync(string fileName, long fileSize);

    /// <summary>Finds complete records with the same stored size on any device, oldest first.</summary>
    Task<List<BackupFileRecord>> FindBySizeAsync(long fileSize);

    /// <summary>Finds complete records that point to a PC file.</summary>
    Task<List<BackupFileRecord>> FindByPathAsync(string destPath);

    /// <summary>Finds complete records of the same photo: same device, path, name, and capture date, newest first.</summary>
    Task<List<BackupFileRecord>> FindVersionsAsync(BackupFileRecord record);

    /// <summary>Reads every complete record, oldest first. Records marked as missing are optional.</summary>
    Task<List<BackupFileRecord>> GetRecordsAsync(bool includeMissing = false);

    /// <summary>Reads what was copied to a second folder.</summary>
    Task<List<SecondCopyRecord>> GetSecondCopiesAsync(string folder);

    /// <summary>Remembers the second copy of a PC file, instead of the one known before.</summary>
    Task SaveSecondCopyAsync(string folder, SecondCopyRecord copy);

    /// <summary>
    /// Finds complete records of photos and videos that a device keeps in one folder under one name, newest first.
    /// </summary>
    /// <param name="deviceUdid">The device.</param>
    /// <param name="sourceStem">The phone path without its extension.</param>
    Task<List<BackupFileRecord>> FindByStemAsync(string deviceUdid, string sourceStem);

    /// <summary>Reads one page of backed up files. Each PC file is listed once.</summary>
    Task<List<BackupFileRecord>> GetFilesAsync(LibraryQuery query, int offset, int limit);

    /// <summary>Counts the PC files that match a query.</summary>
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
