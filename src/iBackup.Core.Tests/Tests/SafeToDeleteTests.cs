namespace iBackup.Core.Tests.Tests;

using FluentAssertions;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

[Collection(DatabaseCollection.Name)]
public sealed class SafeToDeleteTests : IAsyncLifetime
{
    private readonly TestDatabase _database = new();
    private SavedFiles _files = null!;
    private SafeToDeleteChecker _checker = null!;

    public async Task InitializeAsync()
    {
        await _database.Repository.InitializeAsync();
        _files = new SavedFiles(_database);
        _checker = new SafeToDeleteChecker(_database.Repository, NullLogger<SafeToDeleteChecker>.Instance);
    }

    public Task DisposeAsync()
    {
        _database.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task OnlyFilesWithACheckedAndCompleteCopy_AreSafe()
    {
        var good = await _files.AddAsync("good.jpg", "good");
        var converted = await AddBytesAsync("converted.heic", SampleFiles.Jpeg, listedSize: 9);
        var missing = await _files.AddAsync("missing.jpg", "x");
        File.Delete(missing.DestPath);
        var changed = await _files.AddAsync("changed.jpg", "before");
        await File.WriteAllTextAsync(changed.DestPath, "BEFORE");
        var noHash = await _files.AddAsync("nohash.jpg", "x", withHash: false);
        var smaller = await _files.AddAsync("smaller.jpg", "cut", listedSize: 100);
        var offline = await _files.AddAsync("offline.jpg", "x");
        offline.DestPath = Enumerable.Range('D', 23).Select(letter => $"{(char)letter}:\\").Last(root => !Directory.Exists(root)) + "offline.jpg";
        await _database.Repository.RecordBackupAsync(offline);
        var never = new ScannedFile("/DCIM/never.jpg", "never.jpg", 5, SavedFiles.Taken, null, MediaType.Photo);

        var items = await CheckAsync(
            Listed(good), Listed(converted), Listed(missing), Listed(changed), Listed(noHash), Listed(smaller), Listed(offline), never);

        items.Select(item => (item.File.FileName, item.Reason)).Should().Equal(
            ("good.jpg", null),
            ("converted.heic", null),
            ("missing.jpg", NotSafeReason.CopyMissing),
            ("changed.jpg", NotSafeReason.CopyChanged),
            ("nohash.jpg", NotSafeReason.NoFingerprint),
            ("smaller.jpg", NotSafeReason.CopySmaller),
            ("offline.jpg", NotSafeReason.DriveNotConnected),
            ("never.jpg", NotSafeReason.NotSaved));
    }

    [Fact]
    public async Task NewVersionOnThePhone_IsNotSafe()
    {
        var saved = await _files.AddAsync("IMG_0001.JPG", "first version");

        (await CheckAsync(Listed(saved) with { FileSize = 20 })).Single().Reason.Should().Be(NotSafeReason.NotSaved);
    }

    [Fact]
    public async Task FileWithoutADate_IsNotSafe_BecauseThePathCanBeAnotherPhoto()
    {
        var saved = await _files.AddAsync("IMG_0001.JPG", "one");
        saved.CreationDate = DateTime.UnixEpoch;
        await _database.Repository.RecordBackupAsync(saved);

        (await CheckAsync(Listed(saved))).Single().Reason.Should().Be(NotSafeReason.NoDate);
    }

    [Fact]
    public async Task OtherPartsOfOnePhoto_MustBeSafeToo()
    {
        var picture = await _files.AddAsync("IMG_0001.HEIC", "picture");
        var edited = await _files.AddAsync("IMG_E0001.JPG", "edited");
        var other = await _files.AddAsync("IMG_0002.HEIC", "other");
        var clip = new ScannedFile("/DCIM/IMG_0001.MOV", "IMG_0001.MOV", 5, SavedFiles.Taken, null, MediaType.LivePhoto);
        var sameNameElsewhere = new ScannedFile("/OTHER/IMG_0002.MOV", "IMG_0002.MOV", 5, SavedFiles.Taken, null, MediaType.Video);

        var items = await CheckAsync(Listed(picture), clip, Listed(edited), Listed(other), sameNameElsewhere);

        items[0].Should().BeEquivalentTo(new { Reason = NotSafeReason.PartNotSafe, OtherFile = "IMG_0001.MOV" });
        items[2].Reason.Should().Be(NotSafeReason.PartNotSafe);
        items[3].IsSafe.Should().BeTrue();
    }

    [Fact]
    public async Task EditedVersionThatIsNotSaved_KeepsTheOriginalOnThePhone()
    {
        var picture = await _files.AddAsync("CFQV5322.JPG", "picture");
        var edited = new ScannedFile("/DCIM/CFQVE5322.JPG", "CFQVE5322.JPG", 5, SavedFiles.Taken, null, MediaType.Photo);

        (await CheckAsync(Listed(picture), edited))[0].Reason.Should().Be(NotSafeReason.PartNotSafe);
    }

    [Fact]
    public async Task EditFile_FollowsItsPhoto()
    {
        var photo = await _files.AddAsync("IMG_0001.HEIC", "picture");
        var edits = await _files.AddAsync("IMG_0001.AAE", "edits");
        var listed = Listed(photo) with { EditFiles = [Listed(edits)] };

        (await CheckAsync(listed)).Should().ContainSingle("edits are not a photo of their own").Which.IsSafe.Should().BeTrue();

        File.Delete(edits.DestPath);
        (await CheckAsync(listed)).Single().Should().BeEquivalentTo(new { Reason = NotSafeReason.PartNotSafe, OtherFile = "IMG_0001.AAE" });
    }

    [Fact]
    public async Task EditFileThatChangedOnThePhone_IsNotSafe_EvenWithTheSameSize()
    {
        var photo = await _files.AddAsync("IMG_0001.HEIC", "picture");
        var edits = await _files.AddAsync("IMG_0001.AAE", "edits");
        edits.ModificationDate = SavedFiles.Taken;
        await _database.Repository.RecordBackupAsync(edits);

        async Task<bool> IsSafeAsync(DateTime? modified) =>
            (await CheckAsync(Listed(photo) with { EditFiles = [Listed(edits) with { ModificationDate = modified }] })).Single().IsSafe;

        (await IsSafeAsync(SavedFiles.Taken)).Should().BeTrue();
        (await IsSafeAsync(null)).Should().BeTrue("a date that is not known proves nothing");
        (await IsSafeAsync(SavedFiles.Taken.AddMinutes(1))).Should().BeFalse();
    }

    [Fact]
    public async Task OneGoodCopyIsEnough_WhenAnotherRecordIsBroken()
    {
        var gone = await _files.AddAsync("IMG_0001.JPG", "one");
        File.Delete(gone.DestPath);
        await _files.AddAsync("IMG_0001-1.JPG", "one", source: "again/IMG_0001.JPG");

        (await CheckAsync(Listed(gone))).Single().IsSafe.Should().BeTrue();
    }

    [Fact]
    public async Task Csv_ListsEveryFileWithItsReason()
    {
        var good = await _files.AddAsync("good.jpg", "good");
        var never = new ScannedFile("/DCIM/never.jpg", "never.jpg", 5, SavedFiles.Taken, null, MediaType.Photo);

        string csv = CsvReport.FromSafeToDelete(await CheckAsync(Listed(good), never), item => item.Reason.ToString()!, SavedFiles.Taken);

        csv.Split("\r\n")[1].Should().Be($"good.jpg,Yes,,2026-10-01 12:00:00,4,/DCIM/good.jpg,{good.DestPath},4,2026-10-01 12:00:00");
        csv.Should().Contain("never.jpg,No,NotSaved,");
    }

    [Fact]
    public async Task CopyWhoseSizeProvesNothing_IsNotSafe()
    {
        var unknownSize = await AddBytesAsync("unknown.jpg", SampleFiles.Jpeg, listedSize: 0);
        var empty = await AddBytesAsync("empty.jpg", [], listedSize: 0);
        var cutOff = await AddBytesAsync("cut.jpg", SampleFiles.Jpeg[..^2], listedSize: 300);
        var notJudged = await AddBytesAsync("other.gif", new byte[500], listedSize: 300);

        var keptAfterTwoTries = await AddBytesAsync("twice.gif", new byte[500], listedSize: 0);

        var items = await CheckAsync(Listed(unknownSize), Listed(empty), Listed(cutOff), Listed(notJudged), Listed(keptAfterTwoTries));

        items.Should().OnlyContain(item => !item.IsSafe);
    }

    private async Task<BackupFileRecord> AddBytesAsync(string name, byte[] content, long listedSize)
    {
        string path = Path.Combine(_files.Main, name);
        Directory.CreateDirectory(_files.Main);
        await File.WriteAllBytesAsync(path, content);
        return await _files.RecordAsync(path, name, listedSize: listedSize);
    }

    private Task<IReadOnlyList<SafeToDeleteItem>> CheckAsync(params ScannedFile[] files) => _checker.CheckAsync("phone", files);

    private static ScannedFile Listed(BackupFileRecord record) =>
        new(record.SourcePath, record.FileName, record.SourceSize, record.CreationDate, null, record.MediaType);
}
