namespace iBackup.Core.Services;

using iBackup.Core.Models;
using Microsoft.Extensions.Logging;

/// <summary>
/// What a device reports about one file.
/// </summary>
internal sealed record FileDetails(long Size, DateTime? Created, DateTime? Modified);

/// <summary>
/// One entry of a folder on a device. A folder has no details.
/// </summary>
internal sealed record FolderEntry(string Path, FileDetails? Details);

/// <summary>
/// The folder operations of a connected device. An interface, so a scan can be tested without a phone.
/// </summary>
internal interface IDeviceFolders
{
    /// <summary>Lists folders and files together with the file details. One unreadable entry fails the listing.</summary>
    IEnumerable<FolderEntry> List(string folder);

    /// <summary>Lists only the paths of the folders inside a folder.</summary>
    IEnumerable<string> ListFolders(string folder);

    /// <summary>Lists only the paths of the files in a folder.</summary>
    IEnumerable<string> ListFiles(string folder);

    /// <summary>Looks up one file by its path. This is slow, because the device library searches the whole folder.</summary>
    FileDetails GetDetails(string path);

    /// <summary>Throws when the folder can no longer be opened on this connection.</summary>
    void EnsureReachable(string folder);
}

/// <summary>
/// What one folder holds.
/// </summary>
/// <param name="Folders">The folders inside it.</param>
/// <param name="Files">The photos and videos, with their edit files. They are read while this is enumerated.</param>
internal sealed record FolderContents(IReadOnlyList<string> Folders, IEnumerable<ScannedFile> Files);

/// <summary>
/// Reads a device folder with a single listing.
/// </summary>
internal sealed class FolderScan(IDeviceFolders device, ILogger logger)
{
    /// <summary>
    /// Reads one folder. Throws when the listing may be incomplete.
    /// </summary>
    public FolderContents Read(string folder, CancellationToken ct)
    {
        var folders = new List<string>();
        var files = new List<string>();

        // Copies are made by path, which finds the first of two files with the same name. Its details must win here too.
        var details = new Dictionary<string, FileDetails>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var entry in device.List(folder))
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Details == null)
                {
                    folders.Add(entry.Path);
                }
                else
                {
                    files.Add(entry.Path);
                    details.TryAdd(entry.Path, entry.Details);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !DeviceErrors.IsConnectionLost(ex))
        {
            // One unreadable file must not hide the rest. List names only, and look up the details that are still missing.
            logger.LogDebug(ex, "Could not list {Folder} with details.", folder);
            folders = device.ListFolders(folder).ToList();
            files = device.ListFiles(folder).ToList();
        }

        // The device library hides errors in the middle of a listing. After a lost connection, the rest would be missing silently.
        device.EnsureReachable(folder);
        return new FolderContents(folders, Describe(files, details, ct));
    }

    private IEnumerable<ScannedFile> Describe(List<string> files, Dictionary<string, FileDetails> details, CancellationToken ct)
    {
        var media = files.Where(MediaTypeHelper.IsMediaFile).ToList();
        var sameName = media.ToLookup(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase);
        var editFiles = EditFiles.GroupByPhoto(files);
        foreach (string path in media)
        {
            ct.ThrowIfCancellationRequested();
            var type = IsLivePhoto(sameName[Path.GetFileNameWithoutExtension(path)])
                ? MediaType.LivePhoto
                : MediaTypeHelper.DetermineMediaType(Path.GetFileName(path));
            yield return DescribeFile(path, type) with
            {
                EditFiles = [.. editFiles[path].Select(edit => DescribeFile(edit, MediaType.EditFile))]
            };
        }

        ScannedFile DescribeFile(string path, MediaType type)
        {
            var known = details.GetValueOrDefault(path) ?? LookUp(path);

            // Using the current time here would make the file look new on every run.
            return new ScannedFile(
                SourcePath: path,
                FileName: Path.GetFileName(path),
                FileSize: known?.Size ?? 0L,
                CreationDate: known?.Created ?? known?.Modified ?? DateTime.UnixEpoch,
                ModificationDate: known?.Modified,
                MediaType: type);
        }
    }

    private FileDetails? LookUp(string path)
    {
        try
        {
            return device.GetDetails(path);
        }
        catch (Exception ex) when (!DeviceErrors.IsConnectionLost(ex))
        {
            // After a lost connection, going on would list every other file without a size or date, and copy them again as new.
            logger.LogDebug(ex, "Could not retrieve file info for {FilePath}.", path);
            return null;
        }
    }

    private static bool IsLivePhoto(IEnumerable<string> sameName)
    {
        var extensions = sameName.Select(path => Path.GetExtension(path).ToUpperInvariant()).ToList();
        return extensions.Contains(".MOV") && extensions.Exists(extension => extension is ".HEIC" or ".JPG" or ".JPEG");
    }
}
