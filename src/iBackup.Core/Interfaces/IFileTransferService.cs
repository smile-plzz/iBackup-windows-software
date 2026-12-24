namespace iBackup.Core.Interfaces;

using iBackup.Core.Models;

/// <summary>
/// Transfers media files from an attached iOS device to the local file system.
/// </summary>
public interface IFileTransferService
{
    /// <summary>
    /// Keeps the device connection open until the result is disposed, so a scan and its transfers share one connection.
    /// The connection itself is opened by the first use.
    /// </summary>
    /// <param name="deviceUdid">The unique device identifier.</param>
    IDisposable KeepConnected(string deviceUdid);

    /// <summary>
    /// Closes the connection and gives the device a moment to recover. The next use opens a new connection.
    /// </summary>
    /// <param name="deviceUdid">The unique device identifier.</param>
    /// <param name="ct">A cancellation token to observe.</param>
    /// <returns>False when the device is no longer attached.</returns>
    Task<bool> ReconnectAsync(string deviceUdid, CancellationToken ct = default);

    /// <summary>
    /// Transfers an individual file from the connected device to a local destination file path.
    /// </summary>
    /// <param name="deviceUdid">The unique device identifier or friendly identifier.</param>
    /// <param name="sourcePath">The source file path on the device.</param>
    /// <param name="destinationPath">The destination local file path.</param>
    /// <param name="progress">An optional progress reporter for incremental bytes transferred.</param>
    /// <param name="ct">A cancellation token to observe.</param>
    /// <returns>
    /// A <see cref="TransferResult"/> indicating success, transfer duration, and byte count. Its error message is shown to
    /// the user, so technical text belongs in the log.
    /// </returns>
    Task<TransferResult> TransferFileAsync(
        string deviceUdid,
        string sourcePath,
        string destinationPath,
        IProgress<long>? progress = null,
        CancellationToken ct = default);
}
