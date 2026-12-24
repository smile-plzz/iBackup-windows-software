namespace iBackup.Core.Services;

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Checks pairing PINs and blocks guessing.
/// </summary>
internal sealed class PairingGuard(string pin, Func<DateTime>? clock = null)
{
    internal const int AttemptsPerAddress = 5;
    internal const int AttemptsInTotal = 25;
    internal static readonly TimeSpan LockTime = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, (int Failures, DateTime LockedUntil)> _addresses = new();
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private int _totalFailures;

    /// <summary>
    /// Outcome of a pairing attempt.
    /// </summary>
    internal enum Result
    {
        Accepted,
        WrongPin,

        /// <summary>This address can try again after <see cref="LockTime"/>.</summary>
        Locked,

        /// <summary>No PIN is accepted until Wi-Fi backup starts again. With only a pause, a four-digit PIN could be guessed in days.</summary>
        Stopped
    }

    /// <summary>
    /// Creates a random six-digit PIN.
    /// </summary>
    public static string CreatePin() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    /// <summary>
    /// Compares two secrets without revealing how much of them matches.
    /// </summary>
    public static bool Matches(string? left, string right) =>
        left != null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    /// <summary>
    /// Checks one attempt from an address.
    /// </summary>
    public Result Try(string address, string? candidate)
    {
        lock (_addresses)
        {
            var now = _clock();
            var state = _addresses.GetValueOrDefault(address);
            if (_totalFailures >= AttemptsInTotal)
            {
                return Result.Stopped;
            }

            if (state.LockedUntil > now)
            {
                return Result.Locked;
            }

            if (Matches(candidate, pin))
            {
                _addresses.TryRemove(address, out _);
                return Result.Accepted;
            }

            _totalFailures++;
            int failures = state.Failures + 1;
            _addresses[address] = failures >= AttemptsPerAddress ? (0, now + LockTime) : (failures, default);
            return Result.WrongPin;
        }
    }
}
