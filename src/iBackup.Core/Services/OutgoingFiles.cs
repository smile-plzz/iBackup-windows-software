namespace iBackup.Core.Services;

using iBackup.Core.Models;

/// <summary>
/// The files that a paired phone may fetch. Kept in memory only, and the originals are only ever read.
/// </summary>
public sealed class OutgoingFiles
{
    /// <summary>The most files in the queue. A phone page with more becomes slow.</summary>
    public const int Limit = 500;

    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".heic"] = "image/heic",
        [".heif"] = "image/heif",
        [".png"] = "image/png",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".tif"] = "image/tiff",
        [".tiff"] = "image/tiff",
        [".bmp"] = "image/bmp",
        [".dng"] = "image/x-adobe-dng",
        [".mov"] = "video/quicktime",
        [".mp4"] = "video/mp4",
        [".m4v"] = "video/mp4"
    };

    private static readonly HashSet<string> OtherVideos = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".avi", ".wmv", ".flv", ".webm", ".mpg", ".mpeg", ".mts", ".m2ts", ".ts", ".vob", ".ogv", ".3gp"
    };

    private readonly object _gate = new();
    private readonly List<OutgoingFile> _files = [];

    /// <summary>Raised when a phone opens or downloads a file.</summary>
    public event EventHandler<OutgoingFile>? StateChanged;

    /// <summary>Gets the queue, including files that were turned down.</summary>
    public IReadOnlyList<OutgoingFile> Files
    {
        get
        {
            lock (_gate)
            {
                return [.. _files];
            }
        }
    }

    /// <summary>
    /// Queues files, and the photos and videos inside folders. Files that iPhone Photos cannot take are listed with the reason.
    /// </summary>
    /// <param name="paths">Files and folders.</param>
    /// <returns>False when the queue is full and some files were left out.</returns>
    public bool Add(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        foreach (string path in paths.SelectMany(Expand))
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                continue;
            }

            string? contentType = ContentTypes.GetValueOrDefault(file.Extension);
            var item = new OutgoingFile(file, contentType, FindRejection(file, contentType));
            lock (_gate)
            {
                int index = _files.FindIndex(known => known.Path.Equals(item.Path, StringComparison.OrdinalIgnoreCase));
                if (index < 0 && _files.Count >= Limit)
                {
                    return false;
                }

                if (index < 0)
                {
                    _files.Add(item);
                }
                else if (_files[index].State != OutgoingState.Waiting || _files[index].FindProblem() != null)
                {
                    // Adding a file again means sending it again, in its current version.
                    _files[index] = item;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Stops offering a file.
    /// </summary>
    public void Remove(string id)
    {
        lock (_gate)
        {
            _files.RemoveAll(file => file.Id == id);
        }
    }

    /// <summary>
    /// Stops offering every file.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            _files.Clear();
        }
    }

    /// <summary>
    /// Finds a file that may be sent.
    /// </summary>
    internal OutgoingFile? Find(string? id) => Files.FirstOrDefault(file => file.Id == id && file.Rejection == null);

    /// <summary>
    /// Records what the phone received.
    /// </summary>
    internal void Deliver(OutgoingFile file, long from, long end, bool isDownload)
    {
        if (file.Deliver(from, end, isDownload))
        {
            StateChanged?.Invoke(this, file);
        }
    }

    private static IEnumerable<string> Expand(string path)
    {
        if (!Directory.Exists(path))
        {
            return [path];
        }

        // The depth limit ends loops made by folder links. Hidden and system files are skipped by default.
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 20 };
        return Directory.EnumerateFiles(path, "*", options)
            .Where(file => ContentTypes.ContainsKey(Path.GetExtension(file)) || OtherVideos.Contains(Path.GetExtension(file)));
    }

    private static string? FindRejection(FileInfo file, string? contentType)
    {
        if (OtherVideos.Contains(file.Extension))
        {
            return $"iPhone Photos cannot take {file.Extension.ToLowerInvariant()} videos. Convert it to MP4 first.";
        }

        if (contentType == null)
        {
            return "Not a type iBackup can send. Use JPEG, HEIC, PNG, GIF, WebP, TIFF, BMP, DNG, MP4, or MOV.";
        }

        return file.Length == 0 ? "This file is empty." : null;
    }
}
