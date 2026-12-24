namespace iBackup.Core.Tests.Tests;

using FluentAssertions;
using iBackup.Core.Exceptions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

[Collection(DatabaseCollection.Name)]
public sealed class BackupEngineTests : IAsyncLifetime
{
    private static readonly DeviceInfo Device = new("device-1", "Test iPhone", "iPhone", "26.1", 0, 0, true);

    private readonly TestDatabase _database = new();
    private readonly FakeDevice _phone = new();
    private long? _freeSpace = long.MaxValue;
    private BackupEngine _engine = null!;

    private string Destination => Path.Combine(_database.Folder, "backup");

    private string MonthFolder => Path.Combine(Destination, "Test iPhone", "2026", "10");

    private BackupSettings Settings => new() { DeviceUdid = Device.Udid, DestinationPath = Destination };

    public async Task InitializeAsync()
    {
        await _database.Repository.InitializeAsync();
        _engine = new BackupEngine(_phone, _phone, _database.Repository, _database.Store, NullLogger<BackupEngine>.Instance, _ => _freeSpace);
    }

    public Task DisposeAsync()
    {
        _database.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task SecondRun_SkipsEverythingAlreadyCopied()
    {
        _phone.Add("IMG_0001.JPG");
        _phone.Add("IMG_0002.HEIC");

        var first = await _engine.StartBackupAsync(Device, Settings);
        var second = await _engine.StartBackupAsync(Device, Settings);

        first.Should().BeEquivalentTo(new { Status = BackupStatus.Complete, NewFiles = 2, SkippedFiles = 0, FailedFiles = 0 });
        second.Should().BeEquivalentTo(new { Status = BackupStatus.Complete, NewFiles = 0, SkippedFiles = 2, FailedFiles = 0 });
        _phone.Transfers.Should().Be(2);
    }

    [Fact]
    public async Task SecondRun_SkipsFilesThatChangedSizeWhileCopying()
    {
        // iOS can convert HEIC to JPEG during the transfer, so the stored size differs from the listed size.
        _phone.Add("IMG_0001.HEIC", content: new byte[500], listedSize: 300);

        await _engine.StartBackupAsync(Device, Settings);
        var second = await _engine.StartBackupAsync(Device, Settings);

        second.SkippedFiles.Should().Be(1);
    }

    [Fact]
    public async Task FileWithoutDate_GoesToUnknownDateFolder_AndIsNotCopiedTwice()
    {
        _phone.Add("IMG_0001.JPG", created: DateTime.UnixEpoch);

        await _engine.StartBackupAsync(Device, Settings);
        var second = await _engine.StartBackupAsync(Device, Settings);

        second.SkippedFiles.Should().Be(1);
        File.Exists(Path.Combine(Destination, "Test iPhone", "Unknown date", "IMG_0001.JPG")).Should().BeTrue();
    }

    [Fact]
    public async Task Copy_UsesPatternsAndCaptureDate()
    {
        var captured = new DateTime(2026, 3, 4, 5, 6, 7);
        _phone.Add("IMG_0001.MOV", created: captured);
        var settings = Settings;
        settings.Rules.OrganizationMode = FileOrganizationMode.Custom;
        settings.Rules.CustomFolderPattern = @"{type}\{yyyy} {month}";
        settings.Rules.FileNamePattern = "{yyyy}{MM}{dd}_{name}";

        await _engine.StartBackupAsync(Device, settings);

        string path = Path.Combine(Destination, "Videos", "2026 March", "20260304_IMG_0001.MOV");
        File.Exists(path).Should().BeTrue();
        File.GetLastWriteTime(path).Should().Be(captured);
    }

    [Fact]
    public async Task ExistingFile_IsNeverOverwritten()
    {
        string folder = Path.Combine(Destination, "Test iPhone", "2026", "10");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "IMG_0001.JPG"), "mine");
        _phone.Add("IMG_0001.JPG");

        await _engine.StartBackupAsync(Device, Settings);

