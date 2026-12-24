namespace iBackup.Core.Services;

using System.Security.Cryptography;
using System.Text.RegularExpressions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.Extensions.Logging;

/// <summary>
/// One of several PC files with the same content.
/// </summary>
/// <param name="Path">The file.</param>
/// <param name="SavedAt">When it was first recorded.</param>
/// <param name="HasNumber">Whether iBackup added a number to its name, because the name was taken.</param>
public sealed record DuplicateFile(string Path, DateTime SavedAt, bool HasNumber)
{
    /// <summary>Gets other recorded paths that lead to this same file, through a folder link or a hard link.</summary>
    public IReadOnlyList<string> OtherPaths { get; init; } = [];
}

/// <summary>
/// Separate PC files with the same content.
/// </summary>
/// <param name="Sha256Hash">The fingerprint they share.</param>
/// <param name="FileSize">The size of each file.</param>
/// <param name="Files">The files. The one suggested to keep comes first.</param>
public sealed record DuplicateGroup(string Sha256Hash, long FileSize, IReadOnlyList<DuplicateFile> Files);

/// <summary>
/// What happened to the extra files.
/// </summary>
public sealed class DuplicateRemoval
{
    /// <summary>Gets the files that are in the Recycle Bin now.</summary>
    public List<string> Recycled { get; } = [];

    /// <summary>Gets the files that are still there, each with the reason.</summary>
    public List<(string Path, string Reason)> Kept { get; } = [];
}

