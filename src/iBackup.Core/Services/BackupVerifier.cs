namespace iBackup.Core.Services;

using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.Extensions.Logging;

/// <summary>
/// Result of checking the backup folder against the manifest.
/// </summary>
public sealed class VerificationReport
{
    /// <summary>Gets the number of files whose content matches its recorded fingerprint.</summary>
    public int Verified { get; internal set; }

    /// <summary>Gets the number of files that exist with the right size but have no fingerprint to compare.</summary>
    public int SizeOnly { get; internal set; }

    /// <summary>Gets records whose file is gone.</summary>
    public List<BackupFileRecord> Missing { get; } = [];

    /// <summary>Gets records whose file differs from what was saved, because someone edited it or because it is damaged.</summary>
    public List<BackupFileRecord> Changed { get; } = [];

    /// <summary>Gets those of the <see cref="Changed"/> files that are empty or shorter than when they were saved.</summary>
    public List<BackupFileRecord> Shorter { get; } = [];

    /// <summary>Gets how many of the verified files had been marked as missing, and are back in their place.</summary>
    public int Restored { get; internal set; }

    /// <summary>Gets records whose file exists but could not be read.</summary>
    public List<BackupFileRecord> Unreadable { get; } = [];

    /// <summary>Gets records whose file is on a drive that is not connected.</summary>
    public List<BackupFileRecord> Unavailable { get; } = [];

    /// <summary>Gets the drives that are not connected.</summary>
    public SortedSet<string> UnavailableDrives { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the number of files checked.</summary>
    public int Total => Verified + SizeOnly + Missing.Count + Changed.Count + Unreadable.Count + Unavailable.Count;
}

/// <summary>
/// Checks that recorded copies still exist and are unchanged. It never changes a file, only records.
/// </summary>
public sealed class BackupVerifier(IManifestRepository repository, ILogger<BackupVerifier> logger)
{
    private const int PageSize = 500;

    /// <summary>
    /// Checks every recorded file. Files that were marked as missing, and are back with the same content, count as saved again.
    /// </summary>
    /// <param name="progress">Receives the number checked and the total.</param>
    /// <param name="ct">Cancels the check.</param>
    public async Task<VerificationReport> VerifyAsync(IProgress<(int Checked, int Total)>? progress = null, CancellationToken ct = default)
    {
        var query = new LibraryQuery { IncludeEditFiles = true };
        int total = (await repository.GetLibrarySummaryAsync(query)).Files;
        var records = new List<BackupFileRecord>(total);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await repository.GetFilesAsync(query, records.Count, PageSize);
            records.AddRange(page);
            if (page.Count < PageSize)
            {
                break;
            }
        }

        var report = new VerificationReport();
        var roots = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var back = (await repository.GetRecordsAsync(includeMissing: true))
            .Where(record => record.Status == BackupStatus.Missing && IsAvailable(record.DestPath, roots) && File.Exists(record.DestPath))
            .GroupBy(record => record.DestPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        total = records.Count + back.Count;
        for (int i = 0; i < records.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await CheckAsync(records[i], report, roots, ct);
            progress?.Report((i + 1, total));
        }

        for (int i = 0; i < back.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await RestoreAsync([.. back[i]], report, ct);
            progress?.Report((records.Count + i + 1, total));
        }

        logger.LogInformation(
            "Verified the backup: {Ok} match ({Restored} back), {SizeOnly} size only, {Missing} missing, {Changed} changed, {Unreadable} unreadable, {Unavailable} unavailable.",
            report.Verified, report.Restored, report.SizeOnly, report.Missing.Count, report.Changed.Count, report.Unreadable.Count, report.Unavailable.Count);
        return report;
    }

    /// <summary>
    /// Marks files as missing, so the next backup copies them again if they are still on the device. A changed file stays
    /// where it is, and the repeated copy goes beside it. Files that are as recorded by now are left alone.
    /// </summary>
    public async Task MarkMissingAsync(IReadOnlyCollection<BackupFileRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        foreach (var record in records)
        {
            if (!await IsAsRecordedAsync(record))
            {
                await repository.MarkMissingAsync(record.DestPath);
            }
        }
    }

    private static async Task<bool> IsAsRecordedAsync(BackupFileRecord record)
    {
        try
        {
            var file = new FileInfo(record.DestPath);
            return file.Exists && file.Length == record.FileSize
                && (string.IsNullOrEmpty(record.Sha256Hash) || await BackupEngine.ComputeFileHashAsync(record.DestPath) == record.Sha256Hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Takes back the records of one file that was marked as missing. Only a fingerprint proves that it is the same file.
    /// </summary>
    private async Task RestoreAsync(List<BackupFileRecord> records, VerificationReport report, CancellationToken ct)
    {
        string path = records[0].DestPath;
        try
        {
            long length = new FileInfo(path).Length;
            if (!records.Exists(record => record.FileSize == length && !string.IsNullOrEmpty(record.Sha256Hash)))
            {
                return;
            }

            string hash = await BackupEngine.ComputeFileHashAsync(path, ct);
            var same = records.Where(record => record.FileSize == length && record.Sha256Hash == hash).ToList();
            if (same.Count > 0)
            {
                await repository.MoveRecordsAsync(same.Select(record => new RecordMove(record, path)).ToList(), filesMoved: false, ct);
                report.Restored++;
                report.Verified++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not check whether {Path} is back.", path);
        }
    }

    /// <summary>
    /// Returns whether the drive of a file is connected. An unplugged drive says nothing about the files on it.
    /// </summary>
    private static bool IsAvailable(string path, Dictionary<string, bool> roots)
    {
        string root = Path.GetPathRoot(path) ?? string.Empty;
        if (!roots.TryGetValue(root, out bool available))
        {
            roots[root] = available = root.Length > 0 && Directory.Exists(root);
        }

        return available;
    }

    private static async Task CheckAsync(BackupFileRecord record, VerificationReport report, Dictionary<string, bool> roots, CancellationToken ct)
    {
        if (!IsAvailable(record.DestPath, roots))
        {
            report.Unavailable.Add(record);
            report.UnavailableDrives.Add(Path.GetPathRoot(record.DestPath) ?? string.Empty);
            return;
        }

        try
        {
            var file = new FileInfo(record.DestPath);
            if (!file.Exists)
            {
                report.Missing.Add(record);
            }
            else if (file.Length != record.FileSize)
            {
                report.Changed.Add(record);
                if (file.Length < record.FileSize)
                {
                    report.Shorter.Add(record);
                }
            }
            else if (string.IsNullOrEmpty(record.Sha256Hash))
            {
                report.SizeOnly++;
            }
            else if (await BackupEngine.ComputeFileHashAsync(record.DestPath, ct) == record.Sha256Hash)
            {
                report.Verified++;
            }
            else
            {
                report.Changed.Add(record);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            report.Unreadable.Add(record);
        }
    }
}
