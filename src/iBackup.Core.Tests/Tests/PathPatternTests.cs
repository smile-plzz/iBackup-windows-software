namespace iBackup.Core.Tests.Tests;

using FluentAssertions;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Xunit;

public class PathPatternTests
{
    private static readonly ScannedFile File = new("/a", "IMG_0001.HEIC", 1, new DateTime(2026, 3, 4, 5, 6, 7), null, MediaType.Photo);

    [Theory]
    [InlineData(@"{device}\{yyyy}\{MM}", "{name}", @"C:\b\My iPhone\2026\03\IMG_0001.HEIC")]
    [InlineData("{yyyy}/{month}", "{yy}-{MM}-{dd} {HH}.{mm}.{ss} {name}", @"C:\b\2026\March\26-03-04 05.06.07 IMG_0001.HEIC")]
    [InlineData("{type}", "{device}_{name}", @"C:\b\Photos\My iPhone_IMG_0001.HEIC")]
    public void Build_FillsPlaceholders(string folder, string name, string expected) =>
        PathPattern.Build(@"C:\b", folder, name, "My iPhone", File).Should().Be(expected);

    [Theory]
    [InlineData("Work/Home", @"C:\b\Work_Home\IMG_0001.HEIC")]
    [InlineData(@"..\..\Windows", @"C:\b\.._.._Windows\IMG_0001.HEIC")]
    [InlineData("..", @"C:\b\IMG_0001.HEIC")]
    [InlineData("CON", @"C:\b\_CON\IMG_0001.HEIC")]
    [InlineData("", @"C:\b\Device\IMG_0001.HEIC")]
    public void Build_KeepsDeviceNamesInsideTheBackupFolder(string device, string expected) =>
        PathPattern.Build(@"C:\b", "{device}", "{name}", device, File).Should().Be(expected);

    [Theory]
    [InlineData("")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"\\server\share")]
    [InlineData(@"..\{device}")]
    [InlineData("{year}")]
    [InlineData("{yyyy")]
    [InlineData("a*b")]
    public void ValidateFolder_RejectsUnsafePatterns(string pattern) => PathPattern.ValidateFolder(pattern).Should().NotBeNull();

    [Theory]
    [InlineData("{yyyy}")]
    [InlineData(@"{name}\x")]
    [InlineData("{name}:{dd}")]
    public void ValidateFileName_RejectsBadPatterns(string pattern) => PathPattern.ValidateFileName(pattern).Should().NotBeNull();

    [Fact]
    public void EveryBuiltInLayout_IsValid()
    {
        foreach (var mode in Enum.GetValues<FileOrganizationMode>())
        {
            PathPattern.ValidateFolder(new BackupRules { OrganizationMode = mode }.EffectiveFolderPattern).Should().BeNull();
        }

        PathPattern.ValidateFileName(new BackupRules().FileNamePattern).Should().BeNull();
    }
}