/// <summary>
/// Finds saved files with identical content, and recycles the ones the user does not want.
/// </summary>
public sealed partial class DuplicateFinder(
    IManifestRepository repository, BackupStore store, IRecycleBin recycleBin, ILogger<DuplicateFinder> logger)
{
    private const string Stopped = "Stopped before this file.";

    /// <summary>
    /// Compares the content of every saved file that has the same size as another one.
    /// </summary>
    /// <param name="progress">Receives the number of files compared and the total.</param>
    /// <param name="ct">Cancels the search.</param>
    public async Task<IReadOnlyList<DuplicateGroup>> FindAsync(IProgress<(int Checked, int Total)>? progress = null, CancellationToken ct = default)
    {
        // Edits belong beside their photo, so the same edits under another name are not a duplicate.
        var candidates = (await repository.GetRecordsAsync())
            .Where(record => record.MediaType != MediaType.EditFile)
            .GroupBy(record => record.DestPath, StringComparer.OrdinalIgnoreCase)
            .Select(records => (Info: new FileInfo(records.Key), Records: records))
            .Where(file => file.Info is { Exists: true, Length: > 0 })
            .GroupBy(file => file.Info.Length)
            .Where(sameSize => sameSize.Count() > 1)
            .SelectMany(sameSize => sameSize)
            .ToList();

        var files = new List<(string Hash, string Identity, long Size, DuplicateFile File)>();
        for (int i = 0; i < candidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string path = candidates[i].Records.Key;
            try
            {
                string hash = await BackupEngine.ComputeFileHashAsync(path, ct);
                var file = new DuplicateFile(path, candidates[i].Records.Min(record => record.BackupDate), candidates[i].Records.All(HasNumber));
                files.Add((hash, FileIdentity.GetKey(path), candidates[i].Info.Length, file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not compare {Path}.", path);
            }

            progress?.Report((i + 1, candidates.Count));
        }

        // Two paths or hard links to one file take no extra space, and removing one could remove the only copy.
        return files
            .GroupBy(file => file.Hash)
            .Select(same => new DuplicateGroup(
                same.Key,
                same.First().Size,
                Order(same.GroupBy(file => file.Identity).Select(paths => Combine(paths.Select(file => file.File)))).ToList()))
            .Where(group => group.Files.Count > 1)
            .OrderByDescending(group => group.FileSize * (group.Files.Count - 1))
            .ToList();
    }

    /// <summary>
    /// Moves every file of a group except one to the Recycle Bin, and points their records to the one that is kept.
    /// Everything is checked again first.
    /// </summary>
    /// <param name="group">The group, as it was listed.</param>
    /// <param name="keep">The path of the file to keep.</param>
    /// <param name="ct">Stops before the next file.</param>
    public Task<DuplicateRemoval> RemoveExtrasAsync(DuplicateGroup group, string keep, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (!group.Files.Any(file => file.Path == keep))
        {
            throw new ArgumentException("The file to keep is not in this group.", nameof(keep));
        }

        // A backup must not record something against an extra file while it goes away.
        return store.RunAloneAsync(() => RemoveAsync(group, keep, ct), ct);
    }

    private async Task<DuplicateRemoval> RemoveAsync(DuplicateGroup group, string keep, CancellationToken ct)
    {
        var result = new DuplicateRemoval();
        var extras = group.Files.Where(file => file.Path != keep).ToList();
        FileStream kept;
        try
        {
            // While this is open, no program can change or delete the file that stays, by any of its paths.
            kept = new FileStream(keep, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.Kept.AddRange(extras.Select(file => (file.Path, $"The file to keep could not be opened. {ex.Message}")));
            return result;
        }

        await using (kept)
        {
            if (Convert.ToHexString(await SHA256.HashDataAsync(kept, ct)).ToLowerInvariant() != group.Sha256Hash)
            {
                result.Kept.AddRange(extras.Select(file => (file.Path, "The file to keep has changed since the list was made.")));
                return result;
            }

            string keptIdentity = FileIdentity.GetKey(keep);
            foreach (var file in extras)
            {
                string? problem = ct.IsCancellationRequested ? Stopped : await RemoveExtraAsync(file, keep, keptIdentity, group.Sha256Hash, ct);
                if (problem != null)
                {
                    result.Kept.Add((file.Path, problem));
                }
                else
                {
                    result.Recycled.Add(file.Path);
                }
            }
        }

        logger.LogInformation("Moved {Count} duplicates of {Path} to the Recycle Bin, and kept {Kept}.", result.Recycled.Count, keep, result.Kept.Count);
        return result;
    }

    /// <summary>
    /// Recycles one extra file. Returns the reason when it was kept.
    /// </summary>
    private async Task<string?> RemoveExtraAsync(DuplicateFile file, string keep, string keptIdentity, string hash, CancellationToken ct)
    {
        string path = file.Path;
        var records = await repository.FindByPathAsync(path);
        try
        {
            if (!File.Exists(path))
            {
                return "The file is no longer there.";
            }

            if (FileIdentity.GetKey(path) == keptIdentity)
            {
                return "This is the same file as the one to keep.";
            }

            if (await BackupEngine.ComputeFileHashAsync(path, ct) != hash)
            {
                return "The file has changed since the list was made.";
            }

            // A folder link gives one file two paths, and both end when it is recycled. Hard links stay.
            foreach (string other in file.OtherPaths.Where(other => FileIdentity.GetRealPath(other) == FileIdentity.GetRealPath(path)))
            {
                records.AddRange(await repository.FindByPathAsync(other));
            }
        }
        catch (OperationCanceledException)
        {
            return Stopped;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"The file could not be read. {ex.Message}";
        }

        // The records move first. If iBackup stops here, they point to the file that stays, which has the same content.
        var back = records.Select(record => (Record: record, Path: record.DestPath)).ToList();
        await repository.MoveRecordsAsync(records.Select(record => new RecordMove(record, keep)).ToList(), filesMoved: false, CancellationToken.None);

        string? problem = null;
        try
        {
            if (!recycleBin.TryRecycle(path))
            {
                problem = "Windows could not move it to the Recycle Bin. External and network drives often have none.";
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not recycle {Path}.", path);
            problem = ex.Message;
        }

        if (!File.Exists(path))
        {
            return null;
        }

        foreach (var record in records)
        {
            record.DestPath = keep;
        }

        await repository.MoveRecordsAsync(back.Select(old => new RecordMove(old.Record, old.Path)).ToList(), filesMoved: false, CancellationToken.None);
        return problem ?? "The file is still there.";
    }

    private static DuplicateFile Combine(IEnumerable<DuplicateFile> paths)
    {
        var ordered = Order(paths).ToList();
        return ordered[0] with { OtherPaths = ordered.Skip(1).Select(file => file.Path).ToList() };
    }

    private static IOrderedEnumerable<DuplicateFile> Order(IEnumerable<DuplicateFile> files) => files
        .OrderBy(file => file.HasNumber)
        .ThenBy(file => file.SavedAt)
        .ThenBy(file => file.Path.Length)
        .ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Checks for a number that was added to the name. A name that ends with -1 on the phone too does not count.
    /// </summary>
    private static bool HasNumber(BackupFileRecord record)
    {
        var number = NumberRegex().Match(Path.GetFileNameWithoutExtension(record.DestPath));
        return number.Success && !Path.GetFileNameWithoutExtension(record.FileName).EndsWith(number.Value, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"-\d+$")]
    private static partial Regex NumberRegex();
}
