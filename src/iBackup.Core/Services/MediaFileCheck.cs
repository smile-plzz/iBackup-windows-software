namespace iBackup.Core.Services;

using System.Buffers.Binary;

/// <summary>
/// What the structure of a file says about its end.
/// </summary>
public enum FileCheck
{
    /// <summary>The file reaches its own end.</summary>
    Complete,

    /// <summary>The file is cut off or damaged.</summary>
    Incomplete,

    /// <summary>This kind of file cannot be judged.</summary>
    Unknown
}

/// <summary>
/// Checks cheaply whether a photo or video file reaches its own end. It reads a few bytes, not the picture.
/// </summary>
public static class MediaFileCheck
{
    /// <summary>Some cameras and iOS versions pad a JPEG with zeros after its end marker.</summary>
    private const int MaxPadding = 64 * 1024;

    private static readonly byte[] PngSignature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] PngEnd = [0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];

    /// <summary>
    /// Judges JPEG, PNG, HEIC, MOV, and MP4 files. The content decides, because iOS can send a JPEG under a HEIC name.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="name">Its real name, when the file still has a temporary one.</param>
    public static FileCheck Check(string path, string? name = null)
    {
        // Something else under the name of a known type is damaged, for example a file full of zeros.
        var other = Path.GetExtension(name ?? path).ToUpperInvariant() is ".JPG" or ".JPEG" or ".PNG" or ".HEIC" or ".HEIF" or ".MOV" or ".MP4" or ".M4V"
            ? FileCheck.Incomplete
            : FileCheck.Unknown;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> start = stackalloc byte[12];
        if (stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) < start.Length)
        {
            return other;
        }

        if (start[0] == 0xFF && start[1] == 0xD8)
        {
            return EndsLikeJpeg(stream) ? FileCheck.Complete : FileCheck.Incomplete;
        }

        if (start[..PngSignature.Length].SequenceEqual(PngSignature))
        {
            return ReadEnd(stream, PngEnd.Length).AsSpan().SequenceEqual(PngEnd) ? FileCheck.Complete : FileCheck.Incomplete;
        }

        var type = start.Slice(4, 4);
        return type.SequenceEqual("ftyp"u8) || type.SequenceEqual("wide"u8) || type.SequenceEqual("mdat"u8) || type.SequenceEqual("moov"u8)
            ? CheckBoxes(stream)
            : other;
    }

    private static bool EndsLikeJpeg(FileStream stream)
    {
        var end = ReadEnd(stream, MaxPadding).AsSpan().TrimEnd((byte)0);
        return end.Length >= 2 && end[^2] == 0xFF && end[^1] == 0xD9;
    }

    /// <summary>
    /// Walks the top-level boxes of an ISO media file (HEIC, MOV, MP4). They must fill the file exactly.
    /// </summary>
    private static FileCheck CheckBoxes(FileStream stream)
    {
        bool hasIndex = false;
        bool hasData = false;
        long position = 0;
        Span<byte> header = stackalloc byte[16];
        while (position < stream.Length)
        {
            stream.Position = position;
            int read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            if (read < 8)
            {
                return FileCheck.Incomplete;
            }

            var type = header.Slice(4, 4);
            hasIndex |= type.SequenceEqual("moov"u8) || type.SequenceEqual("meta"u8);
            hasData |= type.SequenceEqual("mdat"u8);

            // Size 1 means that a 64-bit size follows. Size 0 means "until the end", which proves nothing.
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size == 0)
            {
                return FileCheck.Unknown;
            }

            long smallest = 8;
            if (size == 1)
            {
                if (read < 16)
                {
                    return FileCheck.Incomplete;
                }

                size = BinaryPrimitives.ReadInt64BigEndian(header[8..]);
                smallest = 16;
            }

            if (size < smallest || size > stream.Length - position)
            {
                return FileCheck.Incomplete;
            }

            position += size;
        }

        return hasIndex && hasData ? FileCheck.Complete : FileCheck.Incomplete;
    }

    private static byte[] ReadEnd(FileStream stream, int count)
    {
        byte[] end = new byte[Math.Min(count, stream.Length)];
        stream.Seek(-end.Length, SeekOrigin.End);
        stream.ReadExactly(end);
        return end;
    }
}
