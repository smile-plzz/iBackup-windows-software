namespace iBackup.Core.Data;

using System.Globalization;
using System.Text;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

/// <summary>
/// SQLite implementation of <see cref="IManifestRepository"/>.
/// </summary>
public sealed class ManifestRepository : IManifestRepository
{
    private const string Iso8601Format = "o";
    private const string FileColumns =
        "id, device_udid, source_path, dest_path, file_name, file_size, creation_date, modification_date, " +
        "sha256_hash, media_type, backup_date, status, source_size, session_id, is_checked";

    private const string SessionColumns =
        "id, device_udid, device_name, started_at, completed_at, total_files, new_files, skipped_files, " +
        "failed_files, total_bytes, status, error_message, replaced_files, identical_files, unreachable_files";

    /// <summary>Matches every version of one photo: a device keeps the path, name, and capture date when it is edited.</summary>
    private const string SameSource =
        "device_udid = @device_udid AND source_path = @source_path AND file_name = @file_name AND creation_date = @creation_date";

    private readonly ILogger<ManifestRepository> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ManifestRepository"/> class.
    /// </summary>
    public ManifestRepository(ILogger<ManifestRepository> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public async Task InitializeAsync()
    {
        _logger.LogInformation("Initializing manifest database.");
        await ManifestDatabase.CreateDatabaseAsync();
    }

    /// <inheritdoc/>
    public async Task<List<BackupFileRecord>> FindCopiesAsync(string deviceUdid, ScannedFile file)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceUdid);
        ArgumentNullException.ThrowIfNull(file);

        // Without a date from the device, the path is the only stable identity left, and only for that device. The size must
        // still match when it is known, because iOS gives the same path to different photos over time. Without a size too, only
        // a record that has no date either can be the same file. Dates are ISO 8601 text, so this is ScannedFile.IsKnownDate.
        const string SameSize = "(file_size = @file_size OR source_size = @file_size)";
        string identity = file.HasKnownDate
            ? $"creation_date = @creation_date AND {SameSize}"
            : $"device_udid = @device_udid AND source_path = @source_path AND {(file.FileSize > 0 ? SameSize : "creation_date < '1981'")}";

        var copies = await QueryAsync(
            $"SELECT {FileColumns} FROM backed_up_files WHERE file_name = @file_name AND LOWER(status) = 'complete' AND {identity};",
            ParseFile,
            ("@device_udid", deviceUdid),
            ("@file_name", file.FileName),
            ("@file_size", file.FileSize),
            ("@creation_date", Format(file.CreationDate)),
            ("@source_path", file.SourcePath));

