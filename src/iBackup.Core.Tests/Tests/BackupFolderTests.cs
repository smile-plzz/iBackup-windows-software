namespace iBackup.Core.Tests.Tests;

using FluentAssertions;
using iBackup.Core.Services;
using Xunit;

public class BackupFolderTests
{
    [Fact]
    public void Prepare_CreatesTheFolderAndLeavesNothingBehind()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ibackup-{Guid.NewGuid():N}", "nested");
        try
        {
            BackupFolder.Prepare(path);

            Directory.Exists(path).Should().BeTrue();
            Directory.EnumerateFileSystemEntries(path).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void Prepare_ExplainsAMissingDrive()
    {
        char letter = "ZYXWVUTSRQ".First(candidate => !Directory.Exists($@"{candidate}:\"));

        var prepare = () => BackupFolder.Prepare($@"{letter}:\Photos");

        prepare.Should().Throw<IOException>().WithMessage($@"{letter}:\ is not connected.*");
    }
}
