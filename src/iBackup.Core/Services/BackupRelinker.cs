namespace iBackup.Core.Services;

using System.Globalization;
using System.Text.RegularExpressions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.Extensions.Logging;

/// <summary>
/// A missing file that was found again.
/// </summary>
/// <param name="Records">Every record of the file.</param>
/// <param name="NewPath">Where the file is now.</param>
/// <param name="HasSameFingerprint">
/// True when its content matches the recorded fingerprint. Without a recorded fingerprint, only the name, size, and date were compared.
/// </param>
public sealed record FoundFile(IReadOnlyList<BackupFileRecord> Records, string NewPath, bool HasSameFingerprint);

/// <summary>
/// A missing file whose name was found, but not its content.
/// </summary>
/// <param name="Record">The record.</param>
/// <param name="Path">The file with the same name.</param>
/// <param name="Reason">Why it was not accepted.</param>
public sealed record DifferentFile(BackupFileRecord Record, string Path, string Reason);

/// <summary>
/// What a search for moved files found. Nothing changes until it is applied.
/// </summary>
public sealed class RelinkPlan
{
    /// <summary>Gets the folder that was searched.</summary>
    public required string Folder { get; init; }

    /// <summary>Gets the files that were found.</summary>
    public List<FoundFile> Found { get; } = [];

    /// <summary>Gets the files that have the right name but not the right content.</summary>
    public List<DifferentFile> Different { get; } = [];

    /// <summary>Gets the files that were not found.</summary>
    public List<BackupFileRecord> NotFound { get; } = [];

    /// <summary>Gets the number of files that were missing.</summary>
    public int Total => Found.Count + Different.Count + NotFound.Count;

    /// <summary>
    /// Works out where a backup folder is now, when most of the files that were in it moved together.
    /// </summary>
    /// <returns>The new folder, or null when the old one still fits.</returns>
    public string? FindNewFolder(string oldFolder)
    {
        var inside = Found.Where(file => FileIdentity.IsInside(file.Records[0].DestPath, oldFolder)).ToList();
        var best = inside
            .Select(file => (Path: file.NewPath, End: Path.DirectorySeparatorChar + Path.GetRelativePath(oldFolder, file.Records[0].DestPath)))
            .Where(file => file.Path.EndsWith(file.End, StringComparison.OrdinalIgnoreCase))
            .GroupBy(file => file.Path[..^file.End.Length], StringComparer.OrdinalIgnoreCase)
            .MaxBy(group => group.Count());
        if (best == null || best.Count() * 2 <= inside.Count)
        {
            return null;
        }

        // "D:" alone means the current folder of that drive.
        string folder = best.Key.EndsWith(':') ? best.Key + Path.DirectorySeparatorChar : best.Key;
        return folder.Equals(Path.TrimEndingDirectorySeparator(oldFolder), StringComparison.OrdinalIgnoreCase) ? null : folder;
    }
}

/// <summary>
/// Finds backed up files that were moved to another folder, and updates their records. It never moves or changes a file.
/// </summary>
public sealed partial class BackupRelinker(IManifestRepository repository, ILogger<BackupRelinker> logger)
{
    /// <summary>File systems round times, FAT to two seconds.</summary>
    private static readonly TimeSpan DateTolerance = TimeSpan.FromSeconds(2);

