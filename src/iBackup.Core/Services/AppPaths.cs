namespace iBackup.Core.Services;

/// <summary>
/// Resolves where iBackup keeps its own data (manifest, preferences, and logs).
/// </summary>
public static class AppPaths
{
    /// <summary>
    /// Environment variable that redirects app data to another folder, so tests never touch the real manifest.
    /// </summary>
    public const string DataDirectoryVariable = "IBACKUP_DATA_DIR";

    /// <summary>
    /// Gets the folder that holds the manifest database and logs.
    /// </summary>
    public static string DataDirectory
    {
        get
        {
            string? custom = Environment.GetEnvironmentVariable(DataDirectoryVariable);
            return string.IsNullOrWhiteSpace(custom)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iBackup")
                : Path.GetFullPath(custom);
        }
    }

    /// <summary>
    /// Gets the folder that holds rolling log files.
    /// </summary>
    public static string LogDirectory => Path.Combine(DataDirectory, "logs");

    /// <summary>
    /// Gets the backup folder suggested before the user has chosen one. Test runs stay inside their data folder.
    /// </summary>
    public static string DefaultDestination =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DataDirectoryVariable))
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "iBackup")
            : Path.Combine(DataDirectory, "Pictures");
}
