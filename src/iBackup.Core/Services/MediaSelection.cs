namespace iBackup.Core.Services;

using iBackup.Core.Models;

/// <summary>
/// Decides which files belong in a backup.
/// </summary>
public static class MediaSelection
{
    /// <summary>
    /// Applies the media type choices in the rules.
    /// </summary>
    public static bool Includes(BackupRules rules, ScannedFile file)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(file);
        return file.MediaType switch
        {
            MediaType.Photo => rules.IncludePhotos,
            MediaType.LivePhoto => rules.IncludePhotos && (!file.IsLivePhotoClip || rules.IncludeLivePhotoVideos),
            MediaType.Video or MediaType.SlowMo or MediaType.TimeLapse => rules.IncludeVideos,
            MediaType.Raw => rules.IncludeRaw,
            MediaType.Screenshot => rules.IncludeScreenshots,
            _ => true
        };
    }

    /// <summary>
    /// Applies a capture date range. Files without a known date are kept only when no range is set.
    /// </summary>
    /// <param name="file">The file to check.</param>
    /// <param name="firstDay">The first day to include, or null.</param>
    /// <param name="lastDay">The last day to include, or null.</param>
    public static bool IsInRange(ScannedFile file, DateTime? firstDay, DateTime? lastDay)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (firstDay == null && lastDay == null)
        {
            return true;
        }

        return file.HasKnownDate
            && (firstDay == null || file.CreationDate.Date >= firstDay.Value.Date)
            && (lastDay == null || file.CreationDate.Date <= lastDay.Value.Date);
    }
}
