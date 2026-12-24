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

    /// <summary>Gets records whose file differs from what was saved.</summary>
    public List<BackupFileRecord> Changed { get; } = [];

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
/// Checks that recorded copies still exist and are unchanged. It never changes a file.
/// </summary>
public sealed class BackupVerifier(IManifestRepository repository, ILogger<BackupVerifier> logger)
{
    private const int PageSize = 500;

    /// <summary>
    /// Checks every recorded file.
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
        for (int i = 0; i < records.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await CheckAsync(records[i], report, roots, ct);
            progress?.Report((i + 1, records.Count));
        }

        logger.LogInformation(
            "Verified the backup: {Ok} match, {SizeOnly} size only, {Missing} missing, {Changed} changed, {Unreadable} unreadable, {Unavailable} unavailable.",
            report.Verified, report.SizeOnly, report.Missing.Count, report.Changed.Count, report.Unreadable.Count, report.Unavailable.Count);
        return report;
    }

    /// <summary>
    /// Marks files as missing, so the next backup copies them again if they are still on the device. Files that are there
    /// again are left alone.
    /// </summary>
    public async Task MarkMissingAsync(IReadOnlyCollection<BackupFileRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        foreach (var record in records.Where(record => !File.Exists(record.DestPath)))
        {
            await repository.MarkMissingAsync(record.DestPath);
        }
    }

    private static async Task CheckAsync(BackupFileRecord record, VerificationReport report, Dictionary<string, bool> roots, CancellationToken ct)
    {
        string root = Path.GetPathRoot(record.DestPath) ?? string.Empty;
        if (!roots.TryGetValue(root, out bool available))
        {
            roots[root] = available = root.Length > 0 && Directory.Exists(root);
        }

        // An unplugged drive says nothing about the files on it.
        if (!available)
        {
            report.Unavailable.Add(record);
            report.UnavailableDrives.Add(root);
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
