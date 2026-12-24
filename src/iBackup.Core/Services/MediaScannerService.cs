namespace iBackup.Core.Services;

using System.Diagnostics;
using System.Runtime.CompilerServices;
using iBackup.Core.Exceptions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using MediaDevices;
using Microsoft.Extensions.Logging;

/// <summary>
/// Scans iOS devices for media files within DCIM directory hierarchies and classifies them.
/// </summary>
public sealed class MediaScannerService : IMediaScanner
{
    private const string IncompleteScan = "Some iPhone media could not be listed. Unlock the phone and retry; this scan was not complete.";

    private readonly DeviceConnections _connections;
    private readonly ILogger<MediaScannerService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediaScannerService"/> class.
    /// </summary>
    /// <param name="connections">The shared device connections.</param>
    /// <param name="logger">The logger instance.</param>
    public MediaScannerService(DeviceConnections connections, ILogger<MediaScannerService> logger)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<ScannedFile> ScanMediaFilesAsync(
        DeviceInfo device,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);

        SharedConnections<MediaDevice>.Lease? lease;
        try
        {
            lease = _connections.Open(device.Udid);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to device {DeviceName}.", device.Name);
            throw new DeviceMediaAccessException(
                "Windows can see the iPhone but cannot open its photo library. Unlock the iPhone, tap Trust if prompted, and keep the screen awake.",
                ex);
        }

        if (lease == null)
        {
            _logger.LogError("Media device {DeviceName} ({DeviceUdid}) not found among connected devices.", device.Name, device.Udid);
            throw new DeviceMediaAccessException(
                "The iPhone is no longer available. Reconnect it, unlock it, and try again.");
        }

        using (lease)
        {
            var mediaDevice = lease.Device;
            var dcimRoots = FindDcimDirectories(mediaDevice);
            if (dcimRoots.Count == 0)
            {
                _logger.LogWarning("No DCIM directory found on device {DeviceName}.", device.Name);
                throw new DeviceMediaAccessException(
                    "No accessible photo library was found. Unlock the iPhone, tap Trust This Computer, open the Photos app once, and try again. If iCloud Photos is optimized, some originals may need to download first.");
            }

            var dirQueue = new Queue<string>(dcimRoots);
            var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var scan = new FolderScan(new DeviceFolders(mediaDevice), _logger);
            int count = 0;

            // Counts only the time spent on the phone, not what the caller does with each file.
            var stopwatch = Stopwatch.StartNew();
            while (dirQueue.Count > 0)
            {
                ct.ThrowIfCancellationRequested();

                string currentDir = dirQueue.Dequeue();
                if (!visitedDirs.Add(currentDir))
                {
                    continue;
                }

                var contents = Guard(() => scan.Read(currentDir, ct));
                foreach (string subDir in contents.Folders)
                {
                    dirQueue.Enqueue(subDir);
                }

                using var files = contents.Files.GetEnumerator();
                while (Guard(files.MoveNext))
                {
                    count++;
                    stopwatch.Stop();

                    // Yield to consumer asynchronously
                    await Task.Yield();
                    yield return files.Current;
                    stopwatch.Start();
                }
            }

            // The device library can end a listing early without an error, and then the scan only looks complete.
            if (!DeviceConnections.IsAttached(device.Udid))
            {
                lease.Retire();
                throw new DeviceMediaAccessException(DeviceErrors.Disconnected);
            }

            _logger.LogInformation(
                "Scanned {Count} photos and videos in {Folders} folders in {Seconds:F1} s.", count, visitedDirs.Count, stopwatch.Elapsed.TotalSeconds);
        }

