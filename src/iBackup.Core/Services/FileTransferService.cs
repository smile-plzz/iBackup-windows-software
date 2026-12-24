namespace iBackup.Core.Services;

using System.Diagnostics;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.Extensions.Logging;

/// <summary>
/// Handles binary file transfers from an attached iOS media device to local storage with progress reporting.
/// </summary>
public sealed class FileTransferService : IFileTransferService
{
    private const int BufferSize = 64 * 1024; // 64 KB buffer

    /// <summary>Time for the phone to finish or give up what it was doing before it is asked again.</summary>
    private static readonly TimeSpan RecoveryTime = TimeSpan.FromSeconds(2);

    private readonly DeviceConnections _connections;
    private readonly ILogger<FileTransferService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileTransferService"/> class.
    /// </summary>
    /// <param name="connections">The shared device connections.</param>
    /// <param name="logger">The logger instance.</param>
    public FileTransferService(DeviceConnections connections, ILogger<FileTransferService> logger)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public IDisposable KeepConnected(string deviceUdid) => _connections.KeepOpen(deviceUdid);

    /// <inheritdoc/>
    public async Task<bool> ReconnectAsync(string deviceUdid, CancellationToken ct = default)
    {
        _connections.Reset(deviceUdid);
        await Task.Delay(RecoveryTime, ct);
        return DeviceConnections.IsAttached(deviceUdid);
    }

    /// <inheritdoc/>
    public async Task<TransferResult> TransferFileAsync(
        string deviceUdid,
        string sourcePath,
        string destinationPath,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceUdid);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        var stopwatch = Stopwatch.StartNew();
        long totalBytesWritten = 0;
        bool createdPartial = false;
        SharedConnections<MediaDevices.MediaDevice>.Lease? lease = null;

        // Copy under a temporary name, so a crash or power loss never leaves a truncated file that looks complete.
        string partialPath = $"{destinationPath}.{Guid.NewGuid():N}.partial";

        try
        {
            lease = _connections.Open(deviceUdid);
            if (lease == null)
            {
                stopwatch.Stop();
                return new TransferResult(
                    Success: false,
                    BytesTransferred: 0,
                    ErrorMessage: "The iPhone is no longer connected.",
                    Duration: stopwatch.Elapsed)
                {
                    DeviceLost = true
                };
            }

            // Ensure target directory exists
            string? destinationDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(destinationDir) && !Directory.Exists(destinationDir))
            {
                Directory.CreateDirectory(destinationDir);
            }

            // MediaDevices 2.x performs the WPD transfer asynchronously into the
            // destination stream. The stream remains owned by this service.
            using (var destinationStream = new ProgressFileStream(
                partialPath,
                progress))
            {
                createdPartial = true;
                await lease.Device.DownloadFileAsync(sourcePath, destinationStream, ct);

                // The record, and recycling an older version, must not come before the data is really on the drive.
                destinationStream.Flush(flushToDisk: true);
                totalBytesWritten = destinationStream.Length;
                progress?.Report(totalBytesWritten);
            }

            File.Move(partialPath, destinationPath, overwrite: false);
            createdPartial = false;

            if (totalBytesWritten == 0)
            {
                // The driver reports a file that the phone never sent as empty. Do not reuse that connection.
                lease.Retire();
            }

            stopwatch.Stop();
            _logger.LogDebug("Successfully transferred {SourcePath} to {DestinationPath} ({Bytes} bytes in {Duration})",
                sourcePath, destinationPath, totalBytesWritten, stopwatch.Elapsed);

            return new TransferResult(
                Success: true,
                BytesTransferred: totalBytesWritten,
                ErrorMessage: null,
                Duration: stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            _logger.LogWarning("Transfer of {SourcePath} was canceled.", sourcePath);
            if (createdPartial) CleanupPartialFile(partialPath);

            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex, "Failed to transfer file {SourcePath} to {DestinationPath}.", sourcePath, destinationPath);
            if (createdPartial) CleanupPartialFile(partialPath);

            // The connection may be dead even though the phone is attached, for example after it was plugged in again.
            lease?.Retire();
            return new TransferResult(
                Success: false,
                BytesTransferred: totalBytesWritten,
                ErrorMessage: DeviceErrors.Describe(ex),
                Duration: stopwatch.Elapsed)
            {
                DeviceLost = !DeviceConnections.IsAttached(deviceUdid)
            };
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private sealed class ProgressFileStream(string path, IProgress<long>? progress)
        : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, true)
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count);
            progress?.Report(Position);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await base.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            progress?.Report(Position);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            progress?.Report(Position);
        }
    }

    private static void CleanupPartialFile(string destinationPath)
    {
        try
        {
            if (File.Exists(destinationPath))
            {
                File.Delete(destinationPath);
            }
        }
        catch
        {
            // Ignore cleanup failure
        }
    }
}
