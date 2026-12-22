namespace iBackup.Core.Models;

/// <summary>
/// A file that could not be copied during a session, with enough detail to try again.
/// </summary>
/// <param name="SessionId">The session the failure belongs to.</param>
/// <param name="File">The file that failed.</param>
/// <param name="Reason">The error text.</param>
public sealed record SessionFailure(int SessionId, ScannedFile File, string Reason);
