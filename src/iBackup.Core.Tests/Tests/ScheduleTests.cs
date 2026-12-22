namespace iBackup.Core.Tests.Tests;

using FluentAssertions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

public class ScheduleTests
{
    // 2026-11-03 is a Tuesday.
    private static readonly DateTime Tuesday = new(2026, 11, 3);

    private static BackupSchedule Daily(int hour) => new() { IsEnabled = true, ScheduledTime = TimeSpan.FromHours(hour) };

    [Fact]
    public void Disabled_IsNeverDue()
    {
        var schedule = Daily(21);
        schedule.IsEnabled = false;

        schedule.FindDueSlot(Tuesday.AddHours(21)).Should().BeNull();
        schedule.CalculateNextRunTime(Tuesday).Should().BeNull();
    }

    [Fact]
    public void MissedSlot_StaysDueUntilABackupRuns()
    {
        var schedule = Daily(21);
        var nextMorning = Tuesday.AddDays(1).AddHours(8);

        schedule.FindDueSlot(nextMorning).Should().Be(Tuesday.AddHours(21));

        schedule.LastRunTime = nextMorning;
        schedule.FindDueSlot(nextMorning.AddMinutes(1)).Should().BeNull();
        schedule.FindDueSlot(Tuesday.AddDays(1).AddHours(21)).Should().Be(Tuesday.AddDays(1).AddHours(21));
    }

    [Fact]
    public void MissedSlot_IsDroppedWhenCatchUpIsOff()
    {
        var schedule = Daily(21);
        schedule.CatchUp = false;

        schedule.FindDueSlot(Tuesday.AddHours(21).AddMinutes(1)).Should().NotBeNull();
        schedule.FindDueSlot(Tuesday.AddHours(23)).Should().BeNull();
    }

    [Fact]
    public void NewSchedule_DoesNotRunForSlotsBeforeItWasTurnedOn()
    {
        var schedule = Daily(21);
        schedule.ActiveSince = Tuesday.AddHours(22);

        schedule.FindDueSlot(Tuesday.AddHours(22).AddMinutes(5)).Should().BeNull();
        schedule.FindDueSlot(Tuesday.AddDays(1).AddHours(21)).Should().NotBeNull();
    }

    [Fact]
    public void Weekly_RunsOnlyOnChosenDays()
    {
        var schedule = Daily(20);
        schedule.Frequency = ScheduleFrequency.Weekly;
        schedule.ScheduledDays = [DayOfWeek.Monday, DayOfWeek.Thursday];
        schedule.ActiveSince = Tuesday;

        schedule.FindDueSlot(Tuesday.AddHours(20)).Should().BeNull();
        schedule.CalculateNextRunTime(Tuesday).Should().Be(new DateTime(2026, 11, 5, 20, 0, 0));
        schedule.FindDueSlot(new DateTime(2026, 11, 9, 20, 0, 5)).Should().Be(new DateTime(2026, 11, 9, 20, 0, 0));
    }

    [Fact]
    public void NextRun_IsTomorrow_WhenTodaysTimeHasPassed() =>
        Daily(10).CalculateNextRunTime(Tuesday.AddHours(14)).Should().Be(Tuesday.AddDays(1).AddHours(10));

    [Fact]
    public void Service_WaitsForPower()
    {
        var settings = new Mock<ISettingsStore>();
        settings.Setup(store => store.Preferences).Returns(new AppPreferences { Schedule = Daily(21) });
        using var service = new BackupSchedulerService(settings.Object, NullLogger<BackupSchedulerService>.Instance);

        service.FindDueSlot(Tuesday.AddHours(21), isOnAcPower: false).Should().BeNull();
        service.FindDueSlot(Tuesday.AddHours(21), isOnAcPower: true).Should().NotBeNull();
    }
}
