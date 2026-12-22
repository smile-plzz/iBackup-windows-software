namespace iBackup.Core.Interfaces;

/// <summary>
/// Watches the clock and announces when a scheduled backup is due.
/// </summary>
public interface IBackupSchedulerService : IDisposable
{
    /// <summary>
    /// Raised with the due slot, and raised again on each check until a backup satisfies it.
    /// </summary>
    event EventHandler<DateTime>? ScheduledBackupDue;

    /// <summary>Starts checking.</summary>
    void Start();

    /// <summary>Stops checking.</summary>
    void Stop();

    /// <summary>Returns the slot that needs a backup now, or null.</summary>
    DateTime? FindDueSlot(DateTime now, bool isOnAcPower);

    /// <summary>Checks right away instead of waiting for the next tick.</summary>
    void CheckNow();

    /// <summary>Records that a backup ran, which satisfies any slot up to that time.</summary>
    Task MarkRunAsync(DateTime when);
}