        T Guard<T>(Func<T> read)
        {
            try
            {
                return read();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Unlocking does not help when the phone has left Windows, so do not suggest it then.
                lease.Retire();
                throw new DeviceMediaAccessException(DeviceConnections.IsAttached(device.Udid) ? IncompleteScan : DeviceErrors.Disconnected, ex);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<int> GetMediaCountAsync(DeviceInfo device, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);

        int count = 0;
        await foreach (var _ in ScanMediaFilesAsync(device, ct))
        {
            count++;
        }

        return count;
    }

    /// <inheritdoc/>
    public Task<bool> IsAccessibleAsync(DeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return Task.Run(() =>
        {
            try
            {
                using var lease = _connections.Open(device.Udid);

                // A locked iPhone connects but lists no folders.
                return lease != null
                    && FindDcimDirectories(lease.Device).Any(root => lease.Device.GetDirectories(root)?.Length > 0);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "The photo library of {DeviceName} is not accessible yet.", device.Name);
                return false;
            }
        });
    }

    private List<string> FindDcimDirectories(MediaDevice mediaDevice)
    {
        var results = new List<string>();

        // Enumerate real paths before probing guessed DCIM paths. On current
        // iPhones, Internal Storage itself contains dated media directories.
        var exposedRoots = mediaDevice.GetDirectories(@"\");
        var internalStorage = exposedRoots.Where(path =>
            string.Equals(Path.GetFileName(path.TrimEnd('\\', '/')), "Internal Storage", StringComparison.OrdinalIgnoreCase)).ToList();
        if (internalStorage.Count > 0) return internalStorage;

        // Common locations for iOS DCIM
        string[] candidateRoots = { @"\Internal Storage\DCIM", @"\DCIM", @"Internal Storage\DCIM", "DCIM" };
        foreach (var candidate in candidateRoots)
        {
            try
            {
                if (mediaDevice.DirectoryExists(candidate))
                {
                    results.Add(candidate);
                    return results;
                }
            }
            catch
            {
                // Ignore probe errors
            }
        }

        // iPhones do not expose one consistent root name through WPD. Walk a
        // few shallow levels to support paths such as
        // \Apple iPhone\Internal Storage\DCIM without traversing media files.
        try
        {
            var queue = new Queue<(string Path, int Depth)>();
            queue.Enqueue((@"\", 0));
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            while (queue.Count > 0)
            {
                var (currentPath, depth) = queue.Dequeue();
                if (!visited.Add(currentPath) || depth > 4)
                {
                    continue;
                }

                string[] children;
                try
                {
                    children = mediaDevice.GetDirectories(currentPath) ?? [];
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not inspect device directory {DirectoryPath}.", currentPath);
                    continue;
                }

                foreach (var child in children)
                {
                    string directoryName = Path.GetFileName(child.TrimEnd('\\', '/'));
                    if (string.Equals(directoryName, "DCIM", StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(child);
                    }
                    else if (depth < 4)
                    {
                        queue.Enqueue((child, depth + 1));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed while searching for the iPhone DCIM directory.");
        }

        if (results.Count == 0)
        {
            // Some iOS/WPD versions expose dated media folders directly below
            // Internal Storage rather than publishing a folder named DCIM.
            // Scan the exposed storage tree and filter by supported media type.
            var storageRoots = mediaDevice.GetDirectories(@"\");
            results.AddRange(storageRoots);
            _logger.LogInformation("No named DCIM folder; scanning {Count} exposed storage roots.", results.Count);
        }
        return results.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Reads folders through MediaDevices. A listing and a lookup by path both end in a MediaFileInfo that has just read
    /// its properties from the device, so both give the same size and dates.
    /// </summary>
    private sealed class DeviceFolders(MediaDevice device) : IDeviceFolders
    {
        public IEnumerable<FolderEntry> List(string folder) => device.GetDirectoryInfo(folder).EnumerateFileSystemInfos()
            .Select(info => new FolderEntry(info.FullName, info is MediaFileInfo file ? ToDetails(file) : null));

        public IEnumerable<string> ListFolders(string folder) => device.GetDirectories(folder);

        public IEnumerable<string> ListFiles(string folder) => device.EnumerateFiles(folder);

        public FileDetails GetDetails(string path) => ToDetails(device.GetFileInfo(path));

        public void EnsureReachable(string folder) => device.GetDirectoryInfo(folder);

        private static FileDetails ToDetails(MediaFileInfo info) => new((long)info.Length, info.CreationTime, info.LastWriteTime);
    }
}
