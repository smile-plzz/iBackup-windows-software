namespace iBackup.App.Helpers;

using iBackup.Core.Models;
using iBackup.Core.Services;

/// <summary>
/// Formats values for display.
/// </summary>
public static class Format
{
    /// <summary>Formats a size, such as 3.4 GB.</summary>
    public static string Size(long bytes) => MediaTypeHelper.FormatFileSize(bytes);

    /// <summary>Describes a list row for screen readers.</summary>
    public static string Row(string name, long bytes) => $"{name}, {Size(bytes)}";

    /// <summary>Formats a count with the right noun.</summary>
    public static string Count(int value, string one, string many) => $"{value:N0} {(value == 1 ? one : many)}";

    /// <summary>Formats a number of files.</summary>
    public static string Files(int value) => Count(value, "file", "files");

    /// <summary>Formats a moment relative to today.</summary>
    public static string When(DateTime value)
    {
        var local = value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;
        return (DateTime.Today - local.Date).Days switch
        {
            0 => $"Today, {local:t}",
            1 => $"Yesterday, {local:t}",
            -1 => $"Tomorrow, {local:t}",
            > 1 and < 7 or < -1 and > -7 => $"{local:dddd}, {local:t}",
            _ => $"{local:d}, {local:t}"
        };
    }

    /// <summary>Describes a session status in plain words.</summary>
    public static string Status(BackupStatus status) => status switch
    {
        BackupStatus.Complete => "Complete",
        BackupStatus.Partial => "Some files not copied",
        BackupStatus.Failed => "Failed",
        BackupStatus.Cancelled => "Cancelled",
        BackupStatus.InProgress => "In progress",
        _ => status.ToString()
    };

    /// <summary>Describes whether a device is connected.</summary>
    public static string Connection(DeviceInfo? device) => device == null ? "Waiting for an iPhone" : $"Connected: {device.Name}";

    /// <summary>Describes a media type.</summary>
    public static string Type(MediaType type) => type switch
    {
        MediaType.LivePhoto => "Live Photo",
        MediaType.Raw => "RAW",
        MediaType.SlowMo => "Slow motion",
        MediaType.TimeLapse => "Time-lapse",
        MediaType.EditFile => "Edits",
        _ => type.ToString()
    };
}
