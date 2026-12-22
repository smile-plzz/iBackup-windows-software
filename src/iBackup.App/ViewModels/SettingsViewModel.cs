namespace iBackup.App.ViewModels;

using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using iBackup.App.Helpers;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;

/// <summary>
/// An entry in the list of devices that settings can apply to.
/// </summary>
/// <param name="Udid">The device, or null for the defaults.</param>
/// <param name="Name">The text to show.</param>
public sealed record SettingsScope(string? Udid, string Name);

/// <summary>
/// A day button in the schedule.
/// </summary>
public sealed partial class DayChoice(DayOfWeek day, Func<DayOfWeek, bool> read, Action<DayOfWeek, bool> write) : ObservableObject
{
    /// <summary>Gets the short name.</summary>
    public string ShortName => CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(day);

    /// <summary>Gets the full name.</summary>
    public string FullName => CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(day);

    /// <summary>Gets or sets a value indicating whether the schedule runs on this day.</summary>
    public bool IsOn
    {
        get => read(day);
        set
        {
            if (value != IsOn)
            {
                write(day, value);
            }

            OnPropertyChanged();
        }
    }
}

/// <summary>
/// Settings page state. Every property reads from and saves to the settings store directly.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private static readonly ScannedFile Sample =
        new("IMG_1234.HEIC", "IMG_1234.HEIC", 0, new DateTime(DateTime.Today.Year, 7, 14, 18, 30, 5), null, MediaType.Photo);

    private readonly ISettingsStore _settings;
    private SettingsScope _scope;
    private string? _folderDraft;
    private string? _fileDraft;

    [ObservableProperty]
    private string _folderPatternError = string.Empty;

    [ObservableProperty]
    private string _filePatternError = string.Empty;

    [ObservableProperty]
    private string _pinError = string.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsViewModel"/> class.
    /// </summary>
    public SettingsViewModel(ISettingsStore settings)
    {
        _settings = settings;
        Scopes =
        [
            new SettingsScope(null, "All devices"),
            .. settings.Devices.Select(device => new SettingsScope(device.Udid, device.Name.Length > 0 ? device.Name : "Apple device"))
        ];
        _scope = Scopes[0];

        var first = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        Days = Enumerable.Range(0, 7)
            .Select(offset => new DayChoice((DayOfWeek)(((int)first + offset) % 7), IsDayOn, SetDay))
            .ToList();
    }

    /// <summary>Gets what the backup settings can apply to.</summary>
    public IReadOnlyList<SettingsScope> Scopes { get; }

    /// <summary>Gets or sets what the backup settings apply to.</summary>
    public SettingsScope Scope
    {
        get => _scope;
        set
        {
            if (value != null && value != _scope)
            {
                _scope = value;
                FolderPatternError = FilePatternError = string.Empty;
                _folderDraft = _fileDraft = null;
                OnPropertyChanged(string.Empty);
            }
        }
    }

    /// <summary>Gets a value indicating whether one device is being edited.</summary>
    public bool IsDeviceScope => _scope.Udid != null;

    /// <summary>Gets a value indicating whether there is any device to choose.</summary>
    public bool HasDevices => Scopes.Count > 1;

    /// <summary>Gets a value indicating whether the edited device differs from the defaults.</summary>
    public bool HasOverrides => IsDeviceScope && _settings.GetDevice(_scope.Udid!).HasOverrides;

    /// <summary>Gets or sets a value indicating whether the device has its own copy rules.</summary>
    public bool UsesOwnRules
    {
        get => !IsDeviceScope || _settings.GetDevice(_scope.Udid!).Rules != null;
        set
        {
            if (IsDeviceScope && value != UsesOwnRules)
            {
                var defaults = P.Rules.Clone();
                Save(_settings.UpdateDeviceAsync(_scope.Udid!, device => device.Rules = value ? defaults : null));
            }
        }
    }

    /// <summary>Gets the folder in effect.</summary>
    public string DestinationPath => Current.DestinationPath;

    /// <summary>Gets or sets a value indicating whether a backup starts on connection.</summary>
    public bool AutoBackup
    {
        get => Current.AutoBackup;
        set
        {
            if (value != AutoBackup)
            {
                Save(IsDeviceScope
                    ? _settings.UpdateDeviceAsync(_scope.Udid!, device => device.AutoBackup = value == P.AutoBackup ? null : value)
                    : _settings.UpdateAsync(preferences => preferences.AutoBackup = value));
            }
        }
    }

    /// <summary>Gets or sets the folder layout.</summary>
    public int LayoutIndex
    {
        get => (int)Rules.OrganizationMode;
        set
        {
            if (value >= 0 && value != LayoutIndex)
            {
                EditRules(rules => rules.OrganizationMode = (FileOrganizationMode)value);
            }
        }
    }

    /// <summary>Gets a value indicating whether the folder pattern is written by hand.</summary>
    public bool IsCustomLayout => Rules.OrganizationMode == FileOrganizationMode.Custom;

    /// <summary>Gets or sets the custom folder pattern.</summary>
    public string FolderPattern
    {
        get => Rules.CustomFolderPattern;
        set
        {
            FolderPatternError = PathPattern.ValidateFolder(value) ?? string.Empty;
            if (FolderPatternError.Length == 0 && value != FolderPattern)
            {
                EditRules(rules => rules.CustomFolderPattern = value.Trim());
            }
        }
    }

    /// <summary>Gets or sets the file name pattern.</summary>
    public string FilePattern
    {
        get => Rules.FileNamePattern;
        set
        {
            FilePatternError = PathPattern.ValidateFileName(value) ?? string.Empty;
            if (FilePatternError.Length == 0 && value != FilePattern)
            {
                EditRules(rules => rules.FileNamePattern = value.Trim());
            }
        }
    }

    /// <summary>Gets an example of where a file would go.</summary>
    public string PathExample => PathPattern.Build(
        DestinationPath,
        IsCustomLayout && _folderDraft != null ? _folderDraft : Rules.EffectiveFolderPattern,
        _fileDraft ?? Rules.FileNamePattern,
        IsDeviceScope ? _scope.Name : "My iPhone",
        Sample);

    /// <summary>Gets or sets a value indicating whether photos are copied.</summary>
    public bool IncludePhotos
    {
        get => Rules.IncludePhotos;
        set => SetRule(IncludePhotos, value, rules => rules.IncludePhotos = value);
    }

    /// <summary>Gets or sets a value indicating whether Live Photo clips are copied.</summary>
    public bool IncludeLiveClips
    {
        get => Rules.IncludeLivePhotoVideos;
        set => SetRule(IncludeLiveClips, value, rules => rules.IncludeLivePhotoVideos = value);
    }

    /// <summary>Gets or sets a value indicating whether videos are copied.</summary>
    public bool IncludeVideos
    {
        get => Rules.IncludeVideos;
        set => SetRule(IncludeVideos, value, rules => rules.IncludeVideos = value);
    }

    /// <summary>Gets or sets a value indicating whether RAW photos are copied.</summary>
    public bool IncludeRaw
    {
        get => Rules.IncludeRaw;
        set => SetRule(IncludeRaw, value, rules => rules.IncludeRaw = value);
    }

    /// <summary>Gets or sets a value indicating whether screenshots are copied.</summary>
    public bool IncludeScreenshots
    {
        get => Rules.IncludeScreenshots;
        set => SetRule(IncludeScreenshots, value, rules => rules.IncludeScreenshots = value);
    }

    /// <summary>Gets or sets a value indicating whether fingerprints are recorded.</summary>
    public bool RecordFingerprints
    {
        get => Rules.VerifyIntegrity;
        set => SetRule(RecordFingerprints, value, rules => rules.VerifyIntegrity = value);
    }

    /// <summary>Gets or sets a value indicating whether copies keep the capture date.</summary>
    public bool KeepDates
    {
        get => Rules.KeepOriginalDates;
        set => SetRule(KeepDates, value, rules => rules.KeepOriginalDates = value);
    }

    /// <summary>Gets or sets a value indicating whether the schedule is on.</summary>
    public bool ScheduleOn
    {
        get => P.Schedule.IsEnabled;
        set => Set(ScheduleOn, value, preferences => preferences.Schedule.IsEnabled = value);
    }

    /// <summary>Gets or sets the frequency.</summary>
    public int FrequencyIndex
    {
        get => P.Schedule.Frequency == ScheduleFrequency.Weekly ? 1 : 0;
        set
        {
            if (value >= 0)
            {
                Set(FrequencyIndex, value, preferences => preferences.Schedule.Frequency = value == 1 ? ScheduleFrequency.Weekly : ScheduleFrequency.Daily);
            }
        }
    }

    /// <summary>Gets a value indicating whether days can be chosen.</summary>
    public bool PicksDays => P.Schedule.Frequency == ScheduleFrequency.Weekly;

    /// <summary>Gets the day buttons.</summary>
    public IReadOnlyList<DayChoice> Days { get; }

    /// <summary>Gets or sets the time of day.</summary>
    public TimeSpan ScheduleTime
    {
        get => P.Schedule.ScheduledTime;
        set => Set(ScheduleTime, value, preferences => preferences.Schedule.ScheduledTime = value);
    }

    /// <summary>Gets or sets a value indicating whether scheduled backups need AC power.</summary>
    public bool ScheduleNeedsPower
    {
        get => P.Schedule.OnlyOnAcPower;
        set => Set(ScheduleNeedsPower, value, preferences => preferences.Schedule.OnlyOnAcPower = value);
    }

    /// <summary>Gets or sets a value indicating whether missed backups run later.</summary>
    public bool ScheduleCatchUp
    {
        get => P.Schedule.CatchUp;
        set => Set(ScheduleCatchUp, value, preferences => preferences.Schedule.CatchUp = value);
    }

    /// <summary>Gets when the schedule runs next.</summary>
    public string ScheduleSummary => P.Schedule.CalculateNextRunTime(DateTime.Now) is { } next
        ? $"Next backup: {Format.When(next)}. iBackup must be running, and the device connected."
        : "Runs while iBackup is open or in the notification area.";

    /// <summary>Gets or sets a value indicating whether Wi-Fi backup starts with the app.</summary>
    public bool WirelessAutoStart
    {
        get => P.WirelessAutoStart;
        set => Set(WirelessAutoStart, value, preferences => preferences.WirelessAutoStart = value);
    }

    /// <summary>Gets or sets the Wi-Fi port.</summary>
    public double WirelessPort
    {
        get => P.WirelessPort;
        set
        {
            if (value is >= 1024 and <= 65535)
            {
                Set(P.WirelessPort, (int)value, preferences => preferences.WirelessPort = (int)value);
            }
            else
            {
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Gets or sets the fixed PIN. Empty means a new one each time.</summary>
    public string WirelessPin
    {
        get => P.WirelessPin ?? string.Empty;
        set
        {
            string pin = value.Trim();
            bool isValid = pin.Length == 0 || (pin.Length is >= 4 and <= 8 && pin.All(char.IsAsciiDigit));
            PinError = isValid ? string.Empty : "Use 4 to 8 digits, or leave this empty.";
            if (isValid)
            {
                Set(WirelessPin, pin, preferences => preferences.WirelessPin = pin.Length == 0 ? null : pin);
            }
        }
    }

    /// <summary>Gets or sets the theme.</summary>
    public int ThemeIndex
    {
        get => (int)P.Theme;
        set
        {
            if (value >= 0)
            {
                Set(ThemeIndex, value, preferences => preferences.Theme = (AppTheme)value);
            }
        }
    }

    /// <summary>Gets the accent color, or null for the Windows accent.</summary>
    public string? AccentColor => P.AccentColor;

    /// <summary>Gets or sets the spacing.</summary>
    public int DensityIndex
    {
        get => (int)P.Density;
        set
        {
            if (value >= 0)
            {
                Set(DensityIndex, value, preferences => preferences.Density = (UiDensity)value);
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether Home shows totals.</summary>
    public bool ShowStats
    {
        get => P.ShowStatsCard;
        set => Set(ShowStats, value, preferences => preferences.ShowStatsCard = value);
    }

    /// <summary>Gets or sets a value indicating whether Home shows automation.</summary>
    public bool ShowAutomation
    {
        get => P.ShowAutomationCard;
        set => Set(ShowAutomation, value, preferences => preferences.ShowAutomationCard = value);
    }

    /// <summary>Gets or sets a value indicating whether Home shows help.</summary>
    public bool ShowHelp
    {
        get => P.ShowHelpCard;
        set => Set(ShowHelp, value, preferences => preferences.ShowHelpCard = value);
    }

    /// <summary>Gets or sets a value indicating whether automatic starts are announced.</summary>
    public bool NotifyStart
    {
        get => P.NotifyOnStart;
        set => Set(NotifyStart, value, preferences => preferences.NotifyOnStart = value);
    }

    /// <summary>Gets or sets a value indicating whether finished backups are announced.</summary>
    public bool NotifyComplete
    {
        get => P.NotifyOnComplete;
        set => Set(NotifyComplete, value, preferences => preferences.NotifyOnComplete = value);
    }

    /// <summary>Gets or sets a value indicating whether problems are announced.</summary>
    public bool NotifyProblem
    {
        get => P.NotifyOnProblem;
        set => Set(NotifyProblem, value, preferences => preferences.NotifyOnProblem = value);
    }

    /// <summary>Gets or sets what the close button does.</summary>
    public int CloseIndex
    {
        get => (int)P.CloseAction;
        set
        {
            if (value >= 0)
            {
                Set(CloseIndex, value, preferences => preferences.CloseAction = (CloseAction)value);
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether the app starts with Windows.</summary>
    public bool StartWithWindows
    {
        get => StartupHelper.IsStartupEnabled();
        set
        {
            if (value != StartWithWindows)
            {
                StartupHelper.SetStartupEnabled(value);
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether the PC stays awake while copying.</summary>
    public bool KeepAwake
    {
        get => P.KeepAwake;
        set => Set(KeepAwake, value, preferences => preferences.KeepAwake = value);
    }

    /// <summary>Gets the version text.</summary>
    public string Version => $"Version {typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3)}";

    private AppPreferences P => _settings.Preferences;

    private BackupSettings Current => _settings.Resolve(_scope.Udid);

    private BackupRules Rules => Current.Rules;

    /// <summary>Updates the example while a folder pattern is being typed. Leaving the box saves it.</summary>
    public void PreviewFolderPattern(string pattern)
    {
        FolderPatternError = PathPattern.ValidateFolder(pattern) ?? string.Empty;
        _folderDraft = FolderPatternError.Length == 0 ? pattern : null;
        OnPropertyChanged(nameof(PathExample));
    }

    /// <summary>Updates the example while a file name pattern is being typed. Leaving the box saves it.</summary>
    public void PreviewFilePattern(string pattern)
    {
        FilePatternError = PathPattern.ValidateFileName(pattern) ?? string.Empty;
        _fileDraft = FilePatternError.Length == 0 ? pattern : null;
        OnPropertyChanged(nameof(PathExample));
    }

    /// <summary>Changes the folder.</summary>
    public Task SetDestinationAsync(string path) => SaveAsync(IsDeviceScope
        ? _settings.UpdateDeviceAsync(_scope.Udid!, device => device.DestinationPath = path == P.DestinationPath ? null : path)
        : _settings.UpdateAsync(preferences => preferences.DestinationPath = path));

    /// <summary>Changes the accent color.</summary>
    public Task SetAccentAsync(string? color) => SaveAsync(_settings.UpdateAsync(preferences => preferences.AccentColor = color));

    /// <summary>Creates the export text.</summary>
    public string Export() => _settings.Export();

    /// <summary>Loads exported settings.</summary>
    public Task ImportAsync(string json) => _settings.ImportAsync(json);

    /// <summary>Restores the defaults.</summary>
    public Task ResetAsync() => _settings.ResetAsync();

    [RelayCommand]
    private Task FollowDefaultsAsync() => IsDeviceScope
        ? SaveAsync(_settings.UpdateDeviceAsync(_scope.Udid!, device =>
        {
            device.DestinationPath = null;
            device.AutoBackup = null;
            device.Rules = null;
        }))
        : Task.CompletedTask;

    private bool IsDayOn(DayOfWeek day)
    {
        var schedule = P.Schedule;
        return schedule.ScheduledDays.Count > 0 ? schedule.ScheduledDays.Contains(day) : schedule.ScheduledDay == day;
    }

    private void SetDay(DayOfWeek day, bool isOn)
    {
        var days = Enum.GetValues<DayOfWeek>().Where(other => other == day ? isOn : IsDayOn(other)).ToList();

        // A weekly schedule needs at least one day.
        if (days.Count > 0)
        {
            Save(_settings.UpdateAsync(preferences => preferences.Schedule.ScheduledDays = days));
        }
    }

    private void SetRule(bool current, bool value, Action<BackupRules> change)
    {
        if (current != value)
        {
            EditRules(change);
        }
    }

    private void EditRules(Action<BackupRules> change)
    {
        var defaults = P.Rules.Clone();
        Save(IsDeviceScope
            ? _settings.UpdateDeviceAsync(_scope.Udid!, device => change(device.Rules ??= defaults))
            : _settings.UpdateAsync(preferences => change(preferences.Rules)));
    }

    private void Set<T>(T current, T value, Action<AppPreferences> change)
    {
        if (!EqualityComparer<T>.Default.Equals(current, value))
        {
            Save(_settings.UpdateAsync(change));
        }
    }

    private void Save(Task saving) => _ = SaveAsync(saving);

    private async Task SaveAsync(Task saving)
    {
        try
        {
            await saving;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Settings could not be saved.");
        }

        // Derived texts depend on many settings, so refresh everything.
        OnPropertyChanged(string.Empty);
    }
}
