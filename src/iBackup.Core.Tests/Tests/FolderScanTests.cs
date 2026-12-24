namespace iBackup.Core.Tests.Tests;

using FluentAssertions;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed class FolderScanTests
{
    private const string Folder = @"\Internal Storage\202612_a";
    private static readonly DateTime Created = new(2026, 12, 8, 14, 35, 14);
    private static readonly DateTime Modified = new(2026, 12, 9, 10, 0, 0);

    private readonly FakeFolders _phone = new();

    [Fact]
    public void Listing_GivesTheSameFilesAsLookingUpEachOne()
    {
        _phone.Add("IMG_0001.HEIC", new FileDetails(100, Created, Modified));
        _phone.Add("IMG_0001.MOV", new FileDetails(200, Created, null));
        _phone.Add("IMG_0001.AAE", new FileDetails(3, Modified, Modified));
        _phone.Add("IMG_0002.JPG", new FileDetails(300, null, Modified));
        _phone.Add("IMG_0003.PNG", new FileDetails(400, null, null));
        _phone.Add("notes.txt", new FileDetails(5, Created, Modified));
        _phone.Folders.Add(Folder + @"\sub");

        var listed = Read();
        _phone.Lookups.Should().BeEmpty("a lookup searches the whole folder for each file");
        _phone.Calls.Should().Equal("list", "check");

        // Without details in the listing, every file is looked up as before.
        _phone.FailListingAt = 0;
        var lookedUp = Read();

        _phone.Lookups.Should().HaveCount(5);
        listed.Should().BeEquivalentTo(lookedUp, options => options.WithStrictOrdering());
        listed.Files.Should().BeEquivalentTo(
            new[]
            {
                File("IMG_0001.HEIC", 100, Created, Modified, MediaType.LivePhoto) with { EditFiles = [File("IMG_0001.AAE", 3, Modified, Modified, MediaType.EditFile)] },
                File("IMG_0001.MOV", 200, Created, null, MediaType.LivePhoto),
                File("IMG_0002.JPG", 300, Modified, Modified, MediaType.Photo),
                File("IMG_0003.PNG", 400, DateTime.UnixEpoch, null, MediaType.Screenshot)
            },
            options => options.WithStrictOrdering());
        listed.Folders.Should().Equal(Folder + @"\sub");
    }

    [Fact]
    public void UnreadableFile_IsListedWithoutDetails_AndTheOthersKeepTheirs()
    {
        _phone.Add("IMG_0001.JPG", new FileDetails(100, Created, Modified));
        _phone.Add("IMG_0002.JPG", null);
        _phone.Add("IMG_0003.JPG", new FileDetails(300, Created, Modified));
        _phone.Folders.Add(Folder + @"\sub");

        var contents = Read();

        contents.Files.Should().BeEquivalentTo(
            new[]
            {
                File("IMG_0001.JPG", 100, Created, Modified, MediaType.Photo),
                File("IMG_0002.JPG", 0, DateTime.UnixEpoch, null, MediaType.Photo),
                File("IMG_0003.JPG", 300, Created, Modified, MediaType.Photo)
            },
            options => options.WithStrictOrdering());
        contents.Folders.Should().Equal(Folder + @"\sub");
        _phone.Lookups.Should().Equal(Folder + @"\IMG_0002.JPG", Folder + @"\IMG_0003.JPG");
    }

    [Fact]
    public void TwoFilesWithOneName_BothGetTheDetailsOfTheFirst()
    {
        _phone.Add("IMG_0001.JPG", new FileDetails(100, Created, Modified));
        _phone.Add("img_0001.jpg", new FileDetails(999, Modified, Modified));

        Read().Files.Select(file => (file.FileSize, file.CreationDate)).Should().Equal((100, Created), (100, Created));
    }

    [Fact]
    public void ConnectionLostWhileListing_FailsTheScan()
    {
        _phone.Add("IMG_0001.JPG", new FileDetails(100, Created, Modified));
        _phone.Add("IMG_0002.JPG", new FileDetails(100, Created, Modified));
        _phone.FailListingAt = 1;
        _phone.ListingError = FakeFolders.ConnectionLost;

        FluentActions.Invoking(() => Read()).Should().Throw<InvalidOperationException>().WithMessage("*802a0002*");
    }

    [Fact]
    public void ListingThatEndsEarlyWithoutAnError_FailsTheScan()
    {
        _phone.Add("IMG_0001.JPG", new FileDetails(100, Created, Modified));
        _phone.IsReachable = false;

        FluentActions.Invoking(() => Read()).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ConnectionLostDuringALookup_FailsTheScan()
    {
        _phone.Add("IMG_0001.JPG", new FileDetails(100, Created, Modified));
        _phone.FailListingAt = 0;
        _phone.LookupError = FakeFolders.ConnectionLost;

        FluentActions.Invoking(() => Read()).Should().Throw<InvalidOperationException>().WithMessage("*802a0002*");
    }

    [Fact]
    public void Cancel_StopsInTheMiddleOfAFolder()
    {
        using var cancel = new CancellationTokenSource();
        for (int i = 0; i < 100; i++)
        {
            _phone.Add($"IMG_{i:D4}.JPG", new FileDetails(100, Created, Modified));
        }

        _phone.OnEntry = index =>
        {
            if (index == 3)
            {
                cancel.Cancel();
            }
        };

        FluentActions.Invoking(() => Read(cancel.Token)).Should().Throw<OperationCanceledException>();
        _phone.EntriesRead.Should().Be(4);
    }

    private static ScannedFile File(string name, long size, DateTime created, DateTime? modified, MediaType type) =>
        new($@"{Folder}\{name}", name, size, created, modified, type);

    private (IReadOnlyList<string> Folders, List<ScannedFile> Files) Read(CancellationToken ct = default)
    {
        var contents = new FolderScan(_phone, NullLogger.Instance).Read(Folder, ct);
        return (contents.Folders, contents.Files.ToList());
    }

    /// <summary>
    /// A folder that can be listed with details, or by name and then file by file.
    /// </summary>
    private sealed class FakeFolders : IDeviceFolders
    {
        private readonly List<(string Path, FileDetails? Details)> _files = [];

        public static Exception ConnectionLost => new InvalidOperationException("COM Error 0x802a0002 in X.Y: text");

        public List<string> Folders { get; } = [];

        public List<string> Lookups { get; } = [];

        public List<string> Calls { get; } = [];

        public int? FailListingAt { get; set; }

        public Exception ListingError { get; set; } = new IOException("Unreadable");

        public Exception? LookupError { get; set; }

        public bool IsReachable { get; set; } = true;

        public Action<int>? OnEntry { get; set; }

        public int EntriesRead { get; private set; }

        /// <summary>Adds a file. Without details, it cannot be read.</summary>
        public void Add(string name, FileDetails? details) => _files.Add(($@"{Folder}\{name}", details));

        public IEnumerable<FolderEntry> List(string folder)
        {
            Calls.Add("list");
            for (int i = 0; i < _files.Count; i++)
            {
                if (i == FailListingAt || _files[i].Details == null)
                {
                    throw ListingError;
                }

                EntriesRead++;
                OnEntry?.Invoke(i);
                yield return new FolderEntry(_files[i].Path, _files[i].Details);
            }

            foreach (string path in Folders)
            {
                yield return new FolderEntry(path, null);
            }
        }

        public IEnumerable<string> ListFolders(string folder) => Folders;

        public IEnumerable<string> ListFiles(string folder) => _files.Select(file => file.Path);

        public FileDetails GetDetails(string path)
        {
            Lookups.Add(path);
            return LookupError != null
                ? throw LookupError
                : _files.Find(file => file.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).Details ?? throw new FileNotFoundException("Gone");
        }

        public void EnsureReachable(string folder)
        {
            Calls.Add("check");
            if (!IsReachable)
            {
                throw ConnectionLost;
            }
        }
    }
}
