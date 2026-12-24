namespace iBackup.App.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using iBackup.App.Helpers;
using iBackup.App.Services;
using iBackup.Core.Exceptions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

/// <summary>
/// Home page state. One instance lives as long as the app, because it also runs automatic backups.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private static readonly TimeSpan UnlockCheckInterval = TimeSpan.FromSeconds(10);
    private const int UnlockChecks = 30;

    private readonly IDeviceMonitor _monitor;
    private readonly IBackupEngine _engine;
    private readonly IMediaScanner _scanner;
    private readonly IManifestRepository _repository;
    private readonly IBackupSchedulerService _scheduler;
    private readonly ISettingsStore _settings;
    private readonly Notifier _notifier;
    private readonly ILogger<MainViewModel> _logger;
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();

    private DateTime? _attemptedSlot;
    private bool _isWaitingForUnlock;
    private bool _hasFailedFiles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected), nameof(IsIdleAndConnected), nameof(HeroTitle), nameof(HeroText), nameof(DestinationPath), nameof(DestinationNote), nameof(StorageText), nameof(StoragePercent), nameof(HasStorage), nameof(AutoBackup), nameof(AutoBackupText))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private DeviceInfo? _device;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdleAndConnected), nameof(HeroTitle), nameof(HeroText), nameof(PauseText))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(PauseCommand), nameof(CancelCommand))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeroTitle), nameof(HeroText))]
    private bool _isScanning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeroTitle))]
    private bool _isRetrying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeroTitle), nameof(HeroText), nameof(PauseText))]
    private bool _isPaused;

    [ObservableProperty]
    private bool _isStopping;

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string _filesText = string.Empty;

    [ObservableProperty]
    private string _bytesText = string.Empty;

    [ObservableProperty]
    private string _speedText = string.Empty;

    [ObservableProperty]
    private string _timeLeftText = string.Empty;

    [ObservableProperty]
    private string _currentFile = string.Empty;

    [ObservableProperty]
    private string _statsFiles = "0";

    [ObservableProperty]
    private string _statsSize = "0 B";

    [ObservableProperty]
    private string _statsLast = "Never";

    [ObservableProperty]
    private bool _isMessageOpen;

    [ObservableProperty]
    private string _messageTitle = string.Empty;

    [ObservableProperty]
    private string _messageText = string.Empty;

    [ObservableProperty]
    private InfoBarSeverity _messageSeverity;

    [ObservableProperty]
    private int? _messageSessionId;

    /// <summary>
    /// Initializes a new instance of the <see cref="MainViewModel"/> class.
    /// </summary>
    public MainViewModel(
        IDeviceMonitor monitor,
        IBackupEngine engine,
        IMediaScanner scanner,
        IManifestRepository repository,
        IBackupSchedulerService scheduler,
        ILocalWirelessServer wireless,
        ISettingsStore settings,
        Notifier notifier,
        ILogger<MainViewModel> logger)
    {
        _monitor = monitor;
        _engine = engine;
        _scanner = scanner;
        _repository = repository;
        _scheduler = scheduler;
        _settings = settings;
        _notifier = notifier;
        _logger = logger;

        _monitor.DeviceConnected += (_, device) => RunOnUI(() => OnConnected(device));
        _monitor.DeviceDisconnected += (_, udid) => RunOnUI(() => OnDisconnected(udid));
        _engine.ProgressChanged += (_, progress) => RunOnUI(() => OnProgress(progress));
        _scheduler.ScheduledBackupDue += (_, slot) => RunOnUI(() => OnScheduleDue(slot));
        _settings.Changed += (_, _) => RunOnUI(() => OnPropertyChanged(string.Empty));
        wireless.TransferCompleted += (_, session) => RunOnUI(() => OnWirelessTransfer(session));

        foreach (var device in _monitor.GetConnectedDevices())
        {
            OnConnected(device);
        }

        _ = RefreshStatsAsync();
    }

    /// <summary>Gets every connected device.</summary>
    public ObservableCollection<DeviceInfo> Devices { get; } = [];

    /// <summary>Gets a value indicating whether there is more than one device to choose from.</summary>
    public bool HasSeveralDevices => Devices.Count > 1;

    /// <summary>Gets a value indicating whether a device is connected.</summary>
    public bool IsConnected => Device != null;

    /// <summary>Gets a value indicating whether a backup can be started.</summary>
    public bool IsIdleAndConnected => IsConnected && !IsBusy;

    /// <summary>Gets the main status line.</summary>
    public string HeroTitle => IsBusy
        ? IsPaused ? "Paused" : IsScanning ? "Looking for new photos and videos" : IsRetrying ? "Trying failed files again" : "Copying to your PC"
        : Device?.Name ?? "Connect your iPhone or iPad";

    /// <summary>Gets the line under the main status.</summary>
    public string HeroText => IsBusy
        ? IsPaused ? "The current file finishes first. Resume when you are ready." : "Keep it unlocked and connected."
        : IsConnected ? "Connected with USB. Keep it unlocked. Only new photos and videos are copied." : "Plug it in with a USB cable, unlock it, and tap Trust when it asks. Wi-Fi works without a cable.";

    /// <summary>Gets the pause button text.</summary>
    public string PauseText => IsPaused ? "Resume" : "Pause";

    /// <summary>Gets the folder used for the current device.</summary>
    public string DestinationPath => _settings.Resolve(Device?.Udid).DestinationPath;

    /// <summary>Gets free space, and whether the folder belongs to this device only.</summary>
    public string DestinationNote
    {
        get
        {
            string space = BackupEngine.GetFreeSpace(DestinationPath) is { } free ? $"{Format.Size(free)} free" : "Free space unknown";
            return Device != null && _settings.GetDevice(Device.Udid).DestinationPath != null ? $"{space}. Used for {Device.Name} only." : space;
        }
    }

    /// <summary>Gets a value indicating whether the device reported its storage.</summary>
    public bool HasStorage => Device?.TotalStorageBytes > 0;

    /// <summary>Gets how full the device is, from 0 to 100.</summary>
    public double StoragePercent => Device is { TotalStorageBytes: > 0 } device ? 100.0 * device.UsedStorageBytes / device.TotalStorageBytes : 0;

    /// <summary>Gets the device storage summary.</summary>
    public string StorageText => HasStorage ? $"{Device!.FriendlyStorageSummary} used on this device" : string.Empty;

    /// <summary>Gets or sets a value indicating whether a backup starts when this device connects.</summary>
    public bool AutoBackup
    {
        get => _settings.Resolve(Device?.Udid).AutoBackup;
        set
        {
            if (value != AutoBackup)
            {
                _ = Device == null
                    ? _settings.UpdateAsync(preferences => preferences.AutoBackup = value)
                    : _settings.UpdateDeviceAsync(Device.Udid, device => device.AutoBackup = value == _settings.Preferences.AutoBackup ? null : value);
            }
        }
    }

    /// <summary>Gets what the automatic backup setting applies to.</summary>
    public string AutoBackupText => Device == null ? "When an iPhone connects" : $"When {Device.Name} connects";

    /// <summary>Gets the next scheduled run.</summary>
    public string ScheduleText => _settings.Preferences.Schedule.CalculateNextRunTime(DateTime.Now) is { } next
        ? $"Next: {Format.When(next)}"
        : "No schedule set";

    /// <summary>Gets a value indicating whether Home shows totals.</summary>
    public bool ShowStats => _settings.Preferences.ShowStatsCard;

    /// <summary>Gets a value indicating whether Home shows automation.</summary>
    public bool ShowAutomation => _settings.Preferences.ShowAutomationCard;

    /// <summary>Gets a value indicating whether Home shows help.</summary>
    public bool ShowHelp => _settings.Preferences.ShowHelpCard;

    /// <summary>Gets a value indicating whether the message can open a session.</summary>
    public bool HasMessageSession => MessageSessionId != null;

    /// <summary>Gets what the session behind the message offers.</summary>
    public string MessageLink => _hasFailedFiles ? "See why and try again" : "See details";

    /// <summary>
    /// Copies exactly these files.
    /// </summary>
    public Task StartSelectionAsync(IReadOnlyList<ScannedFile> files) => RunBackupAsync(files, automatic: false);

    /// <summary>
    /// Changes the folder for the current device, or for all devices when none is connected.
    /// </summary>
    public async Task SetDestinationAsync(string path)
    {
        // The first folder chosen is a general choice. Later ones stay with devices that already have their own.
        if (Device != null && _settings.GetDevice(Device.Udid).DestinationPath != null)
        {
            await _settings.UpdateDeviceAsync(Device.Udid, device => device.DestinationPath = path == _settings.Preferences.DestinationPath ? null : path);
        }
        else
        {
            await _settings.UpdateAsync(preferences => preferences.DestinationPath = path);
        }
    }

    /// <summary>
    /// Reloads the totals.
    /// </summary>
    public async Task RefreshStatsAsync()
    {
        try
        {
            var stats = await _repository.GetStatsAsync();
            StatsFiles = stats.TotalBackedUpFiles.ToString("N0");
            StatsSize = Format.Size(stats.TotalBackedUpBytes);
            StatsLast = stats.LastBackupDate is { } last ? Format.When(last) : "Never";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Totals could not be read.");
        }
    }

    /// <summary>
    /// Shows a message at the top of Home.
    /// </summary>
    public void ShowMessage(string title, string text, InfoBarSeverity severity, int? sessionId = null, bool hasFailedFiles = false)
    {
        IsMessageOpen = false;
        MessageTitle = title;
        MessageText = text;
        MessageSeverity = severity;
        MessageSessionId = sessionId;
        _hasFailedFiles = hasFailedFiles;
        OnPropertyChanged(nameof(HasMessageSession));
        OnPropertyChanged(nameof(MessageLink));
        IsMessageOpen = true;
    }

    /// <summary>
    /// Stops a running backup and waits briefly for it to clean up.
    /// </summary>
    public async Task StopForExitAsync()
    {
        _engine.Cancel();
        for (int i = 0; i < 50 && _engine.IsRunning; i++)
        {
            await Task.Delay(100);
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdleAndConnected))]
    private Task StartAsync() => RunBackupAsync(null, automatic: false);

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Pause()
    {
        if (IsPaused)
        {
            _engine.Resume();
        }
        else
        {
            _engine.Pause();
        }

        IsPaused = !IsPaused;
    }

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel()
    {
        IsStopping = true;
        _engine.Cancel();
    }

    [RelayCommand]
    private void OpenDestination()
    {
        if (!FileDialogs.Open(DestinationPath))
        {
            ShowMessage("The folder does not exist yet", "It is created by the first backup. If it is on an external drive, connect the drive.", InfoBarSeverity.Informational);
        }
    }

    [RelayCommand]
    private static void OpenLogs() => FileDialogs.Open(AppPaths.LogDirectory);

    private async Task RunBackupAsync(IReadOnlyList<ScannedFile>? selection, bool automatic)
    {
        // A page that was just closed may still be reading the phone. It stops within a moment.
        for (int i = 0; i < 20 && !IsBusy && _engine.IsRunning; i++)
        {
            await Task.Delay(100);
        }

        if (Device is not { } device || IsBusy)
        {
            return;
        }

        if (_engine.IsRunning)
        {
            const string reason = "Another page is still reading it. Wait until it is done, or leave that page, then start the backup again.";
            ShowMessage("Your iPhone is busy", reason, InfoBarSeverity.Informational);
            _notifier.Problem("Your iPhone is busy", reason);
            return;
        }

        IsBusy = true;
        IsScanning = selection == null;
        IsRetrying = false;
        IsPaused = false;
        IsStopping = false;
        IsMessageOpen = false;
        ProgressPercent = 0;
        FilesText = "Starting";
        BytesText = SpeedText = TimeLeftText = CurrentFile = string.Empty;

        var settings = _settings.Resolve(device.Udid);
        using var awake = _settings.Preferences.KeepAwake ? new KeepAwakeRequest("iBackup is copying photos and videos.") : null;
        try
        {
            var session = await Task.Run(() => _engine.StartBackupAsync(device, settings, selection));
            if (session.FailedFiles == 0 && selection == null)
            {
                await _scheduler.MarkRunAsync(DateTime.Now);
            }

            Announce(session, device.Name);
        }
        catch (OperationCanceledException)
        {
            ShowMessage("Backup cancelled", "Files copied so far are kept. The next backup continues with the rest.", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            string title = ex switch
            {
                InsufficientSpaceException => "Not enough space",
                DeviceMediaAccessException => "Your iPhone is not available",
                DirectoryNotFoundException or IOException or UnauthorizedAccessException => "The backup folder cannot be used",
                _ => "The backup could not finish"
            };
            ShowMessage(title, ex.Message, InfoBarSeverity.Error);
            _notifier.Problem(title, ex.Message);
            if (automatic)
            {
                _logger.LogWarning("An automatic backup stopped: {Reason}", ex.Message);
            }
        }
        finally
        {
            IsBusy = false;
            IsScanning = false;
            IsPaused = false;
            IsStopping = false;
            OnPropertyChanged(nameof(DestinationNote));
            await RefreshStatsAsync();
        }
    }

    private void Announce(BackupSession session, string deviceName)
    {
        // These were saved before, so they are not copied again, but nothing shows that they still exist.
        string unreachable = session.UnreachableFiles == 0
            ? string.Empty
            : $" {Format.Count(session.UnreachableFiles, "file was backed up before, but its copy", "files were backed up before, but their copies")} cannot be " +
              $"reached now. If {(session.UnreachableFiles == 1 ? "it is" : "they are")} on another drive, connect it. Otherwise, use Library > Manage > Verify backup.";
        if (session.FailedFiles > 0)
        {
            string text = $"{Format.Files(session.FailedFiles)} could not be copied. {Format.Files(session.NewFiles)} copied.{unreachable}";
            ShowMessage("Some files were not copied", text, InfoBarSeverity.Warning, session.Id, hasFailedFiles: true);
            _notifier.Problem("Some files were not copied", text);
        }
        else if (session.TotalFiles == 0)
        {
            string text = $"{deviceName} has no photos or videos of the types chosen in Settings.";
            ShowMessage("Nothing to copy", text, InfoBarSeverity.Informational);
            _notifier.Completed("Nothing to copy", text);
        }
        else if (session.NewFiles == 0 && unreachable.Length > 0)
        {
            string text = $"Nothing new was copied.{unreachable}";
            ShowMessage("Some copies cannot be reached", text, InfoBarSeverity.Warning, session.Id);
            _notifier.Completed("Some copies cannot be reached", text);
        }
        else if (session.NewFiles == 0)
        {
            string text = $"Nothing new on {deviceName}, so nothing was copied. {Format.Count(session.SkippedFiles, "file is", "files are")} already on your PC.";
            ShowMessage("Everything is already backed up", text, InfoBarSeverity.Success);
            _notifier.Completed("Everything is already backed up", text);
        }
        else
        {
            string text = $"{Format.Files(session.NewFiles)} copied ({Format.Size(session.TotalBytes)}). {session.SkippedFiles - session.UnreachableFiles:N0} already on your PC.{unreachable}";
            if (session.ReplacedFiles > 0)
            {
                text += $" {Format.Count(session.ReplacedFiles, "older version is", "older versions are")} in the Recycle Bin.";
            }

            ShowMessage("Backup complete", text, unreachable.Length > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success, session.Id);
            _notifier.Completed("Backup complete", text);
        }
    }

    /// <summary>
    /// Starts a backup that nobody clicked for. An iPhone is often still locked when it is plugged in, so this waits for it.
    /// </summary>
    private async Task RunAutomaticAsync(string reason)
    {
        if (Device is not { } device || IsBusy || _isWaitingForUnlock)
        {
            return;
        }

        _isWaitingForUnlock = true;
        try
        {
            for (int attempt = 0; attempt < UnlockChecks; attempt++)
            {
                if (await _scanner.IsAccessibleAsync(device))
                {
                    if (Device?.Udid == device.Udid && !IsBusy)
                    {
                        _notifier.Started("Backup started", $"{reason} {device.Name}");
                        await RunBackupAsync(null, automatic: true);
                    }

                    return;
                }

                if (attempt == 0)
                {
                    ShowMessage("Unlock your iPhone", "The backup starts by itself once it is unlocked and trusts this PC.", InfoBarSeverity.Informational);
                    _notifier.Problem("Unlock your iPhone", $"Unlock {device.Name} to start its backup.");
                }

                await Task.Delay(UnlockCheckInterval);
                if (Device?.Udid != device.Udid || IsBusy)
                {
                    return;
                }
            }
        }
        finally
        {
            _isWaitingForUnlock = false;
        }
    }

    private void OnConnected(DeviceInfo device)
    {
        if (Devices.All(known => known.Udid != device.Udid))
        {
            Devices.Add(device);
            OnPropertyChanged(nameof(HasSeveralDevices));
        }

        if (_settings.GetDevice(device.Udid).Name != device.Name)
        {
            _ = _settings.UpdateDeviceAsync(device.Udid, profile => profile.Name = device.Name);
        }

        if (IsBusy)
        {
            return;
        }

        Device = Devices.First(known => known.Udid == device.Udid);
        IsMessageOpen = false;
        _attemptedSlot = null;
        if (AutoBackup)
        {
            _ = RunAutomaticAsync("Connected:");
        }
        else
        {
            _scheduler.CheckNow();
        }
    }

    private void OnDisconnected(string udid)
    {
        if (Devices.FirstOrDefault(known => known.Udid == udid) is not { } device)
        {
            return;
        }

        bool wasCurrent = Device?.Udid == udid;
        Devices.Remove(device);
        OnPropertyChanged(nameof(HasSeveralDevices));
        if (wasCurrent)
        {
            _engine.Abort(new DeviceMediaAccessException("The device was disconnected. Reconnect it and start again to copy the remaining files."));
            Device = Devices.FirstOrDefault();
        }
    }

    private void OnScheduleDue(DateTime slot)
    {
        if (IsBusy || _engine.IsRunning || _attemptedSlot == slot)
        {
            return;
        }

        // Try once per slot and connection. Otherwise a failing backup would restart every 30 seconds.
        _attemptedSlot = slot;
        if (IsConnected)
        {
            _ = RunAutomaticAsync("Scheduled:");
        }
        else
        {
            ShowMessage("A scheduled backup is waiting", "Connect your iPhone or iPad and it starts by itself.", InfoBarSeverity.Informational);
            _notifier.Problem("A scheduled backup is waiting", "Connect your iPhone or iPad to start it.");
        }
    }

    private void OnWirelessTransfer(BackupSession session)
    {
        _ = RefreshStatsAsync();
        if (session.FailedFiles > 0)
        {
            _notifier.Problem("Some Wi-Fi files were not saved", $"{Format.Files(session.FailedFiles)} from {session.DeviceName}.");
        }
        else if (session.TotalFiles > 0)
        {
            _notifier.Completed("Wi-Fi backup complete", $"{Format.Files(session.NewFiles)} saved, {session.SkippedFiles:N0} already on your PC.");
        }
    }

    private void OnProgress(BackupProgress progress)
    {
        if (!IsBusy)
        {
            return;
        }

        IsScanning = progress.IsScanning;
        if (progress.IsScanning)
        {
            FilesText = $"{Format.Files(progress.FilesCompleted)} found";
            return;
        }

        IsRetrying = progress.IsRetrying;
        ProgressPercent = progress.PercentComplete;
        FilesText = $"{progress.FilesCompleted:N0} of {Format.Files(progress.TotalFiles)}";
        BytesText = $"{Format.Size(progress.BytesCompleted)} of {Format.Size(progress.TotalBytes)}";
        SpeedText = progress.CurrentSpeedBytesPerSecond > 1 ? $"{Format.Size((long)progress.CurrentSpeedBytesPerSecond)}/s" : "Measuring";
        TimeLeftText = progress.EstimatedSecondsRemaining is { } seconds ? MediaTypeHelper.FormatDuration(TimeSpan.FromSeconds(Math.Min(seconds, 359_999))) : "Measuring";
        if (progress.CurrentFileName.Length > 0)
        {
            CurrentFile = progress.CurrentFileName;
        }
    }

    private void RunOnUI(Action action)
    {
        if (_dispatcher.HasThreadAccess)
        {
            action();
        }
        else
        {
            _dispatcher.TryEnqueue(() => action());
        }
    }
}
