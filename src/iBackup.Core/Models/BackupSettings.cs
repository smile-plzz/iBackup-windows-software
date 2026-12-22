namespace iBackup.Core.Models;

/// <summary>
/// The final settings for one backup run, after app-wide defaults and device overrides are combined.
/// </summary>
public class BackupSettings
{
    /// <summary>Gets or sets the device identifier.</summary>
    public string DeviceUdid { get; set; } = string.Empty;

    /// <summary>Gets or sets the backup folder.</summary>
    public string DestinationPath { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether a backup starts when the device connects.</summary>
    public bool AutoBackup { get; set; }

    /// <summary>Gets or sets what to copy and how copies are named.</summary>
    public BackupRules Rules { get; set; } = new();
}
