namespace iBackup.Core.Services;

using System.Globalization;
using System.Security.Cryptography;
using iBackup.Core.Exceptions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.Extensions.Logging;

/// <summary>
/// Progress of an update of the second copy.
/// </summary>
/// <param name="FileName">The file being copied.</param>
/// <param name="FilesDone">Files handled so far, out of those that need work.</param>
/// <param name="FilesTotal">Files that need work.</param>
/// <param name="BytesDone">Bytes handled so far.</param>
/// <param name="BytesTotal">Bytes that need work.</param>
public sealed record SecondCopyProgress(string FileName, int FilesDone, int FilesTotal, long BytesDone, long BytesTotal);

/// <summary>
/// What an update of the second copy did.
/// </summary>
public sealed class SecondCopyResult
{
    /// <summary>Gets the number of files that were there already.</summary>
    public int AlreadyThere { get; internal set; }

    /// <summary>Gets the number of files copied, including new versions.</summary>
    public int Copied { get; internal set; }

    /// <summary>Gets how many of the copied files replaced an older version, which is in the Recycle Bin.</summary>
    public int Replaced { get; internal set; }

    /// <summary>Gets how many of the copied files left an older version or another file beside them.</summary>
    public int KeptBoth { get; internal set; }

    /// <summary>Gets the number of files that are gone from the main backup. Their second copies are kept.</summary>
    public int MissingInMain { get; internal set; }

    /// <summary>Gets the number of files that were changed on this PC. Their earlier second copies are kept.</summary>
    public int ChangedInMain { get; internal set; }

    /// <summary>Gets the number of backed up files outside the backup folders in use, which are not copied.</summary>
    public int Outside { get; internal set; }

    /// <summary>Gets the number of files that could not be copied.</summary>
    public int Failed { get; internal set; }

    /// <summary>Gets the reason for the first failure.</summary>
    public string? FirstError { get; internal set; }
}

/// <summary>
/// Copies the backup to a second folder. It adds files and puts new versions in place, and never removes anything else there.
/// </summary>
public sealed class SecondCopier
{
    /// <summary>Space left free on the second drive.</summary>
    private const long ReservedBytes = 100L * 1024 * 1024;

    private const int BufferSize = 1024 * 1024;
    private const int DiskFull = unchecked((int)0x80070070);
    private const int HandleDiskFull = unchecked((int)0x80070027);

    private readonly IManifestRepository _repository;
    private readonly IRecycleBin _recycleBin;
    private readonly ILogger<SecondCopier> _logger;
    private readonly Func<string, long?> _getFreeSpace;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecondCopier"/> class.
    /// </summary>
    public SecondCopier(IManifestRepository repository, IRecycleBin recycleBin, ILogger<SecondCopier> logger)
        : this(repository, recycleBin, logger, BackupEngine.GetFreeSpace)
    {
    }

    internal SecondCopier(IManifestRepository repository, IRecycleBin recycleBin, ILogger<SecondCopier> logger, Func<string, long?> getFreeSpace)
    {
        _repository = repository;
        _recycleBin = recycleBin;
        _logger = logger;
        _getFreeSpace = getFreeSpace;
    }

