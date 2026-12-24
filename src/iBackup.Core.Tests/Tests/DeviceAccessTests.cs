namespace iBackup.Core.Tests.Tests;

using System.Buffers.Binary;
using FluentAssertions;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Xunit;

/// <summary>
/// The parts of device access that work without a phone.
/// </summary>
public sealed class DeviceAccessTests : IDisposable
{
    // The texts that MediaDevices 2.0.0 wrote to a real log.
    private const string DeviceNotOpen =
        "COM Error 0x802a0002 in IPortableDeviceContent.EnumObjects: Shutdown was already called on this object or the object that owns it. (0x802A0002)";

    private const string ReadFault =
        @"COM Error 0x8007001e in IPortableDeviceResources.GetStream with \Internal Storage\202612_a\empty: The system cannot read from the specified device. (0x8007001E)";

    private readonly string _file = Path.GetTempFileName();
    private readonly List<string> _log = [];
    private readonly SharedConnections<string> _connections;
    private int _opened;
    private bool _isAttached = true;

    public DeviceAccessTests() => _connections = new SharedConnections<string>(
        id =>
        {
            if (!_isAttached)
            {
                return null;
            }

            string name = $"{id}{++_opened}";
            _log.Add("open " + name);
            return name;
        },
        device => _log.Add("close " + device));

    public void Dispose() => File.Delete(_file);

    [Fact]
    public void Connection_IsShared_AndClosesAfterItsLastUser()
    {
        var scan = _connections.Open("a")!;
        var check = _connections.Open("A")!;

        check.Device.Should().Be(scan.Device);
        scan.Dispose();
        scan.Dispose();
        _log.Should().Equal("open a1");
        check.Dispose();
        _log.Should().Equal("open a1", "close a1");
    }

    [Fact]
    public void KeptConnection_StaysOpenBetweenUses()
    {
        using (_connections.KeepOpen("a"))
        {
            _log.Should().BeEmpty("keeping a connection does not open one");
            _connections.Open("a")!.Dispose();
            _connections.Open("a")!.Dispose();
            _log.Should().Equal("open a1");
        }

        _log.Should().Equal("open a1", "close a1");
    }

    [Fact]
    public void BrokenConnection_IsNotReused_ButStaysOpenForItsOtherUsers()
    {
        using var keeper = _connections.KeepOpen("a");
        var first = _connections.Open("a")!;
        var other = _connections.Open("a")!;

        first.Retire();
        first.Dispose();
        using var next = _connections.Open("a")!;

        next.Device.Should().Be("a2");
        _log.Should().Equal("open a1", "open a2");
        other.Dispose();
        _log.Should().Equal("open a1", "open a2", "close a1");
    }

    [Fact]
    public void Reset_ClosesAKeptConnection_ThatNobodyUses()
    {
        using var keeper = _connections.KeepOpen("a");
        _connections.Open("a")!.Dispose();

        _connections.Reset("a");
        _connections.Reset("a");

        _log.Should().Equal("open a1", "close a1");
    }

    [Fact]
    public void MissingDevice_GivesNoConnection_AndIsAskedForAgain()
    {
        _isAttached = false;
        _connections.Open("a").Should().BeNull();
        _isAttached = true;

        using var lease = _connections.Open("a");

        lease.Should().NotBeNull();
    }

    [Theory]
    [InlineData(DeviceNotOpen, true, "The connection to the iPhone was interrupted")]
    [InlineData(ReadFault, false, "The iPhone did not send this file")]
    [InlineData("COM Error 0x80070005 in X.Y: Access is denied.", false, "Unlock it")]
    public void DeviceError_IsExplainedWithoutTechnicalText(string message, bool connectionLost, string expected)
    {
        // The library wraps some errors.
        var error = new AggregateException("Exception inside ThreadSafeWorker", new InvalidOperationException(message));

        DeviceErrors.IsConnectionLost(error).Should().Be(connectionLost);
        DeviceErrors.Describe(error).Should().Contain(expected).And.NotContain("COM").And.NotContain("0x");
    }

    [Fact]
    public void UnprovenCause_IsNotPresentedAsAFact()
    {
        foreach (string text in new[] { DeviceErrors.NotSent, DeviceErrors.EmptyFile })
        {
            text.Should().Contain("may be only in iCloud").And.Contain("Keep Originals").And.Contain("Settings > Apps > Photos").And.Contain("older iOS");
        }
    }

    [Fact]
    public void PcSideError_KeepsTheTextFromWindows() =>
        DeviceErrors.Describe(new IOException("There is not enough space on the disk.")).Should().Be("There is not enough space on the disk.");

    [Fact]
    public void ShortCopy_NamesBytes_WhenRoundedSizesLookTheSame() =>
        DeviceErrors.DescribeShortCopy(1_999_998, 2_000_000).Should().StartWith("Only 1,999,998 of 2,000,000 bytes arrived");

