namespace iBackup.Core.Models;

/// <summary>
/// Choices that apply to one device only. Anything left null follows the app-wide defaults.
/// </summary>
public sealed class DeviceProfile
{
    /// <summary>Gets or sets the device identifier.</summary>
    public string Udid { get; set; } = string.Empty;

    /// <summary>Gets or sets the last known device name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets a device-specific backup folder.</summary>
    public string? DestinationPath { get; set; }

    /// <summary>Gets or sets a device-specific choice for backing up on connection.</summary>
    public bool? AutoBackup { get; set; }

    /// <summary>Gets or sets device-specific copy rules.</summary>
    public BackupRules? Rules { get; set; }

    /// <summary>Gets a value indicating whether the device differs from the defaults in any way.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasOverrides => DestinationPath != null || AutoBackup != null || Rules != null;
}
