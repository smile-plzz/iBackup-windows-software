namespace iBackup.Core.Tests.Tests;

using FluentAssertions;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

[Collection(DatabaseCollection.Name)]
public sealed class BackupRelinkerTests : IAsyncLifetime
{
    private readonly TestDatabase _database = new();
    private SavedFiles _files = null!;
    private BackupRelinker _relinker = null!;

    private string Moved => Path.Combine(_database.Folder, "moved", "Photos");

    public async Task InitializeAsync()
    {
        await _database.Repository.InitializeAsync();
        _files = new SavedFiles(_database);
        _relinker = new BackupRelinker(_database.Repository, NullLogger<BackupRelinker>.Instance);
    }

    public Task DisposeAsync()
    {
        _database.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task MovedAndRenamedRoot_IsFound_AndRecordsFollow()
    {
        await _files.AddAsync(@"My iPhone\2026\10\IMG_0001.JPG", "one");
        await _files.AddAsync(@"My iPhone\2026\10\IMG_0002.JPG", "two");
        MoveMain();

        // The parent folder may be picked too.
        var plan = await _relinker.FindAsync(Path.GetDirectoryName(Moved)!);

        plan.Found.Should().HaveCount(2).And.OnlyContain(file => file.HasSameFingerprint);
        (await PathsAsync()).Should().OnlyContain(path => path.StartsWith(_files.Main), "nothing changes before it is applied");
        (await _relinker.ApplyAsync(plan)).Should().Be(2);
        (await PathsAsync()).Should().Equal(
            Path.Combine(Moved, @"My iPhone\2026\10\IMG_0001.JPG"), Path.Combine(Moved, @"My iPhone\2026\10\IMG_0002.JPG"));
        SavedFiles.List(Moved).Should().HaveCount(2);
        (await _relinker.FindAsync(Moved)).Total.Should().Be(0);
    }

    [Fact]
    public async Task EditFiles_MoveWithTheirPhotos()
    {
        await _files.AddAsync(@"2026\IMG_0001.HEIC", "one");
        await _files.AddAsync(@"2026\IMG_0001.AAE", "edits");
        await _files.AddAsync(@"2026\IMG_0002.AAE", "edits");
        MoveMain();

        await _relinker.ApplyAsync(await _relinker.FindAsync(Moved));

        (await PathsAsync()).Should().Equal(new[] { "IMG_0001.HEIC", "IMG_0001.AAE", "IMG_0002.AAE" }.Select(name => Path.Combine(Moved, "2026", name)));
    }

    [Fact]
    public async Task RenamedFolderInside_IsFound()
    {
        await _files.AddAsync(@"My iPhone\2026\IMG_0001.JPG", "one");
        Directory.Move(Path.Combine(_files.Main, "My iPhone"), Path.Combine(_files.Main, "Old phone"));

        var plan = await _relinker.FindAsync(_files.Main);

        plan.Found.Should().ContainSingle().Which.NewPath.Should().Be(Path.Combine(_files.Main, @"Old phone\2026\IMG_0001.JPG"));
        plan.FindNewFolder(_files.Main).Should().BeNull("the backup folder itself did not move");
    }

    [Fact]
    public async Task DifferentContent_IsReported_AndKeepsItsRecord()
    {
        await _files.AddAsync(@"2026\IMG_0001.JPG", "one");
        await _files.AddAsync(@"2026\IMG_0002.JPG", "two");
        await _files.AddAsync(@"2026\IMG_0003.JPG", "three");
        MoveMain();
        await File.WriteAllTextAsync(Path.Combine(Moved, @"2026\IMG_0001.JPG"), "ONE");
        await File.WriteAllTextAsync(Path.Combine(Moved, @"2026\IMG_0002.JPG"), "longer than before");
        File.Delete(Path.Combine(Moved, @"2026\IMG_0003.JPG"));

        var plan = await _relinker.FindAsync(Moved);
        await _relinker.ApplyAsync(plan);

        plan.Found.Should().BeEmpty();
        plan.Different.Select(file => file.Reason).Should().Equal("Its content is different.", "Its size is different.");
        plan.NotFound.Should().ContainSingle().Which.FileName.Should().Be("IMG_0003.JPG");
        (await PathsAsync()).Should().OnlyContain(path => path.StartsWith(_files.Main));
    }

    [Fact]
    public async Task SameNameInAnotherFolder_WithAnotherSize_IsSimplyNotFound()
    {
        await _files.AddAsync(@"2026\10\IMG_0001.JPG", "one");
        File.Delete(Path.Combine(_files.Main, @"2026\10\IMG_0001.JPG"));
        Directory.CreateDirectory(Path.Combine(Moved, @"2024\03"));
        await File.WriteAllTextAsync(Path.Combine(Moved, @"2024\03\IMG_0001.JPG"), "another photo");

        var plan = await _relinker.FindAsync(Moved);

        plan.Different.Should().BeEmpty();
        plan.NotFound.Should().ContainSingle();
    }

    [Fact]
    public async Task SeveralCandidates_ContentDecides_ThenTheFolder()
    {
        await _files.AddAsync(@"2026\10\IMG_0001.JPG", "one");
        MoveMain();
        string right = Path.Combine(Moved, @"2026\10\IMG_0001.JPG");
        foreach (var (folder, content) in new[] { (@"a\10", "two"), (@"b\2026\10", "ONE"), ("c", "one") })
        {
            Directory.CreateDirectory(Path.Combine(Moved, folder));
            await File.WriteAllTextAsync(Path.Combine(Moved, folder, "IMG_0001.JPG"), content);
        }

        (await _relinker.FindAsync(Moved)).Found.Should().ContainSingle().Which.NewPath.Should().Be(right);

        File.Delete(right);
        (await _relinker.FindAsync(Moved)).Found.Should().ContainSingle().Which.NewPath.Should().Be(Path.Combine(Moved, @"c\IMG_0001.JPG"));
    }

    [Theory]
    [InlineData("IMG_0001-1.JPG", "IMG_0001.JPG")]
    [InlineData("IMG_0001.JPG", "IMG_0001-1.JPG")]
    [InlineData("IMG_0001.JPG", "IMG_0001 (2).JPG")]
    public async Task NumberInTheName_DoesNotHideAFile(string before, string after)
    {
        await _files.AddAsync(before, "one", source: "IMG_0001.JPG");
        MoveMain();
        File.Move(Path.Combine(Moved, before), Path.Combine(Moved, after));

        var plan = await _relinker.FindAsync(Moved);

        plan.Found.Should().ContainSingle().Which.NewPath.Should().Be(Path.Combine(Moved, after));
    }

    [Fact]
    public async Task RecordsThatShareAFile_MoveTogether()
    {
        var first = await _files.AddAsync("IMG_0001.JPG", "one");
        await _files.RecordAsync(first.DestPath.ToUpperInvariant(), "IMG_0777.JPG");
        await _files.RecordAsync(first.DestPath, "IMG_0888.JPG", withHash: false);
        MoveMain();

        var plan = await _relinker.FindAsync(Moved);
        await _relinker.ApplyAsync(plan);

        plan.Total.Should().Be(1);
        (await PathsAsync()).Should().HaveCount(3).And.OnlyContain(path => path == Path.Combine(Moved, "IMG_0001.JPG"));
    }

    [Fact]
    public async Task WithoutAFingerprint_SizeAndDateDecide_AndThatIsStated()
    {
        await _files.AddAsync("IMG_0001.JPG", "one", withHash: false);
        await _files.AddAsync("IMG_0002.JPG", "two", withHash: false);
        MoveMain();
        File.SetLastWriteTime(Path.Combine(Moved, "IMG_0002.JPG"), SavedFiles.Taken.AddDays(3));

        var plan = await _relinker.FindAsync(Moved);

        plan.Found.Should().ContainSingle().Which.HasSameFingerprint.Should().BeFalse();
        plan.Different.Should().ContainSingle().Which.Reason.Should().Contain("no fingerprint");
    }

    [Fact]
    public async Task CopiesFromBeforeVersion030_AreRecognizedByTheTimeOfCopying()
    {
        // Those versions recorded neither a fingerprint nor set the file date to the capture date.
        var record = await _files.AddAsync("IMG_0001.JPG", "one", withHash: false);
        MoveMain();
        File.SetLastWriteTimeUtc(Path.Combine(Moved, "IMG_0001.JPG"), record.BackupDate.AddSeconds(-5));

        (await _relinker.FindAsync(Moved)).Found.Should().ContainSingle();
    }

    [Fact]
    public async Task FilesMarkedAsMissingBefore_AreFoundToo()
    {
        var record = await _files.AddAsync("IMG_0001.JPG", "one");
        MoveMain();
        await _database.Repository.MarkMissingAsync(record.DestPath);

        await _relinker.ApplyAsync(await _relinker.FindAsync(Moved));

        (await PathsAsync()).Should().Equal(Path.Combine(Moved, "IMG_0001.JPG"));
    }

    [Fact]
    public async Task FilesMarkedAsMissing_ThatAreBackAtTheirPlace_AreAccepted()
    {
        var back = await _files.AddAsync("IMG_0001.JPG", "one");
        var changed = await _files.AddAsync("IMG_0002.JPG", "two");
        await _database.Repository.MarkMissingAsync(back.DestPath);
        await _database.Repository.MarkMissingAsync(changed.DestPath);
        await File.WriteAllTextAsync(changed.DestPath, "TWO");
        Directory.CreateDirectory(Moved);

        // Any folder can be chosen, because the place is known.
        var plan = await _relinker.FindAsync(Moved);
        await _relinker.ApplyAsync(plan);

        plan.Found.Should().ContainSingle().Which.NewPath.Should().Be(back.DestPath);
        (await PathsAsync()).Should().Equal(back.DestPath);
    }

    [Fact]
    public async Task CancelledSearch_ChangesNothing()
    {
        await _files.AddAsync("IMG_0001.JPG", "one");
        await _files.AddAsync("IMG_0002.JPG", "two");
        MoveMain();
        using var cancellation = new CancellationTokenSource();
        var progress = new DirectProgress<(int Checked, int Total)>(value =>
        {
            if (value.Checked == 1)
            {
                cancellation.Cancel();
            }
        });

        await _relinker.Invoking(relinker => relinker.FindAsync(Moved, progress, cancellation.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await PathsAsync()).Should().OnlyContain(path => path.StartsWith(_files.Main));
    }

    [Fact]
    public async Task StoppedWhileApplying_LeavesNothingHalfUpdated()
    {
        await _files.AddAsync("IMG_0001.JPG", "one");
        await _files.AddAsync("IMG_0002.JPG", "two");
        MoveMain();
        var plan = await _relinker.FindAsync(Moved);
        await using (var connection = new SqliteConnection($"Data Source={_database.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER stop BEFORE UPDATE ON backed_up_files WHEN NEW.file_name = 'IMG_0002.JPG' BEGIN SELECT RAISE(ABORT, 'stopped'); END;";
            await command.ExecuteNonQueryAsync();
        }

        await _relinker.Invoking(relinker => relinker.ApplyAsync(plan)).Should().ThrowAsync<SqliteException>();
        (await PathsAsync()).Should().OnlyContain(path => path.StartsWith(_files.Main));

        await _relinker.Invoking(relinker => relinker.ApplyAsync(plan, new CancellationToken(canceled: true))).Should().ThrowAsync<OperationCanceledException>();
        (await PathsAsync()).Should().OnlyContain(path => path.StartsWith(_files.Main));
    }

    [Fact]
    public async Task BackupFolderSettings_FollowOnlyWhereTheyPointToTheOldPlace()
    {
        await _files.AddAsync(@"My iPhone\IMG_0001.JPG", "one");
        MoveMain();
        var settings = new SettingsStore(_database.Repository, NullLogger<SettingsStore>.Instance);
        await settings.UpdateAsync(preferences => preferences.DestinationPath = _files.Main + @"\");
        await settings.UpdateDeviceAsync("same", device => device.DestinationPath = _files.Main);
        await settings.UpdateDeviceAsync("other", device => device.DestinationPath = @"C:\Elsewhere");
        var plan = await _relinker.FindAsync(Moved);

        plan.FindNewFolder(settings.Preferences.DestinationPath).Should().Be(Moved);
        await BackupRelinker.MoveBackupFoldersAsync(settings, plan);

        settings.Preferences.DestinationPath.Should().Be(Moved);
        settings.GetDevice("same").DestinationPath.Should().Be(Moved);
        settings.GetDevice("other").DestinationPath.Should().Be(@"C:\Elsewhere");
    }

    private void MoveMain()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Moved)!);
        Directory.Move(_files.Main, Moved);
    }

    private async Task<string[]> PathsAsync() => (await _database.Repository.GetRecordsAsync()).Select(record => record.DestPath).ToArray();
}