        (await File.ReadAllTextAsync(Path.Combine(folder, "IMG_0001.JPG"))).Should().Be("mine");
        File.Exists(Path.Combine(folder, "IMG_0001-1.JPG")).Should().BeTrue();
    }

    [Fact]
    public async Task FailedFile_IsRecordedWithReason_AndCanBeRetried()
    {
        _phone.Add("IMG_0001.JPG");
        var broken = _phone.Add("IMG_0002.JPG");
        _phone.Errors[broken.SourcePath] = "Read error";

        var session = await _engine.StartBackupAsync(Device, Settings);
        var failures = await _database.Repository.GetFailuresAsync(session.Id);

        session.Should().BeEquivalentTo(new { Status = BackupStatus.Partial, NewFiles = 1, FailedFiles = 1 });
        failures.Should().ContainSingle().Which.Should().BeEquivalentTo(new { File = broken, Reason = "Read error" });

        _phone.Errors.Clear();
        var retry = await _engine.StartBackupAsync(Device, Settings, failures.Select(failure => failure.File).ToList());
        retry.Should().BeEquivalentTo(new { Status = BackupStatus.Complete, TotalFiles = 1, NewFiles = 1 });
    }

    [Fact]
    public async Task EmptyCopy_IsAFailure_AndIsRemoved()
    {
        _phone.Add("IMG_0001.JPG", content: [], listedSize: 100);

        var session = await _engine.StartBackupAsync(Device, Settings);

        session.Status.Should().Be(BackupStatus.Failed);
        Directory.EnumerateFiles(Destination, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task NotEnoughSpace_StopsBeforeCopying()
    {
        _phone.Add("IMG_0001.JPG");
        _freeSpace = 50;

        var act = () => _engine.StartBackupAsync(Device, Settings);

        await act.Should().ThrowAsync<InsufficientSpaceException>();
        _phone.Transfers.Should().Be(0);
        (await LastSessionAsync()).Should().BeEquivalentTo(new { Status = BackupStatus.Failed, FailedFiles = 0 });
    }

    [Fact]
    public async Task SpaceCheck_IgnoresFilesAlreadyCopied()
    {
        _phone.Add("IMG_0001.JPG");
        await _engine.StartBackupAsync(Device, Settings);
        _freeSpace = 0;

        var session = await _engine.StartBackupAsync(Device, Settings);

        session.Status.Should().Be(BackupStatus.Complete);
    }

    [Fact]
    public async Task Cancel_KeepsFinishedCopies_AndIsRecordedAsCancelled()
    {
        _phone.Add("IMG_0001.JPG");
        _phone.Add("IMG_0002.JPG");
        _phone.BeforeTransfer = count =>
        {
            if (count == 2)
            {
                _engine.Cancel();
            }
        };

        var act = () => _engine.StartBackupAsync(Device, Settings);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await LastSessionAsync()).Should().BeEquivalentTo(
            new { Status = BackupStatus.Cancelled, NewFiles = 1, FailedFiles = 0, ErrorMessage = (string?)null });
        _engine.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task Abort_RecordsTheProblemInsteadOfACancellation()
    {
        _phone.Add("IMG_0001.JPG");
        _phone.BeforeTransfer = _ => _engine.Abort(new DeviceMediaAccessException("Unplugged"));
        Exception? reported = null;
        _engine.BackupFailed += (_, reason) => reported = reason;

        var act = () => _engine.StartBackupAsync(Device, Settings);

        await act.Should().ThrowAsync<DeviceMediaAccessException>().WithMessage("Unplugged");
        reported.Should().BeOfType<DeviceMediaAccessException>();
        (await LastSessionAsync()).Should().BeEquivalentTo(new { Status = BackupStatus.Failed, ErrorMessage = "Unplugged" });
    }

    [Fact]
    public async Task LostDevice_StopsInsteadOfFailingEveryFile()
    {
        for (int i = 0; i < 20; i++)
        {
            _phone.Add($"IMG_{i:D4}.JPG");
        }

        _phone.LoseDeviceAfter = 3;

        var act = () => _engine.StartBackupAsync(Device, Settings);

        await act.Should().ThrowAsync<DeviceMediaAccessException>();
        (await LastSessionAsync()).Should().BeEquivalentTo(new { Status = BackupStatus.Partial, NewFiles = 3, FailedFiles = 0 });
    }

    [Fact]
    public async Task NoMediaOnDevice_FailsClearly()
    {
        var act = () => _engine.StartBackupAsync(Device, Settings);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no supported photos or videos*");
    }

    [Fact]
    public async Task Preview_CopiesNothing_AndMarksSavedFiles()
    {
        var saved = _phone.Add("IMG_0001.JPG");
        await _engine.StartBackupAsync(Device, Settings);
        var added = _phone.Add("IMG_0002.JPG");

        var items = await _engine.PreviewAsync(Device);

        items.Should().Equal(new PreviewItem(saved, true), new PreviewItem(added, false));
        _phone.Transfers.Should().Be(1);
        _engine.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task Progress_CountsOnlyBytesThatNeedCopying()
    {
        _phone.Add("IMG_0001.JPG", content: new byte[1000]);
        await _engine.StartBackupAsync(Device, Settings);
        _phone.Add("IMG_0002.JPG", content: new byte[400]);
        var updates = new List<BackupProgress>();
        _engine.ProgressChanged += (_, update) => updates.Add(update);

        await _engine.StartBackupAsync(Device, Settings);

        updates.Should().Contain(update => update.IsScanning);
        updates[^1].Should().BeEquivalentTo(new { FilesCompleted = 2, TotalFiles = 2, BytesCompleted = 400L, TotalBytes = 400L });
    }

    [Theory]
    [InlineData("IMG_1.HEIC", MediaType.LivePhoto, true, true, true)]
    [InlineData("IMG_1.MOV", MediaType.LivePhoto, true, true, true)]
    [InlineData("IMG_1.MOV", MediaType.LivePhoto, true, false, false)]
    [InlineData("IMG_1.HEIC", MediaType.LivePhoto, false, true, false)]
    public void LivePhotos_FollowThePhotoChoice(string name, MediaType type, bool photos, bool clips, bool expected)
    {
        var rules = new BackupRules { IncludePhotos = photos, IncludeVideos = true, IncludeLivePhotoVideos = clips };
        var file = new ScannedFile("/" + name, name, 1, DateTime.Now, null, type);

        MediaSelection.Includes(rules, file).Should().Be(expected);
    }

    [Fact]
    public async Task ThirdRun_StillCopiesNothing()
    {
        _phone.Add("IMG_0001.JPG");
        _phone.Add("IMG_0002.MOV");
        await BackUpAsync();

        await BackUpAsync();
        var third = await BackUpAsync();

        third.Should().BeEquivalentTo(new { TotalFiles = 2, NewFiles = 0, SkippedFiles = 2 });
        _phone.Transfers.Should().Be(2);
        SavedFiles().Should().BeEquivalentTo("IMG_0001.JPG", "IMG_0002.MOV");
    }

    [Fact]
    public async Task ChangedDeviceId_CopiesNothing()
    {
        _phone.Add("IMG_0001.JPG");
        await BackUpAsync();

        var session = await _engine.StartBackupAsync(Device with { Udid = "other-id" }, Settings);

        session.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1 });
        _phone.Transfers.Should().Be(1);
    }

    [Fact]
    public async Task DeletedCopy_IsSkippedOnTheSameDevice_ButCopiedForAnotherId()
    {
        _phone.Add("IMG_0001.JPG");
        await BackUpAsync();
        File.Delete(Path.Combine(MonthFolder, "IMG_0001.JPG"));

        (await BackUpAsync()).SkippedFiles.Should().Be(1);
        var other = await _engine.StartBackupAsync(Device with { Udid = "other-id" }, Settings);

        other.NewFiles.Should().Be(1);
    }

    [Fact]
    public async Task SameNameAndDate_WithAnotherSize_IsNotSkippedForAnotherId()
    {
        var file = _phone.Add("IMG_0001.JPG");
        await BackUpAsync();

        var similar = file with { FileSize = file.FileSize + 1 };

        (await _database.Repository.IsFileBackedUpAsync("other-id", file)).Should().BeTrue();
        (await _database.Repository.IsFileBackedUpAsync("other-id", similar)).Should().BeFalse();
        (await _database.Repository.IsFileBackedUpAsync("other-id", file with { CreationDate = file.CreationDate.AddSeconds(1) })).Should().BeFalse();
        (await _database.Repository.IsFileBackedUpAsync("other-id", file with { FileName = "IMG_0002.JPG" })).Should().BeFalse();
    }

    [Fact]
    public async Task UnknownDate_IsNotEnoughToSkipForAnotherId_ButTheContentIsKeptOnce()
    {
        _phone.Add("IMG_0001.JPG", created: DateTime.UnixEpoch);
        await BackUpAsync();

        var other = Device with { Udid = "other-id" };
        var first = await _engine.StartBackupAsync(other, Settings);
        await _engine.StartBackupAsync(other, Settings);

        first.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1, IdenticalFiles = 1 });
        _phone.Transfers.Should().Be(2, "the second run with the other id recognizes the path");
        SavedFiles().Should().ContainSingle();
    }

    [Fact]
    public async Task WifiThenUsb_LeavesOneFile()
    {
        byte[] content = Guid.NewGuid().ToByteArray();
        await using (var server = new LocalWirelessServer(_database.Repository, _database.Store, NullLogger<LocalWirelessServer>.Instance))
        {
            await server.StartAsync(new WirelessOptions(Destination, new BackupRules(), Port: 0, LoopbackOnly: true));
            using var http = new HttpClient();
            http.DefaultRequestHeaders.Add("X-iBackup-Key", server.PairingUrl.Split("?k=")[1]);
            using var response = await http.PostAsync(
                $"{server.Url}/api/upload?client=abcdef1234567890&name=IMG_0001.JPG&size={content.Length}", new ByteArrayContent(content));
            response.EnsureSuccessStatusCode();
        }

        _phone.Add("IMG_0001.JPG", content);
        var first = await BackUpAsync();
        await BackUpAsync();

        first.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1, IdenticalFiles = 1 });
        SavedFiles().Should().ContainSingle();
        _phone.Transfers.Should().Be(1);
    }

    [Fact]
    public async Task SameFileInTwoPhoneFolders_IsCopiedOnce()
    {
        byte[] content = Guid.NewGuid().ToByteArray();
        _phone.Add("IPTK3421.MP4", content, folder: "202612_c");
        _phone.Add("IPTK3421.MP4", content, folder: "202612_b");

        var preview = await _engine.PreviewAsync(Device);
        var first = await BackUpAsync();
        var second = await BackUpAsync();

        preview.Should().ContainSingle();
        first.Should().BeEquivalentTo(new { TotalFiles = 2, NewFiles = 1, SkippedFiles = 1, IdenticalFiles = 1, FailedFiles = 0 });
        second.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 2 });
        _phone.Transfers.Should().Be(1);
        SavedFiles().Should().Equal("IPTK3421.MP4");
    }

    [Fact]
    public async Task SameFileInTwoPhoneFolders_IsCopiedFromTheSecond_WhenTheFirstFails()
    {
        byte[] content = Guid.NewGuid().ToByteArray();
        var broken = _phone.Add("IPTK3421.MP4", content, folder: "202612_c");
        _phone.Add("IPTK3421.MP4", content, folder: "202612_b");
        _phone.Errors[broken.SourcePath] = "Read error";

        var session = await BackUpAsync();

        session.Should().BeEquivalentTo(new { TotalFiles = 2, NewFiles = 1, FailedFiles = 1 });
        SavedFiles().Should().Equal("IPTK3421.MP4");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdenticalContentUnderTwoNames_IsKeptOnce_AndNotTransferredAgain(bool verifyIntegrity)
    {
        byte[] content = Guid.NewGuid().ToByteArray();
        _phone.Add("IMG_0001.JPG", content);
        _phone.Add("Copy.JPG", content, created: new DateTime(2026, 11, 2));
        var settings = Settings;
        settings.Rules.VerifyIntegrity = verifyIntegrity;

        var first = await _engine.StartBackupAsync(Device, settings);
        var second = await _engine.StartBackupAsync(Device, settings);

        first.Should().BeEquivalentTo(new { NewFiles = 1, SkippedFiles = 1, IdenticalFiles = 1, TotalBytes = 16L });
        second.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 2, IdenticalFiles = 0 });
        _phone.Transfers.Should().Be(2);
        SavedFiles().Should().Equal("IMG_0001.JPG");
        (await _database.Repository.GetLibrarySummaryAsync(new LibraryQuery())).Should().Be(new LibrarySummary(1, 16));
        (await LastSessionAsync(skip: 1)).IdenticalFiles.Should().Be(1);
    }

    [Fact]
    public async Task IdenticalContent_IsCopiedAgain_WhenTheSavedFileWasEdited()
    {
        byte[] content = Guid.NewGuid().ToByteArray();
        _phone.Add("IMG_0001.JPG", content);
        await BackUpAsync();
        await File.WriteAllBytesAsync(Path.Combine(MonthFolder, "IMG_0001.JPG"), new byte[content.Length]);
        _phone.Add("Copy.JPG", content);

        await BackUpAsync();

        (await File.ReadAllBytesAsync(Path.Combine(MonthFolder, "Copy.JPG"))).Should().Equal(content);
    }

    [Fact]
    public async Task EditedPhoto_ReplacesTheOldCopy_WhichIsRecycled()
    {
        string path = Path.Combine(MonthFolder, "IMG_0001.JPG");
        _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", [2, 2, 2]);

        var session = await BackUpAsync();
        var again = await BackUpAsync();

        session.Should().BeEquivalentTo(new { TotalFiles = 1, NewFiles = 1, ReplacedFiles = 1, SkippedFiles = 0 });
        again.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1 });
        SavedFiles().Should().Equal("IMG_0001.JPG");
        (await File.ReadAllBytesAsync(path)).Should().Equal(2, 2, 2);
        _database.Bin.Files.Should().ContainSingle().Which.Should().BeEquivalentTo(new KeyValuePair<string, byte[]>(path, [1, 1]));
        (await RecordsAsync()).Should().ContainSingle().Which.Should().BeEquivalentTo(new { DestPath = path, FileSize = 3L, SourceSize = 3L });
        (await LastSessionAsync(skip: 1)).ReplacedFiles.Should().Be(1);
    }

    [Fact]
    public async Task EditedPhoto_GoesToTheNewFolder_WhenThePatternChanged()
    {
        _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", [2, 2, 2]);
        var settings = Settings;
        settings.Rules.OrganizationMode = FileOrganizationMode.Flat;

        var session = await _engine.StartBackupAsync(Device, settings);

        session.ReplacedFiles.Should().Be(1);
        Directory.GetFiles(Destination, "*", SearchOption.AllDirectories)
            .Should().Equal(Path.Combine(Destination, "Test iPhone", "IMG_0001.JPG"));
    }

    [Fact]
    public async Task EditedPhoto_KeepsBoth_WhenTheCopyWasChangedOnThePc()
    {
        _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        await File.WriteAllBytesAsync(Path.Combine(MonthFolder, "IMG_0001.JPG"), [9, 9]);
        _phone.Add("IMG_0001.JPG", [2, 2, 2]);

        var session = await BackUpAsync();
        await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = 0 });
        await ShouldHaveBothAsync([9, 9], [2, 2, 2]);
        _database.Bin.Files.Should().BeEmpty();
        _phone.Transfers.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditedPhoto_KeepsBoth_WhenRecyclingFails(bool throws)
    {
        _database.Bin.OnRecycle = _ => throws ? throw new InvalidOperationException("No bin") : false;
        _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", [2, 2, 2]);

        var session = await BackUpAsync();
        var again = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = 0, FailedFiles = 0 });
        again.NewFiles.Should().Be(0);
        await ShouldHaveBothAsync([1, 1], [2, 2, 2]);
    }

    [Fact]
    public async Task EditedPhoto_KeepsBoth_WhenAnotherRecordUsesTheOldFile()
    {
        _phone.Add("IMG_0001.JPG", [1, 1]);
        _phone.Add("Copy.JPG", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", [2, 2, 2]);

        var session = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = 0, SkippedFiles = 1 });
        await ShouldHaveBothAsync([1, 1], [2, 2, 2]);
    }

    [Fact]
    public async Task EditedPhoto_KeepsBoth_WhenLessArrivesThanTheDeviceListed()
    {
        _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", [2, 2, 2], listedSize: 900);

        (await BackUpAsync()).ReplacedFiles.Should().Be(0);

        await ShouldHaveBothAsync([1, 1], [2, 2, 2]);
    }

    [Fact]
    public async Task ReusedNameWithAnotherDate_KeepsBoth_AndSkipsBothLater()
    {
        var older = _phone.Add("IMG_0001.JPG", [1, 1], created: new DateTime(2026, 10, 1));
        await BackUpAsync();
        var newer = _phone.Add("IMG_0001.JPG", [2, 2, 2], created: new DateTime(2026, 10, 2));

        var session = await BackUpAsync();
        var again = await _engine.StartBackupAsync(Device, Settings, [older, newer]);

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = 0 });
        again.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 2 });
        await ShouldHaveBothAsync([1, 1], [2, 2, 2]);
    }

    [Fact]
    public async Task LostDatabase_MakesNoDuplicates()
    {
        _phone.Add("IMG_0001.JPG", [1, 1], created: new DateTime(2026, 10, 1));
        _phone.Add("IMG_0001.JPG", [2, 2], created: new DateTime(2026, 10, 2), folder: "other");
        _phone.Add("IMG_0002.JPG");
        await BackUpAsync();
        string[] before = SavedFiles();
        await ExecuteAsync("DELETE FROM backed_up_files;");

        var session = await BackUpAsync();
        var again = await BackUpAsync();

        before.Should().HaveCount(3);
        SavedFiles().Should().Equal(before);
        session.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 3, IdenticalFiles = 3 });
        again.Should().BeEquivalentTo(new { SkippedFiles = 3, IdenticalFiles = 0 });
        _phone.Transfers.Should().Be(6);
    }

    [Fact]
    public async Task CancelWhileAnEditedPhotoArrives_KeepsTheOldFile()
    {
        _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", [2, 2, 2]);
        _phone.AfterTransfer = _engine.Cancel;

        await FluentActions.Awaiting(BackUpAsync).Should().ThrowAsync<OperationCanceledException>();

        await ShouldHaveOnlyAsync([1, 1]);
        _phone.AfterTransfer = null;
        (await BackUpAsync()).ReplacedFiles.Should().Be(1, "the new version is still missing after a cancelled run");
    }

    [Fact]
    public async Task FailureWhileAnEditedPhotoArrives_KeepsTheOldFile()
    {
        var file = _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", [2, 2, 2]);
        _phone.Errors[file.SourcePath] = "Read error";

        (await BackUpAsync()).FailedFiles.Should().Be(1);

        await ShouldHaveOnlyAsync([1, 1]);
    }

    [Fact]
    public async Task WhileReplacing_ACompleteCopyIsOnRecordAtEveryStep()
    {
        string path = Path.Combine(MonthFolder, "IMG_0001.JPG");
        _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", [2, 2, 2]);
        List<BackupFileRecord> atRecycle = [];
        _database.Bin.OnRecycle = _ =>
        {
            // Both versions must be safe before the old one goes.
            atRecycle = Task.Run(RecordsAsync).Result;
            atRecycle.Should().HaveCount(2).And.OnlyContain(record => new FileInfo(record.DestPath).Length == record.FileSize);
            _engine.Cancel();
            return true;
        };

        // Cancelling this late no longer stops the replacement halfway.
        await _engine.StartBackupAsync(Device, Settings);

        atRecycle.Should().HaveCount(2);
        SavedFiles().Should().Equal("IMG_0001.JPG");
        (await File.ReadAllBytesAsync(path)).Should().Equal(2, 2, 2);
    }

    [Theory]
    [InlineData("INSERT ON backed_up_files WHEN NEW.source_size = 3")]
    [InlineData("INSERT ON backed_up_files WHEN NEW.source_size < 0")]
    [InlineData("DELETE ON backed_up_files")]
    public async Task StoppingInTheMiddleOfAReplacement_LeavesACompleteCopyOnRecord(string stopBefore)
    {
        _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", [2, 2, 2]);
        await ExecuteAsync($"CREATE TRIGGER stop BEFORE {stopBefore} BEGIN SELECT RAISE(ABORT, 'stopped'); END;");

        await FluentActions.Awaiting(BackUpAsync).Should().ThrowAsync<SqliteException>();

        (await RecordsAsync()).Should().Contain(record =>
            File.Exists(record.DestPath) && BackupEngine.ComputeFileHashAsync(record.DestPath, default).Result == record.Sha256Hash);
        await ExecuteAsync("DROP TRIGGER stop;");
        await BackUpAsync();
        (await BackUpAsync()).SkippedFiles.Should().Be(1);
        SavedFiles().Should().ContainSingle("the next runs neither lose nor duplicate the photo");
    }

    private Task<BackupSession> BackUpAsync() => _engine.StartBackupAsync(Device, Settings);

    private string[] SavedFiles() =>
        Directory.GetFiles(Destination, "*", SearchOption.AllDirectories).Select(path => Path.GetFileName(path)).Order().ToArray();

    private Task<List<BackupFileRecord>> RecordsAsync() => _database.Repository.GetFilesAsync(new LibraryQuery(), 0, 100);

    private async Task ShouldHaveBothAsync(byte[] old, byte[] added)
    {
        SavedFiles().Should().Equal("IMG_0001-1.JPG", "IMG_0001.JPG");
        (await File.ReadAllBytesAsync(Path.Combine(MonthFolder, "IMG_0001.JPG"))).Should().Equal(old);
        (await File.ReadAllBytesAsync(Path.Combine(MonthFolder, "IMG_0001-1.JPG"))).Should().Equal(added);
        (await RecordsAsync()).Select(record => Path.GetFileName(record.DestPath)).Should().BeEquivalentTo("IMG_0001.JPG", "IMG_0001-1.JPG");
    }

    private async Task ShouldHaveOnlyAsync(byte[] content)
    {
        SavedFiles().Should().Equal("IMG_0001.JPG");
        (await File.ReadAllBytesAsync(Path.Combine(MonthFolder, "IMG_0001.JPG"))).Should().Equal(content);
        (await RecordsAsync()).Should().ContainSingle().Which.FileSize.Should().Be(content.Length);
        _database.Bin.Files.Should().BeEmpty();
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_database.DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<BackupSession> LastSessionAsync(int skip = 0) => (await _database.Repository.GetBackupHistoryAsync())[skip];

    /// <summary>
    /// A device whose transfers write real files.
    /// </summary>
    private sealed class FakeDevice : IMediaScanner, IFileTransferService
    {
        private readonly List<ScannedFile> _files = [];
        private readonly Dictionary<string, byte[]> _contents = [];

        public Dictionary<string, string> Errors { get; } = [];

        public Action<int>? BeforeTransfer { get; set; }

        public Action? AfterTransfer { get; set; }

        public int? LoseDeviceAfter { get; set; }

        public int Transfers { get; private set; }

        /// <summary>Adds a file, or replaces the one at the same path.</summary>
        public ScannedFile Add(string name, byte[]? content = null, long? listedSize = null, DateTime? created = null, string folder = "DCIM")
        {
            content ??= Guid.NewGuid().ToByteArray();
            var file = new ScannedFile(
                $"/{folder}/{name}", name, listedSize ?? content.Length, created ?? new DateTime(2026, 10, 1, 12, 0, 0), null, MediaTypeHelper.DetermineMediaType(name));
            _files.RemoveAll(existing => existing.SourcePath == file.SourcePath);
            _files.Add(file);
            _contents[file.SourcePath] = content;
            return file;
        }

        public async IAsyncEnumerable<ScannedFile> ScanMediaFilesAsync(
            DeviceInfo device, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var file in _files.ToList())
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return file;
            }
        }

        public Task<int> GetMediaCountAsync(DeviceInfo device, CancellationToken ct = default) => Task.FromResult(_files.Count);

        public Task<bool> IsAccessibleAsync(DeviceInfo device) => Task.FromResult(true);

        public async Task<TransferResult> TransferFileAsync(
            string deviceUdid, string sourcePath, string destinationPath, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            if (Transfers >= LoseDeviceAfter)
            {
                return new TransferResult(false, 0, "Gone", TimeSpan.Zero) { DeviceLost = true };
            }

            Transfers++;
            BeforeTransfer?.Invoke(Transfers);
            ct.ThrowIfCancellationRequested();
            if (Errors.TryGetValue(sourcePath, out string? error))
            {
                return new TransferResult(false, 0, error, TimeSpan.Zero);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            await File.WriteAllBytesAsync(destinationPath, _contents[sourcePath], ct);
            progress?.Report(_contents[sourcePath].Length);
            AfterTransfer?.Invoke();
            return new TransferResult(true, _contents[sourcePath].Length, null, TimeSpan.Zero);
        }
    }
}
