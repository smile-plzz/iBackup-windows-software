namespace iBackup.Core.Exceptions;

/// <summary>
/// The backup folder's drive does not have room for the files that still need copying.
/// </summary>
public sealed class InsufficientSpaceException(string message) : IOException(message);
