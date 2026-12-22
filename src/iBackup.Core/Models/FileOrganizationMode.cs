namespace iBackup.Core.Models;

/// <summary>
/// Defines how backed up files are arranged into folders.
/// </summary>
public enum FileOrganizationMode
{
    /// <summary>Device / year / month.</summary>
    ByYearMonth,

    /// <summary>Device / year / month / day.</summary>
    ByYearMonthDay,

    /// <summary>All files in one folder per device.</summary>
    Flat,

    /// <summary>A folder pattern written by the user.</summary>
    Custom
}
