namespace iBackup.Core.Models;

/// <summary>
/// Represents a media file discovered during device scanning.
/// </summary>
/// <param name="SourcePath">The full path of the file on the source device storage.</param>
/// <param name="FileName">The file name including its extension.</param>
/// <param name="FileSize">The size of the file in bytes.</param>
/// <param name="CreationDate">The creation timestamp of the file.</param>
/// <param name="ModificationDate">The last modification timestamp of the file, if available.</param>
/// <param name="MediaType">The categorized media type of the file.</param>
public record ScannedFile(
    string SourcePath,
    string FileName,
    long FileSize,
    DateTime CreationDate,
    DateTime? ModificationDate,
    MediaType MediaType)
{
    /// <summary>
    /// Gets the edit files that belong to this photo or video. They are copied with it, and are never listed on their own.
    /// </summary>
    public IReadOnlyList<ScannedFile> EditFiles { get; init; } = [];

    /// <summary>
    /// Gets a value indicating whether the device reported a usable capture date.
    /// </summary>
    public bool HasKnownDate => IsKnownDate(CreationDate);

    /// <summary>
    /// Gets a value indicating whether this is the motion clip that belongs to a Live Photo.
    /// </summary>
    public bool IsLivePhotoClip =>
        MediaType == MediaType.LivePhoto && FileName.EndsWith(".mov", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets a fast unique fingerprint string composed of file name, size, and creation timestamp for deduplication.
    /// </summary>
    public string Fingerprint => $"{FileName}_{FileSize}_{CreationDate:yyyyMMddHHmmss}";

    /// <summary>
    /// Gets what tells this file apart from the others in one scan. A device can list the same photo in two folders.
    /// </summary>
    internal object Identity => HasKnownDate
        ? (FileName, FileSize, CreationDate, MediaType == MediaType.EditFile ? ModificationDate : null)
        : SourcePath;

    /// <summary>
    /// Returns whether a date is a real capture date. Dates up to 1980 are what devices report instead of "unknown".
    /// </summary>
    internal static bool IsKnownDate(DateTime date) => date.Year > 1980;
}
