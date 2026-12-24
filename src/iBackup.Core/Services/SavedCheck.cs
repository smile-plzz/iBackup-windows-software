namespace iBackup.Core.Services;

using iBackup.Core.Interfaces;
using iBackup.Core.Models;

/// <summary>
/// Whether a phone file is saved.
/// </summary>
internal enum SavedState
{
    /// <summary>It must be copied.</summary>
    NotSaved,

    /// <summary>It is on record, but the PC file is gone or on a drive that is not connected.</summary>
    Unreachable,

    /// <summary>It is on record, and the PC file is there.</summary>
    Saved
}

/// <summary>
/// Decides whether a phone file needs to be copied. One instance serves one run, because it remembers which drives are connected.
/// </summary>
internal sealed class SavedCheck(IManifestRepository repository)
{
    private readonly Dictionary<string, bool> _drives = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Looks for a record that proves the file is saved.
    /// </summary>
    public async Task<SavedState> CheckAsync(string deviceUdid, ScannedFile file)
    {
        var state = SavedState.NotSaved;
        foreach (var copy in await repository.FindCopiesAsync(deviceUdid, file))
        {
            bool isConnected = IsConnected(copy.DestPath);
            var saved = new FileInfo(copy.DestPath);
            if (isConnected && saved.Exists)
            {
                // An empty file is certainly not what was saved. Any other difference can be an edit, so only Verify shows it.
                if (saved.Length == 0)
                {
                    continue;
                }

                if (await IsWholeAsync(copy) is not { } isWhole)
                {
                    state = SavedState.Unreachable;
                }
                else if (isWhole)
                {
                    return SavedState.Saved;
                }
            }
            else if (copy.DeviceUdid == deviceUdid && copy.FileSize > 0 && (!isConnected || IsTrusted(copy)))
            {
                // Someone who deletes a copy on the PC does not want it back on every backup, and an unplugged drive says
                // nothing about its files. A record from another device id counts only while its file is really there.
                state = SavedState.Unreachable;
            }
        }

        return state;
    }

    /// <summary>
    /// Returns whether the record alone says that the whole file arrived. Version 0.3.0 also recorded files that were cut off.
    /// </summary>
    private static bool IsTrusted(BackupFileRecord copy) =>
        copy.FileSize > 0 && (copy.IsChecked || copy.FileSize >= copy.SourceSize);

    /// <summary>
    /// Checks a smaller copy once, and remembers when it is complete after all because iOS converted it. Another file that took
    /// its place proves nothing.
    /// </summary>
    /// <returns>Null when the file cannot be read now.</returns>
    private async Task<bool?> IsWholeAsync(BackupFileRecord copy)
    {
        if (IsTrusted(copy))
        {
            return true;
        }

        try
        {
            if (new FileInfo(copy.DestPath).Length != copy.FileSize
                || MediaFileCheck.Check(copy.DestPath) != FileCheck.Complete
                || (copy.Sha256Hash != null && await BackupEngine.ComputeFileHashAsync(copy.DestPath) != copy.Sha256Hash))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        await repository.MarkCheckedAsync(copy.Id);
        return true;
    }

    private bool IsConnected(string path)
    {
        string root = Path.GetPathRoot(path) ?? string.Empty;
        if (!_drives.TryGetValue(root, out bool isConnected))
        {
            _drives[root] = isConnected = Directory.Exists(root);
        }

        return isConnected;
    }
}
