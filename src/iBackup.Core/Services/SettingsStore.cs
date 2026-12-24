namespace iBackup.Core.Services;

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.Extensions.Logging;

/// <summary>
/// Keeps preferences in memory and saves each change to the manifest database.
/// </summary>
public sealed partial class SettingsStore : ISettingsStore
{
    internal const string PreferencesKey = "preferences";
    internal const string DeviceKeyPrefix = "device:";
    private const int ExportVersion = 1;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IManifestRepository _repository;
    private readonly ILogger<SettingsStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile AppPreferences _preferences = new() { DestinationPath = AppPaths.DefaultDestination };
    private volatile IReadOnlyDictionary<string, DeviceProfile> _devices = new Dictionary<string, DeviceProfile>();

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsStore"/> class.
    /// </summary>
    public SettingsStore(IManifestRepository repository, ILogger<SettingsStore> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public event EventHandler? Changed;

    /// <inheritdoc/>
    public AppPreferences Preferences => _preferences;

    /// <inheritdoc/>
    public IReadOnlyList<DeviceProfile> Devices => _devices.Values.ToList();

    /// <inheritdoc/>
    public async Task LoadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var saved = await _repository.GetStateAsync(PreferencesKey);
            if (saved.TryGetValue(PreferencesKey, out string? json) && TryRead(json, out AppPreferences? preferences))
            {
                _preferences = Normalize(preferences);
            }

            var devices = new Dictionary<string, DeviceProfile>();
            foreach (var (key, value) in await _repository.GetStateAsync(DeviceKeyPrefix))
            {
                if (TryRead(value, out DeviceProfile? profile))
                {
                    profile.Udid = key[DeviceKeyPrefix.Length..];
                    devices[profile.Udid] = Normalize(profile);
                }
            }

            _devices = devices;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    public async Task UpdateAsync(Action<AppPreferences> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        await _gate.WaitAsync();
        try
        {
            // Work on a copy, so readers never see a half-applied change and a failed save changes nothing.
            var next = Copy(_preferences);
            var previousSchedule = _preferences.Schedule;
            change(next);
            next = Normalize(next);
            if (!next.Schedule.HasSameTiming(previousSchedule))
            {
                next.Schedule.ActiveSince = DateTime.Now;
            }

            await _repository.SetStateAsync(PreferencesKey, JsonSerializer.Serialize(next, JsonOptions));
            _preferences = next;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    public DeviceProfile GetDevice(string udid) =>
        _devices.TryGetValue(udid, out var profile) ? profile : new DeviceProfile { Udid = udid };

    /// <inheritdoc/>
    public async Task UpdateDeviceAsync(string udid, Action<DeviceProfile> change)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        ArgumentNullException.ThrowIfNull(change);
        await _gate.WaitAsync();
        try
        {
            var next = Copy(GetDevice(udid));
            change(next);
            next.Udid = udid;
            next = Normalize(next);
            await _repository.SetStateAsync(DeviceKeyPrefix + udid, JsonSerializer.Serialize(next, JsonOptions));
            _devices = new Dictionary<string, DeviceProfile>(_devices) { [udid] = next };
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    public BackupSettings Resolve(string? udid)
    {
        var preferences = _preferences;
        var device = string.IsNullOrWhiteSpace(udid) ? new DeviceProfile() : GetDevice(udid);
        return new BackupSettings
        {
            DeviceUdid = udid ?? string.Empty,
            DestinationPath = device.DestinationPath ?? preferences.DestinationPath,
            AutoBackup = device.AutoBackup ?? preferences.AutoBackup,
            Rules = (device.Rules ?? preferences.Rules).Clone()
        };
    }

    /// <inheritdoc/>
    public string Export()
    {
        var preferences = Copy(_preferences);
        preferences.WirelessPin = null;
        preferences.Schedule.LastRunTime = null;
        preferences.Schedule.ActiveSince = null;
        return JsonSerializer.Serialize(new SettingsExport(ExportVersion, preferences, [.. _devices.Values]), JsonOptions);
    }

    /// <inheritdoc/>
    public async Task ImportAsync(string json)
    {
        SettingsExport? import;
        try
        {
            import = JsonSerializer.Deserialize<SettingsExport>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new FormatException("This file is not a valid iBackup settings export.", ex);
        }

        if (import?.Preferences == null || import.Version < 1)
        {
            throw new FormatException("This file is not a valid iBackup settings export.");
        }

        if (import.Version > ExportVersion)
        {
            throw new FormatException("This file was exported by a newer version of iBackup.");
        }

        import.Preferences.FirstRunCompleted = true;
        import.Preferences.Schedule ??= new BackupSchedule();
        import.Preferences.Schedule.ActiveSince = DateTime.Now;
        import.Preferences.Schedule.LastRunTime = null;
        await ReplaceAsync(import.Preferences, (import.Devices ?? []).Where(device => !string.IsNullOrWhiteSpace(device?.Udid)));
    }

    /// <inheritdoc/>
    public Task ResetAsync() => ReplaceAsync(
        new AppPreferences { DestinationPath = AppPaths.DefaultDestination, FirstRunCompleted = true },
        []);

    private async Task ReplaceAsync(AppPreferences preferences, IEnumerable<DeviceProfile> devices)
    {
        await _gate.WaitAsync();
        try
        {
            preferences = Normalize(preferences);
            var next = devices.Select(Normalize).GroupBy(device => device.Udid).ToDictionary(group => group.Key, group => group.Last());

            foreach (string udid in _devices.Keys.Where(udid => !next.ContainsKey(udid)))
            {
                await _repository.SetStateAsync(DeviceKeyPrefix + udid, null);
            }

            foreach (var device in next.Values)
            {
                await _repository.SetStateAsync(DeviceKeyPrefix + device.Udid, JsonSerializer.Serialize(device, JsonOptions));
            }

            await _repository.SetStateAsync(PreferencesKey, JsonSerializer.Serialize(preferences, JsonOptions));
            _devices = next;
            _preferences = preferences;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static AppPreferences Normalize(AppPreferences value)
    {
        value.Rules = Normalize(value.Rules);
        value.Schedule ??= new BackupSchedule();
        value.Schedule.ScheduledDays ??= [];
        if (value.Schedule.ScheduledTime < TimeSpan.Zero || value.Schedule.ScheduledTime >= TimeSpan.FromDays(1))
        {
            value.Schedule.ScheduledTime = new TimeSpan(21, 0, 0);
        }

        if (string.IsNullOrWhiteSpace(value.DestinationPath))
        {
            value.DestinationPath = AppPaths.DefaultDestination;
        }

        value.SecondCopyPath = string.IsNullOrWhiteSpace(value.SecondCopyPath) ? null : value.SecondCopyPath.Trim();
        if (value.WirelessPort is < 1024 or > 65535)
        {
            value.WirelessPort = 52424;
        }

        if (value.WirelessPin != null && !PinRegex().IsMatch(value.WirelessPin))
        {
            value.WirelessPin = null;
        }

        if (value.AccentColor != null && !ColorRegex().IsMatch(value.AccentColor))
        {
            value.AccentColor = null;
        }

        return value;
    }

    private static DeviceProfile Normalize(DeviceProfile value)
    {
        value.Name ??= string.Empty;
        value.DestinationPath = string.IsNullOrWhiteSpace(value.DestinationPath) ? null : value.DestinationPath;
        value.Rules = value.Rules == null ? null : Normalize(value.Rules);
        return value;
    }

    private static BackupRules Normalize(BackupRules? value)
    {
        value ??= new BackupRules();
        if (PathPattern.ValidateFolder(value.CustomFolderPattern) != null)
        {
            value.CustomFolderPattern = new BackupRules().CustomFolderPattern;
        }

        if (PathPattern.ValidateFileName(value.FileNamePattern) != null)
        {
            value.FileNamePattern = new BackupRules().FileNamePattern;
        }

        return value;
    }

    private bool TryRead<T>(string json, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? value) where T : class
    {
        try
        {
            value = JsonSerializer.Deserialize<T>(json, JsonOptions);
            return value != null;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Saved {Type} could not be read. Defaults are used instead.", typeof(T).Name);
            value = null;
            return false;
        }
    }

    private static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonOptions), JsonOptions)!;

    [GeneratedRegex(@"^\d{4,8}$")]
    private static partial Regex PinRegex();

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex ColorRegex();

    private sealed record SettingsExport(int Version, AppPreferences Preferences, List<DeviceProfile> Devices);
}
