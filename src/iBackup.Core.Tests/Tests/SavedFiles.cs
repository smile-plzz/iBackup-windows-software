namespace iBackup.Core.Tests.Tests;

using iBackup.Core.Models;
using iBackup.Core.Services;

/// <summary>
/// Creates real files with records, as a backup would leave them.
/// </summary>
internal sealed class SavedFiles(TestDatabase database)
{
    public static readonly DateTime Taken = new(2026, 10, 1, 12, 0, 0);

    /// <summary>Gets the main backup folder.</summary>
    public string Main { get; } = Path.Combine(database.Folder, "main");

    /// <summary>Writes a file below the main folder and records it.</summary>
    /// <param name="relative">Its path below the main folder.</param>
    /// <param name="content">Its content.</param>
    /// <param name="source">The name on the phone. The file name is used when it is left out.</param>
    /// <param name="withHash">Whether a fingerprint is recorded.</param>
    /// <param name="saved">When it was saved, in days after the first one.</param>
    /// <param name="listedSize">The size the phone listed, if it differs.</param>
    public async Task<BackupFileRecord> AddAsync(
        string relative, string content, string? source = null, bool withHash = true, int saved = 0, long? listedSize = null)
    {
        string path = Path.Combine(Main, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
        File.SetLastWriteTime(path, Taken);
        return await RecordAsync(path, source ?? Path.GetFileName(relative), withHash, saved, listedSize);
    }

    /// <summary>Records a file that exists.</summary>
    public async Task<BackupFileRecord> RecordAsync(string path, string source, bool withHash = true, int saved = 0, long? listedSize = null)
    {
        long size = new FileInfo(path).Length;
        var record = new BackupFileRecord
        {
            DeviceUdid = "phone",
            SourcePath = "/DCIM/" + source,
            DestPath = path,
            FileName = Path.GetFileName(source),
            FileSize = size,
            SourceSize = listedSize ?? size,
            CreationDate = Taken,
            MediaType = MediaTypeHelper.DetermineMediaType(source),
            BackupDate = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(saved),
            Sha256Hash = withHash ? await BackupEngine.ComputeFileHashAsync(path) : null
        };
        await database.Repository.RecordBackupAsync(record);
        return record;
    }

    /// <summary>Lists the files below a folder, relative to it.</summary>
    public static string[] List(string folder) =>
        Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(folder, path)).Order(StringComparer.Ordinal).ToArray();
}

/// <summary>
/// Reports on the calling thread, unlike <see cref="Progress{T}"/>.
/// </summary>
internal sealed class DirectProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
