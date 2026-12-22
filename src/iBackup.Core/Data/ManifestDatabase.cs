namespace iBackup.Core.Data;

using iBackup.Core.Services;
using Microsoft.Data.Sqlite;

/// <summary>
/// Creates, opens, and upgrades the SQLite manifest.
/// </summary>
public static class ManifestDatabase
{
    /// <summary>The schema version written by this release.</summary>
    public const int SchemaVersion = 3;

    private const string DatabaseFileName = "manifest.db";

    private const string CreateTablesSql = """
        CREATE TABLE IF NOT EXISTS backed_up_files (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            device_udid TEXT NOT NULL,
            source_path TEXT NOT NULL,
            dest_path TEXT NOT NULL,
            file_name TEXT NOT NULL,
            file_size INTEGER NOT NULL,
            creation_date TEXT NOT NULL,
            modification_date TEXT,
            sha256_hash TEXT,
            media_type TEXT NOT NULL,
            backup_date TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'complete',
            UNIQUE(device_udid, source_path)
        );

        CREATE TABLE IF NOT EXISTS backup_sessions (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            device_udid TEXT NOT NULL,
            device_name TEXT NOT NULL,
            started_at TEXT NOT NULL,
            completed_at TEXT,
            total_files INTEGER DEFAULT 0,
            new_files INTEGER DEFAULT 0,
            skipped_files INTEGER DEFAULT 0,
            failed_files INTEGER DEFAULT 0,
            total_bytes INTEGER DEFAULT 0,
            status TEXT NOT NULL DEFAULT 'in_progress'
        );

        CREATE TABLE IF NOT EXISTS session_failures (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id INTEGER NOT NULL,
            source_path TEXT NOT NULL,
            file_name TEXT NOT NULL,
            file_size INTEGER NOT NULL,
            creation_date TEXT NOT NULL,
            modification_date TEXT,
            media_type TEXT NOT NULL,
            reason TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS app_state (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        """;

    private const string CreateIndexesSql = """
        CREATE INDEX IF NOT EXISTS idx_fingerprint ON backed_up_files(device_udid, file_name, file_size, creation_date);
        CREATE INDEX IF NOT EXISTS idx_name_size ON backed_up_files(file_name, file_size);
        CREATE INDEX IF NOT EXISTS idx_hash ON backed_up_files(sha256_hash);
        CREATE INDEX IF NOT EXISTS idx_created ON backed_up_files(creation_date);
        CREATE INDEX IF NOT EXISTS idx_failures_session ON session_failures(session_id);
        """;

    /// <summary>
    /// Gets the absolute path to the manifest file.
    /// </summary>
    public static string GetDatabasePath() => Path.Combine(AppPaths.DataDirectory, DatabaseFileName);

    /// <summary>
    /// Gets or sets an optional connection string used by tests.
    /// </summary>
    public static string? CustomConnectionString { get; set; }

    /// <summary>
    /// Gets the connection string for the manifest.
    /// </summary>
    public static string GetConnectionString() => string.IsNullOrWhiteSpace(CustomConnectionString)
        ? new SqliteConnectionStringBuilder { DataSource = GetDatabasePath() }.ToString()
        : CustomConnectionString;

    /// <summary>
    /// Creates an unopened connection to the manifest.
    /// </summary>
    public static SqliteConnection GetConnection() => new(GetConnectionString());

    /// <summary>
    /// Creates the manifest, or upgrades an older one after saving a copy of it.
    /// </summary>
    public static async Task CreateDatabaseAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(CustomConnectionString))
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
        }

        await using var connection = GetConnection();
        await connection.OpenAsync(cancellationToken);
        Execute(connection, null, "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;");

        long version = Convert.ToInt64(Scalar(connection, "PRAGMA user_version;"));
        if (version >= SchemaVersion)
        {
            return;
        }

        bool isUpgrade = TableExists(connection, "backed_up_files");
        if (isUpgrade)
        {
            SaveCopyBeforeUpgrade(connection, version);
        }

        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, CreateTablesSql);
        AddColumn(connection, transaction, "backed_up_files", "source_size", "INTEGER NOT NULL DEFAULT 0");
        AddColumn(connection, transaction, "backed_up_files", "session_id", "INTEGER");
        AddColumn(connection, transaction, "backup_sessions", "error_message", "TEXT");
        Execute(connection, transaction, CreateIndexesSql);

        if (isUpgrade)
        {
            LegacySettingsMigration.Run(connection, transaction);
        }

        Execute(connection, transaction, $"PRAGMA user_version = {SchemaVersion};");
        transaction.Commit();
    }

    /// <summary>
    /// Returns true when the named table exists.
    /// </summary>
    internal static bool TableExists(SqliteConnection connection, string table, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(1) FROM sqlite_master WHERE type = 'table' AND name = @name;";
        command.Parameters.AddWithValue("@name", table);
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    /// <summary>
    /// Lists the columns of a table.
    /// </summary>
    internal static HashSet<string> GetColumns(SqliteConnection connection, SqliteTransaction? transaction, string table)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA table_info({table});";
        using var reader = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static void SaveCopyBeforeUpgrade(SqliteConnection connection, long version)
    {
        string source = connection.DataSource;
        if (string.IsNullOrWhiteSpace(source) || source.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string copyPath = $"{source}.before-v{SchemaVersion}-from-v{version}.bak";
        if (File.Exists(copyPath))
        {
            return;
        }

        // Write to a temporary name first, so an interrupted copy is never mistaken for a complete one.
        string temporaryPath = $"{copyPath}.{Guid.NewGuid():N}.tmp";
        using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temporaryPath, Pooling = false }.ToString()))
        {
            copy.Open();
            connection.BackupDatabase(copy);
        }

        File.Move(temporaryPath, copyPath);
    }

    private static void AddColumn(SqliteConnection connection, SqliteTransaction transaction, string table, string column, string definition)
    {
        if (!GetColumns(connection, transaction, table).Contains(column))
        {
            Execute(connection, transaction, $"ALTER TABLE {table} ADD COLUMN {column} {definition};");
        }
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
