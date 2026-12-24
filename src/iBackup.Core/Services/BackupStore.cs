namespace iBackup.Core.Services;

using System.Globalization;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.Extensions.Logging;

/// <summary>
/// How a received file was stored.
/// </summary>
public enum StoreOutcome
{
    /// <summary>The file was added.</summary>
    Added,

    /// <summary>The file was added, and the older version of the same photo went to the Recycle Bin.</summary>
    Replaced,

    /// <summary>A saved file has the same content, so the received one is not needed.</summary>
    Identical
}

/// <summary>
/// Puts received files into the backup folder and records them. USB and Wi-Fi backup share these rules: the same
/// content is kept once, and a file is replaced only by a new version of the same photo.
/// </summary>
/// <remarks>
/// A new version is complete and on record before the old one is touched, so stopping at any point loses neither.
/// </remarks>
public sealed class BackupStore(IManifestRepository repository, IRecycleBin recycleBin, ILogger<BackupStore> logger)
{
    /// <summary>A listed size that no device reports. It keeps the record of a file that is about to move apart.</summary>
    private const long MovingSize = -1;

    // Two uploads with the same content or the same name must not pass each other.
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Gets a temporary name beside the final one, where the file is received before it is checked.
    /// </summary>
    public static string GetReceivePath(string destination) => $"{destination}.{Guid.NewGuid():N}.partial";