    /// <summary>Versions before 0.3.0 kept the time of copying as the file date, just before the record was written.</summary>
    private static readonly TimeSpan CopyTolerance = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Looks for every missing file in a folder and its subfolders.
    /// </summary>
    /// <param name="folder">Where the files are now.</param>
    /// <param name="progress">Receives the number of missing files checked and their total.</param>
    /// <param name="ct">Cancels the search.</param>
    public async Task<RelinkPlan> FindAsync(string folder, IProgress<(int Checked, int Total)>? progress = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        folder = Path.GetFullPath(folder);
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"{folder} was not found.");
        }

        // Records that were marked as missing before are worth finding too. Their file can even be back in its place.
        var plan = new RelinkPlan { Folder = folder };
        var hashes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<List<BackupFileRecord>>();
        foreach (var group in (await repository.GetRecordsAsync(includeMissing: true)).GroupBy(record => record.DestPath, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(group.Key);
            foreach (var records in SplitByContent(group.Where(record => !file.Exists || record.Status == BackupStatus.Missing)))
            {
                if (file.Exists && await FindDifferenceAsync(file, records, hashes, ct) == null)
                {
                    plan.Found.Add(new FoundFile(records, group.Key, records[0].Sha256Hash != null));
                }
                else
                {
                    missing.Add(records);
                }
            }
        }

        if (missing.Count == 0)
        {
            return plan;
        }

        progress?.Report((0, missing.Count));
        var files = ListFiles(folder, ct).ToLookup(file => NormalizeName(file.Name), StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < missing.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await FindFileAsync(missing[i], files, hashes, plan, ct);
            progress?.Report((i + 1, missing.Count));
        }

        logger.LogInformation(
            "Looked for {Total} missing files: {Found} found, {Different} different, {NotFound} not found.",
            plan.Total, plan.Found.Count, plan.Different.Count, plan.NotFound.Count);
        return plan;
    }

    /// <summary>
    /// Points the records to the files that were found, in one step.
    /// </summary>
    /// <returns>The number of files whose records changed. Files that disappeared since the search are left out.</returns>
    public async Task<int> ApplyAsync(RelinkPlan plan, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var present = plan.Found.Where(file => new FileInfo(file.NewPath) is { Exists: true } info && info.Length == file.Records[0].FileSize).ToList();
        await repository.MoveRecordsAsync(
            present.SelectMany(file => file.Records.Select(record => new RecordMove(record, file.NewPath))).ToList(), filesMoved: true, ct);
        logger.LogInformation("Updated the records of {Count} moved files.", present.Count);
        return present.Count;
    }

    /// <summary>
    /// Changes the backup folder in Settings wherever it still points to the place the files came from.
    /// </summary>
    public static async Task MoveBackupFoldersAsync(ISettingsStore settings, RelinkPlan plan)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(plan);
        foreach (var device in settings.Devices)
        {
            if (device.DestinationPath != null && plan.FindNewFolder(device.DestinationPath) is { } moved)
            {
                await settings.UpdateDeviceAsync(device.Udid, profile => profile.DestinationPath = moved);
            }
        }

        if (plan.FindNewFolder(settings.Preferences.DestinationPath) is { } folder)
        {
            await settings.UpdateAsync(preferences => preferences.DestinationPath = folder);
        }
    }

    /// <summary>
    /// Records of one path normally describe the same content. If they do not, each content is looked for on its own.
    /// A record without a fingerprint joins one of the same size.
    /// </summary>
    private static IEnumerable<List<BackupFileRecord>> SplitByContent(IEnumerable<BackupFileRecord> records)
    {
        var all = records.ToList();
        return all
            .GroupBy(record => (record.FileSize, record.Sha256Hash ?? all.Find(other => other.Sha256Hash != null && other.FileSize == record.FileSize)?.Sha256Hash))
            .Select(group => group.OrderBy(record => record.Sha256Hash == null).ToList());
    }

    private static async Task FindFileAsync(
        List<BackupFileRecord> records, ILookup<string, FileInfo> files, Dictionary<string, string?> hashes, RelinkPlan plan, CancellationToken ct)
    {
        // The first record has the fingerprint, if any of them does.
        var record = records[0];
        string name = Path.GetFileName(record.DestPath);
        var sameName = files[NormalizeName(name)].Concat(files[NormalizeName(record.FileName)])
            .DistinctBy(file => file.FullName, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(file => CountSharedFolders(file.FullName, record.DestPath))
            .ThenByDescending(file => file.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .ThenBy(file => file.FullName.Length)
            .ThenBy(file => file.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        DifferentFile? different = null;
        foreach (var file in sameName)
        {
            string? problem = await FindDifferenceAsync(file, records, hashes, ct);
            if (problem == null)
            {
                plan.Found.Add(new FoundFile(records, file.FullName, record.Sha256Hash != null));
                return;
            }

            // iPhones reuse names, so another size in another folder is simply another photo.
            bool isExpectedPlace = CountSharedFolders(file.FullName, record.DestPath) > 0
                || Path.GetDirectoryName(file.FullName) == Path.TrimEndingDirectorySeparator(plan.Folder);
            if (file.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && (file.Length == record.FileSize || isExpectedPlace))
            {
                different ??= new DifferentFile(record, file.FullName, problem);
            }
        }

        if (different != null)
        {
            plan.Different.Add(different);
        }
        else
        {
            plan.NotFound.Add(record);
        }
    }

    /// <summary>
    /// Compares a file with its records, and returns why it is not the recorded one. The first record has the fingerprint, if any does.
    /// </summary>
    private static async Task<string?> FindDifferenceAsync(
        FileInfo file, List<BackupFileRecord> records, Dictionary<string, string?> hashes, CancellationToken ct)
    {
        var record = records[0];
        return file.Length != record.FileSize ? "Its size is different."
            : record.Sha256Hash == null ? (HasRecordedDate(file, records) ? null : "Its date is different, and no fingerprint was recorded.")
            : await GetHashAsync(file.FullName, hashes, ct) is not { } hash ? "It could not be read."
            : hash == record.Sha256Hash ? null : "Its content is different.";
    }

    /// <summary>
    /// Lists the files below a folder. Links to other folders are skipped, because they can lead back.
    /// </summary>
    private static IEnumerable<FileInfo> ListFiles(string root, CancellationToken ct)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
        var folders = new Stack<DirectoryInfo>([new DirectoryInfo(root)]);
        while (folders.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var file in folder.EnumerateFiles("*", options))
            {
                yield return file;
            }

            // OneDrive folders are also reparse points, so only real links count.
            foreach (var child in folder.EnumerateDirectories("*", options).Where(child => child.LinkTarget == null))
            {
                folders.Push(child);
            }
        }
    }

    private static async Task<string?> GetHashAsync(string path, Dictionary<string, string?> hashes, CancellationToken ct)
    {
        if (!hashes.TryGetValue(path, out string? hash))
        {
            try
            {
                hash = await BackupEngine.ComputeFileHashAsync(path, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                hash = null;
            }

            hashes[path] = hash;
        }

        return hash;
    }

    private static bool HasRecordedDate(FileInfo file, List<BackupFileRecord> records)
    {
        bool IsSame(DateTime? date) =>
            date is { Year: > 1980 } known && (known.ToUniversalTime() - file.LastWriteTimeUtc).Duration() <= DateTolerance;

        bool WasJustCopied(DateTime recorded)
        {
            var age = recorded.ToUniversalTime() - file.LastWriteTimeUtc;
            return age >= -DateTolerance && age <= CopyTolerance;
        }

        return records.Exists(record => IsSame(record.ModificationDate) || IsSame(record.CreationDate) || WasJustCopied(record.BackupDate));
    }

    /// <summary>
    /// Counts how many folders above the file have the same name in both paths, starting at the file.
    /// </summary>
    private static int CountSharedFolders(string first, string second)
    {
        var firstFolders = Path.GetDirectoryName(first)?.Split(Path.DirectorySeparatorChar) ?? [];
        var secondFolders = Path.GetDirectoryName(second)?.Split(Path.DirectorySeparatorChar) ?? [];
        return firstFolders.Reverse().Zip(secondFolders.Reverse())
            .TakeWhile(pair => pair.First.Equals(pair.Second, StringComparison.OrdinalIgnoreCase))
            .Count();
    }

    /// <summary>
    /// Removes the number that iBackup or File Explorer adds to a name that is taken: IMG-1.JPG and IMG (1).JPG become IMG.JPG.
    /// </summary>
    private static string NormalizeName(string name) =>
        NumberRegex().Replace(Path.GetFileNameWithoutExtension(name), string.Empty) + Path.GetExtension(name);

    [GeneratedRegex(@"(-\d+| \(\d+\))$")]
    private static partial Regex NumberRegex();
}