    [Fact]
    public void CompleteFiles_AreRecognizedByContent()
    {
        IsComplete(SampleFiles.Jpeg).Should().BeTrue();
        IsComplete([.. SampleFiles.Jpeg, 0, 0, 0]).Should().BeTrue("a JPEG can be padded");
        IsComplete(SampleFiles.Png).Should().BeTrue();
        IsComplete(SampleFiles.Heic).Should().BeTrue();
        IsComplete(SampleFiles.Mov).Should().BeTrue();
    }

    [Fact]
    public void FilesCutAnywhere_AreNotComplete()
    {
        foreach (byte[] whole in new[] { SampleFiles.Jpeg, SampleFiles.Png, SampleFiles.Heic, SampleFiles.Mov })
        {
            foreach (int length in new[] { 0, 1, 11, 20, whole.Length / 2, whole.Length - 1 })
            {
                IsComplete(whole[..length]).Should().BeFalse($"only {length} of {whole.Length} bytes are there");
            }
        }
    }

    [Fact]
    public void DoubtfulFiles_AreNotComplete()
    {
        byte[] openEnded = [.. SampleFiles.Heic];
        BinaryPrimitives.WriteUInt32BigEndian(openEnded.AsSpan(SampleFiles.Heic.Length - 108), 0);

        IsComplete(new byte[5000]).Should().BeFalse();
        IsComplete(SampleFiles.Box("ftyp", 20)).Should().BeFalse("it has no picture");
        IsComplete(openEnded).Should().BeFalse("a box without a size cannot prove anything");
    }

    [Fact]
    public void EditFiles_BelongToTheStillOfTheSameName()
    {
        string[] paths = [@"\d\IMG_0001.MOV", @"\d\IMG_0001.HEIC", @"\d\IMG_0001.AAE", @"\d\IMG_O0001.AAE", @"\d\IMG_0002.mov", @"\d\img_0002.aae", @"\d\IMG_0003.AAE", @"\d\CFQV5322.HEIC", @"\d\CFQVO5322.AAE"];

        var groups = EditFiles.GroupByPhoto(paths);

        groups[@"\d\IMG_0001.HEIC"].Should().Equal(@"\d\IMG_0001.AAE", @"\d\IMG_O0001.AAE");
        groups[@"\d\CFQV5322.HEIC"].Should().Equal(@"\d\CFQVO5322.AAE");
        groups[@"\d\IMG_0002.mov"].Should().Equal(@"\d\img_0002.aae");
        groups.Should().HaveCount(3, "an edit file without a photo is left out");
    }

    [Fact]
    public void EditFile_IsNotMedia_ButHasItsOwnType()
    {
        MediaTypeHelper.IsMediaFile("IMG_0001.AAE").Should().BeFalse();
        MediaTypeHelper.DetermineMediaType("IMG_0001.AAE").Should().Be(MediaType.EditFile);
    }

    private bool IsComplete(byte[] content)
    {
        File.WriteAllBytes(_file, content);
        return MediaFileCheck.Check(_file) == FileCheck.Complete;
    }
}

/// <summary>
/// Small files with the structure of real ones. The picture data inside is not valid.
/// </summary>
internal static class SampleFiles
{
    public static byte[] Jpeg { get; } = [0xFF, 0xD8, 0xFF, 0xE0, .. Filler(494), 0xFF, 0xD9];

    public static byte[] Png { get; } =
        [0x89, .. "PNG"u8, 0x0D, 0x0A, 0x1A, 0x0A, .. Filler(100), 0, 0, 0, 0, .. "IEND"u8, 0xAE, 0x42, 0x60, 0x82];

    public static byte[] Heic { get; } = [.. Box("ftyp", 16), .. Box("meta", 40), .. Box("mdat", 100)];

    /// <summary>Gets a video whose data box has a 64-bit size, as long recordings do.</summary>
    public static byte[] Mov { get; } = [.. Box("ftyp", 12), .. Box("wide", 0), .. LargeBox("mdat", 300), .. Box("moov", 60)];

    public static byte[] Box(string type, int content)
    {
        byte[] box = [0, 0, 0, 0, .. System.Text.Encoding.ASCII.GetBytes(type), .. Filler(content)];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        return box;
    }

    private static byte[] LargeBox(string type, int content)
    {
        byte[] box = [0, 0, 0, 1, .. System.Text.Encoding.ASCII.GetBytes(type), 0, 0, 0, 0, 0, 0, 0, 0, .. Filler(content)];
        BinaryPrimitives.WriteInt64BigEndian(box.AsSpan(8), box.Length);
        return box;
    }

    private static byte[] Filler(int count) => [.. Enumerable.Repeat((byte)0x55, count)];
}
