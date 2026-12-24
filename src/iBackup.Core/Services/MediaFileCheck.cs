namespace iBackup.Core.Services;

using System.Buffers.Binary;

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
    /// Returns true only when the file is a JPEG, PNG, HEIC, MOV, or MP4 with an intact structure. The content decides,
    /// because iOS can send a JPEG under a HEIC name. Any other or doubtful file returns false.
    /// </summary>
    public static bool IsComplete(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> start = stackalloc byte[12];
        if (stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) < start.Length)
        {
            return false;
        }

        if (start[0] == 0xFF && start[1] == 0xD8)
        {
            return EndsLikeJpeg(stream);
        }

        if (start[..PngSignature.Length].SequenceEqual(PngSignature))
        {
            return ReadEnd(stream, PngEnd.Length).AsSpan().SequenceEqual(PngEnd);
        }

        return HasWholeBoxes(stream);
    }

    private static bool EndsLikeJpeg(FileStream stream)
    {
        var end = ReadEnd(stream, MaxPadding).AsSpan().TrimEnd((byte)0);
        return end.Length >= 2 && end[^2] == 0xFF && end[^1] == 0xD9;
    }

    /// <summary>
    /// Walks the top-level boxes of an ISO media file (HEIC, MOV, MP4). They must fill the file exactly.
    /// </summary>
    private static bool HasWholeBoxes(FileStream stream)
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
                return false;
            }

            var type = header.Slice(4, 4);
            if (position == 0 && !type.SequenceEqual("ftyp"u8) && !type.SequenceEqual("wide"u8) && !type.SequenceEqual("mdat"u8) && !type.SequenceEqual("moov"u8))
            {
                return false;
            }

            hasIndex |= type.SequenceEqual("moov"u8) || type.SequenceEqual("meta"u8);
            hasData |= type.SequenceEqual("mdat"u8);

            // Size 1 means that a 64-bit size follows. Size 0 means "until the end", which proves nothing, so it fails below.
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            long smallest = 8;
            if (size == 1)
            {
                if (read < 16)
                {
                    return false;
                }

                size = BinaryPrimitives.ReadInt64BigEndian(header[8..]);
                smallest = 16;
            }

            if (size < smallest || size > stream.Length - position)
            {
                return false;
            }

            position += size;
        }

        return hasIndex && hasData;
    }

    private static byte[] ReadEnd(FileStream stream, int count)
    {
        byte[] end = new byte[Math.Min(count, stream.Length)];
        stream.Seek(-end.Length, SeekOrigin.End);
        stream.ReadExactly(end);
        return end;
    }
}