    /// <summary>
    /// Stores a received file. The caller removes the received file afterwards if it is still there.
    /// </summary>
    /// <param name="received">The complete file, under a temporary name in the folder of <paramref name="destination"/>.</param>
    /// <param name="destination">The name the file should get. Another free name is used when it is taken.</param>
    /// <param name="record">
    /// Describes the file. The final path and the fingerprint are filled in. <see cref="BackupFileRecord.FileSize"/> is the received size.
    /// </param>
    /// <param name="alwaysHash">Whether to record a fingerprint even when no comparison needs it.</param>
    /// <param name="ct">Cancels the comparison. Once the file is being put in place, it is finished.</param>
    public async Task<StoreOutcome> SaveAsync(
        string received, string destination, BackupFileRecord record, bool alwaysHash, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await _gate.WaitAsync(ct);
        try
        {
            if (new FileInfo(received).Length != record.FileSize)
            {
                throw new IOException("The file did not arrive completely.");
            }

            if (alwaysHash)
            {
                record.Sha256Hash ??= await BackupEngine.ComputeFileHashAsync(received, ct);
            }

            if (await FindIdenticalAsync(received, destination, record, ct) is { } existing)
            {
                // The history lists copied files by session, and this one was not copied.
                record.DestPath = existing;
                record.SessionId = null;
                await repository.RecordBackupAsync(record);
                return StoreOutcome.Identical;
            }

            string? old = await FindReplaceableAsync(record, ct);
            ct.ThrowIfCancellationRequested();

            record.DestPath = MoveToFreeName(received, destination);
            try
            {
                await repository.RecordBackupAsync(record);
            }
            catch
            {
                // Without a record, this file would only be in the way next time.
                File.Delete(record.DestPath);
                throw;
            }

            return old != null && await ReplaceAsync(old, destination, record) ? StoreOutcome.Replaced : StoreOutcome.Added;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Runs work that changes saved files or their records while no received file is being stored.
    /// </summary>
    internal async Task<T> RunAloneAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await work();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Finds a saved file with the same content: one on record, or one that already has the wanted name, which happens
    /// when the database was lost. The files themselves are compared, because a copy may have been edited since.
    /// </summary>
    private async Task<string?> FindIdenticalAsync(string received, string destination, BackupFileRecord record, CancellationToken ct)
    {
        var candidates = new List<string>();
        foreach (var match in await repository.FindBySizeAsync(record.FileSize))
        {
            // An edit file is useful only beside its own photo, so the same edits under another name do not count.
            bool isElsewhere = record.MediaType == MediaType.EditFile && !IsNumberedNameOf(match.DestPath, destination);
            if (!isElsewhere && (match.Sha256Hash == null || record.Sha256Hash == null || match.Sha256Hash == record.Sha256Hash))
            {
                candidates.Add(match.DestPath);
            }
        }

        candidates.AddRange(FindNumberedFiles(destination));
        foreach (string path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists || file.Length != record.FileSize)
                {
                    continue;
                }

                record.Sha256Hash ??= await BackupEngine.ComputeFileHashAsync(received, ct);
                if (await BackupEngine.ComputeFileHashAsync(path, ct) == record.Sha256Hash)
                {
                    return path;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A second copy is better than trusting a file that cannot be read.
                logger.LogWarning(ex, "Could not compare with {Path}.", path);
            }
        }

        return null;
    }

    /// <summary>
    /// Finds the older version that this file may replace, or null when everything must be kept.
    /// </summary>
    private async Task<string?> FindReplaceableAsync(BackupFileRecord record, CancellationToken ct)
    {
        // Without a capture date, the same path could just as well be another photo.
        if (!ScannedFile.IsKnownDate(record.CreationDate))
        {
            return null;
        }

        var old = (await repository.FindVersionsAsync(record)).Find(version => File.Exists(version.DestPath));
        if (old == null)
        {
            return null;
        }

        string? reason = GetReasonToKeep(old, record) is { } different ? different
            : (await repository.FindByPathAsync(old.DestPath)).Exists(other => !IsSamePhoto(other, record)) ? "another record uses it"
            : !await IsUnchangedAsync(old, ct) ? "it was changed on this PC"
            : null;
        if (reason != null)
        {
            logger.LogInformation("Kept the older version {Path}, because {Reason}.", old.DestPath, reason);
            return null;
        }

        return old.DestPath;
    }

    /// <summary>
    /// Compares two versions of one photo, and returns why the new one must not replace the old one.
    /// </summary>
    private static string? GetReasonToKeep(BackupFileRecord old, BackupFileRecord added)
    {
        // Only a file that is certainly whole may replace another one. When iOS converts a file, it usually gets larger.
        if (added.SourceSize <= 0)
        {
            return "the device reported no size for the new version";
        }

        if (added.FileSize < added.SourceSize)
        {
            return "the new version is smaller than the device reported";
        }

        if (added.FileSize > added.SourceSize && !added.IsChecked)
        {
            return "the new version could not be checked";
        }

        if (added.ModificationDate < old.ModificationDate)
        {
            return "the new version has an older date";
        }

        // iOS writes edits again, but never makes an original smaller. That is more likely the optimized version of an
        // iCloud photo. Dates that are missing compare as not newer.
        bool isSmaller = added.FileSize < old.FileSize || added.SourceSize < old.SourceSize;
        bool isEdit = added.MediaType == MediaType.EditFile || EditFiles.IsEditedPhoto(added.FileName);
        return isSmaller && !isEdit && !(added.ModificationDate > old.ModificationDate)
            ? "the new version is smaller, but not newer"
            : null;
    }

    /// <summary>
    /// Recycles the old version and gives its name to the new one, which is already complete and on record.
    /// </summary>
    /// <returns>False when the old version is still there, so both are kept.</returns>
    private async Task<bool> ReplaceAsync(string old, string destination, BackupFileRecord record)
    {
        bool isRecycled = false;
        try
        {
            isRecycled = recycleBin.TryRecycle(old);
            if (!isRecycled)
            {
                logger.LogWarning("Kept the older version {Path}, because it could not be moved to the Recycle Bin.", old);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Kept the older version {Path}.", old);
        }

        // A file also seems gone when its drive was unplugged. Its folder is then gone too.
        if (File.Exists(old) || (!isRecycled && !Directory.Exists(Path.GetDirectoryName(old))))
        {
            return false;
        }

        try
        {
            // The old name is kept, unless the folder or name pattern now leads somewhere else.
            if (IsNumberedNameOf(old, destination))
            {
                // Between the move and the next database write, this second record is the one that is right.
                await repository.RecordBackupAsync(Copy(record, old, MovingSize));
                File.Move(record.DestPath, old, overwrite: false);
                record.DestPath = old;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The new version stays at {Path}.", record.DestPath);
        }

        await repository.RecordReplacementAsync(record, old);
        return true;
    }

    private static async Task<bool> IsUnchangedAsync(BackupFileRecord old, CancellationToken ct)
    {
        try
        {
            // An empty file holds nothing that someone could miss.
            long length = new FileInfo(old.DestPath).Length;
            return length == 0 || (length == old.FileSize
                && (old.Sha256Hash == null || await BackupEngine.ComputeFileHashAsync(old.DestPath, ct) == old.Sha256Hash));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsSamePhoto(BackupFileRecord first, BackupFileRecord second) =>
        first.DeviceUdid == second.DeviceUdid
        && first.SourcePath == second.SourcePath
        && first.FileName == second.FileName
        && first.CreationDate == second.CreationDate;

    private static BackupFileRecord Copy(BackupFileRecord record, string destPath, long sourceSize) => new()
    {
        DeviceUdid = record.DeviceUdid,
        SourcePath = record.SourcePath,
        DestPath = destPath,
        FileName = record.FileName,
        FileSize = record.FileSize,
        SourceSize = sourceSize,
        CreationDate = record.CreationDate,
        ModificationDate = record.ModificationDate,
        Sha256Hash = record.Sha256Hash,
        MediaType = record.MediaType,
        BackupDate = record.BackupDate,
        Status = record.Status,
        SessionId = record.SessionId,
        IsChecked = record.IsChecked
    };

    /// <summary>
    /// Moves a complete file to the wanted name, or to the next free one. It never overwrites a file.
    /// </summary>
    internal static string MoveToFreeName(string received, string destination)
    {
        while (true)
        {
            string candidate = NumberedNames(destination).First(path => !File.Exists(path));
            try
            {
                File.Move(received, candidate, overwrite: false);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate) && File.Exists(received))
            {
                // Another program took the name first. Look for the next free one.
            }
        }
    }

    /// <summary>
    /// Lists the wanted name, then the same name with -1, -2, and so on.
    /// </summary>
    internal static IEnumerable<string> NumberedNames(string destination)
    {
        yield return destination;
        string stem = Path.Combine(Path.GetDirectoryName(destination) ?? string.Empty, Path.GetFileNameWithoutExtension(destination));
        string extension = Path.GetExtension(destination);
        for (int number = 1; number < int.MaxValue; number++)
        {
            yield return $"{stem}-{number}{extension}";
        }
    }

    /// <summary>
    /// Finds the files that have the wanted name or a numbered one. Numbers can be missing, because files can be deleted.
    /// </summary>
    internal static List<string> FindNumberedFiles(string destination)
    {
        string? folder = Path.GetDirectoryName(destination);
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, $"{Path.GetFileNameWithoutExtension(destination)}*{Path.GetExtension(destination)}")
                .Where(path => IsNumberedNameOf(path, destination))
                .OrderBy(path => path.Length).ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : [];
    }

    private static bool IsNumberedNameOf(string path, string destination)
    {
        string stem = Path.ChangeExtension(destination, null);
        string pathStem = Path.ChangeExtension(path, null);
        return Path.GetExtension(path).Equals(Path.GetExtension(destination), StringComparison.OrdinalIgnoreCase)
            && pathStem.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
            && (pathStem.Length == stem.Length
                || (pathStem[stem.Length] == '-' && int.TryParse(pathStem.AsSpan(stem.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _)));
    }
}
