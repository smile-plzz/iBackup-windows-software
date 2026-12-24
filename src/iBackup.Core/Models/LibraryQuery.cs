namespace iBackup.Core.Models;

/// <summary>
/// Filters for browsing backed up files.
/// </summary>
public sealed record LibraryQuery
{
    /// <summary>Gets the device to show, or null for all.</summary>
    public string? DeviceUdid { get; init; }

    /// <summary>Gets the media types to show, or empty for all.</summary>
    public IReadOnlyList<MediaType> MediaTypes { get; init; } = [];

    /// <summary>Gets the first capture date to include.</summary>
    public DateTime? From { get; init; }

    /// <summary>Gets the capture date to stop before.</summary>
    public DateTime? Before { get; init; }

    /// <summary>Gets text that the file name must contain.</summary>
    public string? Search { get; init; }

    /// <summary>Gets a value indicating whether edit files (AAE) are included. They are not photos, so lists leave them out.</summary>
    public bool IncludeEditFiles { get; init; }

    /// <summary>Gets a value indicating whether the oldest files come first.</summary>
    public bool OldestFirst { get; init; }
}

/// <summary>Totals for a library query.</summary>
/// <param name="Files">The number of files.</param>
/// <param name="Bytes">Their combined size.</param>
public sealed record LibrarySummary(int Files, long Bytes);

/// <summary>A device that appears in the manifest.</summary>
/// <param name="Udid">The device identifier.</param>
/// <param name="Name">The most recent name.</param>
public sealed record KnownDevice(string Udid, string Name);
