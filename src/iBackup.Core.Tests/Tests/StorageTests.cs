namespace iBackup.Core.Tests.Tests;

using FluentAssertions;
using iBackup.Core.Data;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

[Collection(DatabaseCollection.Name)]
public sealed class StorageTests : IDisposable
{
    private readonly TestDatabase _database = new();

    private ManifestRepository Repository => _database.Repository;

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task Settings_FollowDefaultsUntilADeviceOverridesThem()
    {
        var store = await CreateStoreAsync();
        await store.UpdateAsync(preferences => preferences.DestinationPath = @"D:\Photos");
        await store.UpdateDeviceAsync("phone", device => device.AutoBackup = true);

        // This is the v0.2.0 bug: later changes to the defaults must still reach a device that was used before.
        await store.UpdateAsync(preferences => preferences.Rules.IncludeRaw = false);

        var phone = store.Resolve("phone");
        phone.DestinationPath.Should().Be(@"D:\Photos");
        phone.AutoBackup.Should().BeTrue();
        phone.Rules.IncludeRaw.Should().BeFalse();
        store.Resolve("other").AutoBackup.Should().BeFalse();
    }

    [Fact]
    public async Task Settings_SurviveRestart()
    {
        var store = await CreateStoreAsync();
        await store.UpdateAsync(preferences =>
        {
            preferences.Theme = AppTheme.Dark;
            preferences.AccentColor = "#0A5FD0";
            preferences.Schedule.ScheduledDays = [DayOfWeek.Friday];
        });
        await store.UpdateDeviceAsync(@"\\?\usb#1", device => device.Rules = new BackupRules { IncludeVideos = false });

        var reopened = await CreateStoreAsync();

        reopened.Preferences.Should().BeEquivalentTo(store.Preferences);
        reopened.Resolve(@"\\?\usb#1").Rules.IncludeVideos.Should().BeFalse();
    }

    [Fact]
    public async Task ChangingScheduleTime_RestartsTheSchedule_ButOtherChangesDoNot()
    {
        var store = await CreateStoreAsync();
        await store.UpdateAsync(preferences => preferences.Schedule.IsEnabled = true);
        var since = store.Preferences.Schedule.ActiveSince;
        since.Should().NotBeNull();

        await store.UpdateAsync(preferences => preferences.Theme = AppTheme.Light);
        store.Preferences.Schedule.ActiveSince.Should().Be(since);
    }

