namespace iBackup.Core.Tests.Tests;

using iBackup.Core.Data;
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
    }

    public string Folder { get; }

    public string DatabasePath { get; }

    public ManifestRepository Repository { get; }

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
