namespace iBackup.Core.Services;

/// <summary>
/// Checks the folder for the second copy.
/// </summary>
public static class SecondCopyFolder
{
    /// <summary>
    /// Explains why a folder cannot hold the second copy, or returns null when it can.
    /// </summary>
    /// <param name="folder">The second folder.</param>
    /// <param name="mainFolders">Every backup folder in use.</param>
    public static string? FindProblem(string folder, IEnumerable<string> mainFolders)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(mainFolders);
        if (!Path.IsPathFullyQualified(folder))
        {
            return "Choose a complete folder path, such as E:\\iPhone copy.";
        }

        string second = FileIdentity.GetRealPath(folder);
        foreach (string main in mainFolders.Select(FileIdentity.GetRealPath))
        {
            if (second.Equals(main, StringComparison.OrdinalIgnoreCase))
            {
                return "This is the backup folder itself. Choose a folder on another drive.";
            }

            if (FileIdentity.IsInside(second, main))
            {
                return "This folder is inside the backup folder. Choose a folder on another drive.";
            }

            if (FileIdentity.IsInside(main, second))
            {
                return "The backup folder is inside this folder. Choose a folder on another drive.";
            }
        }

        return null;
    }

    /// <summary>
    /// Returns true when the second folder is on the same drive as a backup folder, so one failed drive can take both.
    /// </summary>
    public static bool IsOnSameDrive(string folder, IEnumerable<string> mainFolders)
    {
        ArgumentNullException.ThrowIfNull(mainFolders);
        string? drive = Path.GetPathRoot(FileIdentity.GetRealPath(folder));
        return mainFolders.Any(main => string.Equals(Path.GetPathRoot(FileIdentity.GetRealPath(main)), drive, StringComparison.OrdinalIgnoreCase));
    }
}
