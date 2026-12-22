namespace iBackup.Core.Tests.Tests;

using FluentAssertions;
using iBackup.Core.Exceptions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;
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

    private BackupSettings Settings => new() { DeviceUdid = Device.Udid, DestinationPath = Destination };

    public async Task InitializeAsync()
    {
        await _database.Repository.InitializeAsync();
        _engine = new BackupEngine(_phone, _phone, _database.Repository, NullLogger<BackupEngine>.Instance, _ => _freeSpace);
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

    private async Task<BackupSession> LastSessionAsync() => (await _database.Repository.GetBackupHistoryAsync(limit: 1))[0];

    /// <summary>
    /// A device whose transfers write real files.
    /// </summary>
    private sealed class FakeDevice : IMediaScanner, IFileTransferService
    {
        private readonly List<ScannedFile> _files = [];
        private readonly Dictionary<string, byte[]> _contents = [];

        public Dictionary<string, string> Errors { get; } = [];

        public Action<int>? BeforeTransfer { get; set; }

        public int? LoseDeviceAfter { get; set; }

        public int Transfers { get; private set; }

        public ScannedFile Add(string name, byte[]? content = null, long? listedSize = null, DateTime? created = null)
        {
            content ??= Guid.NewGuid().ToByteArray();
            var file = new ScannedFile(
                "/DCIM/" + name, name, listedSize ?? content.Length, created ?? new DateTime(2026, 10, 1, 12, 0, 0), null, MediaTypeHelper.DetermineMediaType(name));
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
            return new TransferResult(true, _contents[sourcePath].Length, null, TimeSpan.Zero);
        }
    }
}
