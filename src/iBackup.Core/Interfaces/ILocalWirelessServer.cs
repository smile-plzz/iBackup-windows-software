namespace iBackup.Core.Interfaces;

using iBackup.Core.Models;
using iBackup.Core.Services;

/// <summary>
/// Settings for one run of the Wi-Fi backup page.
/// </summary>
/// <param name="DestinationPath">The backup folder.</param>
/// <param name="Rules">How copies are arranged and named.</param>
/// <param name="Port">The port to listen on.</param>
/// <param name="Pin">A fixed pairing PIN, or null for a random one.</param>
/// <param name="LoopbackOnly">Whether only this PC can connect. Used by tests.</param>
public sealed record WirelessOptions(string DestinationPath, BackupRules Rules, int Port, string? Pin = null, bool LoopbackOnly = false);

/// <summary>
/// Progress of one file arriving over Wi-Fi.
/// </summary>
/// <param name="FileName">The file name.</param>
/// <param name="BytesReceived">The bytes received so far.</param>
/// <param name="TotalBytes">The expected size.</param>
public sealed record WirelessProgress(string FileName, long BytesReceived, long TotalBytes);

/// <summary>
/// What happened to a file sent over Wi-Fi.
/// </summary>
public enum WirelessOutcome
{
    /// <summary>A new copy was saved.</summary>
    Saved,

    /// <summary>The same content was already in the backup.</summary>
    Duplicate,

    /// <summary>The file could not be saved.</summary>
    Failed
}

/// <summary>
/// The result of one file sent over Wi-Fi.
/// </summary>
/// <param name="FileName">The file name.</param>
/// <param name="Outcome">What happened.</param>
/// <param name="Path">Where the copy is, if there is one.</param>
/// <param name="Error">Why it failed, if it did.</param>
public sealed record WirelessResult(string FileName, WirelessOutcome Outcome, string? Path = null, string? Error = null);

/// <summary>
/// Serves pages on the local network that let a phone send photos and videos to this PC, and get files from it.
/// </summary>
public interface ILocalWirelessServer : IAsyncDisposable
{
    /// <summary>Raised when the server starts or stops.</summary>
    event EventHandler? StateChanged;

    /// <summary>Raised when a device pairs, with its name.</summary>
    event EventHandler<string>? DevicePaired;

    /// <summary>Raised while a file arrives.</summary>
    event EventHandler<WirelessProgress>? UploadProgress;

    /// <summary>Raised after each file.</summary>
    event EventHandler<WirelessResult>? FileProcessed;

    /// <summary>Raised when a device has finished sending a group of files.</summary>
    event EventHandler<BackupSession>? TransferCompleted;

    /// <summary>Gets a value indicating whether the page is available.</summary>
    bool IsRunning { get; }

    /// <summary>Gets the current pairing PIN.</summary>
    string Pin { get; }

    /// <summary>Gets the address to type on the phone.</summary>
    string Url { get; }

    /// <summary>Gets the address in the QR code, which pairs without the PIN.</summary>
    string PairingUrl { get; }

    /// <summary>Gets the files that a paired phone may fetch. The queue stays when the server stops.</summary>
    OutgoingFiles Outgoing { get; }

    /// <summary>Gets the address to type on the phone to get files from this PC.</summary>
    string ReceiveUrl { get; }

    /// <summary>Gets the HTTPS address, or an empty text while one-tap saving is off.</summary>
    string OneTapUrl { get; }

    /// <summary>Starts the page.</summary>
    /// <exception cref="IOException">The port is in use or cannot be opened.</exception>
    Task StartAsync(WirelessOptions options, CancellationToken ct = default);

    /// <summary>Stops the page.</summary>
    Task StopAsync();

    /// <summary>Also serves the pages over HTTPS, so the phone can save many files at once. Does nothing while the server is stopped.</summary>
    /// <param name="port">A second port.</param>
    /// <param name="certificateFolder">Where to keep the self-signed certificate.</param>
    /// <exception cref="IOException">The port or the certificate cannot be used. The plain pages keep working.</exception>
    Task StartOneTapAsync(int port, string certificateFolder);

    /// <summary>Stops the HTTPS pages only.</summary>
    Task StopOneTapAsync();

    /// <summary>Creates a PNG of the pairing QR code.</summary>
    /// <param name="forReceiving">Whether the code opens the page for getting files from this PC.</param>
    byte[] CreateQrCode(bool forReceiving = false);
}
