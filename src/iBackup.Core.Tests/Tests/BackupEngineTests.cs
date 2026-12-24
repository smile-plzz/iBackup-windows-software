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
        _phone.Add("IMG_0001.HEIC", SampleFiles.Jpeg, listedSize: 300);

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

        (await _database.IsSavedAsync("other-id", file)).Should().BeTrue();
        (await _database.IsSavedAsync("other-id", similar)).Should().BeFalse();
        (await _database.IsSavedAsync("other-id", file with { CreationDate = file.CreationDate.AddSeconds(1) })).Should().BeFalse();
        (await _database.IsSavedAsync("other-id", file with { FileName = "IMG_0002.JPG" })).Should().BeFalse();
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

        session.Should().BeEquivalentTo(
            new { Status = BackupStatus.Complete, TotalFiles = 2, NewFiles = 1, SkippedFiles = 1, IdenticalFiles = 1, FailedFiles = 0 });
        (await _database.Repository.GetFailuresAsync(session.Id)).Should().BeEmpty();
        _phone.Transfers.Should().Be(2, "nothing is left to try again");
        SavedFiles().Should().Equal("IPTK3421.MP4");
    }

    [Fact]
    public async Task SameFileInTwoPhoneFolders_CountsAsSaved_WhenOnlyTheSecondTryWorks()
    {
        byte[] content = Guid.NewGuid().ToByteArray();
        var first = _phone.Add("IPTK3421.MP4", content, folder: "202612_c");
        var second = _phone.Add("IPTK3421.MP4", content, folder: "202612_b");
        _phone.Errors[first.SourcePath] = _phone.Errors[second.SourcePath] = "Read error";
        _phone.OnReconnect = _phone.Errors.Clear;

        var session = await BackUpAsync();

        session.Should().BeEquivalentTo(new { Status = BackupStatus.Complete, NewFiles = 1, SkippedFiles = 1, FailedFiles = 0 });
        _phone.Transfers.Should().Be(3);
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
        _phone.Add("IMG_0001.JPG", SampleFiles.Jpeg, listedSize: 900);

        (await BackUpAsync()).ReplacedFiles.Should().Be(0);

        await ShouldHaveBothAsync([1, 1], SampleFiles.Jpeg);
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

    [Fact]
    public async Task FailedFile_IsTriedAgainOnANewConnection_AndCountsAsNew()
    {
        var flaky = _phone.Add("IMG_0001.JPG");
        _phone.Add("IMG_0002.JPG");
        _phone.Errors[flaky.SourcePath] = "Read error";
        _phone.OnReconnect = _phone.Errors.Clear;
        var updates = new List<BackupProgress>();
        _engine.ProgressChanged += (_, update) => updates.Add(update);

        var session = await BackUpAsync();

        session.Should().BeEquivalentTo(new { Status = BackupStatus.Complete, TotalFiles = 2, NewFiles = 2, FailedFiles = 0, TotalBytes = 32L });
        (await _database.Repository.GetFailuresAsync(session.Id)).Should().BeEmpty();
        _phone.Log.Should().Equal("IMG_0001.JPG", "IMG_0002.JPG", "reconnect", "IMG_0001.JPG");

        var copying = updates.Where(update => !update.IsScanning).ToList();
        copying.Select(update => update.FilesCompleted).Should().BeInAscendingOrder();
        copying.Select(update => update.BytesCompleted).Should().BeInAscendingOrder();
        copying.First(update => update.IsRetrying).Should().BeEquivalentTo(new { FilesCompleted = 1, BytesCompleted = 16L });
        copying[^1].Should().BeEquivalentTo(new { FilesCompleted = 2, BytesCompleted = 32L, IsRetrying = false });
    }

    [Fact]
    public async Task NothingFailed_DoesNotReconnect_AndUsesOneConnection()
    {
        _phone.Add("IMG_0001.JPG");
        _phone.Add("IMG_0002.JPG");

        await BackUpAsync();

        _phone.Log.Should().Equal("IMG_0001.JPG", "IMG_0002.JPG");
        _phone.TransfersWithoutConnection.Should().Be(0);
        _phone.OpenConnections.Should().Be(0, "the connection is released when the backup ends");
    }

    [Fact]
    public async Task HopelessFiles_AreNotAllTriedTwice()
    {
        for (int i = 0; i < 100; i++)
        {
            _phone.Add($"IMG_E{i:D4}.JPG", content: [], listedSize: 100);
            _phone.Errors[_phone.Add($"IMG_{i:D4}.JPG").SourcePath] = "Read error";
        }

        var good = _phone.Add("IMG_9999.JPG");

        var session = await BackUpAsync();
        var failures = await _database.Repository.GetFailuresAsync(session.Id);

        session.Should().BeEquivalentTo(new { Status = BackupStatus.Partial, TotalFiles = 201, NewFiles = 1, FailedFiles = 200 });
        failures.Select(failure => failure.File.FileName).Should().OnlyHaveUniqueItems().And.HaveCount(200).And.NotContain(good.FileName);
        _phone.Transfers.Should().Be(201 + 20, "each kind of failure gets ten more tries");
        _phone.Log.SkipWhile(entry => entry != "reconnect").Skip(1).Take(10).Should().OnlyContain(
            name => !name.StartsWith("IMG_E"), "an empty file can make the next one fail, so empty files come last");
    }

    [Fact]
    public async Task RetryLimit_StartsAgainAfterASuccess()
    {
        for (int i = 0; i < 30; i++)
        {
            _phone.Errors[_phone.Add($"IMG_{i:D4}.JPG").SourcePath] = "Read error";
        }

        _phone.OnReconnect = () =>
        {
            foreach (string path in _phone.Errors.Keys.Where((_, index) => index % 10 == 9).ToList())
            {
                _phone.Errors.Remove(path);
            }
        };

        var session = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 3, FailedFiles = 27 });
        _phone.Transfers.Should().Be(60);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppingDuringTheSecondTry_StillRecordsTheFailures(bool unplugged)
    {
        _phone.Errors[_phone.Add("IMG_0001.JPG").SourcePath] = "Read error";
        _phone.Errors[_phone.Add("IMG_0002.JPG").SourcePath] = "Read error";
        _phone.Add("IMG_0003.JPG");
        if (unplugged)
        {
            _phone.IsAttached = false;
        }
        else
        {
            _phone.OnReconnect = _engine.Cancel;
        }

        await FluentActions.Awaiting(BackUpAsync).Should().ThrowAsync<Exception>();

        var session = await LastSessionAsync();
        session.Should().BeEquivalentTo(new
        {
            Status = unplugged ? BackupStatus.Partial : BackupStatus.Cancelled,
            NewFiles = 1,
            FailedFiles = 2,
            ErrorMessage = unplugged ? DeviceErrors.Disconnected : null
        });
        (await _database.Repository.GetFailuresAsync(session.Id)).Should().HaveCount(2);
        _phone.OpenConnections.Should().Be(0);
    }

    [Fact]
    public async Task FullDriveDuringTheSecondTry_StopsTheBackup()
    {
        _phone.Errors[_phone.Add("IMG_0001.JPG").SourcePath] = "Disk error";
        _phone.OnReconnect = () => _freeSpace = 0;

        await FluentActions.Awaiting(BackUpAsync).Should().ThrowAsync<InsufficientSpaceException>();

        (await LastSessionAsync()).FailedFiles.Should().Be(1);
    }

    [Fact]
    public async Task CutOffFile_IsNotKept_AndTheReasonIsInTheHistory()
    {
        var file = _phone.Add("IMG_0001.JPG", SampleFiles.Jpeg[..^2], listedSize: 5000);

        var session = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 0, FailedFiles = 1 });
        _phone.Transfers.Should().Be(2);
        SavedFiles().Should().BeEmpty();
        (await _database.Repository.GetFailuresAsync(session.Id)).Should().ContainSingle().Which.Reason.Should().Contain("Only 498 B of 4.9 KB arrived").And.Contain("Keep Originals");
        (await _database.IsSavedAsync(Device.Udid, file)).Should().BeFalse();
    }

    [Fact]
    public async Task ShortFile_ThatArrivesCompleteTheSecondTime_IsKept()
    {
        byte[] whole = [.. Enumerable.Repeat((byte)7, 50)];
        var file = _phone.Add("IMG_0001.GIF", whole[..20], listedSize: 50);
        _phone.OnReconnect = () => _phone.SetContent(file, whole);

        (await BackUpAsync()).Should().BeEquivalentTo(new { Status = BackupStatus.Complete, NewFiles = 1, TotalBytes = 50L });
    }

    [Fact]
    public async Task ConvertedFile_ThatIsSmallerTwice_IsKeptWhenComplete()
    {
        _phone.Add("IMG_0001.HEIC", SampleFiles.Jpeg, listedSize: 5000);

        var first = await BackUpAsync();
        var second = await BackUpAsync();

        first.Should().BeEquivalentTo(new { Status = BackupStatus.Complete, NewFiles = 1, FailedFiles = 0 });
        second.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1 });
        _phone.Transfers.Should().Be(2);
    }

    [Fact]
    public async Task ShortFile_WithAnotherLengthEachTime_IsNotKept()
    {
        var file = _phone.Add("IMG_0001.JPG", SampleFiles.Jpeg, listedSize: 5000);
        _phone.OnReconnect = () => _phone.SetContent(file, [.. SampleFiles.Jpeg, 0]);

        (await BackUpAsync()).FailedFiles.Should().Be(1);
    }

    [Fact]
    public async Task EditFile_IsCopiedBesideItsPhoto_AndIsNotListedAsAPhoto()
    {
        _phone.Add("IMG_0001.HEIC", edits: [("IMG_0001.AAE", [1]), ("IMG_O0001.AAE", [2, 2])]);

        var preview = await _engine.PreviewAsync(Device);
        var first = await BackUpAsync();
        var second = await BackUpAsync();

        preview.Should().ContainSingle();
        first.Should().BeEquivalentTo(new { TotalFiles = 3, NewFiles = 3 });
        second.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 3 });
        SavedFiles().Should().Equal("IMG_0001.AAE", "IMG_0001.HEIC", "IMG_O0001.AAE");
        (await RecordsAsync()).Should().ContainSingle().Which.FileName.Should().Be("IMG_0001.HEIC");
        (await _database.Repository.GetStatsAsync()).TotalBackedUpFiles.Should().Be(1);
        (await _database.Repository.GetFilesAsync(new LibraryQuery { IncludeEditFiles = true }, 0, 10)).Should().HaveCount(3);
    }

    [Fact]
    public async Task EditFile_TakesTheNumberedNameAndFolderOfItsPhoto()
    {
        _phone.Add("IMG_0001.JPG", created: new DateTime(2026, 10, 1), folder: "a", edits: [("IMG_0001.AAE", [1])]);
        _phone.Add("IMG_0001.JPG", created: new DateTime(2026, 10, 2), folder: "b", edits: [("IMG_0001.AAE", [2])]);
        var settings = Settings;
        settings.Rules.FileNamePattern = "{yyyy}_{name}";

        await _engine.StartBackupAsync(Device, settings);

        SavedFiles().Should().Equal("2026_IMG_0001-1.AAE", "2026_IMG_0001-1.JPG", "2026_IMG_0001.AAE", "2026_IMG_0001.JPG");
        (await File.ReadAllBytesAsync(Path.Combine(MonthFolder, "2026_IMG_0001-1.AAE"))).Should().Equal(2);
    }

    [Fact]
    public async Task EditFile_AddedLater_GoesBesideThePhotoCopiedBefore()
    {
        byte[] photo = Guid.NewGuid().ToByteArray();
        _phone.Add("IMG_0001.JPG", photo);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", photo, edits: [("IMG_0001.AAE", [1])]);
        var settings = Settings;
        settings.Rules.OrganizationMode = FileOrganizationMode.Flat;

        var session = await _engine.StartBackupAsync(Device, settings);

        session.Should().BeEquivalentTo(new { NewFiles = 1, SkippedFiles = 1 });
        File.Exists(Path.Combine(MonthFolder, "IMG_0001.AAE")).Should().BeTrue();
    }

    [Fact]
    public async Task EditFiles_WithTheSameContent_StayWithTheirOwnPhotos()
    {
        _phone.Add("IMG_0001.JPG", edits: [("IMG_0001.AAE", [1])]);
        _phone.Add("IMG_0002.JPG", edits: [("IMG_0002.AAE", [1])]);
        await BackUpAsync();
        await ExecuteAsync("DELETE FROM backed_up_files;");

        var again = await BackUpAsync();

        SavedFiles().Should().Equal("IMG_0001.AAE", "IMG_0001.JPG", "IMG_0002.AAE", "IMG_0002.JPG");
        again.Should().BeEquivalentTo(new { NewFiles = 0, IdenticalFiles = 4 });
    }

    [Fact]
    public async Task ChangedEditFile_ReplacesTheOldOne()
    {
        byte[] photo = Guid.NewGuid().ToByteArray();
        _phone.Add("IMG_0001.JPG", photo, edits: [("IMG_0001.AAE", [1])]);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", photo, edits: [("IMG_0001.AAE", [2, 2])]);

        var session = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = 1, SkippedFiles = 1 });
        (await File.ReadAllBytesAsync(Path.Combine(MonthFolder, "IMG_0001.AAE"))).Should().Equal(2, 2);
        SavedFiles().Should().Equal("IMG_0001.AAE", "IMG_0001.JPG");
    }

    [Fact]
    public async Task EditFile_FollowsTheChoiceForItsPhoto()
    {
        _phone.Add("IMG_0001.JPG", edits: [("IMG_0001.AAE", [1])]);
        _phone.Add("IMG_0002.MOV", edits: [("IMG_0002.AAE", [2])]);
        var settings = Settings;
        settings.Rules.IncludePhotos = false;

        await _engine.StartBackupAsync(Device, settings);

        SavedFiles().Should().Equal("IMG_0002.AAE", "IMG_0002.MOV");
    }

    [Fact]
    public async Task FailedEditFile_TriedFromTheHistory_StillGoesBesideItsPhoto()
    {
        var photo = _phone.Add("IMG_0001.JPG", edits: [("IMG_0001.AAE", [1])]);
        _phone.Errors[photo.EditFiles[0].SourcePath] = "Read error";
        var session = await BackUpAsync();
        var failures = await _database.Repository.GetFailuresAsync(session.Id);
        _phone.Errors.Clear();
        var settings = Settings;
        settings.Rules.OrganizationMode = FileOrganizationMode.Flat;

        await _engine.StartBackupAsync(Device, settings, failures.Select(failure => failure.File).ToList());

        failures.Should().ContainSingle().Which.File.MediaType.Should().Be(MediaType.EditFile);
        File.Exists(Path.Combine(MonthFolder, "IMG_0001.AAE")).Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task ListedSizeZero_IsAFailure_WhenTheFileIsEmptyOrCutOff(int received)
    {
        _phone.Add("IMG_0001.JPG", SampleFiles.Jpeg);
        await BackUpAsync();
        var broken = _phone.Add("IMG_0001.JPG", SampleFiles.Jpeg[..received], listedSize: 0);

        // Without a date too, as when the phone could not describe the file.
        _phone.Add("IMG_0002.JPG", SampleFiles.Jpeg[..received], listedSize: 0, created: DateTime.UnixEpoch);

        var session = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 0, ReplacedFiles = 0, FailedFiles = 2 });
        await ShouldHaveOnlyAsync(SampleFiles.Jpeg);
        (await _database.Repository.FindCopiesAsync(Device.Udid, broken)).Should().BeEmpty();
    }

    [Fact]
    public async Task ListedSizeZero_IsKeptWhenComplete_ButReplacesNothing()
    {
        _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", SampleFiles.Jpeg, listedSize: 0);

        var session = await BackUpAsync();
        var again = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = 0 });
        again.SkippedFiles.Should().Be(1);
        await ShouldHaveBothAsync([1, 1], SampleFiles.Jpeg);
    }

    [Theory]
    [InlineData("IMG_0001.JPG")]
    [InlineData("IMG_0001.HEIC")]
    public async Task FileLargerThanListed_IsAFailure_WhenItIsNotComplete(string name)
    {
        byte[] good = [1, 1];
        _phone.Add(name, good);
        await BackUpAsync();
        var file = _phone.Add(name, name.EndsWith("JPG") ? SampleFiles.Jpeg[..^2] : new byte[500], listedSize: 300);

        var session = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 0, FailedFiles = 1 });
        (await _database.Repository.GetFailuresAsync(session.Id)).Should().ContainSingle().Which.Reason.Should().NotBeEmpty();
        SavedFiles().Should().Equal(name);
        _database.Bin.Files.Should().BeEmpty();
        (await _database.Repository.FindCopiesAsync(Device.Udid, file)).Should().BeEmpty();
    }

    [Fact]
    public async Task FileLargerThanListed_ThatCannotBeJudged_IsKeptBesideTheOldOne()
    {
        _phone.Add("IMG_0001.GIF", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.GIF", new byte[500], listedSize: 300);

        var session = await BackUpAsync();
        var again = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = 0, FailedFiles = 0 });
        again.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1 });
        SavedFiles().Should().Equal("IMG_0001-1.GIF", "IMG_0001.GIF");
    }

    [Fact]
    public async Task ConvertedFile_LargerThanListed_ReplacesTheOldOne()
    {
        _phone.Add("IMG_0001.HEIC", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.HEIC", SampleFiles.Jpeg, listedSize: 300);

        (await BackUpAsync()).ReplacedFiles.Should().Be(1);

        SavedFiles().Should().Equal("IMG_0001.HEIC");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CutOffCopyFromAnOlderRelease_IsRepaired_AndTheBadFileIsRecycledOrKept(bool hasBin)
    {
        _phone.Add("IMG_0001.JPG", SampleFiles.Jpeg);
        await RecordOldCopyAsync("IMG_0001.JPG", SampleFiles.Jpeg[..100], listedSize: SampleFiles.Jpeg.Length);
        _database.Bin.OnRecycle = _ => hasBin;

        var session = await BackUpAsync();
        var again = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = hasBin ? 1 : 0, FailedFiles = 0 });
        again.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1 });
        SavedFiles().Should().Equal(hasBin ? ["IMG_0001.JPG"] : ["IMG_0001-1.JPG", "IMG_0001.JPG"]);
        (await RecordsAsync()).Should().ContainSingle().Which.FileSize.Should().Be(SampleFiles.Jpeg.Length);
        (await File.ReadAllBytesAsync((await RecordsAsync())[0].DestPath)).Should().Equal(SampleFiles.Jpeg);
    }

    [Theory]
    [InlineData("INSERT ON backed_up_files WHEN NEW.source_size < 0")]
    [InlineData("DELETE ON backed_up_files")]
    public async Task StoppingInTheMiddleOfARepair_LeavesTheCompleteCopyOnRecord(string stopBefore)
    {
        // The good file has the same listed size as the bad one, so both use the same record.
        _phone.Add("IMG_0001.JPG", SampleFiles.Jpeg);
        await RecordOldCopyAsync("IMG_0001.JPG", SampleFiles.Jpeg[..100], listedSize: SampleFiles.Jpeg.Length);
        await ExecuteAsync($"CREATE TRIGGER stop BEFORE {stopBefore} BEGIN SELECT RAISE(ABORT, 'stopped'); END;");

        await FluentActions.Awaiting(BackUpAsync).Should().ThrowAsync<SqliteException>();

        (await RecordsAsync()).Should().Contain(record => File.Exists(record.DestPath) && new FileInfo(record.DestPath).Length == SampleFiles.Jpeg.Length);
        await ExecuteAsync("DROP TRIGGER stop;");
        await BackUpAsync();
        (await BackUpAsync()).SkippedFiles.Should().Be(1);
        SavedFiles().Should().ContainSingle();
    }

    [Fact]
    public async Task ConvertedCopyFromAnOlderRelease_IsCheckedOnce_AndNotCopiedAgain()
    {
        _phone.Add("IMG_0001.HEIC", SampleFiles.Jpeg, listedSize: 5000);
        string path = await RecordOldCopyAsync("IMG_0001.HEIC", SampleFiles.Jpeg, listedSize: 5000);

        (await BackUpAsync()).Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1 });

        // The file is not opened again, so a program that uses it does not matter now.
        await using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            (await BackUpAsync()).Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1 });
        }

        _phone.Transfers.Should().Be(0);
    }

    [Fact]
    public async Task DriveUnpluggedDuringAReplacement_IsNotTakenForRecycled()
    {
        _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", [2, 2, 2]);
        string away = Destination + "-unplugged";
        _database.Bin.OnRecycle = _ =>
        {
            Directory.Move(Destination, away);
            return false;
        };

        var session = await BackUpAsync();
        Directory.Move(away, Destination);

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = 0 });
        await ShouldHaveBothAsync([1, 1], [2, 2, 2]);
    }

    [Theory]
    [InlineData("IMG_0001.JPG", 3, 4, -1, false)] // Older than the saved one.
    [InlineData("IMG_0001.JPG", 3, 4, 1, true)]
    [InlineData("IMG_0001.JPG", 3, 4, null, true)]
    [InlineData("IMG_0001.JPG", 3, 2, 0, false)] // Smaller: it may be the optimized version that iOS keeps for iCloud photos.
    [InlineData("IMG_0001.JPG", 3, 2, null, false)]
    [InlineData("IMG_0001.JPG", 3, 2, 1, true)]
    [InlineData("ABCE1234.JPG", 3, 2, 0, false)] // The E belongs to the random name.
    [InlineData("IMG_E0001.JPG", 3, 2, 0, true)] // iOS writes edited pictures again.
    [InlineData("CFQVE5322.JPG", 3, 2, null, true)]
    [InlineData("IMG_E0001.JPG", 3, 2, -1, false)]
    public async Task OlderOrSmallerVersion_ReplacesOnlyWhenItIsReallyNewer(string name, int oldSize, int newSize, int? newerBy, bool isReplaced)
    {
        var date = new DateTime(2026, 10, 1, 12, 0, 0);
        _phone.Add(name, new byte[oldSize], modified: date);
        await BackUpAsync();
        _phone.Add(name, new byte[newSize], modified: newerBy is { } hours ? date.AddHours(hours) : null);

        var session = await BackUpAsync();
        var again = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = isReplaced ? 1 : 0 });
        again.SkippedFiles.Should().Be(1);
        SavedFiles().Should().HaveCount(isReplaced ? 1 : 2);
    }

    [Fact]
    public async Task FileWithoutDate_IsCopied_WhenItsSizeDiffersFromTheOneOnRecord()
    {
        _phone.Add("IMG_0001.JPG", [1, 1]);
        _phone.Add("IMG_0002.JPG", [1, 2], created: DateTime.UnixEpoch);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", [3, 3, 3], created: DateTime.UnixEpoch);
        _phone.Add("IMG_0002.JPG", [4, 4, 4], created: DateTime.UnixEpoch);

        (await BackUpAsync()).Should().BeEquivalentTo(new { NewFiles = 2, ReplacedFiles = 0, SkippedFiles = 0 });
        (await BackUpAsync()).SkippedFiles.Should().Be(2);
    }

    [Fact]
    public async Task ChangedEditFile_WithTheSameSize_ReplacesTheOldOne()
    {
        byte[] photo = Guid.NewGuid().ToByteArray();
        var date = new DateTime(2026, 10, 1, 12, 0, 0);
        _phone.Add("IMG_0001.JPG", photo, edits: [("IMG_0001.AAE", [1, 1])], modified: date);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", photo, edits: [("IMG_0001.AAE", [2, 2])], modified: date.AddDays(1));

        var session = await BackUpAsync();
        var again = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = 1, SkippedFiles = 1 });
        again.SkippedFiles.Should().Be(2);
        SavedFiles().Should().Equal("IMG_0001.AAE", "IMG_0001.JPG");
        (await File.ReadAllBytesAsync(Path.Combine(MonthFolder, "IMG_0001.AAE"))).Should().Equal(2, 2);
    }

    [Fact]
    public async Task EditFile_GoesToTheCurrentFolder_WhenTheDriveOfItsPhotoIsGone()
    {
        byte[] photo = Guid.NewGuid().ToByteArray();
        _phone.Add("IMG_0001.JPG", photo);
        await BackUpAsync();
        await MoveRecordsToMissingDriveAsync();
        _phone.Add("IMG_0001.JPG", photo, edits: [("IMG_0001.AAE", [1])]);

        var session = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, SkippedFiles = 1, FailedFiles = 0 });
        File.Exists(Path.Combine(MonthFolder, "IMG_0001.AAE")).Should().BeTrue();
    }

    [Fact]
    public async Task EditFile_StaysAwayFromAnOlderPhoto_ThatHadTheSamePath()
    {
        _phone.Add("IMG_0001.JPG", created: new DateTime(2026, 10, 1));
        await BackUpAsync();
        var newer = _phone.Add("IMG_0001.JPG", created: new DateTime(2026, 10, 2), edits: [("IMG_0001.AAE", [1])]);
        _phone.Errors[newer.SourcePath] = "Read error";

        await BackUpAsync();
        SavedFiles().Should().Equal("IMG_0001-1.AAE", "IMG_0001.JPG");

        _phone.Errors.Clear();
        await BackUpAsync();
        SavedFiles().Should().Equal("IMG_0001-1.AAE", "IMG_0001-1.JPG", "IMG_0001.JPG");
    }

    [Fact]
    public async Task EditFile_AddedLater_GoesBesideThePhotoSavedUnderAnotherDeviceId()
    {
        byte[] photo = Guid.NewGuid().ToByteArray();
        _phone.Add("IMG_0001.JPG", photo);
        await BackUpAsync();
        _phone.Add("IMG_0001.JPG", photo, edits: [("IMG_0001.AAE", [1])]);

        await _engine.StartBackupAsync(Device with { Udid = "other-id" }, Settings);

        SavedFiles().Should().Equal("IMG_0001.AAE", "IMG_0001.JPG");
    }

    [Fact]
    public async Task LostDatabase_MakesNoDuplicates_WhenANumberIsMissing()
    {
        var photos = Enumerable.Range(1, 3)
            .Select(day => _phone.Add("IMG_0001.JPG", [(byte)day, 0], created: new DateTime(2026, 10, day), folder: "folder" + day))
            .ToList();
        await BackUpAsync();
        File.Delete(Path.Combine(MonthFolder, "IMG_0001-1.JPG"));
        await ExecuteAsync("DELETE FROM backed_up_files;");

        var session = await _engine.StartBackupAsync(Device, Settings, [photos[2], photos[0]]);

        session.Should().BeEquivalentTo(new { NewFiles = 0, IdenticalFiles = 2 });
        SavedFiles().Should().Equal("IMG_0001-2.JPG", "IMG_0001.JPG");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingRecord_IsKeptForRelinking_UntilThePhotoIsCopiedAgain(bool hasNewVersion)
    {
        var photo = _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        string path = Path.Combine(MonthFolder, "IMG_0001.JPG");
        File.Delete(path);
        await _database.Repository.MarkMissingAsync(path);

        await _database.Repository.CleanupPartialRecordsAsync(Device.Udid);
        (await _database.Repository.GetRecordsAsync(includeMissing: true)).Should().ContainSingle("a search for moved files needs it");
        (await _database.IsSavedAsync(Device.Udid, photo)).Should().BeFalse();

        if (hasNewVersion)
        {
            _phone.Add("IMG_0001.JPG", [2, 2, 2]);
        }

        (await BackUpAsync()).NewFiles.Should().Be(1);
        (await _database.Repository.GetRecordsAsync(includeMissing: true)).Should().ContainSingle(
            "an old record must not come back as a second photo").Which.Status.Should().Be(BackupStatus.Complete);
    }

    [Fact]
    public async Task MissingRecordOfAnotherDeviceId_IsGone_OnceThePhotoIsCopiedAgain()
    {
        _phone.Add("IMG_0001.JPG", [1, 1]);
        await BackUpAsync();
        string path = Path.Combine(MonthFolder, "IMG_0001.JPG");
        File.Delete(path);
        await _database.Repository.MarkMissingAsync(path);

        await _engine.StartBackupAsync(Device with { Udid = "other-id" }, Settings);

        (await _database.Repository.GetRecordsAsync(includeMissing: true)).Should().ContainSingle().Which.DeviceUdid.Should().Be("other-id");
    }

    [Fact]
    public async Task CopiesOnAMissingDrive_AreCounted_AndCopiedAgainOnlyOnRequest()
    {
        _phone.Add("IMG_0001.JPG");
        _phone.Add("IMG_0002.JPG");
        await BackUpAsync();
        await MoveRecordsToMissingDriveAsync();
        _phone.Add("IMG_0003.JPG");
        var verifier = new BackupVerifier(_database.Repository, NullLogger<BackupVerifier>.Instance);

        var session = await BackUpAsync();
        var report = await verifier.VerifyAsync();
        await verifier.MarkMissingAsync(report.Missing);
        var untouched = await BackUpAsync();
        await verifier.MarkMissingAsync(report.Unavailable);
        var again = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, SkippedFiles = 2, UnreachableFiles = 2 });
        (await LastSessionAsync(skip: 2)).UnreachableFiles.Should().Be(2);
        report.Unavailable.Should().HaveCount(2);
        untouched.Should().BeEquivalentTo(new { NewFiles = 0, UnreachableFiles = 2 });
        again.Should().BeEquivalentTo(new { NewFiles = 2, SkippedFiles = 1, UnreachableFiles = 0 });
        SavedFiles().Should().Equal("IMG_0001.JPG", "IMG_0002.JPG", "IMG_0003.JPG");
    }

    [Fact]
    public async Task DeletedCopy_IsNotCountedAsBeingOnThePc()
    {
        _phone.Add("IMG_0001.JPG");
        await BackUpAsync();
        File.Delete(Path.Combine(MonthFolder, "IMG_0001.JPG"));

        (await BackUpAsync()).Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1, UnreachableFiles = 1 });
    }

    [Theory]
    [InlineData("IMG_0001.GIF")]
    [InlineData("IMG_0001.DNG")]
    [InlineData("IMG_0001.MOV")]
    public async Task ListedSizeZero_IsKept_WhenAFileThatCannotBeJudgedArrivesTwice(string name)
    {
        // The data of this video runs until the end of the file, so its size says nothing.
        byte[] content = name.EndsWith("MOV") ? [.. SampleFiles.Box("ftyp", 12), .. SampleFiles.Box("moov", 60), 0, 0, 0, 0, .. "mdat"u8, .. new byte[100]] : new byte[500];
        _phone.Add(name, [1, 1]);
        await BackUpAsync();
        _phone.Add(name, content, listedSize: 0);

        var session = await BackUpAsync();
        var again = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = 0, FailedFiles = 0 });
        again.SkippedFiles.Should().Be(1);
        SavedFiles().Should().HaveCount(2);
        _phone.Transfers.Should().Be(3);
    }

    [Fact]
    public async Task ListedSizeZero_IsAFailure_WhenAFileThatCannotBeJudgedArrivesWithTwoLengths()
    {
        var file = _phone.Add("IMG_0001.GIF", new byte[500], listedSize: 0);
        _phone.OnReconnect = () => _phone.SetContent(file, new byte[400]);

        (await BackUpAsync()).Should().BeEquivalentTo(new { NewFiles = 0, FailedFiles = 1 });

        SavedFiles().Should().BeEmpty();
    }

    [Fact]
    public async Task FileWithoutDateAndSize_IsNotRecognizedByThePathOfADatedPhoto()
    {
        _phone.Add("IMG_0001.JPG", SampleFiles.Jpeg);
        await BackUpAsync();
        byte[] other = [.. SampleFiles.Jpeg, 0];
        _phone.Add("IMG_0001.JPG", other, listedSize: 0, created: DateTime.UnixEpoch);

        (await BackUpAsync()).NewFiles.Should().Be(1, "iOS gives the same path to different photos over time");
        (await BackUpAsync()).Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1 });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CutOffCopyFromAnOlderRelease_IsNotProvenByAnotherFileInItsPlace(bool hasHash)
    {
        _phone.Add("IMG_0001.JPG", SampleFiles.Jpeg, listedSize: SampleFiles.Jpeg.Length);
        int recorded = hasHash ? SampleFiles.Png.Length : 100;
        string path = await RecordOldCopyAsync(
            "IMG_0001.JPG", new byte[recorded], listedSize: SampleFiles.Jpeg.Length, hash: hasHash ? "of the cut off file" : null);
        await File.WriteAllBytesAsync(path, SampleFiles.Png);

        var session = await BackUpAsync();

        session.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = 0 });
        SavedFiles().Should().Equal("IMG_0001-1.JPG", "IMG_0001.JPG");
        (await File.ReadAllBytesAsync(path)).Should().Equal(SampleFiles.Png);
    }

    [Fact]
    public async Task EmptyFileOnThePc_IsNotSaved_AndIsReplacedByTheRepeatedCopy()
    {
        byte[] content = [1, 2, 3];
        _phone.Add("IMG_0001.JPG", content);
        await BackUpAsync();
        await File.WriteAllBytesAsync(Path.Combine(MonthFolder, "IMG_0001.JPG"), []);

        var session = await BackUpAsync();
        var again = await BackUpAsync();

        session.NewFiles.Should().Be(1);
        again.Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1 });
        SavedFiles().Should().Equal("IMG_0001.JPG");
        (await File.ReadAllBytesAsync(Path.Combine(MonthFolder, "IMG_0001.JPG"))).Should().Equal(content);
    }

    [Fact]
    public async Task EditedFileOnThePc_IsCopiedAgainOnlyOnRequest_AndIsNeverReplaced()
    {
        _phone.Add("IMG_0001.JPG", [1, 2, 3]);
        await BackUpAsync();
        string path = Path.Combine(MonthFolder, "IMG_0001.JPG");
        await File.WriteAllBytesAsync(path, [9]);
        var verifier = new BackupVerifier(_database.Repository, NullLogger<BackupVerifier>.Instance);

        (await BackUpAsync()).Should().BeEquivalentTo(new { NewFiles = 0, SkippedFiles = 1 });
        var report = await verifier.VerifyAsync();
        await verifier.MarkMissingAsync(report.Changed);
        var again = await BackUpAsync();

        report.Shorter.Should().ContainSingle();
        again.Should().BeEquivalentTo(new { NewFiles = 1, ReplacedFiles = 0 });
        (await File.ReadAllBytesAsync(path)).Should().Equal(9);
        (await File.ReadAllBytesAsync(Path.Combine(MonthFolder, "IMG_0001-1.JPG"))).Should().Equal(1, 2, 3);
        _database.Bin.Files.Should().BeEmpty();
    }

    /// <summary>Removes the backup folder, and makes all records point to a drive that is not connected.</summary>
    private Task MoveRecordsToMissingDriveAsync()
    {
        char drive = Enumerable.Range('D', 23).Select(letter => (char)letter).Last(letter => !Directory.Exists(letter + @":\"));
        Directory.Delete(Destination, recursive: true);
        return ExecuteAsync($"UPDATE backed_up_files SET dest_path = '{drive}' || substr(dest_path, 2);");
    }

    /// <summary>Leaves a file and a record as version 0.3.0 did, which kept incomplete files.</summary>
    private async Task<string> RecordOldCopyAsync(string name, byte[] content, long listedSize, string? hash = null)
    {
        string path = Path.Combine(MonthFolder, name);
        Directory.CreateDirectory(MonthFolder);
        await File.WriteAllBytesAsync(path, content);
        await _database.Repository.RecordBackupAsync(new BackupFileRecord
        {
            DeviceUdid = Device.Udid,
            SourcePath = "/DCIM/" + name,
            DestPath = path,
            FileName = name,
            FileSize = content.Length,
            SourceSize = listedSize,
            CreationDate = new DateTime(2026, 10, 1, 12, 0, 0),
            BackupDate = DateTime.UtcNow,
            Sha256Hash = hash,
            SessionId = 0
        });
        return path;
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

        public bool IsAttached { get; set; } = true;

        public Action? OnReconnect { get; set; }

        /// <summary>Gets the names of the files in the order they were asked for, and each reconnection.</summary>
        public List<string> Log { get; } = [];

        public int OpenConnections { get; private set; }

        public int TransfersWithoutConnection { get; private set; }

        /// <summary>Adds a file, or replaces the one at the same path.</summary>
        public ScannedFile Add(
            string name,
            byte[]? content = null,
            long? listedSize = null,
            DateTime? created = null,
            string folder = "DCIM",
            (string Name, byte[] Content)[]? edits = null,
            DateTime? modified = null)
        {
            content ??= Guid.NewGuid().ToByteArray();
            var file = Describe(name, listedSize ?? content.Length);
            if (edits != null)
            {
                file = file with { EditFiles = edits.Select(edit => Describe(edit.Name, edit.Content.Length)).ToList() };
                foreach (var (edit, described) in edits.Zip(file.EditFiles))
                {
                    _contents[described.SourcePath] = edit.Content;
                }
            }

            _files.RemoveAll(existing => existing.SourcePath == file.SourcePath);
            _files.Add(file);
            _contents[file.SourcePath] = content;
            return file;

            ScannedFile Describe(string fileName, long size) => new(
                $"/{folder}/{fileName}", fileName, size, created ?? new DateTime(2026, 10, 1, 12, 0, 0), modified, MediaTypeHelper.DetermineMediaType(fileName));
        }

        public void SetContent(ScannedFile file, byte[] content) => _contents[file.SourcePath] = content;

        public IDisposable KeepConnected(string deviceUdid)
        {
            OpenConnections++;
            return new Connection(() => OpenConnections--);
        }

        public Task<bool> ReconnectAsync(string deviceUdid, CancellationToken ct = default)
        {
            Log.Add("reconnect");
            OnReconnect?.Invoke();
            return Task.FromResult(IsAttached);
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
            Log.Add(sourcePath.Split('/')[^1]);
            TransfersWithoutConnection += OpenConnections == 0 ? 1 : 0;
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

        private sealed class Connection(Action onDispose) : IDisposable
        {
            public void Dispose() => onDispose();
        }
    }
}
