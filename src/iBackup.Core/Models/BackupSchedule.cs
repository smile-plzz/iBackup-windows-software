namespace iBackup.Core.Models;

/// <summary>
/// Supported automatic backup schedule frequencies.
/// </summary>
public enum ScheduleFrequency
{
    /// <summary>No schedule.</summary>
    Disabled = 0,

    /// <summary>Every day at the chosen time.</summary>
    Daily = 1,

    /// <summary>On the chosen days of the week.</summary>
    Weekly = 2,

    /// <summary>Written by v0.2.0 only. Migration turns it into the "back up when connected" setting.</summary>
    OnConnect = 3
}

/// <summary>
/// Configuration for recurring backups.
/// </summary>
public class BackupSchedule
{
    /// <summary>How late a run may start when catching up is turned off.</summary>
    private static readonly TimeSpan OnTimeWindow = TimeSpan.FromMinutes(5);

    /// <summary>Gets or sets a value indicating whether the schedule is on.</summary>
    public bool IsEnabled { get; set; }

    /// <summary>Gets or sets the frequency.</summary>
    public ScheduleFrequency Frequency { get; set; } = ScheduleFrequency.Daily;

    /// <summary>Gets or sets the time of day.</summary>
    public TimeSpan ScheduledTime { get; set; } = new(21, 0, 0);

    /// <summary>Gets or sets the day used by a weekly schedule when <see cref="ScheduledDays"/> is empty.</summary>
    public DayOfWeek ScheduledDay { get; set; } = DayOfWeek.Sunday;

    /// <summary>Gets or sets the days used by a weekly schedule.</summary>
    public List<DayOfWeek> ScheduledDays { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether the PC must be plugged in.</summary>
    public bool OnlyOnAcPower { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether a missed backup runs as soon as it can.</summary>
    public bool CatchUp { get; set; } = true;

    /// <summary>Gets or sets when a backup last satisfied the schedule.</summary>
    public DateTime? LastRunTime { get; set; }

    /// <summary>Gets or sets when the current timing was chosen, so older slots are never treated as missed.</summary>
    public DateTime? ActiveSince { get; set; }

    /// <summary>
    /// Calculates the next run after <paramref name="now"/>, or null when nothing is scheduled.
    /// </summary>
    public DateTime? CalculateNextRunTime(DateTime now)
    {
        if (!HasTiming)
        {
            return null;
        }

        for (int offset = 0; offset <= 7; offset++)
        {
            DateTime candidate = now.Date.AddDays(offset).Add(ScheduledTime);
            if (candidate > now && RunsOn(candidate.DayOfWeek))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Finds the most recent scheduled slot at or before <paramref name="now"/>.
    /// </summary>
    public DateTime? FindLatestSlot(DateTime now)
    {
        if (!HasTiming)
        {
            return null;
        }

        for (int offset = 0; offset <= 7; offset++)
        {
            DateTime candidate = now.Date.AddDays(-offset).Add(ScheduledTime);
            if (candidate <= now && RunsOn(candidate.DayOfWeek))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the slot that still needs a backup, or null when the schedule is satisfied.
    /// </summary>
    public DateTime? FindDueSlot(DateTime now)
    {
        if (FindLatestSlot(now) is not { } slot)
        {
            return null;
        }

        if (LastRunTime >= slot || ActiveSince > slot)
        {
            return null;
        }

        return CatchUp || now - slot <= OnTimeWindow ? slot : null;
    }

    /// <summary>
    /// Returns true when the other schedule fires at the same times.
    /// </summary>
    public bool HasSameTiming(BackupSchedule other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return IsEnabled == other.IsEnabled
            && Frequency == other.Frequency
            && ScheduledTime == other.ScheduledTime
            && Enum.GetValues<DayOfWeek>().All(day => RunsOn(day) == other.RunsOn(day));
    }

    /// <summary>Creates an independent copy.</summary>
    public BackupSchedule Clone()
    {
        var copy = (BackupSchedule)MemberwiseClone();
        copy.ScheduledDays = [.. ScheduledDays];
        return copy;
    }

    private bool HasTiming => IsEnabled && (Frequency is ScheduleFrequency.Daily or ScheduleFrequency.Weekly);

    private bool RunsOn(DayOfWeek day) => Frequency switch
    {
        ScheduleFrequency.Daily => true,
        ScheduleFrequency.Weekly => ScheduledDays.Count > 0 ? ScheduledDays.Contains(day) : day == ScheduledDay,
        _ => false
    };
}
