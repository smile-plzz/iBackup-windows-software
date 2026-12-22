namespace iBackup.Core.Services;

using System.Globalization;
using System.Text;
using iBackup.Core.Models;

/// <summary>
/// Writes history as CSV.
/// </summary>
public static class CsvReport
{
    /// <summary>
    /// Creates one row per backup session.
    /// </summary>
    public static string FromSessions(IEnumerable<BackupSession> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        var csv = new StringBuilder();
        Append(csv, "Started", "Finished", "Device", "Status", "Files", "New", "Skipped", "Failed", "Bytes copied", "Reason");
        foreach (var session in sessions)
        {
            Append(
                csv,
                Format(session.StartedAt),
                session.CompletedAt is { } completed ? Format(completed) : string.Empty,
                session.DeviceName,
                session.Status.ToString(),
                Format(session.TotalFiles),
                Format(session.NewFiles),
                Format(session.SkippedFiles),
                Format(session.FailedFiles),
                Format(session.TotalBytes),
                session.ErrorMessage ?? string.Empty);
        }

        return csv.ToString();
    }

    /// <summary>
    /// Creates one row per file of a session.
    /// </summary>
    public static string FromSessionFiles(IEnumerable<BackupFileRecord> copied, IEnumerable<SessionFailure> failures)
    {
        ArgumentNullException.ThrowIfNull(copied);
        ArgumentNullException.ThrowIfNull(failures);
        var csv = new StringBuilder();
        Append(csv, "File", "Result", "Bytes", "Captured", "Saved to", "Reason");
        foreach (var failure in failures)
        {
            Append(csv, failure.File.FileName, "Failed", Format(failure.File.FileSize), Format(failure.File.CreationDate), string.Empty, failure.Reason);
        }

        foreach (var file in copied)
        {
            Append(csv, file.FileName, "Copied", Format(file.FileSize), Format(file.CreationDate), file.DestPath, string.Empty);
        }

        return csv.ToString();
    }

    private static void Append(StringBuilder csv, params string[] values) =>
        csv.AppendJoin(',', values.Select(Escape)).Append("\r\n");

    private static string Escape(string value)
    {
        // Spreadsheet apps run text that starts like a formula, and device and file names are not ours to trust.
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0]) && !double.TryParse(value, CultureInfo.InvariantCulture, out _))
        {
            value = "'" + value;
        }

        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }

    private static string Format(DateTime value) =>
        (value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
}
