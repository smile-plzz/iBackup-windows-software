namespace iBackup.Core.Tests.Tests;

using System.Reflection;
using FluentAssertions;
using iBackup.Core.Exceptions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

[Collection(DatabaseCollection.Name)]
public sealed class SecondCopyTests : IAsyncLifetime
{
    private readonly TestDatabase _database = new();
    private SavedFiles _files = null!;
    private SecondCopier _copier = null!;
    private long? _freeSpace = long.MaxValue;

    private string Second => Path.Combine(_database.Folder, "second");

    public async Task InitializeAsync()
    {
        await _database.Repository.InitializeAsync();
        _files = new SavedFiles(_database);
        _copier = new SecondCopier(_database.Repository, _database.Bin, NullLogger<SecondCopier>.Instance, _ => _freeSpace);
        Directory.CreateDirectory(Second);
        Directory.CreateDirectory(_files.Main);
    }

    public Task DisposeAsync()
    {
        _database.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Copies_KeepTheLayoutAndDates_AndAreNotRepeated()
    {
        await _files.AddAsync(@"My iPhone\2026\10\IMG_0001.JPG", "one");
        await _files.AddAsync("IMG_0002.JPG", "two", withHash: false);
        await _files.AddAsync("IMG_0002.AAE", "edits");

        var first = await RunAsync();
        var second = await RunAsync();

        first.Should().BeEquivalentTo(new { Copied = 3, AlreadyThere = 0, Failed = 0 });
        second.Should().BeEquivalentTo(new { Copied = 0, AlreadyThere = 3, Failed = 0 });
        SavedFiles.List(Second).Should().Equal("IMG_0002.AAE", "IMG_0002.JPG", @"My iPhone\2026\10\IMG_0001.JPG");
        (await ReadAsync(@"My iPhone\2026\10\IMG_0001.JPG")).Should().Be("one");
        File.GetLastWriteTime(Path.Combine(Second, "IMG_0002.JPG")).Should().Be(SavedFiles.Taken);
    }

    [Fact]
    public async Task StoppedCopy_LeavesOnlyCompleteFiles_AndContinues()
    {
        await _files.AddAsync("IMG_0001.JPG", "one");
        await _files.AddAsync("IMG_0002.JPG", "two");
        using var cancellation = new CancellationTokenSource();
        var progress = new DirectProgress<SecondCopyProgress>(value =>
        {
            // Stop while the second file has its temporary name.
            if (value.FilesDone == 1 && value.BytesDone > 3)
            {
                cancellation.Cancel();
            }
        });

        await _copier.Invoking(copier => copier.RunAsync(Second, [_files.Main], progress, cancellation.Token)).Should().ThrowAsync<OperationCanceledException>();
        SavedFiles.List(Second).Should().Equal("IMG_0001.JPG");

        // Power loss can leave the temporary file behind.
        await File.WriteAllTextAsync(Path.Combine(Second, "IMG_0002.JPG.ibackup-copy.partial"), "half of a longer file");
        (await RunAsync()).Should().BeEquivalentTo(new { Copied = 1, AlreadyThere = 1 });
        SavedFiles.List(Second).Should().Equal("IMG_0001.JPG", "IMG_0002.JPG");
        (await ReadAsync("IMG_0002.JPG")).Should().Be("two");
    }

    [Fact]
    public async Task FilesThatAreThereAlready_AreRecognizedByContent()
    {
        await _files.AddAsync("IMG_0001.JPG", "one");
        await _files.AddAsync("IMG_0002.JPG", "two");
        await File.WriteAllTextAsync(Path.Combine(Second, "IMG_0001.JPG"), "one");
        await File.WriteAllTextAsync(Path.Combine(Second, "IMG_0002.JPG"), "TWO");

        var result = await RunAsync();

        result.Should().BeEquivalentTo(new { AlreadyThere = 1, Copied = 1, KeptBoth = 1 });
        SavedFiles.List(Second).Should().Equal("IMG_0001.JPG", "IMG_0002-1.JPG", "IMG_0002.JPG");
        (await ReadAsync("IMG_0002.JPG")).Should().Be("TWO", "a file iBackup did not put there is never touched");
        (await RunAsync()).AlreadyThere.Should().Be(2);
    }

    [Fact]
    public async Task MissingDrive_IsReported_AndTheFolderIsNotCreatedElsewhere()
    {
        await _files.AddAsync("IMG_0001.JPG", "one");
        string unusedDrive = Enumerable.Range('D', 23).Select(letter => $"{(char)letter}:\\").Last(root => !Directory.Exists(root));

        await _copier.Invoking(copier => copier.RunAsync(unusedDrive + "copy", [_files.Main])).Should()
            .ThrowAsync<DirectoryNotFoundException>().WithMessage($"{unusedDrive} is not connected.");

        // Another drive can have the same letter.
        Directory.Delete(Second);
        await FluentActions.Awaiting(RunAsync).Should().ThrowAsync<DirectoryNotFoundException>().WithMessage("*right drive*");
        Directory.Exists(Second).Should().BeFalse();
    }

    [Fact]
    public async Task DriveThatDisappears_StopsTheRun_AndTheNextOneContinues()
    {
        await _files.AddAsync("IMG_0001.JPG", "one");
        await _files.AddAsync("IMG_0002.JPG", "two");
        string away = Second + "-unplugged";
        var progress = new DirectProgress<SecondCopyProgress>(value =>
        {
            if (value.FilesDone == 1 && Directory.Exists(Second))
            {
                Directory.Move(Second, away);
            }
        });

        await _copier.Invoking(copier => copier.RunAsync(Second, [_files.Main], progress)).Should().ThrowAsync<DirectoryNotFoundException>();
        Directory.Exists(Second).Should().BeFalse();

        Directory.Move(away, Second);
        (await RunAsync()).Should().BeEquivalentTo(new { Copied = 1, AlreadyThere = 1 });
    }

    [Fact]
    public async Task FullDrive_StopsWithAMessage_AndKeepsWhatIsThere()
    {
        await _files.AddAsync("IMG_0001.JPG", "one");
        await _files.AddAsync("IMG_0002.JPG", "two");
        await RunAsync();
        await _files.AddAsync("IMG_0003.JPG", "three");
        _freeSpace = 100L * 1024 * 1024;

        await FluentActions.Awaiting(RunAsync).Should().ThrowAsync<InsufficientSpaceException>().WithMessage("*full*");

        SavedFiles.List(Second).Should().Equal("IMG_0001.JPG", "IMG_0002.JPG");
        _freeSpace = null;
        (await RunAsync()).Copied.Should().Be(1, "a drive that does not report its free space is still used");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewVersion_TakesTheName_AndTheOldOneIsRecycledOrKept(bool hasBin)
    {
        var old = await _files.AddAsync(@"2026\IMG_0001.JPG", "first");
        await RunAsync();
        await ReplaceAsync(old, "second version");
        _database.Bin.Files.Clear();
        _database.Bin.OnRecycle = _ => hasBin;

        var result = await RunAsync();

        result.Should().BeEquivalentTo(new { Copied = 1, Replaced = hasBin ? 1 : 0, KeptBoth = hasBin ? 0 : 1, Failed = 0 });
        (await ReadAsync(@"2026\IMG_0001.JPG")).Should().Be("second version");
        if (hasBin)
        {
            SavedFiles.List(Second).Should().Equal(@"2026\IMG_0001.JPG");
            _database.Bin.Files.Keys.Should().Equal(Path.Combine(Second, @"2026\IMG_0001.JPG"));
        }
        else
        {
            SavedFiles.List(Second).Should().Equal(@"2026\IMG_0001 (older version).JPG", @"2026\IMG_0001.JPG");
            (await ReadAsync(@"2026\IMG_0001 (older version).JPG")).Should().Be("first");
        }

        (await RunAsync()).AlreadyThere.Should().Be(1);
    }

    [Fact]
    public async Task SecondCopyThatWasChangedThere_IsKeptBesideTheNewVersion()
    {
        var old = await _files.AddAsync("IMG_0001.JPG", "first");
        await RunAsync();
        await File.WriteAllTextAsync(Path.Combine(Second, "IMG_0001.JPG"), "edited there");
        await ReplaceAsync(old, "second version");
        _database.Bin.Files.Clear();

        await RunAsync();

        _database.Bin.Files.Should().BeEmpty();
        (await ReadAsync("IMG_0001.JPG")).Should().Be("edited there");
        (await ReadAsync("IMG_0001-1.JPG")).Should().Be("second version");
    }

    [Fact]
    public async Task DeletedMainFile_KeepsItsSecondCopy_EvenWhenAnotherPhotoGetsItsName()
    {
        var deleted = await _files.AddAsync("IMG_0001.JPG", "first photo");
        await RunAsync();
        File.Delete(deleted.DestPath);

        (await RunAsync()).MissingInMain.Should().Be(1);
        SavedFiles.List(Second).Should().Equal("IMG_0001.JPG");

        await _files.AddAsync("IMG_0001.JPG", "another photo", source: "101APPLE/IMG_0001.JPG");
        await RunAsync();

        _database.Bin.Files.Should().BeEmpty("this may be the only copy left");
        (await ReadAsync("IMG_0001.JPG")).Should().Be("first photo");
        (await ReadAsync("IMG_0001-1.JPG")).Should().Be("another photo");
    }

    [Fact]
    public async Task MainFileThatWasEdited_DoesNotReplaceTheGoodCopy()
    {
        var file = await _files.AddAsync("IMG_0001.JPG", "good");
        var noHash = await _files.AddAsync("IMG_0002.JPG", "good too", withHash: false);
        await RunAsync();
        await File.WriteAllTextAsync(file.DestPath, "damaged");
        await File.WriteAllTextAsync(noHash.DestPath, "damaged");

        (await RunAsync()).Should().BeEquivalentTo(new { ChangedInMain = 2, Copied = 0 });

        (await ReadAsync("IMG_0001.JPG")).Should().Be("good");
        (await ReadAsync("IMG_0002.JPG")).Should().Be("good too");
    }

    [Fact]
    public async Task ChangedMainFile_IsCopied_WhenThereIsNoEarlierCopy()
    {
        var edited = await _files.AddAsync("IMG_0001.JPG", "from the phone");
        await File.WriteAllTextAsync(edited.DestPath, "edited on the PC");
        var names = new List<string>();
        var progress = new DirectProgress<SecondCopyProgress>(value => names.Add(value.FileName));

        (await RunAsync()).Should().BeEquivalentTo(new { Copied = 1, ChangedInMain = 0, ChangedCopied = 1 });
        var again = await _copier.RunAsync(Second, [_files.Main], progress);

        (await ReadAsync("IMG_0001.JPG")).Should().Be("edited on the PC");
        again.Should().BeEquivalentTo(new { Copied = 0, AlreadyThere = 1, ChangedInMain = 0, ChangedCopied = 0 });
        names.Should().Equal([string.Empty], "nothing is read again without a new change");

        // From now on this is the earlier copy.
        await File.WriteAllTextAsync(edited.DestPath, "edited once more");
        (await RunAsync()).Should().BeEquivalentTo(new { Copied = 0, ChangedInMain = 1 });
        (await ReadAsync("IMG_0001.JPG")).Should().Be("edited on the PC");
    }

    [Fact]
    public async Task ChangedMainFile_IsNotCopied_WhenAGoodCopyIsThereWithoutARecord()
    {
        var edited = await _files.AddAsync("IMG_0001.JPG", "from the phone");
        await File.WriteAllTextAsync(Path.Combine(Second, "IMG_0001.JPG"), "from the phone");
        await File.WriteAllTextAsync(edited.DestPath, "damaged");

        (await RunAsync()).Should().BeEquivalentTo(new { Copied = 0, ChangedInMain = 1 });

        SavedFiles.List(Second).Should().Equal("IMG_0001.JPG");
    }

    [Fact]
    public async Task CopyOfAChangedFile_IsKept_WhenTheMainFileGetsItsOldContentBack()
    {
        var file = await _files.AddAsync("IMG_0001.JPG", "from the phone");
        await File.WriteAllTextAsync(file.DestPath, "edited");
        await RunAsync();
        await File.WriteAllTextAsync(file.DestPath, "from the phone");

        (await RunAsync()).Should().BeEquivalentTo(new { Copied = 1, Replaced = 0, KeptBoth = 1 });

        _database.Bin.Files.Should().BeEmpty("the edit exists nowhere else");
        (await ReadAsync("IMG_0001.JPG")).Should().Be("edited");
        (await ReadAsync("IMG_0001-1.JPG")).Should().Be("from the phone");
    }

    [Fact]
    public async Task EmptyMainFile_IsNotCopied()
    {
        var file = await _files.AddAsync("IMG_0001.JPG", "good");
        await File.WriteAllTextAsync(file.DestPath, string.Empty);

        (await RunAsync()).Should().BeEquivalentTo(new { Copied = 0, MissingInMain = 1 });
    }

    [Fact]
    public async Task Message_SaysWhichVersionTheSecondCopyHas()
    {
        var kept = await _files.AddAsync("IMG_0001.JPG", "one");
        using var service = CreateService(await CreateSettingsAsync());
        service.Update();
        await service.WaitAsync();
        await File.WriteAllTextAsync(kept.DestPath, "one, edited");
        var copied = await _files.AddAsync("IMG_0002.JPG", "two");
        await File.WriteAllTextAsync(copied.DestPath, "two, edited");

        service.Update();
        await service.WaitAsync();

        service.Status.Message.Should().Contain("1 file was changed on this PC, and its second copy is the version from before.")
            .And.Contain("1 file was changed on this PC before it had a second copy. The changed version was copied.");
    }

    [Fact]
    public async Task FilesThatAreThereAlready_AreRecognized_WhenANumberIsMissing()
    {
        await _files.AddAsync("IMG_0001.JPG", "one");
        await File.WriteAllTextAsync(Path.Combine(Second, "IMG_0001-2.JPG"), "one");

        (await RunAsync()).Should().BeEquivalentTo(new { AlreadyThere = 1, Copied = 0 });
    }

    [Theory]
    [InlineData("same!")]
    [InlineData("the whole file")]
    public async Task RepairedFile_WithTheSameListedSize_TakesThePlaceOfItsOldCopy(string content)
    {
        var old = await _files.AddAsync("IMG_0001.JPG", "first", listedSize: 14);
        await RunAsync();
        await File.WriteAllTextAsync(old.DestPath, content);
        await _files.RecordAsync(old.DestPath, "IMG_0001.JPG", listedSize: 14);

        (await RunAsync()).Should().BeEquivalentTo(new { Copied = 1, Replaced = 1, KeptBoth = 0 });

        SavedFiles.List(Second).Should().Equal("IMG_0001.JPG");
        (await ReadAsync("IMG_0001.JPG")).Should().Be(content);
    }

    [Fact]
    public async Task MovedMainFolder_NeedsNoNewCopies()
    {
        await _files.AddAsync(@"2026\IMG_0001.JPG", "one");
        await RunAsync();
        string moved = Path.Combine(_database.Folder, "moved");
        Directory.Move(_files.Main, moved);
        var relinker = new BackupRelinker(_database.Repository, NullLogger<BackupRelinker>.Instance);
        await relinker.ApplyAsync(await relinker.FindAsync(moved));

        (await _copier.RunAsync(Second, [moved])).Should().BeEquivalentTo(new { AlreadyThere = 1, Copied = 0 });

        SavedFiles.List(Second).Should().Equal(@"2026\IMG_0001.JPG");
    }

    [Fact]
    public async Task FilesOutsideTheBackupFolders_AreCounted_AndDeviceFoldersKeepTheirLayout()
    {
        await _files.AddAsync("IMG_0001.JPG", "general");
        await _files.AddAsync(@"phone\IMG_0001.JPG", "phone", source: "b/IMG_0001.JPG");
        string elsewhere = Path.Combine(_database.Folder, "old.jpg");
        await File.WriteAllTextAsync(elsewhere, "old");
        await _files.RecordAsync(elsewhere, "old.jpg");

        var result = await _copier.RunAsync(Second, [_files.Main, Path.Combine(_files.Main, "phone")]);

        result.Should().BeEquivalentTo(new { Copied = 2, Outside = 1 });
        SavedFiles.List(Second).Should().Equal("IMG_0001-1.JPG", "IMG_0001.JPG");
    }

    [Fact]
    public async Task LockedFile_DoesNotStopTheOthers()
    {
        var locked = await _files.AddAsync("IMG_0001.JPG", "one");
        await _files.AddAsync("IMG_0002.JPG", "two");
        await using (new FileStream(locked.DestPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = await RunAsync();
            result.Should().BeEquivalentTo(new { Copied = 1, Failed = 1 });
            result.FirstError.Should().NotBeNullOrEmpty();
        }

        (await RunAsync()).Copied.Should().Be(1);
    }

    [Fact]
    public async Task OverlappingFolders_AreRejected_AlsoThroughLinks()
    {
        string inside = Path.Combine(_files.Main, "copy");
        string link = Path.Combine(_database.Folder, "link");
        DuplicateFinderTests.CreateJunction(link, _files.Main);

        SecondCopyFolder.FindProblem(_files.Main.ToUpperInvariant() + @"\", [_files.Main]).Should().Contain("itself");
        SecondCopyFolder.FindProblem(inside, [_files.Main]).Should().Contain("inside the backup folder");
        SecondCopyFolder.FindProblem(_database.Folder, [_files.Main]).Should().Contain("is inside this folder");
        SecondCopyFolder.FindProblem(link, [_files.Main]).Should().Contain("itself");
        SecondCopyFolder.FindProblem(Path.Combine(link, "new"), [_files.Main]).Should().Contain("inside the backup folder");
        SecondCopyFolder.FindProblem("copy", [_files.Main]).Should().Contain("complete folder path");
        SecondCopyFolder.FindProblem(_files.Main + "2", [_files.Main]).Should().BeNull("a similar name is another folder");
        SecondCopyFolder.IsOnSameDrive(Second, [_files.Main]).Should().BeTrue();
        SecondCopyFolder.IsOnSameDrive(@"\\server\share\copy", [_files.Main]).Should().BeFalse();

        Directory.CreateDirectory(inside);
        await _copier.Invoking(copier => copier.RunAsync(inside, [_files.Main])).Should().ThrowAsync<InvalidOperationException>();
        Directory.Delete(link);
    }

    [Fact]
    public async Task Service_FollowsBackups_AndContinuesWhenTheDriveIsBack()
    {
        var settings = await CreateSettingsAsync();
        using var service = CreateService(settings);
        var engine = EventSource.Create<IBackupEngine>();
        var wireless = EventSource.Create<ILocalWirelessServer>();
        await service.StartAsync(engine, wireless);
        service.Status.State.Should().Be(SecondCopyState.NotStarted, "choosing a folder does not start copying by itself");

        await _files.AddAsync("IMG_0001.JPG", "one");
        EventSource.Raise(engine, nameof(IBackupEngine.BackupCompleted));
        await service.WaitAsync();
        service.Status.Should().BeEquivalentTo(new { State = SecondCopyState.UpToDate, Folder = Second, Message = string.Empty });

        Directory.Move(Second, Second + "-unplugged");
        await _files.AddAsync("IMG_0002.JPG", "two");
        EventSource.Raise(wireless, nameof(ILocalWirelessServer.TransferCompleted));
        await service.WaitAsync();
        service.Status.State.Should().Be(SecondCopyState.Waiting);
        service.ContinueWhenDriveIsBack();
        service.Status.State.Should().Be(SecondCopyState.Waiting);

        Directory.Move(Second + "-unplugged", Second);
        service.ContinueWhenDriveIsBack();
        await service.WaitAsync();
        service.Status.State.Should().Be(SecondCopyState.UpToDate);
        SavedFiles.List(Second).Should().HaveCount(2);

        // The state survives a restart.
        using var reopened = CreateService(settings);
        await reopened.StartAsync(EventSource.Create<IBackupEngine>(), EventSource.Create<ILocalWirelessServer>());
        reopened.Status.State.Should().Be(SecondCopyState.UpToDate);
        reopened.Status.EndedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Service_StopsOnRequest_AndResumesAfterTheAppWasClosed()
    {
        await _files.AddAsync("IMG_0001.JPG", "one");
        await _files.AddAsync("IMG_0002.JPG", "two");
        var settings = await CreateSettingsAsync();
        using var service = CreateService(settings);
        await service.StartAsync(EventSource.Create<IBackupEngine>(), EventSource.Create<ILocalWirelessServer>());
        EventHandler cancel = (_, _) => { if (service.Status.Progress != null) { service.Cancel(); } };
        service.StatusChanged += cancel;

        service.Update();
        await service.WaitAsync();
        service.Status.State.Should().Be(SecondCopyState.Stopped);
        service.StatusChanged -= cancel;

        Task? stopping = null;
        service.StatusChanged += (_, _) => stopping ??= service.StopAsync();
        service.Update();
        await service.WaitAsync();
        await stopping!;

        using var reopened = CreateService(settings);
        await reopened.StartAsync(EventSource.Create<IBackupEngine>(), EventSource.Create<ILocalWirelessServer>());
        await reopened.WaitAsync();
        reopened.Status.State.Should().Be(SecondCopyState.UpToDate);
        SavedFiles.List(Second).Should().Equal("IMG_0001.JPG", "IMG_0002.JPG");
    }

    [Fact]
    public async Task Service_ReportsFullDrives_AndTurnsOffWithTheSetting()
    {
        await _files.AddAsync("IMG_0001.JPG", "one");
        _freeSpace = 0;
        var settings = await CreateSettingsAsync();
        using var service = CreateService(settings);
        await service.StartAsync(EventSource.Create<IBackupEngine>(), EventSource.Create<ILocalWirelessServer>());

        service.Update();
        await service.WaitAsync();
        service.Status.State.Should().Be(SecondCopyState.DriveFull);
        service.Status.Message.Should().Contain("full");

        await settings.UpdateAsync(preferences => preferences.SecondCopyPath = null);
        service.Status.State.Should().Be(SecondCopyState.Off);
        service.Update();
        service.Status.State.Should().Be(SecondCopyState.Off);
    }

    [Fact]
    public async Task Setting_IsOffByDefault_AndIsExportedImportedAndReset()
    {
        var settings = await CreateSettingsAsync(secondFolder: null);
        settings.Preferences.SecondCopyPath.Should().BeNull();
        await settings.UpdateAsync(preferences => preferences.SecondCopyPath = @" E:\Copy ");
        string export = settings.Export();

        await settings.ResetAsync();
        settings.Preferences.SecondCopyPath.Should().BeNull();
        await settings.ImportAsync(export);
        settings.Preferences.SecondCopyPath.Should().Be(@"E:\Copy");
        await settings.UpdateAsync(preferences => preferences.SecondCopyPath = " ");
        settings.Preferences.SecondCopyPath.Should().BeNull();
    }

    private Task<SecondCopyResult> RunAsync() => _copier.RunAsync(Second, [_files.Main]);

    private Task<string> ReadAsync(string relative) => File.ReadAllTextAsync(Path.Combine(Second, relative));

    private SecondCopyService CreateService(ISettingsStore settings) =>
        new(_copier, settings, _database.Repository, NullLogger<SecondCopyService>.Instance);

    private Task<SettingsStore> CreateSettingsAsync() => CreateSettingsAsync(Second);

    private async Task<SettingsStore> CreateSettingsAsync(string? secondFolder)
    {
        var settings = new SettingsStore(_database.Repository, NullLogger<SettingsStore>.Instance);
        await settings.UpdateAsync(preferences =>
        {
            preferences.DestinationPath = _files.Main;
            preferences.SecondCopyPath = secondFolder;
        });
        return settings;
    }

    /// <summary>Stores a new version of a photo the way a backup does.</summary>
    private async Task ReplaceAsync(BackupFileRecord old, string content)
    {
        string received = BackupStore.GetReceivePath(old.DestPath);
        await File.WriteAllTextAsync(received, content);
        var record = new BackupFileRecord
        {
            DeviceUdid = old.DeviceUdid,
            SourcePath = old.SourcePath,
            FileName = old.FileName,
            FileSize = content.Length,
            SourceSize = content.Length,
            CreationDate = old.CreationDate,
            BackupDate = DateTime.UtcNow,
            SessionId = 1
        };
        (await _database.Store.SaveAsync(received, old.DestPath, record, alwaysHash: true)).Should().Be(StoreOutcome.Replaced);
    }

    /// <summary>
    /// Stands in for an interface of which only the events matter.
    /// </summary>
    public class EventSource : DispatchProxy
    {
        private readonly Dictionary<string, Delegate?> _handlers = [];

        public static T Create<T>() where T : class => Create<T, EventSource>();

        public static void Raise(object source, string name) => ((EventSource)source)._handlers[name]!.DynamicInvoke(source, null);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name.StartsWith("add_", StringComparison.Ordinal))
            {
                _handlers[targetMethod.Name[4..]] = (Delegate?)args![0];
            }

            return null;
        }
    }
}
