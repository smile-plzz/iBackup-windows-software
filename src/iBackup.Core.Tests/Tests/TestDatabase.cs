namespace iBackup.Core.Tests.Tests;

using iBackup.Core.Data;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// The connection string is process-wide, so tests that use a real database run one at a time.
/// </summary>
[CollectionDefinition(Name)]
public sealed class DatabaseCollection
{
    public const string Name = "database";
}

/// <summary>
/// A temporary folder with an empty manifest.
/// </summary>
public sealed class TestDatabase : IDisposable
{
    public TestDatabase()
    {
        Folder = Directory.CreateTempSubdirectory("ibackup_test_").FullName;
        DatabasePath = Path.Combine(Folder, "manifest.db");
        ManifestDatabase.CustomConnectionString = $"Data Source={DatabasePath};";
        Repository = new ManifestRepository(NullLogger<ManifestRepository>.Instance);
        Store = new BackupStore(Repository, Bin, NullLogger<BackupStore>.Instance);
    }

    public string Folder { get; }

    public string DatabasePath { get; }

    public ManifestRepository Repository { get; }

    public FakeRecycleBin Bin { get; } = new();

    public BackupStore Store { get; }

    /// <summary>Tells whether the next backup would skip a file.</summary>
    public async Task<bool> IsSavedAsync(string deviceUdid, ScannedFile file) =>
        await new SavedCheck(Repository).CheckAsync(deviceUdid, file) != SavedState.NotSaved;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        ManifestDatabase.CustomConnectionString = null;
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (IOException)
        {
            // Windows can hold a file briefly. The temp folder is cleaned up by the system.
        }
    }
}

/// <summary>
/// Remembers the content of recycled files instead of filling the real Recycle Bin.
/// </summary>
public sealed class FakeRecycleBin : IRecycleBin
{
    public Dictionary<string, byte[]> Files { get; } = [];

    /// <summary>Gets or sets what happens before a file is recycled. False means that the bin refuses it.</summary>
    public Func<string, bool> OnRecycle { get; set; } = _ => true;

    public bool TryRecycle(string path)
    {
        if (!OnRecycle(path))
        {
            return false;
        }

        Files[path] = File.ReadAllBytes(path);
        File.Delete(path);
        return true;
    }
}
