namespace iBackup.Core.Models;

/// <summary>
/// A record that should point to another PC file.
/// </summary>
/// <param name="Record">The record as it was read.</param>
/// <param name="NewPath">Where the file is now.</param>
public sealed record RecordMove(BackupFileRecord Record, string NewPath);