    /// <summary>
    /// Copies what is missing or has a new version. Stopping at any point leaves complete files only, and the next run continues.
    /// </summary>
    /// <param name="folder">The second folder. It must exist, because another drive can get the same letter.</param>
    /// <param name="mainFolders">Every backup folder in use. The layout below them is kept.</param>
    /// <param name="progress">Receives progress once there is something to copy.</param>
    /// <param name="ct">Stops the update.</param>
    /// <exception cref="InvalidOperationException">The folder overlaps with a backup folder.</exception>
    /// <exception cref="DirectoryNotFoundException">The folder is not there, or disappeared.</exception>
    /// <exception cref="InsufficientSpaceException">The drive is full.</exception>
    public async Task<SecondCopyResult> RunAsync(
        string folder, IReadOnlyList<string> mainFolders, IProgress<SecondCopyProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(mainFolders);
        folder = Path.GetFullPath(folder);
        EnsureAvailable(folder);
        if (SecondCopyFolder.FindProblem(folder, mainFolders) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        var run = new Run(folder, progress, ct);
        await PlanAsync(run, mainFolders);
        for (int i = 0; i < run.Pending.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = run.Pending[i];
            run.Report(file.Relative, i);
            await CopyFileAsync(run, file, i);
            run.BytesDone += file.Size;
        }

        run.Report(string.Empty, run.Pending.Count);
        var result = run.Result;
        _logger.LogInformation(
            "Updated the second copy: {Copied} copied ({Replaced} replaced, {KeptBoth} kept beside another file), {There} already there, {Missing} missing and {Changed} changed in the main backup, {Outside} outside it, {Failed} failed.",
            result.Copied, result.Replaced, result.KeptBoth, result.AlreadyThere, result.MissingInMain, result.ChangedInMain, result.Outside, result.Failed);
        return result;
    }

    /// <summary>
    /// Finds the files that need work. It compares only sizes and dates, so a run without new files is quick.
    /// </summary>
    private async Task PlanAsync(Run run, IReadOnlyList<string> mainFolders)
    {
        foreach (var saved in await _repository.GetSecondCopiesAsync(run.Folder))
        {
            run.Known[saved.MainPath] = saved;
        }

        // The longest folder comes first, so a device folder inside the general one keeps its own layout.
        var roots = mainFolders.Select(main => Path.TrimEndingDirectorySeparator(Path.GetFullPath(main))).OrderByDescending(main => main.Length).ToList();
        var files = (await _repository.GetRecordsAsync()).GroupBy(record => record.DestPath, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var file in files)
        {
            // Names in use by files that are no longer on record are free to be recognized again.
            if (run.Known.TryGetValue(file.Key, out var copy))
            {
                run.Claimed[run.GetPath(copy.CopyPath)] = file.Key;
            }
        }

        foreach (var file in files)
        {
            run.Token.ThrowIfCancellationRequested();
            var known = run.Known.GetValueOrDefault(file.Key);
            if (roots.Find(root => FileIdentity.IsInside(file.Key, root)) is not { } main)
            {
                run.Result.Outside++;
                continue;
            }

            var info = new FileInfo(file.Key);
            if (!info.Exists)
            {
                run.Result.MissingInMain++;
            }
            else if (known != null && IsUpToDate(run, known, info, file))
            {
                run.Result.AlreadyThere++;
            }
            else
            {
                run.Pending.Add(new PendingFile(file.Key, Path.GetRelativePath(main, file.Key), info.Length));
            }
        }

        run.BytesTotal = run.Pending.Sum(file => file.Size);
    }

    private static bool IsUpToDate(Run run, SecondCopyRecord known, FileInfo main, IEnumerable<BackupFileRecord> records) =>
        known.FileSize == main.Length
        && known.MainModifiedUtc == main.LastWriteTimeUtc
        && records.All(record => record.Sha256Hash == null || record.Sha256Hash == known.Sha256Hash)
        && new FileInfo(run.GetPath(known.CopyPath)) is { Exists: true } copy
        && copy.Length == known.FileSize;

    private async Task CopyFileAsync(Run run, PendingFile file, int index)
    {
        try
        {
            await UpdateFileAsync(run, file, index);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not InsufficientSpaceException)
        {
            EnsureAvailable(run.Folder);
            if (ex.HResult is DiskFull or HandleDiskFull)
            {
                throw NoSpace(run);
            }

            if (!File.Exists(file.MainPath))
            {
                run.Result.MissingInMain++;
                return;
            }

            _logger.LogWarning(ex, "Could not update the second copy of {Path}.", file.MainPath);
            run.Result.Failed++;
            run.Result.FirstError ??= ex.Message;
        }
    }

    private async Task UpdateFileAsync(Run run, PendingFile file, int index)
    {
        // A backup can replace files while this runs, so the records are read again.
        var records = await _repository.FindByPathAsync(file.MainPath);
        if (records.Count == 0)
        {
            return;
        }

        if (!run.Known.TryGetValue(file.MainPath, out var known) || run.GetPath(known.CopyPath) is not { } current || !File.Exists(current))
        {
            if (await FindExistingAsync(run, file) is var (path, hash))
            {
                if (!IsAsRecorded(file.MainPath, hash, records))
                {
                    run.Result.ChangedInMain++;
                    return;
                }

                await RememberAsync(run, file, records, path, hash);
                run.Result.AlreadyThere++;
                return;
            }

            await CopyAsync(run, file, records, index, run.GetPath(file.Relative));
            return;
        }

        string mainHash = await GetHashAsync(file.MainPath, run.Token);
        string copyHash = await GetHashAsync(current, run.Token);
        if (mainHash == copyHash)
        {
            await RememberAsync(run, file, records, current, copyHash);
            run.Result.AlreadyThere++;
            return;
        }

        bool isCopyIntact = copyHash == known.Sha256Hash;
        if (!IsAsRecorded(file.MainPath, mainHash, records) && isCopyIntact)
        {
            // Someone edited the main file, or it is damaged. The copy from before is worth more than another one of that.
            run.Result.ChangedInMain++;
            return;
        }

        // The record changes only when a backup stores the photo again. Without a fingerprint, a size has to show that.
        bool isNewVersion = records.Exists(record => GetPhoto(record) == known.Photo
            && (record.SourceSize != known.SourceSize || record.FileSize != known.FileSize || (record.Sha256Hash != null && record.Sha256Hash != known.Sha256Hash)));
        await CopyAsync(run, file, records, index, current, older: isCopyIntact && isNewVersion && known.Photo.Length > 0 ? current : null);
    }

    /// <summary>
    /// Finds a copy that is there already, for example after iBackup lost its database or the drive got another letter.
    /// </summary>
    private static async Task<(string Path, string Hash)?> FindExistingAsync(Run run, PendingFile file)
    {
        string? mainHash = null;
        foreach (string path in BackupStore.FindNumberedFiles(run.GetPath(file.Relative)))
        {
            if (new FileInfo(path).Length != file.Size || run.IsClaimedByOther(path, file.MainPath))
            {
                continue;
            }

            mainHash ??= await GetHashAsync(file.MainPath, run.Token);
            if (await GetHashAsync(path, run.Token) == mainHash)
            {
                return (path, mainHash);
            }
        }

        return null;
    }

    /// <summary>
    /// Copies one file under a temporary name, checks it, and only then gives it its name.
    /// </summary>
    /// <param name="run">The current update.</param>
    /// <param name="file">The file.</param>
    /// <param name="records">Its records.</param>
    /// <param name="index">Its position, for progress.</param>
    /// <param name="wanted">The name it should get. Another free name is used when it is taken.</param>
    /// <param name="older">The older version to replace, if any.</param>
    private async Task CopyAsync(Run run, PendingFile file, List<BackupFileRecord> records, int index, string wanted, string? older = null)
    {
        if (_getFreeSpace(run.Folder) is { } free && free - ReservedBytes < file.Size)
        {
            throw NoSpace(run);
        }

        // Only folders inside the second folder are created, never that folder itself.
        EnsureAvailable(run.Folder);
        Directory.CreateDirectory(Path.GetDirectoryName(wanted)!);

        // The name is always the same, so the rest of an interrupted copy is overwritten and does not pile up.
        string temporary = wanted + ".ibackup-copy.partial";
        try
        {
            string hash = await WriteAsync(file.MainPath, temporary, written => run.Report(file.Relative, index, written), run.Token);
            if (await GetHashAsync(temporary, run.Token) != hash)
            {
                throw new IOException($"The copy of {Path.GetFileName(file.MainPath)} did not match after writing. The drive may be failing.");
            }

            if (!IsAsRecorded(file.MainPath, hash, records))
            {
                run.Result.ChangedInMain++;
                return;
            }

            if (older != null)
            {
                run.Token.ThrowIfCancellationRequested();
                if (MoveOlderAway(older))
                {
                    run.Result.Replaced++;
                }
                else
                {
                    run.Result.KeptBoth++;
                }
            }

            string final = BackupStore.MoveToFreeName(temporary, wanted);
            if (older == null && !final.Equals(run.GetPath(file.Relative), StringComparison.OrdinalIgnoreCase))
            {
                run.Result.KeptBoth++;
            }

            await RememberAsync(run, file, records, final, hash);
            run.Result.Copied++;
        }
        finally
        {
            DeleteTemporary(temporary);
        }
    }

    /// <summary>
    /// Recycles the older version. Drives without a Recycle Bin are normal here, so it then stays under another name.
    /// </summary>
    /// <returns>True when it is in the Recycle Bin.</returns>
    private bool MoveOlderAway(string path)
    {
        try
        {
            if (_recycleBin.TryRecycle(path) && !File.Exists(path))
            {
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not recycle the older version {Path}.", path);
        }

        if (File.Exists(path))
        {
            string name = $"{Path.GetFileNameWithoutExtension(path)} (older version){Path.GetExtension(path)}";
            string kept = BackupStore.MoveToFreeName(path, Path.Combine(Path.GetDirectoryName(path)!, name));
            _logger.LogInformation("Kept the older version as {Path}, because it could not be moved to the Recycle Bin.", kept);
        }

        return false;
    }

    private async Task RememberAsync(Run run, PendingFile file, List<BackupFileRecord> records, string path, string hash)
    {
        var main = new FileInfo(file.MainPath);
        var record = records.Find(record => record.SessionId != null) ?? records[0];
        var copy = new SecondCopyRecord(
            file.MainPath, main.Exists ? main.LastWriteTimeUtc : default, Path.GetRelativePath(run.Folder, path), new FileInfo(path).Length, hash, GetPhoto(record), record.SourceSize);
        await _repository.SaveSecondCopyAsync(run.Folder, copy);
        run.Known[file.MainPath] = copy;
        run.Claimed[path] = file.MainPath;
    }

    private static bool IsAsRecorded(string path, string hash, List<BackupFileRecord> records) => records.Exists(record =>
        record.Sha256Hash != null ? record.Sha256Hash == hash : new FileInfo(path) is { Exists: true } file && file.Length == record.FileSize);

    /// <summary>
    /// Identifies a photo across its versions. Without a capture date the same path can be another photo, so there is no identity.
    /// </summary>
    private static string GetPhoto(BackupFileRecord record) => ScannedFile.IsKnownDate(record.CreationDate)
        ? string.Join('|', record.DeviceUdid, record.SourcePath, record.FileName, record.CreationDate.ToString("s", CultureInfo.InvariantCulture))
        : string.Empty;

    private static async Task<string> GetHashAsync(string path, CancellationToken ct)
    {
        await using var stream = OpenShared(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

    private static async Task<string> WriteAsync(string source, string destination, Action<long> report, CancellationToken ct)
    {
        await using var input = OpenShared(source);
        await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 1, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[BufferSize];
        long written = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            written += read;
            report(written);
        }

        // External drives are unplugged without warning, so the data must be on the drive before the file gets its name.
        output.Flush(flushToDisk: true);
        File.SetCreationTimeUtc(output.SafeFileHandle, File.GetCreationTimeUtc(source));
        File.SetLastWriteTimeUtc(output.SafeFileHandle, File.GetLastWriteTimeUtc(source));
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>
    /// Opens a file without getting in the way of a backup that wants to replace it.
    /// </summary>
    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static void EnsureAvailable(string folder)
    {
        if (!Directory.Exists(folder))
        {
            string root = Path.GetPathRoot(folder) ?? folder;
            throw new DirectoryNotFoundException(Directory.Exists(root)
                ? $"{folder} was not found. Connect the right drive, or choose the folder again."
                : $"{root} is not connected.");
        }
    }

    private static InsufficientSpaceException NoSpace(Run run) => new(
        $"The drive with the second copy is full. {MediaTypeHelper.FormatFileSize(run.BytesTotal - run.BytesDone)} still need to be copied. " +
        "Free up space there, or choose another folder.");

    private void DeleteTemporary(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not remove an incomplete copy at {Path}.", path);
        }
    }

    private sealed record PendingFile(string MainPath, string Relative, long Size);

    /// <summary>
    /// The state of one update.
    /// </summary>
    private sealed class Run(string folder, IProgress<SecondCopyProgress>? progress, CancellationToken token)
    {
        public string Folder { get; } = folder;

        public CancellationToken Token { get; } = token;

        public SecondCopyResult Result { get; } = new();

        public List<PendingFile> Pending { get; } = [];

        public long BytesTotal { get; set; }

        public long BytesDone { get; set; }

        /// <summary>Gets what was copied before, by main file.</summary>
        public Dictionary<string, SecondCopyRecord> Known { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Gets which main file each second copy belongs to.</summary>
        public Dictionary<string, string> Claimed { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string GetPath(string relative) => Path.Combine(Folder, relative);

        public bool IsClaimedByOther(string path, string mainPath) =>
            Claimed.TryGetValue(path, out string? owner) && !owner.Equals(mainPath, StringComparison.OrdinalIgnoreCase);

        public void Report(string name, int done, long written = 0) =>
            progress?.Report(new SecondCopyProgress(name, done, Pending.Count, BytesDone + written, BytesTotal));
    }
}
