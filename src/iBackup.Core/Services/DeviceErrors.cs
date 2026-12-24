namespace iBackup.Core.Services;

using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>
/// Turns device errors into text that says what to do next. The technical text belongs in the log.
/// </summary>
public static partial class DeviceErrors
{
    /// <summary>Shown when the phone is gone.</summary>
    public const string Disconnected = "The iPhone was disconnected. Reconnect it and start again to copy the remaining files.";

    /// <summary>Shown when a file arrives without content.</summary>
    public const string EmptyFile = "The iPhone sent an empty file. " + PossibleCauses;

    /// <summary>Shown when a file arrives that is cut off or damaged, although its size does not say so.</summary>
    public const string Damaged =
        "The file arrived damaged or incomplete, so it was not kept. Keep the iPhone unlocked and connected, and try again. " +
        "If this happens again, " + KeepOriginals + ".";

    /// <summary>Shown when the phone refuses to send a file.</summary>
    public const string NotSent = "The iPhone did not send this file. " + PossibleCauses;

    /// <summary>The setting that stops iOS from converting files while they are copied.</summary>
    private const string KeepOriginals =
        "set Settings > Apps > Photos > Transfer to Mac or PC to Keep Originals (older iOS: Settings > Photos)";

    // Windows reports the same error for both causes, so the text must not claim one of them.
    private const string PossibleCauses =
        "The original may be only in iCloud, or iOS could not convert it. Open it once on the iPhone so it downloads, and " +
        KeepOriginals + ". Then try again.";

    // E_WPD_DEVICE_NOT_OPEN. Windows has no text for it, and shows "Shutdown was already called" from another component instead.
    private const uint DeviceNotOpen = 0x802A0002;
    private const uint DeviceNotConnected = 0x8007048F;
    private const uint RpcServerUnavailable = 0x800706BA;
    private const uint AccessDenied = 0x80070005;

    /// <summary>
    /// Explains why a file could not be copied.
    /// </summary>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (IsConnectionLost(exception))
        {
            return "The connection to the iPhone was interrupted. Check the cable, keep the iPhone unlocked, and try again.";
        }

        return GetCode(exception) switch
        {
            AccessDenied => "The iPhone did not allow access. Unlock it, tap Trust if it asks, and try again.",
            not null => NotSent,
            null => exception switch
            {
                FileNotFoundException => "This file is no longer on the iPhone. Start a new backup to look for it again.",

                // These come from the PC side, where Windows already names the problem.
                IOException or UnauthorizedAccessException => exception.Message,
                _ => NotSent
            }
        };
    }

    /// <summary>
    /// Explains that a file arrived incomplete.
    /// </summary>
    public static string DescribeShortCopy(long received, long listed)
    {
        string got = MediaTypeHelper.FormatFileSize(received);
        string expected = MediaTypeHelper.FormatFileSize(listed);
        if (got == expected)
        {
            got = received.ToString("N0", CultureInfo.InvariantCulture);
            expected = listed.ToString("N0", CultureInfo.InvariantCulture) + " bytes";
        }

        return $"Only {got} of {expected} arrived, so the incomplete copy was not kept. Keep the iPhone unlocked and connected, and try again. " +
            $"If this happens again, {KeepOriginals}.";
    }

    /// <summary>
    /// Returns whether an error means that this connection is dead, even if the phone is attached again by now.
    /// </summary>
    public static bool IsConnectionLost(Exception exception) =>
        GetCode(exception) is DeviceNotOpen or DeviceNotConnected or RpcServerUnavailable;

    /// <summary>
    /// Finds the Windows error code. The device library gives it only as part of the message.
    /// </summary>
    private static uint? GetCode(Exception exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (ErrorCodeRegex().Match(current.Message) is { Success: true } match)
            {
                return uint.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    [GeneratedRegex("COM Error 0x([0-9a-fA-F]{8})")]
    private static partial Regex ErrorCodeRegex();
}
