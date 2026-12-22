namespace iBackup.Core.Services;

using System.Globalization;
using System.Text.RegularExpressions;
using iBackup.Core.Models;

/// <summary>
/// Turns user-written folder and file name patterns into safe paths.
/// </summary>
public static partial class PathPattern
{
    private const string UnknownDate = "Unknown date";

    private static readonly string[] DateTokens = ["yyyy", "yy", "MM", "month", "dd", "HH", "mm", "ss"];

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>Gets the tokens a pattern may contain.</summary>
    public static IReadOnlyList<string> Tokens { get; } = [.. DateTokens, "device", "type", "name"];

    /// <summary>Returns a message that explains what is wrong with a folder pattern, or null when it is valid.</summary>
    public static string? ValidateFolder(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "Enter a folder pattern.";
        }

        if (Path.IsPathRooted(pattern) || pattern.Contains(':'))
        {
            return "Use a pattern inside the backup folder, not a full path.";
        }

        if (SplitFolders(pattern).Any(part => part.Trim() is "." or ".."))
        {
            return "Folder names cannot be . or ..";
        }

        return ValidateCommon(pattern.Replace('\\', ' ').Replace('/', ' '));
    }

    /// <summary>Returns a message that explains what is wrong with a file name pattern, or null when it is valid.</summary>
    public static string? ValidateFileName(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "Enter a file name pattern.";
        }

        if (!pattern.Contains("{name}", StringComparison.Ordinal))
        {
            return "Include {name}, so each file can be traced to its original.";
        }

        return ValidateCommon(pattern);
    }

    /// <summary>
    /// Builds the full destination path for a file.
    /// </summary>
    public static string Build(string root, string folderPattern, string fileNamePattern, string deviceName, ScannedFile file)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(file);

        var folders = new List<string>();
        foreach (string part in SplitFolders(folderPattern))
        {
            string folder = CleanSegment(Render(part, deviceName, file));

            // An unknown date would otherwise repeat for year, month, and day.
            if (folder.Length > 0 && !(folder == UnknownDate && folders.Contains(UnknownDate)))
            {
                folders.Add(folder);
            }
        }

        string extension = Path.GetExtension(file.FileName);
        string name = CleanSegment(Render(fileNamePattern, deviceName, file));
        if (name.Length == 0)
        {
            name = "file";
        }

        return Path.Combine([root, .. folders, name + extension]);
    }

    /// <summary>
    /// Makes text safe to use as one folder or file name.
    /// </summary>
    public static string CleanSegment(string value)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        if (cleaned.Length > 120)
        {
            cleaned = cleaned[..120].TrimEnd('.', ' ');
        }

        return ReservedNames.Contains(cleaned.Split('.')[0]) ? "_" + cleaned : cleaned;
    }

    private static string? ValidateCommon(string pattern)
    {
        foreach (Match match in TokenRegex().Matches(pattern))
        {
            if (!Tokens.Contains(match.Groups[1].Value))
            {
                return $"{match.Value} is not a known placeholder.";
            }
        }

        string literal = TokenRegex().Replace(pattern, string.Empty);
        if (literal.IndexOfAny(['{', '}']) >= 0)
        {
            return "A { or } is missing its partner.";
        }

        return literal.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            ? "Windows does not allow \\ / : * ? \" < > | in names."
            : null;
    }

    private static string[] SplitFolders(string pattern) =>
        pattern.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Render(string pattern, string deviceName, ScannedFile file)
    {
        // Values can contain separators, such as a device named "Work/Home", so each one is cleaned on its own.
        return TokenRegex().Replace(pattern, match =>
        {
            string token = match.Groups[1].Value;
            if (DateTokens.Contains(token))
            {
                if (!file.HasKnownDate)
                {
                    return UnknownDate;
                }

                string format = token == "month" ? "MMMM" : token;
                return file.CreationDate.ToString(format, CultureInfo.InvariantCulture);
            }

            string value = token switch
            {
                "device" => string.IsNullOrWhiteSpace(deviceName) ? "Device" : deviceName,
                "type" => DescribeType(file.MediaType),
                "name" => Path.GetFileNameWithoutExtension(file.FileName),
                _ => match.Value
            };
            return CleanSegment(value);
        });
    }

    private static string DescribeType(MediaType type) => type switch
    {
        MediaType.Video or MediaType.SlowMo or MediaType.TimeLapse => "Videos",
        MediaType.LivePhoto => "Live Photos",
        MediaType.Raw => "RAW",
        MediaType.Screenshot => "Screenshots",
        _ => "Photos"
    };

    [GeneratedRegex(@"\{([A-Za-z]+)\}")]
    private static partial Regex TokenRegex();
}