    [Fact]
    public async Task ExportAndImport_RoundTrip_WithoutThePin()
    {
        var store = await CreateStoreAsync();
        await store.UpdateAsync(preferences =>
        {
            preferences.WirelessPin = "123456";
            preferences.Density = UiDensity.Compact;
        });
        await store.UpdateDeviceAsync("phone", device => device.DestinationPath = @"E:\Phone");
        string export = store.Export();

        export.Should().NotContain("123456");
        await store.ResetAsync();
        store.Resolve("phone").DestinationPath.Should().Be(AppPaths.DefaultDestination);

        await store.ImportAsync(export);
        store.Preferences.Density.Should().Be(UiDensity.Compact);
        store.Resolve("phone").DestinationPath.Should().Be(@"E:\Phone");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"Version":99,"Preferences":{}}""")]
    public async Task Import_RejectsOtherFiles_AndKeepsCurrentSettings(string json)
    {
        var store = await CreateStoreAsync();
        await store.UpdateAsync(preferences => preferences.Theme = AppTheme.Dark);

        await store.Invoking(target => target.ImportAsync(json)).Should().ThrowAsync<FormatException>();

        store.Preferences.Theme.Should().Be(AppTheme.Dark);
    }

    [Fact]
    public async Task Import_RepairsUnsafeValues()
    {
        var store = await CreateStoreAsync();

        await store.ImportAsync(
            """{"Version":1,"Preferences":{"WirelessPort":80,"AccentColor":"red","Rules":{"CustomFolderPattern":"..\\..","FileNamePattern":"x"}},"Devices":null}""");

        store.Preferences.WirelessPort.Should().Be(52424);
        store.Preferences.AccentColor.Should().BeNull();
        store.Preferences.Rules.Should().BeEquivalentTo(new BackupRules());
    }

    [Fact]
    public async Task Upgrade_KeepsHistoryAndRealChoices_AndSavesACopyFirst()
    {
        CreateLegacyDatabase();

        var store = await CreateStoreAsync();

        store.Preferences.DestinationPath.Should().Be(@"D:\Default");
        store.Preferences.FirstRunCompleted.Should().BeTrue();
        store.Preferences.Rules.IncludeRaw.Should().BeFalse();
        store.Preferences.AutoBackup.Should().BeTrue("the old On Connect schedule becomes auto-backup");
        store.Preferences.Schedule.IsEnabled.Should().BeFalse();

        var phone = store.GetDevice("phone");
        phone.Name.Should().Be("My iPhone");
        phone.DestinationPath.Should().Be(@"E:\Phone");
        phone.AutoBackup.Should().BeFalse();
        phone.Rules.Should().BeNull("copied rules were never a choice made for this device");

        var file = new ScannedFile("/1", "IMG_0001.HEIC", 10, new DateTime(2026, 10, 1), null, MediaType.Photo);
        (await _database.IsSavedAsync("phone", file)).Should().BeTrue();
        Directory.GetFiles(_database.Folder, "*.bak").Should().ContainSingle();
    }

    [Fact]
    public async Task Upgrade_RunsOnce()
    {
        CreateLegacyDatabase();
        var store = await CreateStoreAsync();
        await store.UpdateAsync(preferences => preferences.DestinationPath = @"F:\New");

        var reopened = await CreateStoreAsync();

        reopened.Preferences.DestinationPath.Should().Be(@"F:\New");
    }

    [Fact]
    public async Task UpgradeFromVersion3_KeepsEveryRecord_AndLeavesSettingsAlone()
    {
        CreateVersion3Database();

        var store = await CreateStoreAsync();

        store.Resolve("phone").DestinationPath.Should().Be(AppPaths.DefaultDestination, "version 3 already converted the old settings");
        var files = await Repository.GetFilesAsync(new LibraryQuery { OldestFirst = true }, 0, 10);
        files.Should().HaveCount(2);
        files[0].Should().BeEquivalentTo(new BackupFileRecord
        {
            Id = 7,
            DeviceUdid = "phone",
            SourcePath = "/1",
            DestPath = @"E:\Phone\IMG_0001.HEIC",
            FileName = "IMG_0001.HEIC",
            FileSize = 10,
            SourceSize = 8,
            CreationDate = new DateTime(2026, 10, 1),
            ModificationDate = new DateTime(2026, 10, 2),
            Sha256Hash = "abc",
            MediaType = MediaType.Photo,
            BackupDate = new DateTime(2026, 10, 13, 0, 0, 0, DateTimeKind.Utc),
            SessionId = 1
        });
        (await Repository.GetBackupHistoryAsync()).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Id = 1, NewFiles = 2, ReplacedFiles = 0, IdenticalFiles = 0 });
        Directory.GetFiles(_database.Folder, "*.bak").Should().ContainSingle().Which.Should().EndWith(".before-v6-from-v3.bak");

        // Another photo at the same path gets its own record, with a new id.
        var reused = files[0];
        reused.CreationDate = new DateTime(2026, 11, 1);
        await Repository.RecordBackupAsync(reused);
        reused.Id.Should().Be(10);
    }

    [Fact]
    public async Task UpgradeFromVersion4_AddsTheSecondCopyTable_AndKeepsEverything()
    {
        // Version 4 is the current schema without that table.
        var store = await CreateStoreAsync();
        await store.UpdateAsync(preferences => preferences.Theme = AppTheme.Dark);
        await AddFileAsync("IMG_0001.JPG", DateTime.Now, MediaType.Photo);
        await using (var connection = new SqliteConnection($"Data Source={_database.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE second_copies; PRAGMA user_version = 4;";
            await command.ExecuteNonQueryAsync();
        }

        var reopened = await CreateStoreAsync();

        reopened.Preferences.Should().BeEquivalentTo(store.Preferences);
        reopened.Preferences.SecondCopyPath.Should().BeNull();
        (await Repository.GetRecordsAsync()).Should().ContainSingle();
        var copy = new SecondCopyRecord(@"D:\a.jpg", DateTime.UtcNow, "a.jpg", 5, "abc", "photo", 5);
        await Repository.SaveSecondCopyAsync(@"E:\Copy", copy);
        (await Repository.GetSecondCopiesAsync(@"e:\copy")).Should().Equal(copy);
        Directory.GetFiles(_database.Folder, "*.bak").Should().ContainSingle().Which.Should().EndWith(".before-v6-from-v4.bak");
    }

    [Fact]
    public async Task Upgrade_SavesAFreshCopy_WhenAnEarlierOneIsThere()
    {
        CreateLegacyDatabase();
        await CreateStoreAsync();
        string copy = Directory.GetFiles(_database.Folder, "*.bak").Single();
        SqliteConnection.ClearAllPools();
        Directory.GetFiles(_database.Folder, "manifest.db*").Where(path => path != copy).ToList().ForEach(File.Delete);
        await File.WriteAllTextAsync(copy, "from an earlier try");
        CreateLegacyDatabase();

        await CreateStoreAsync();

        (await File.ReadAllTextAsync(copy)).Should().Be("from an earlier try");
        string fresh = Directory.GetFiles(_database.Folder, "*.bak").Should().HaveCount(2).And.Subject.Single(path => path != copy);
        await using var connection = new SqliteConnection($"Data Source={fresh};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(1) FROM backed_up_files;";
        (await command.ExecuteScalarAsync()).Should().Be(1L);
    }

    [Fact]
    public async Task SeveralRecordsOfOneFile_AreShownAndCountedOnce()
    {
        await Repository.InitializeAsync();
        var file = await AddRealFileAsync("photo.jpg", "photo", sessionId: 1);
        await AddFileAsync("copy.jpg", DateTime.Now, MediaType.Photo, file.DestPath.ToUpperInvariant(), file.Sha256Hash, file.FileSize);
        await AddFileAsync("another.jpg", DateTime.Now, MediaType.Photo, file.DestPath, file.Sha256Hash, file.FileSize);
        var verifier = new BackupVerifier(Repository, NullLogger<BackupVerifier>.Instance);

        (await Repository.GetFilesAsync(new LibraryQuery(), 0, 10)).Should().ContainSingle().Which.FileName.Should().Be("photo.jpg");
        (await Repository.GetFilesAsync(new LibraryQuery { Search = "copy" }, 0, 10)).Should().ContainSingle();
        (await Repository.GetLibrarySummaryAsync(new LibraryQuery())).Should().Be(new LibrarySummary(1, 5));
        (await Repository.GetStatsAsync()).Should().BeEquivalentTo(new { TotalBackedUpFiles = 1, TotalBackedUpBytes = 5L });
        (await verifier.VerifyAsync()).Should().BeEquivalentTo(new { Verified = 1, Total = 1 });

        File.Delete(file.DestPath);
        var report = await verifier.VerifyAsync();
        await verifier.MarkMissingAsync(report.Missing);

        report.Missing.Should().ContainSingle();
        (await Repository.GetLibrarySummaryAsync(new LibraryQuery())).Files.Should().Be(0, "no record of the missing file may keep it from being copied again");
    }

    [Fact]
    public async Task Library_FiltersByTypeDateAndName()
    {
        await Repository.InitializeAsync();
        await AddFileAsync("IMG_0001.HEIC", new DateTime(2026, 1, 5), MediaType.Photo);
        await AddFileAsync("IMG_0002.MOV", new DateTime(2026, 2, 5), MediaType.Video);
        await AddFileAsync("100%_real.JPG", new DateTime(2025, 2, 5), MediaType.Photo);

        async Task<string[]> Find(LibraryQuery query) => (await Repository.GetFilesAsync(query, 0, 10)).Select(file => file.FileName).ToArray();

        (await Find(new LibraryQuery())).Should().Equal("IMG_0002.MOV", "IMG_0001.HEIC", "100%_real.JPG");
        (await Find(new LibraryQuery { MediaTypes = [MediaType.Video, MediaType.Raw] })).Should().Equal("IMG_0002.MOV");
        (await Find(new LibraryQuery { From = new DateTime(2026, 1, 1), Before = new DateTime(2026, 2, 1) })).Should().Equal("IMG_0001.HEIC");
        (await Find(new LibraryQuery { Search = "0%_R" })).Should().Equal("100%_real.JPG");
        (await Find(new LibraryQuery { DeviceUdid = "other" })).Should().BeEmpty();
        (await Repository.GetLibrarySummaryAsync(new LibraryQuery())).Should().Be(new LibrarySummary(3, 30));
    }

    [Fact]
    public async Task InterruptedSession_IsClosedOnNextStart()
    {
        await Repository.InitializeAsync();
        await Repository.CreateSessionAsync("phone", "My iPhone");

        await Repository.CloseInterruptedSessionsAsync();

        var session = (await Repository.GetBackupHistoryAsync()).Should().ContainSingle().Subject;
        session.Status.Should().Be(BackupStatus.Failed);
        session.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Verify_FindsMissingAndChangedFiles_AndLeavesUnpluggedDrivesAlone()
    {
        await Repository.InitializeAsync();
        await AddRealFileAsync("good.jpg", "good");
        var changed = await AddRealFileAsync("changed.jpg", "before");
        await File.WriteAllTextAsync(changed.DestPath, "after!");
        var missing = await AddRealFileAsync("missing.jpg", "x");
        File.Delete(missing.DestPath);
        var noHash = await AddRealFileAsync("nohash.jpg", "y");
        noHash.Sha256Hash = null;
        await Repository.RecordBackupAsync(noHash);
        string unusedDrive = Enumerable.Range('D', 23).Select(letter => $"{(char)letter}:\\").Last(root => !Directory.Exists(root));
        await AddFileAsync("offline.jpg", DateTime.Now, MediaType.Photo, unusedDrive + "offline.jpg");
        var verifier = new BackupVerifier(Repository, NullLogger<BackupVerifier>.Instance);

        var report = await verifier.VerifyAsync();
        await verifier.MarkMissingAsync(report.Missing);

        report.Verified.Should().Be(1);
        report.SizeOnly.Should().Be(1);
        report.Changed.Should().ContainSingle().Which.FileName.Should().Be("changed.jpg");
        report.Missing.Should().ContainSingle().Which.FileName.Should().Be("missing.jpg");
        report.UnavailableDrives.Should().Equal(unusedDrive);
        report.Total.Should().Be(5);
        (await Repository.GetLibrarySummaryAsync(new LibraryQuery())).Files.Should().Be(4);
    }

    [Fact]
    public async Task Verify_RestoresFilesThatAreBack_ButOnlyWhenTheirContentIsProven()
    {
        await Repository.InitializeAsync();
        var back = await AddRealFileAsync("back.jpg", "good");
        var changed = await AddRealFileAsync("changed.jpg", "before");
        var noHash = await AddRealFileAsync("nohash.jpg", "y");
        noHash.Sha256Hash = null;
        await Repository.RecordBackupAsync(noHash);
        foreach (var file in new[] { back, changed, noHash })
        {
            await Repository.MarkMissingAsync(file.DestPath);
        }

        await File.WriteAllTextAsync(changed.DestPath, "after!");
        var verifier = new BackupVerifier(Repository, NullLogger<BackupVerifier>.Instance);

        var report = await verifier.VerifyAsync();

        report.Should().BeEquivalentTo(new { Verified = 1, Restored = 1, Total = 1 });
        (await Repository.GetRecordsAsync()).Should().ContainSingle().Which.FileName.Should().Be("back.jpg");
    }

    [Fact]
    public async Task UpgradeFromAnEarlyVersion5_AddsTheMissingColumns()
    {
        await CreateStoreAsync();
        var file = await AddFileAsync("IMG_0001.JPG", DateTime.Now, MediaType.Photo);
        var session = await Repository.CreateSessionAsync("phone", "My iPhone");
        await using (var connection = new SqliteConnection($"Data Source={_database.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "ALTER TABLE backed_up_files DROP COLUMN is_checked; ALTER TABLE backup_sessions DROP COLUMN unreachable_files; PRAGMA user_version = 5;";
            await command.ExecuteNonQueryAsync();
        }

        await CreateStoreAsync();

        (await Repository.GetRecordsAsync()).Should().ContainSingle().Which.Id.Should().Be(file.Id);
        (await Repository.GetBackupHistoryAsync()).Should().ContainSingle().Which.Id.Should().Be(session.Id);
        Directory.GetFiles(_database.Folder, "*.bak").Should().ContainSingle().Which.Should().EndWith(".before-v6-from-v5.bak");
    }

    [Fact]
    public void Csv_EscapesQuotesAndFormulas()
    {
        var session = new BackupSession { DeviceName = "=HYPERLINK(\"x\"), phone", Status = BackupStatus.Complete };

        CsvReport.FromSessions([session]).Should().Contain("\"'=HYPERLINK(\"\"x\"\"), phone\"");
    }

    private async Task<SettingsStore> CreateStoreAsync()
    {
        await Repository.InitializeAsync();
        var store = new SettingsStore(Repository, NullLogger<SettingsStore>.Instance);
        await store.LoadAsync();
        return store;
    }

    private async Task<BackupFileRecord> AddFileAsync(string name, DateTime created, MediaType type, string? path = null, string? hash = null, long size = 10, int? sessionId = null)
    {
        var record = new BackupFileRecord
        {
            DeviceUdid = "phone",
            SourcePath = "/" + name,
            DestPath = path ?? Path.Combine(_database.Folder, name),
            FileName = name,
            FileSize = size,
            CreationDate = created,
            MediaType = type,
            BackupDate = DateTime.UtcNow,
            Sha256Hash = hash,
            SessionId = sessionId
        };
        await Repository.RecordBackupAsync(record);
        return record;
    }

    private async Task<BackupFileRecord> AddRealFileAsync(string name, string content, int? sessionId = null)
    {
        string path = Path.Combine(_database.Folder, name);
        await File.WriteAllTextAsync(path, content);
        return await AddFileAsync(name, DateTime.Now, MediaType.Photo, path, await BackupEngine.ComputeFileHashAsync(path), content.Length, sessionId);
    }

    /// <summary>
    /// Builds the schema as v0.1.x created it, plus the columns that v0.2.0 added.
    /// </summary>
    private void CreateLegacyDatabase()
    {
        using var connection = new SqliteConnection($"Data Source={_database.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE backed_up_files (
                id INTEGER PRIMARY KEY AUTOINCREMENT, device_udid TEXT NOT NULL, source_path TEXT NOT NULL, dest_path TEXT NOT NULL,
                file_name TEXT NOT NULL, file_size INTEGER NOT NULL, creation_date TEXT NOT NULL, modification_date TEXT, sha256_hash TEXT,
                media_type TEXT NOT NULL, backup_date TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'complete', UNIQUE(device_udid, source_path));
            CREATE TABLE backup_sessions (
                id INTEGER PRIMARY KEY AUTOINCREMENT, device_udid TEXT NOT NULL, device_name TEXT NOT NULL, started_at TEXT NOT NULL,
                completed_at TEXT, total_files INTEGER DEFAULT 0, new_files INTEGER DEFAULT 0, skipped_files INTEGER DEFAULT 0,
                failed_files INTEGER DEFAULT 0, total_bytes INTEGER DEFAULT 0, status TEXT NOT NULL DEFAULT 'in_progress');
            CREATE TABLE device_settings (
                device_udid TEXT PRIMARY KEY, device_name TEXT NOT NULL, destination_path TEXT, auto_backup INTEGER DEFAULT 1,
                organization_mode TEXT DEFAULT 'YearMonth', include_photos INTEGER DEFAULT 1, include_videos INTEGER DEFAULT 1,
                include_raw INTEGER DEFAULT 1, include_screenshots INTEGER DEFAULT 1, verify_integrity INTEGER DEFAULT 0,
                minimize_to_tray INTEGER DEFAULT 1, last_seen TEXT, start_with_windows INTEGER DEFAULT 0, enable_wireless INTEGER DEFAULT 1,
                wireless_port INTEGER DEFAULT 52424, schedule_json TEXT);
            INSERT INTO backed_up_files VALUES
                (1, 'phone', '/1', 'E:\Phone\IMG_0001.HEIC', 'IMG_0001.HEIC', 10, '2026-10-01T00:00:00.0000000', NULL, 'abc', 'Photo', '2026-10-13T00:00:00Z', 'Complete');
            INSERT INTO backup_sessions VALUES
                (1, 'phone', 'My iPhone', '2026-10-13T00:00:00Z', '2026-10-13T00:01:00Z', 1, 1, 0, 0, 10, 'Complete');
            INSERT INTO device_settings (device_udid, device_name, destination_path, auto_backup, organization_mode, include_raw, schedule_json) VALUES
                ('global_default', 'global_default', 'D:\Default', 0, 'ByYearMonth', 0, '{"IsEnabled":true,"Frequency":3,"ScheduledTime":"21:00:00"}'),
                ('phone', 'phone', 'E:\Phone', 0, 'ByYearMonth', 1, NULL);
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Builds the schema as v0.3.0 created it, with settings from an older version that were converted already.
    /// </summary>
    private void CreateVersion3Database()
    {
        CreateLegacyDatabase();
        using var connection = new SqliteConnection($"Data Source={_database.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            ALTER TABLE backed_up_files ADD COLUMN source_size INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE backed_up_files ADD COLUMN session_id INTEGER;
            ALTER TABLE backup_sessions ADD COLUMN error_message TEXT;
            CREATE TABLE app_state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE INDEX idx_fingerprint ON backed_up_files(device_udid, file_name, file_size, creation_date);
            CREATE INDEX idx_name_size ON backed_up_files(file_name, file_size);
            CREATE INDEX idx_hash ON backed_up_files(sha256_hash);
            CREATE INDEX idx_created ON backed_up_files(creation_date);
            DELETE FROM backed_up_files;
            INSERT INTO backed_up_files VALUES
                (7, 'phone', '/1', 'E:\Phone\IMG_0001.HEIC', 'IMG_0001.HEIC', 10, '2026-10-01T00:00:00.0000000', '2026-10-02T00:00:00.0000000',
                 'abc', 'Photo', '2026-10-13T00:00:00.0000000Z', 'Complete', 8, 1),
                (9, 'phone', '/2', 'E:\Phone\IMG_0002.HEIC', 'IMG_0002.HEIC', 20, '2026-10-03T00:00:00.0000000', NULL,
                 NULL, 'Photo', '2026-10-13T00:00:00.0000000Z', 'Complete', 20, 1);
            UPDATE backup_sessions SET new_files = 2;
            PRAGMA user_version = 3;
            """;
        command.ExecuteNonQuery();
    }
}
