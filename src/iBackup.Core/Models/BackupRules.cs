namespace iBackup.Core.Models;

/// <summary>
/// Describes what to copy and how copies are named. Used for the app-wide defaults and for per-device overrides.
/// </summary>
public sealed class BackupRules
{
    /// <summary>Gets or sets the folder layout.</summary>
    public FileOrganizationMode OrganizationMode { get; set; } = FileOrganizationMode.ByYearMonth;

    /// <summary>Gets or sets the folder pattern used when <see cref="OrganizationMode"/> is Custom.</summary>
    public string CustomFolderPattern { get; set; } = @"{device}\{yyyy}\{MM}";

    /// <summary>Gets or sets the file name pattern, without the extension.</summary>
    public string FileNamePattern { get; set; } = "{name}";

    /// <summary>Gets or sets a value indicating whether photos are copied.</summary>
    public bool IncludePhotos { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether videos are copied.</summary>
    public bool IncludeVideos { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether the motion clip of a Live Photo is copied with its photo.</summary>
    public bool IncludeLivePhotoVideos { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether ProRAW files are copied.</summary>
    public bool IncludeRaw { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether screenshots and other PNG images are copied.</summary>
    public bool IncludeScreenshots { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether a SHA-256 fingerprint of each copy is recorded.</summary>
    public bool VerifyIntegrity { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether copies keep the capture date as their file date.</summary>
    public bool KeepOriginalDates { get; set; } = true;

    /// <summary>Gets the folder pattern that the selected layout stands for.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveFolderPattern => OrganizationMode switch
    {
        FileOrganizationMode.ByYearMonthDay => @"{device}\{yyyy}\{MM}\{dd}",
        FileOrganizationMode.Flat => "{device}",
        FileOrganizationMode.Custom => CustomFolderPattern,
        _ => @"{device}\{yyyy}\{MM}"
    };

    /// <summary>Creates an independent copy.</summary>
    public BackupRules Clone() => (BackupRules)MemberwiseClone();
}
