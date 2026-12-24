namespace iBackup.Core.Models;

/// <summary>
/// What iBackup put in the second folder for one file of the main backup.
/// </summary>
/// <param name="MainPath">The file in the main backup.</param>
/// <param name="MainModifiedUtc">When that file was last changed. A different time means that it needs another look.</param>
/// <param name="CopyPath">The copy, relative to the second folder.</param>
/// <param name="FileSize">The size of both files.</param>
/// <param name="Sha256Hash">The fingerprint of the copy, checked after it was written.</param>
/// <param name="Photo">Which photo it is. Another photo can get the same file name later.</param>
/// <param name="SourceSize">The size the device listed, which differs between versions of one photo.</param>
public sealed record SecondCopyRecord(
    string MainPath, DateTime MainModifiedUtc, string CopyPath, long FileSize, string Sha256Hash, string Photo, long SourceSize);