        // New edits can have the same size as the old ones, so the date of the change counts too.
        copies.RemoveAll(copy => file.MediaType == MediaType.EditFile
            && file.ModificationDate is { } listed && copy.ModificationDate is { } saved && listed != saved);
        return copies;
    }

    /// <inheritdoc/>
    public async Task RecordBackupAsync(BackupFileRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var connection = ManifestDatabase.GetConnection();
        await connection.OpenAsync();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        await SaveRecordAsync(connection, transaction, record);
        await transaction.CommitAsync();
    }

    /// <inheritdoc/>
    public async Task RecordReplacementAsync(BackupFileRecord record, string replacedPath)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var connection = ManifestDatabase.GetConnection();
        await connection.OpenAsync();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        await using (var delete = CreateCommand(
            connection,
            $"DELETE FROM backed_up_files WHERE {SameSource} AND dest_path = @dest_path COLLATE NOCASE;",
            [.. SourceParameters(record), ("@dest_path", replacedPath)]))
        {
            delete.Transaction = transaction;
            await delete.ExecuteNonQueryAsync();
        }

        await SaveRecordAsync(connection, transaction, record);
        await transaction.CommitAsync();
    }

    /// <inheritdoc/>
    public Task MarkCheckedAsync(int recordId) => ExecuteAsync("UPDATE backed_up_files SET is_checked = 1 WHERE id = @id;", ("@id", recordId));

    /// <inheritdoc/>
    public Task MarkMissingAsync(string destPath) => ExecuteAsync(
        "UPDATE backed_up_files SET status = 'Missing' WHERE dest_path = @path COLLATE NOCASE AND LOWER(status) = 'complete';",
        ("@path", destPath));

    /// <inheritdoc/>
    public async Task MoveRecordsAsync(IReadOnlyCollection<RecordMove> moves, bool filesMoved, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(moves);
        await using var connection = ManifestDatabase.GetConnection();
        await connection.OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var move in moves)
        {
            ct.ThrowIfCancellationRequested();
            (string, object?)[] parameters = [("@id", move.Record.Id), ("@old", move.Record.DestPath), ("@new", move.NewPath)];
            await using var update = CreateCommand(
                connection, "UPDATE backed_up_files SET dest_path = @new, status = 'Complete' WHERE id = @id AND dest_path = @old;", parameters);
            update.Transaction = transaction;
            await update.ExecuteNonQueryAsync(ct);
            if (filesMoved)
            {
                await using var follow = CreateCommand(
                    connection, "UPDATE OR IGNORE second_copies SET main_path = @new WHERE main_path = @old;", parameters);
                follow.Transaction = transaction;
                await follow.ExecuteNonQueryAsync(ct);
            }
        }

        await transaction.CommitAsync(ct);
    }

    /// <inheritdoc/>
    public async Task CleanupPartialRecordsAsync(string deviceUdid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceUdid);
        int rows = await ExecuteAsync(
            "DELETE FROM backed_up_files WHERE device_udid = @device_udid AND LOWER(status) NOT IN ('complete', 'missing');",
            ("@device_udid", deviceUdid));
        _logger.LogInformation("Cleaned up {Count} unfinished records for device {DeviceUdid}.", rows, deviceUdid);
    }

    /// <inheritdoc/>
    public Task<List<BackupFileRecord>> FindByNameAndSizeAsync(string fileName, long fileSize) => QueryAsync(
        $"SELECT {FileColumns} FROM backed_up_files WHERE file_name = @name AND file_size = @size AND LOWER(status) = 'complete' LIMIT 20;",
        ParseFile,
        ("@name", fileName),
        ("@size", fileSize));

    /// <inheritdoc/>
    public Task<List<BackupFileRecord>> FindBySizeAsync(long fileSize) => QueryAsync(
        $"SELECT {FileColumns} FROM backed_up_files WHERE file_size = @size AND LOWER(status) = 'complete' ORDER BY id;",
        ParseFile,
        ("@size", fileSize));

    /// <inheritdoc/>
    public Task<List<BackupFileRecord>> FindByPathAsync(string destPath) => QueryAsync(
        $"SELECT {FileColumns} FROM backed_up_files WHERE dest_path = @path COLLATE NOCASE AND LOWER(status) = 'complete';",
        ParseFile,
        ("@path", destPath));

    /// <inheritdoc/>
    public Task<List<BackupFileRecord>> FindVersionsAsync(BackupFileRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return QueryAsync(
            $"SELECT {FileColumns} FROM backed_up_files WHERE {SameSource} AND LOWER(status) = 'complete' ORDER BY id DESC;",
            ParseFile,
            SourceParameters(record));
    }

    /// <inheritdoc/>
    public Task<List<BackupFileRecord>> GetRecordsAsync(bool includeMissing = false) => QueryAsync(
        $"SELECT {FileColumns} FROM backed_up_files WHERE LOWER(status) IN ('complete', {(includeMissing ? "'missing'" : "'complete'")}) ORDER BY id;",
        ParseFile);

    /// <inheritdoc/>
    public Task<List<SecondCopyRecord>> GetSecondCopiesAsync(string folder) => QueryAsync(
        "SELECT main_path, main_modified, copy_path, file_size, sha256_hash, photo, source_size FROM second_copies WHERE folder = @folder;",
        reader => new SecondCopyRecord(
            reader.GetString(0),
            new DateTime(reader.GetInt64(1), DateTimeKind.Utc),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetInt64(6)),
        ("@folder", folder));

    /// <inheritdoc/>
    public Task SaveSecondCopyAsync(string folder, SecondCopyRecord copy)
    {
        ArgumentNullException.ThrowIfNull(copy);
        return ExecuteAsync(
            """
            INSERT OR REPLACE INTO second_copies (folder, main_path, main_modified, copy_path, file_size, sha256_hash, photo, source_size)
            VALUES (@folder, @main_path, @main_modified, @copy_path, @file_size, @sha256_hash, @photo, @source_size);
            """,
            ("@folder", folder),
            ("@main_path", copy.MainPath),
            ("@main_modified", copy.MainModifiedUtc.Ticks),
            ("@copy_path", copy.CopyPath),
            ("@file_size", copy.FileSize),
            ("@sha256_hash", copy.Sha256Hash),
            ("@photo", copy.Photo),
            ("@source_size", copy.SourceSize));
    }

    /// <inheritdoc/>
    public Task<List<BackupFileRecord>> FindByStemAsync(string deviceUdid, string sourceStem) => QueryAsync(
        $"""
        SELECT {FileColumns} FROM backed_up_files
        WHERE device_udid = @device_udid AND source_path > @first AND source_path < @end
          AND media_type != 'EditFile' AND LOWER(status) = 'complete'
        ORDER BY id DESC;
        """,
        ParseFile,
        ("@device_udid", deviceUdid),
        ("@first", sourceStem + "."),
        // A slash sorts right after a dot, so the range covers every extension and can use the index.
        ("@end", sourceStem + "/"));

    /// <inheritdoc/>
    public Task<List<BackupFileRecord>> GetFilesAsync(LibraryQuery query, int offset, int limit)
    {
        var (where, parameters) = BuildFilter(query);
        string direction = query.OldestFirst ? "ASC" : "DESC";
        return QueryAsync(
            $"SELECT {FileColumns} FROM ({OnePerFile(where)}) WHERE place = 1 ORDER BY creation_date {direction}, id {direction} LIMIT @limit OFFSET @offset;",
            ParseFile,
            [.. parameters, ("@limit", limit), ("@offset", offset)]);
    }

    /// <inheritdoc/>
    public async Task<LibrarySummary> GetLibrarySummaryAsync(LibraryQuery query)
    {
        var (where, parameters) = BuildFilter(query);
        var rows = await QueryAsync(
            $"SELECT COUNT(1), COALESCE(SUM(file_size), 0) FROM ({OnePerFile(where)}) WHERE place = 1;",
            reader => new LibrarySummary(reader.GetInt32(0), reader.GetInt64(1)),
            parameters);
        return rows[0];
    }

    /// <inheritdoc/>
    public Task<List<KnownDevice>> GetKnownDevicesAsync() => QueryAsync(
        """
        SELECT f.device_udid,
               COALESCE((SELECT s.device_name FROM backup_sessions s WHERE s.device_udid = f.device_udid ORDER BY s.id DESC LIMIT 1), '')
        FROM (SELECT DISTINCT device_udid FROM backed_up_files WHERE LOWER(status) = 'complete') f;
        """,
        reader =>
        {
            string udid = reader.GetString(0);
            string name = reader.GetString(1);
            string fallback = udid.StartsWith("wireless_", StringComparison.Ordinal) ? "Wi-Fi uploads" : "Apple device";
            return new KnownDevice(udid, string.IsNullOrWhiteSpace(name) ? fallback : name);
        });

    /// <inheritdoc/>
    public async Task<BackupSession> CreateSessionAsync(string deviceUdid, string deviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceUdid);

        var session = new BackupSession
        {
            DeviceUdid = deviceUdid,
            DeviceName = deviceName ?? string.Empty,
            StartedAt = DateTime.UtcNow,
            Status = BackupStatus.InProgress
        };
        session.Id = (int)await ScalarAsync(
            """
            INSERT INTO backup_sessions (device_udid, device_name, started_at, status)
            VALUES (@device_udid, @device_name, @started_at, @status)
            RETURNING id;
            """,
            ("@device_udid", session.DeviceUdid),
            ("@device_name", session.DeviceName),
            ("@started_at", Format(session.StartedAt)),
            ("@status", session.Status.ToString()));
        return session;
    }

    /// <inheritdoc/>
    public Task CompleteSessionAsync(BackupSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.CompletedAt ??= DateTime.UtcNow;
        return ExecuteAsync(
            """
            UPDATE backup_sessions SET
                status = @status, completed_at = @completed_at, total_files = @total_files, new_files = @new_files,
                skipped_files = @skipped_files, failed_files = @failed_files, total_bytes = @total_bytes,
                error_message = @error_message, replaced_files = @replaced_files, identical_files = @identical_files,
                unreachable_files = @unreachable_files
            WHERE id = @id;
            """,
            ("@id", session.Id),
            ("@status", session.Status.ToString()),
            ("@completed_at", Format(session.CompletedAt.Value)),
            ("@total_files", session.TotalFiles),
            ("@new_files", session.NewFiles),
            ("@skipped_files", session.SkippedFiles),
            ("@failed_files", session.FailedFiles),
            ("@total_bytes", session.TotalBytes),
            ("@error_message", session.ErrorMessage),
            ("@replaced_files", session.ReplacedFiles),
            ("@identical_files", session.IdenticalFiles),
            ("@unreachable_files", session.UnreachableFiles));
    }

    /// <inheritdoc/>
    public Task CloseInterruptedSessionsAsync() => ExecuteAsync(
        """
        UPDATE backup_sessions
        SET status = 'Failed', completed_at = started_at, error_message = 'iBackup closed before this backup finished.'
        WHERE completed_at IS NULL;
        """);

    /// <inheritdoc/>
    public Task<List<BackupSession>> GetBackupHistoryAsync(string? deviceUdid = null, int limit = 200)
    {
        string where = string.IsNullOrWhiteSpace(deviceUdid) ? string.Empty : "WHERE device_udid = @device_udid";
        return QueryAsync(
            $"SELECT {SessionColumns} FROM backup_sessions {where} ORDER BY id DESC LIMIT @limit;",
            ParseSession,
            ("@device_udid", deviceUdid),
            ("@limit", limit));
    }

    /// <inheritdoc/>
    public Task RecordFailureAsync(SessionFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return ExecuteAsync(
            """
            INSERT INTO session_failures (
                session_id, source_path, file_name, file_size, creation_date, modification_date, media_type, reason
            ) VALUES (
                @session_id, @source_path, @file_name, @file_size, @creation_date, @modification_date, @media_type, @reason
            );
            """,
            ("@session_id", failure.SessionId),
            ("@source_path", failure.File.SourcePath),
            ("@file_name", failure.File.FileName),
            ("@file_size", failure.File.FileSize),
            ("@creation_date", Format(failure.File.CreationDate)),
            ("@modification_date", failure.File.ModificationDate is { } modified ? Format(modified) : null),
            ("@media_type", failure.File.MediaType.ToString()),
            ("@reason", failure.Reason));
    }

    /// <inheritdoc/>
    public Task<List<SessionFailure>> GetFailuresAsync(int sessionId) => QueryAsync(
        """
        SELECT source_path, file_name, file_size, creation_date, modification_date, media_type, reason
        FROM session_failures WHERE session_id = @session_id ORDER BY id;
        """,
        reader => new SessionFailure(
            sessionId,
            new ScannedFile(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2),
                ParseDate(reader.GetString(3)),
                reader.IsDBNull(4) ? null : ParseDate(reader.GetString(4)),
                ParseEnum(reader.GetString(5), MediaType.Photo)),
            reader.GetString(6)),
        ("@session_id", sessionId));

    /// <inheritdoc/>
    public Task<List<BackupFileRecord>> GetSessionFilesAsync(int sessionId, int limit = 500) => QueryAsync(
        $"SELECT {FileColumns} FROM backed_up_files WHERE session_id = @session_id ORDER BY id LIMIT @limit;",
        ParseFile,
        ("@session_id", sessionId),
        ("@limit", limit));

    /// <inheritdoc/>
    public async Task<BackupStats> GetStatsAsync(string? deviceUdid = null)
    {
        var files = await GetLibrarySummaryAsync(new LibraryQuery { DeviceUdid = deviceUdid });
        string filter = string.IsNullOrWhiteSpace(deviceUdid) ? string.Empty : "AND device_udid = @device_udid";
        var sessions = await QueryAsync(
            $"""
            SELECT MAX(completed_at), COUNT(1) FROM backup_sessions
            WHERE LOWER(status) IN ('complete', 'partial') {filter};
            """,
            reader => (Last: reader.IsDBNull(0) ? (DateTime?)null : ParseDate(reader.GetString(0)), Count: reader.GetInt32(1)),
            ("@device_udid", deviceUdid));
        return new BackupStats(files.Files, files.Bytes, sessions[0].Last, sessions[0].Count);
    }

    /// <inheritdoc/>
    public async Task<Dictionary<string, string>> GetStateAsync(string keyPrefix)
    {
        var rows = await QueryAsync(
            "SELECT key, value FROM app_state WHERE substr(key, 1, length(@prefix)) = @prefix;",
            reader => (Key: reader.GetString(0), Value: reader.GetString(1)),
            ("@prefix", keyPrefix));
        return rows.ToDictionary(row => row.Key, row => row.Value);
    }

    /// <inheritdoc/>
    public Task SetStateAsync(string key, string? value) => value == null
        ? ExecuteAsync("DELETE FROM app_state WHERE key = @key;", ("@key", key))
        : ExecuteAsync(
            "INSERT INTO app_state (key, value) VALUES (@key, @value) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            ("@key", key),
            ("@value", value));

    private static async Task SaveRecordAsync(SqliteConnection connection, SqliteTransaction transaction, BackupFileRecord record)
    {
        await using var command = CreateCommand(
            connection,
            """
            INSERT INTO backed_up_files (
                device_udid, source_path, dest_path, file_name, file_size, creation_date, modification_date,
                sha256_hash, media_type, backup_date, status, source_size, session_id, is_checked
            ) VALUES (
                @device_udid, @source_path, @dest_path, @file_name, @file_size, @creation_date, @modification_date,
                @sha256_hash, @media_type, @backup_date, @status, @source_size, @session_id, @is_checked
            )
            ON CONFLICT(device_udid, source_path, creation_date, source_size) DO UPDATE SET
                dest_path = excluded.dest_path,
                file_name = excluded.file_name,
                file_size = excluded.file_size,
                modification_date = excluded.modification_date,
                sha256_hash = excluded.sha256_hash,
                media_type = excluded.media_type,
                backup_date = excluded.backup_date,
                status = excluded.status,
                session_id = excluded.session_id,
                is_checked = excluded.is_checked
            RETURNING id;
            """,
            [
                .. SourceParameters(record),
                ("@dest_path", record.DestPath),
                ("@file_size", record.FileSize),
                ("@modification_date", record.ModificationDate is { } modified ? Format(modified) : null),
                ("@sha256_hash", record.Sha256Hash),
                ("@media_type", record.MediaType.ToString()),
                ("@backup_date", Format(record.BackupDate)),
                ("@status", record.Status.ToString()),
                ("@source_size", record.SourceSize),
                ("@session_id", record.SessionId),
                ("@is_checked", record.IsChecked)
            ]);
        command.Transaction = transaction;
        record.Id = Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        if (!ScannedFile.IsKnownDate(record.CreationDate))
        {
            return;
        }

        // The photo is saved again. A record of its missing copy would come back as a second photo after a search for moved files.
        await using var forget = CreateCommand(
            connection,
            """
            DELETE FROM backed_up_files
            WHERE LOWER(status) = 'missing' AND file_name = @file_name AND creation_date = @creation_date
              AND ((device_udid = @device_udid AND source_path = @source_path)
                OR file_size = @file_size
                OR (source_size > 0 AND source_size = @source_size));
            """,
            [.. SourceParameters(record), ("@file_size", record.FileSize), ("@source_size", record.SourceSize)]);
        forget.Transaction = transaction;
        await forget.ExecuteNonQueryAsync();
    }

    private static (string Name, object? Value)[] SourceParameters(BackupFileRecord record) =>
    [
        ("@device_udid", record.DeviceUdid),
        ("@source_path", record.SourcePath),
        ("@file_name", record.FileName),
        ("@creation_date", Format(record.CreationDate))
    ];

    /// <summary>
    /// Numbers the records that point to the same PC file, so that each file is shown and counted once. The record
    /// that copied the file comes first, because it has the name and date of the file. Records without a session
    /// belong to identical files that were not copied.
    /// </summary>
    private static string OnePerFile(string where) =>
        "SELECT *, ROW_NUMBER() OVER (PARTITION BY dest_path COLLATE NOCASE ORDER BY session_id IS NULL, id DESC) AS place " +
        $"FROM backed_up_files {where}";

    private static (string Where, (string Name, object? Value)[] Parameters) BuildFilter(LibraryQuery query)
    {
        var where = new StringBuilder("WHERE LOWER(status) = 'complete'");
        var parameters = new List<(string, object?)>();

        if (!string.IsNullOrWhiteSpace(query.DeviceUdid))
        {
            where.Append(" AND device_udid = @device_udid");
            parameters.Add(("@device_udid", query.DeviceUdid));
        }

        if (query.MediaTypes.Count > 0)
        {
            var names = query.MediaTypes.Select((type, index) => (Name: $"@type{index}", Value: (object?)type.ToString())).ToList();
            where.Append($" AND media_type IN ({string.Join(", ", names.Select(name => name.Name))})");
            parameters.AddRange(names);
        }
        else if (!query.IncludeEditFiles)
        {
            where.Append(" AND media_type != 'EditFile'");
        }

        // Dates are stored as ISO 8601 text, which sorts the same way as the dates themselves.
        if (query.From is { } from)
        {
            where.Append(" AND creation_date >= @from");
            parameters.Add(("@from", from.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)));
        }

        if (query.Before is { } before)
        {
            where.Append(" AND creation_date < @before");
            parameters.Add(("@before", before.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            where.Append(" AND instr(LOWER(file_name), LOWER(@search)) > 0");
            parameters.Add(("@search", query.Search.Trim()));
        }

        return (where.ToString(), parameters.ToArray());
    }

    private static async Task<int> ExecuteAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = ManifestDatabase.GetConnection();
        await connection.OpenAsync();
        await using var command = CreateCommand(connection, sql, parameters);
        return await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = ManifestDatabase.GetConnection();
        await connection.OpenAsync();
        await using var command = CreateCommand(connection, sql, parameters);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<List<T>> QueryAsync<T>(string sql, Func<SqliteDataReader, T> parse, params (string Name, object? Value)[] parameters)
    {
        await using var connection = ManifestDatabase.GetConnection();
        await connection.OpenAsync();
        await using var command = CreateCommand(connection, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<T>();
        while (await reader.ReadAsync())
        {
            rows.Add(parse(reader));
        }

        return rows;
    }

    private static SqliteCommand CreateCommand(SqliteConnection connection, string sql, (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static BackupFileRecord ParseFile(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt32(0),
        DeviceUdid = reader.GetString(1),
        SourcePath = reader.GetString(2),
        DestPath = reader.GetString(3),
        FileName = reader.GetString(4),
        FileSize = reader.GetInt64(5),
        CreationDate = ParseDate(reader.GetString(6)),
        ModificationDate = reader.IsDBNull(7) ? null : ParseDate(reader.GetString(7)),
        Sha256Hash = reader.IsDBNull(8) ? null : reader.GetString(8),
        MediaType = ParseEnum(reader.GetString(9), MediaType.Photo),
        BackupDate = ParseDate(reader.GetString(10)),
        Status = ParseEnum(reader.GetString(11), BackupStatus.Complete),
        SourceSize = reader.GetInt64(12),
        SessionId = reader.IsDBNull(13) ? null : reader.GetInt32(13),
        IsChecked = reader.GetBoolean(14)
    };

    private static BackupSession ParseSession(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt32(0),
        DeviceUdid = reader.GetString(1),
        DeviceName = reader.GetString(2),
        StartedAt = ParseDate(reader.GetString(3)),
        CompletedAt = reader.IsDBNull(4) ? null : ParseDate(reader.GetString(4)),
        TotalFiles = reader.GetInt32(5),
        NewFiles = reader.GetInt32(6),
        SkippedFiles = reader.GetInt32(7),
        FailedFiles = reader.GetInt32(8),
        TotalBytes = reader.GetInt64(9),
        Status = ParseEnum(reader.GetString(10), BackupStatus.InProgress),
        ErrorMessage = reader.IsDBNull(11) ? null : reader.GetString(11),
        ReplacedFiles = reader.GetInt32(12),
        IdenticalFiles = reader.GetInt32(13),
        UnreachableFiles = reader.GetInt32(14)
    };

    private static string Format(DateTime value) => value.ToString(Iso8601Format, CultureInfo.InvariantCulture);

    private static T ParseEnum<T>(string value, T fallback) where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: true, out var parsed) ? parsed : fallback;

    private static DateTime ParseDate(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTime.UnixEpoch;
}
