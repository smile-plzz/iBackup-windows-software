namespace iBackup.Core.Models;

/// <summary>
/// One file found on the device before anything is copied.
/// </summary>
/// <param name="File">The file on the device.</param>
/// <param name="AlreadyBackedUp">Whether a complete copy is already on record.</param>
public sealed record PreviewItem(ScannedFile File, bool AlreadyBackedUp);
