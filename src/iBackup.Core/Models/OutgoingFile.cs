namespace iBackup.Core.Models;

/// <summary>
/// How far a queued file got. The PC cannot see whether the phone saved it to Photos.
/// </summary>
public enum OutgoingState
{
    /// <summary>The phone has not asked for the file.</summary>
    Waiting,

    /// <summary>The phone opened the file.</summary>
    Opened,

    /// <summary>Every byte was sent as a download.</summary>
    Downloaded
}

/// <summary>
/// A file on this PC that a paired phone may fetch.
/// </summary>
public sealed class OutgoingFile
{
    // Reading such a file would make OneDrive download it first, which can take very long. .NET names only the first flag.
    private const FileAttributes CloudOnly = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    private readonly object _gate = new();
    private long _delivered;

    internal OutgoingFile(FileInfo file, string? contentType, string? rejection)
    {
        Path = file.FullName;
        Name = file.Name;
        Size = file.Length;
        Modified = file.LastWriteTimeUtc;
        ContentType = contentType;
        Rejection = rejection;
    }

    /// <summary>Gets the random name under which phones ask for the file.</summary>
    public string Id { get; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>Gets where the file is on this PC. Never sent to the phone.</summary>
    public string Path { get; }

    /// <summary>Gets the file name.</summary>
    public string Name { get; }

    /// <summary>Gets the size when the file was queued.</summary>
    public long Size { get; }

    /// <summary>Gets the change time (UTC) when the file was queued.</summary>
    public DateTime Modified { get; }

    /// <summary>Gets the MIME type, or null when the file cannot be sent.</summary>
    public string? ContentType { get; }

    /// <summary>Gets why the file cannot be sent at all, or null when it can.</summary>
    public string? Rejection { get; }

    /// <summary>Gets how far the file got.</summary>
    public OutgoingState State { get; private set; }

    /// <summary>
    /// Returns what stops the file from being sent right now, or null when it is ready.
    /// </summary>
    public string? FindProblem()
    {
        if (Rejection != null)
        {
            return Rejection;
        }

        var file = new FileInfo(Path);
        if (!file.Exists)
        {
            return "This file is no longer on the PC.";
        }

        if (file.Length != Size || file.LastWriteTimeUtc != Modified)
        {
            return "This file changed on the PC. Add it to iBackup again.";
        }

        return (file.Attributes & CloudOnly) != 0
            ? "This file is only in the cloud. On the PC, right-click it and choose Always keep on this device."
            : null;
    }

    /// <summary>
    /// Records what the phone received. Returns true when the state changed.
    /// </summary>
    /// <param name="from">The first byte sent.</param>
    /// <param name="end">The position after the last byte sent.</param>
    /// <param name="isDownload">Whether the phone is keeping the file, and not only showing it.</param>
    internal bool Deliver(long from, long end, bool isDownload)
    {
        lock (_gate)
        {
            // Phones can fetch a download in parts, so only an unbroken run from the start counts.
            if (isDownload && from <= _delivered)
            {
                _delivered = Math.Max(_delivered, end);
            }

            var state = _delivered == Size ? OutgoingState.Downloaded : OutgoingState.Opened;
            if (state <= State)
            {
                return false;
            }

            State = state;
            return true;
        }
    }
}
