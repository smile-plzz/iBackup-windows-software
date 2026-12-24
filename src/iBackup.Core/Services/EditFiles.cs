namespace iBackup.Core.Services;

using System.Text.RegularExpressions;

/// <summary>
/// Finds the photo or video that an .AAE file belongs to. iOS stores edits there and leaves the original unchanged.
/// </summary>
public static partial class EditFiles
{
    /// <summary>
    /// Returns whether a name is that of an edit file.
    /// </summary>
    public static bool IsEditFile(string fileName) =>
        string.Equals(Path.GetExtension(fileName), ".aae", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Groups the edit files in one phone folder by the path of their photo. Edit files without a photo are left out.
    /// </summary>
    public static ILookup<string, string> GroupByPhoto(IReadOnlyCollection<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        // A Live Photo has a still and a clip with the same name. The edits belong to the still.
        var photos = paths
            .Where(MediaTypeHelper.IsMediaFile)
            .OrderBy(MediaTypeHelper.IsVideoFile)
            .GroupBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        return paths
            .Where(IsEditFile)
            .Where(path => photos.ContainsKey(GetPhotoStem(path)))
            .ToLookup(path => photos[GetPhotoStem(path)], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets the name of the photo without its extension. IMG_O0001.AAE holds the first edits of IMG_0001.
    /// </summary>
    public static string GetPhotoStem(string editPath) =>
        FirstEditsRegex().Replace(Path.GetFileNameWithoutExtension(editPath), "$1$2");

    /// <summary>
    /// Returns whether a name is that of an edited picture or video. iOS keeps IMG_0001 and writes the result to IMG_E0001.
    /// Other names get the letter in the same place, as in CFQV5322 and CFQVE5322.
    /// </summary>
    public static bool IsEditedPhoto(string fileName) => EditedPhotoRegex().IsMatch(Path.GetFileNameWithoutExtension(fileName));

    /// <summary>
    /// Gets the name that a photo, its edited version, and its edit files share, without an extension.
    /// </summary>
    public static string GetOriginalStem(string fileName) =>
        EditedPhotoRegex().Replace(GetPhotoStem(fileName), "$1$2");

    [GeneratedRegex(@"^(IMG_|[A-Z]{4})E(\d{4,})$", RegexOptions.IgnoreCase)]
    private static partial Regex EditedPhotoRegex();

    [GeneratedRegex(@"^(IMG_|[A-Z]{4})O(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex FirstEditsRegex();
}
