namespace iBackup.Core.Tests.Tests;

using System.Runtime.InteropServices;
using FluentAssertions;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

[Collection(DatabaseCollection.Name)]
public sealed class DuplicateFinderTests : IAsyncLifetime
{
    private readonly TestDatabase _database = new();
    private SavedFiles _files = null!;
    private DuplicateFinder _finder = null!;

    public async Task InitializeAsync()
    {
        await _database.Repository.InitializeAsync();
        _files = new SavedFiles(_database);
        _finder = new DuplicateFinder(_database.Repository, _database.Store, _database.Bin, NullLogger<DuplicateFinder>.Instance);
    }

    public Task DisposeAsync()
    {
        _database.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task IdenticalFiles_AreGrouped_WithTheOriginalNameFirst()
    {
        await _files.AddAsync("IPTK3421-1.MP4", "movie", source: "a/IPTK3421.MP4", withHash: false);
        await _files.AddAsync("IPTK3421.MP4", "movie", source: "b/IPTK3421.MP4", saved: 1);
        await _files.AddAsync("IPTK3999.MP4", "MOVIE");
        await _files.AddAsync("empty1.jpg", string.Empty);
        await _files.AddAsync("empty2.jpg", string.Empty);

        var groups = await _finder.FindAsync();

        groups.Should().ContainSingle().Which.Files.Select(file => Path.GetFileName(file.Path)).Should().Equal("IPTK3421.MP4", "IPTK3421-1.MP4");
    }

    [Fact]
    public async Task IdenticalEdits_AreNotDuplicates()
    {
        await _files.AddAsync("IMG_0001.AAE", "edits");
        await _files.AddAsync("IMG_0002.AAE", "edits");

        (await _finder.FindAsync()).Should().BeEmpty("each one belongs beside its own photo");
    }

    [Fact]
    public async Task WithoutANumber_TheOldestComesFirst_AndANameFromThePhoneIsNotANumber()
    {
        await _files.AddAsync("B.JPG", "same", saved: 2);
        await _files.AddAsync("A.JPG", "same", saved: 1);
        await _files.AddAsync("scan-1.JPG", "same");

        (await _finder.FindAsync()).Single().Files.Select(file => Path.GetFileName(file.Path)).Should().Equal("scan-1.JPG", "A.JPG", "B.JPG");
    }

    [Fact]
    public async Task Extras_GoToTheRecycleBin_AndTheirRecordsPointToTheKeptFile()
    {
        var kept = await _files.AddAsync("IMG_0001.JPG", "same", source: "a/IMG_0001.JPG");
        var extra = await _files.AddAsync("IMG_0001-1.JPG", "same", source: "b/IMG_0001.JPG");
        var shared = await _files.RecordAsync(extra.DestPath, "c/IMG_0001.JPG");
        var group = (await _finder.FindAsync()).Single();

        var result = await _finder.RemoveExtrasAsync(group, kept.DestPath);

        result.Recycled.Should().Equal(extra.DestPath);
        result.Kept.Should().BeEmpty();
        _database.Bin.Files.Keys.Should().Equal(extra.DestPath);
        SavedFiles.List(_files.Main).Should().Equal("IMG_0001.JPG");
        (await _database.Repository.FindByPathAsync(kept.DestPath)).Should().HaveCount(3);
        (await _finder.FindAsync()).Should().BeEmpty();
        foreach (var record in new[] { kept, extra, shared })
        {
            var phoneFile = new ScannedFile(record.SourcePath, record.FileName, record.FileSize, record.CreationDate, null, record.MediaType);
            (await _database.Repository.IsFileBackedUpAsync("phone", phoneFile)).Should().BeTrue("the next backup must not copy it again");
        }
    }

    [Fact]
    public async Task TheUserCanKeepAnotherFile()
    {
        await _files.AddAsync("IMG_0001.JPG", "same");
        var chosen = await _files.AddAsync("IMG_0001-1.JPG", "same", source: "IMG_0002.JPG");

        await _finder.RemoveExtrasAsync((await _finder.FindAsync()).Single(), chosen.DestPath);

        SavedFiles.List(_files.Main).Should().Equal("IMG_0001-1.JPG");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedRecycling_KeepsTheFileAndItsRecords(bool throws)
    {
        var kept = await _files.AddAsync("IMG_0001.JPG", "same");
        var extra = await _files.AddAsync("IMG_0001-1.JPG", "same", source: "IMG_0002.JPG");
        _database.Bin.OnRecycle = _ => throws ? throw new IOException("No bin") : false;

        var result = await _finder.RemoveExtrasAsync((await _finder.FindAsync()).Single(), kept.DestPath);

        result.Recycled.Should().BeEmpty();
        result.Kept.Should().ContainSingle().Which.Path.Should().Be(extra.DestPath);
        SavedFiles.List(_files.Main).Should().HaveCount(2);
        (await _database.Repository.FindByPathAsync(extra.DestPath)).Should().ContainSingle();
        (await _database.Repository.FindByPathAsync(kept.DestPath)).Should().ContainSingle();
    }

    [Theory]
    [InlineData("IMG_0001.JPG")]
    [InlineData("IMG_0001-1.JPG")]
    public async Task FileThatChangedSinceTheList_RemovesNothing(string changed)
    {
        var kept = await _files.AddAsync("IMG_0001.JPG", "same");
        await _files.AddAsync("IMG_0001-1.JPG", "same", source: "IMG_0002.JPG");
        var group = (await _finder.FindAsync()).Single();
        await File.WriteAllTextAsync(Path.Combine(_files.Main, changed), "SAME");

        var result = await _finder.RemoveExtrasAsync(group, kept.DestPath);

        result.Recycled.Should().BeEmpty();
        result.Kept.Should().ContainSingle().Which.Reason.Should().Contain("changed since");
        SavedFiles.List(_files.Main).Should().HaveCount(2);
    }

    [Fact]
    public async Task KeptFileThatIsGone_RemovesNothing()
    {
        var kept = await _files.AddAsync("IMG_0001.JPG", "same");
        await _files.AddAsync("IMG_0001-1.JPG", "same", source: "IMG_0002.JPG");
        var group = (await _finder.FindAsync()).Single();
        File.Delete(kept.DestPath);

        (await _finder.RemoveExtrasAsync(group, kept.DestPath)).Recycled.Should().BeEmpty();

        SavedFiles.List(_files.Main).Should().Equal("IMG_0001-1.JPG");
    }

    [Fact]
    public async Task HardLink_IsNotADuplicate()
    {
        var file = await _files.AddAsync("IMG_0001.JPG", "same");
        string link = Path.Combine(_files.Main, "IMG_0001-1.JPG");
        CreateHardLink(link, file.DestPath, 0).Should().BeTrue();
        await _files.RecordAsync(link, "IMG_0002.JPG");

        (await _finder.FindAsync()).Should().BeEmpty();

        // Even a list from before the link existed must not remove it.
        var stale = new DuplicateGroup(file.Sha256Hash!, 4, [new(file.DestPath, default, false), new(link, default, true)]);
        var result = await _finder.RemoveExtrasAsync(stale, file.DestPath);
        result.Recycled.Should().BeEmpty();
        result.Kept.Single().Reason.Should().Contain("same file");
        _database.Bin.Files.Should().BeEmpty();
    }

    [Fact]
    public async Task FileReachedThroughAFolderLink_IsOneFile_AndBothPathsFollow()
    {
        var file = await _files.AddAsync(@"real\IMG_0001-1.JPG", "same", source: "IMG_0001.JPG");
        string link = Path.Combine(_files.Main, "link");
        CreateJunction(link, Path.Combine(_files.Main, "real"));
        string other = Path.Combine(link, "IMG_0001-1.JPG");
        await _files.RecordAsync(other, "IMG_0002.JPG", saved: 1);
        (await _finder.FindAsync()).Should().BeEmpty();

        var kept = await _files.AddAsync("IMG_0009.JPG", "same");
        var group = (await _finder.FindAsync()).Single();
        group.Files.Should().HaveCount(2);
        await _finder.RemoveExtrasAsync(group, kept.DestPath);

        File.Exists(other).Should().BeFalse();
        (await _database.Repository.FindByPathAsync(kept.DestPath)).Should().HaveCount(3);
        Directory.Delete(link);
    }

    [Fact]
    public async Task Cancelled_KeepsTheRest()
    {
        var kept = await _files.AddAsync("A.JPG", "same");
        await _files.AddAsync("B.JPG", "same", saved: 1);
        await _files.AddAsync("C.JPG", "same", saved: 2);
        var group = (await _finder.FindAsync()).Single();
        using var cancellation = new CancellationTokenSource();
        _database.Bin.OnRecycle = _ =>
        {
            cancellation.Cancel();
            return true;
        };

        var result = await _finder.RemoveExtrasAsync(group, kept.DestPath, cancellation.Token);

        result.Recycled.Should().ContainSingle().Which.Should().EndWith("B.JPG");
        result.Kept.Should().ContainSingle().Which.Path.Should().EndWith("C.JPG");
        SavedFiles.List(_files.Main).Should().Equal("A.JPG", "C.JPG");
    }

    /// <summary>Creates a folder link. Unlike a symbolic link, a junction needs no special rights.</summary>
    internal static void CreateJunction(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!;
        process.WaitForExit();
        process.ExitCode.Should().Be(0);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateHardLinkW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string file, nint security);
}
