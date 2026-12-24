namespace iBackup.Core.Services;

using System.Text.RegularExpressions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.Extensions.Logging;

/// <summary>
/// Why a phone file is not listed as safe to delete. The order says which reason is closest to being safe.
/// </summary>
public enum NotSafeReason
{
    /// <summary>There is no copy on record.</summary>
    NotSaved,

    /// <summary>The PC file is gone.</summary>
    CopyMissing,

    /// <summary>The PC file is on a drive that is not connected.</summary>
    DriveNotConnected,

    /// <summary>The PC file could not be read.</summary>
    CopyUnreadable,

    /// <summary>The PC file no longer matches its fingerprint.</summary>
    CopyChanged,

    /// <summary>The PC file is smaller than the phone listed, so it may be cut off.</summary>
    CopySmaller,

    /// <summary>The size does not show that the copy is whole: the phone listed none, or another one than the copy has.</summary>
    SizeNotConfirmed,

    /// <summary>No fingerprint was recorded, so the content cannot be checked.</summary>
    NoFingerprint,

    /// <summary>The phone did not report a capture date, so the copy could belong to another photo with the same name.</summary>
    NoDate,

    /// <summary>Deleting the photo on the phone also deletes another file, and that one is not safe.</summary>
    PartNotSafe
}

/// <summary>
/// The result for one file on the phone.
/// </summary>
/// <param name="File">The file on the phone.</param>
/// <param name="Reason">Why it is left out, or null when its copy was checked and is complete.</param>
/// <param name="Copy">The record of the PC copy, if there is one.</param>
/// <param name="OtherFile">The file that keeps this one from being safe, for <see cref="NotSafeReason.PartNotSafe"/>.</param>
public sealed record SafeToDeleteItem(ScannedFile File, NotSafeReason? Reason, BackupFileRecord? Copy, string? OtherFile = null)
{
    /// <summary>Gets a value indicating whether the PC copy was checked and is complete.</summary>
    public bool IsSafe => Reason == null;
}

/// <summary>
/// Compares a phone with its copies on the PC. It only reads: iBackup never deletes anything from a phone.
/// </summary>
public sealed partial class SafeToDeleteChecker(IManifestRepository repository, ILogger<SafeToDeleteChecker> logger)
{
    /// <summary>
    /// Checks the PC copy of every file on the phone, by reading it and comparing its fingerprint.
    /// </summary>
    /// <param name="deviceUdid">The phone.</param>
    /// <param name="files">What the phone lists now.</param>
    /// <param name="progress">Receives the number checked and the total.</param>
    /// <param name="ct">Cancels the check.</param>
    public async Task<IReadOnlyList<SafeToDeleteItem>> CheckAsync(
        string deviceUdid, IReadOnlyList<ScannedFile> files, IProgress<(int Checked, int Total)>? progress = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceUdid);
        ArgumentNullException.ThrowIfNull(files);

        // Several phone files can share one PC file, which needs to be read only once.
        var states = new Dictionary<string, NotSafeReason?>(StringComparer.OrdinalIgnoreCase);
        var items = new List<SafeToDeleteItem>(files.Count);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var item = await CheckFileAsync(deviceUdid, file, states, ct);
            foreach (var edit in file.EditFiles.TakeWhile(_ => item.IsSafe))
            {
                // The phone deletes the edits together with the photo, so they need a good copy too.
                if (!(await CheckFileAsync(deviceUdid, edit, states, ct)).IsSafe)
                {
                    item = item with { Reason = NotSafeReason.PartNotSafe, OtherFile = edit.FileName };
                }
            }

            items.Add(item);
            progress?.Report((items.Count, files.Count));
        }

        var result = LeaveOutIncompletePhotos(items);
        logger.LogInformation("Checked {Total} phone files: {Safe} have a complete copy on this PC.", result.Count, result.Count(item => item.IsSafe));
        return result;
    }

    private async Task<SafeToDeleteItem> CheckFileAsync(
        string deviceUdid, ScannedFile file, Dictionary<string, NotSafeReason?> states, CancellationToken ct)
    {
        var closest = new SafeToDeleteItem(file, NotSafeReason.NotSaved, null);
        foreach (var copy in await repository.FindCopiesAsync(deviceUdid, file))
        {
            NotSafeReason? reason;
            if (!file.HasKnownDate)
            {
                reason = NotSafeReason.NoDate;
            }
            else if (string.IsNullOrEmpty(copy.Sha256Hash))
            {
                reason = NotSafeReason.NoFingerprint;
            }
            else
            {
                string key = $"{copy.Sha256Hash}|{copy.DestPath}";
                if (!states.TryGetValue(key, out reason))
                {
                    states[key] = reason = await CheckCopyAsync(copy, ct);
                }

                reason ??= CheckSize(copy, file.FileSize);
            }

            if (reason == null)
            {
                return new SafeToDeleteItem(file, null, copy);
            }

            if (reason > closest.Reason)
            {
                closest = new SafeToDeleteItem(file, reason, copy);
            }
        }

        return closest;
    }

    private static async Task<NotSafeReason?> CheckCopyAsync(BackupFileRecord copy, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(copy.DestPath))
            {
                return Directory.Exists(Path.GetPathRoot(copy.DestPath)) ? NotSafeReason.CopyMissing : NotSafeReason.DriveNotConnected;
            }

            return await BackupEngine.ComputeFileHashAsync(copy.DestPath, ct) == copy.Sha256Hash ? null : NotSafeReason.CopyChanged;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NotSafeReason.CopyUnreadable;
        }
    }

    private static NotSafeReason? CheckSize(BackupFileRecord copy, long listed)
    {
        try
        {
            long size = new FileInfo(copy.DestPath).Length;
            return listed <= 0 || size == 0 ? NotSafeReason.SizeNotConfirmed
                : size < listed ? NotSafeReason.CopySmaller
                : size > listed && MediaFileCheck.Check(copy.DestPath) != FileCheck.Complete ? NotSafeReason.SizeNotConfirmed
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NotSafeReason.CopyUnreadable;
        }
    }

    /// <summary>
    /// One photo can be several files: the picture, its Live Photo clip, and an edited version. The Photos app deletes them
    /// together, so none of them is safe until all are. Edit files (AAE) are not listed, and were checked with their photo.
    /// </summary>
    private static List<SafeToDeleteItem> LeaveOutIncompletePhotos(List<SafeToDeleteItem> items)
    {
        var unsafeParts = items.Where(item => !item.IsSafe)
            .GroupBy(item => GetPhotoKey(item.File))
            .ToDictionary(group => group.Key, group => group.First().OtherFile ?? group.First().File.FileName);
        return items
            .Select(item => item.IsSafe && unsafeParts.TryGetValue(GetPhotoKey(item.File), out string? other)
                ? item with { Reason = NotSafeReason.PartNotSafe, OtherFile = other }
                : item)
            .ToList();
    }

    /// <summary>
    /// Gets what the files of one photo share: the folder and the number. IMG_E0001 is the edited version of IMG_0001.
    /// </summary>
    private static string GetPhotoKey(ScannedFile file)
    {
        int nameStart = file.SourcePath.LastIndexOfAny(['\\', '/']) + 1;
        string stem = EditedRegex().Replace(Path.GetFileNameWithoutExtension(file.FileName), "$1$2");
        return (file.SourcePath[..nameStart] + stem).ToUpperInvariant();
    }

    [GeneratedRegex(@"^(IMG_)[EO](\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex EditedRegex();
}
