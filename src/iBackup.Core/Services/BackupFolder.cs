namespace iBackup.Core.Services;

/// <summary>
/// Makes sure the backup folder can be used before anything is copied.
/// </summary>
public static class BackupFolder
{
    /// <summary>
    /// Creates the folder if needed, and checks that files can be written to it.
    /// </summary>
    /// <param name="path">The backup folder.</param>
    /// <exception cref="IOException">The folder cannot be used. The message tells the user why.</exception>
    public static void Prepare(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string root = Path.GetPathRoot(path) ?? string.Empty;
        if (!Directory.Exists(root))
        {
            throw new IOException($"{root} is not connected. Connect the drive, or choose another backup folder.");
        }

        try
        {
            Directory.CreateDirectory(path);
            string probe = Path.Combine(path, $".ibackup-{Guid.NewGuid():N}.tmp");
            using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or FileNotFoundException)
        {
            // Controlled folder access reports a blocked folder as "file not found".
            throw new IOException(
                $"Windows did not let iBackup write to {path}. If Controlled folder access is on, allow iBackup in Windows Security, " +
                "under Virus & threat protection, Ransomware protection. You can also choose another folder.",
                ex);
        }
    }
}
