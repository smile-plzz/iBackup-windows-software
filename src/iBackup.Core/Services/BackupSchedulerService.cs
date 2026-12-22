namespace iBackup.Core.Services;

using System.Runtime.InteropServices;
using iBackup.Core.Interfaces;
using Microsoft.Extensions.Logging;

/// <summary>
/// Compares the schedule with the last run, so a slot missed during sleep or a busy moment is still noticed.
/// </summary>
public sealed class BackupSchedulerService : IBackupSchedulerService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    private readonly ISettingsStore _settings;
    private readonly ILogger<BackupSchedulerService> _logger;
    private readonly object _lock = new();
    private CancellationTokenSource? _loopCts;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupSchedulerService"/> class.
    /// </summary>
    public BackupSchedulerService(ISettingsStore settings, ILogger<BackupSchedulerService> logger)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public event EventHandler<DateTime>? ScheduledBackupDue;

    /// <inheritdoc/>
    public void Start()
    {
        lock (_lock)
        {
            if (_loopCts != null)
            {
                return;
            }

            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;
            _ = Task.Run(() => RunAsync(token), CancellationToken.None);
        }
    }

    /// <inheritdoc/>
    public void Stop()
    {
        lock (_lock)
        {
            _loopCts?.Cancel();
            _loopCts?.Dispose();
            _loopCts = null;
        }
    }

    /// <inheritdoc/>
    public DateTime? FindDueSlot(DateTime now, bool isOnAcPower)
    {
        var schedule = _settings.Preferences.Schedule;
        return schedule.OnlyOnAcPower && !isOnAcPower ? null : schedule.FindDueSlot(now);
    }

    /// <inheritdoc/>
    public void CheckNow()
    {
        if (FindDueSlot(DateTime.Now, IsOnAcPower()) is { } slot)
        {
            ScheduledBackupDue?.Invoke(this, slot);
        }
    }

    /// <inheritdoc/>
    public Task MarkRunAsync(DateTime when) => _settings.Preferences.Schedule.IsEnabled
        ? _settings.UpdateAsync(preferences => preferences.Schedule.LastRunTime = when)
        : Task.CompletedTask;

    /// <inheritdoc/>
    public void Dispose() => Stop();

    private async Task RunAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(CheckInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                try
                {
                    CheckNow();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "The schedule check failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
    }

    private static bool IsOnAcPower() => !GetSystemPowerStatus(out var status) || status.ACLineStatus != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
