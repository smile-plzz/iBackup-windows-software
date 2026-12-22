namespace iBackup.Core.Interfaces;

using iBackup.Core.Models;

/// <summary>
/// The single source of preferences and device profiles.
/// </summary>
public interface ISettingsStore
{
    /// <summary>Raised after any saved change.</summary>
    event EventHandler? Changed;

    /// <summary>Gets the current preferences. Change them only through <see cref="UpdateAsync"/>.</summary>
    AppPreferences Preferences { get; }

    /// <summary>Gets every saved device profile.</summary>
    IReadOnlyList<DeviceProfile> Devices { get; }

    /// <summary>Loads saved values.</summary>
    Task LoadAsync();

    /// <summary>Changes and saves the preferences.</summary>
    Task UpdateAsync(Action<AppPreferences> change);

    /// <summary>Gets the profile for a device, or an empty one that follows the defaults.</summary>
    DeviceProfile GetDevice(string udid);

    /// <summary>Changes and saves one device profile.</summary>
    Task UpdateDeviceAsync(string udid, Action<DeviceProfile> change);

    /// <summary>Combines the defaults with a device's overrides.</summary>
    BackupSettings Resolve(string? udid);

    /// <summary>Exports preferences as JSON. The pairing PIN is left out.</summary>
    string Export();

    /// <summary>Replaces preferences and device profiles with an exported file.</summary>
    /// <exception cref="FormatException">The text is not a valid export.</exception>
    Task ImportAsync(string json);

    /// <summary>Restores the default preferences and removes device overrides.</summary>
    Task ResetAsync();
}
