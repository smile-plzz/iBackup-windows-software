namespace iBackup.Core.Models;

/// <summary>Color theme of the app.</summary>
public enum AppTheme
{
    /// <summary>Follow Windows.</summary>
    System,

    /// <summary>Always light.</summary>
    Light,

    /// <summary>Always dark.</summary>
    Dark
}

/// <summary>Spacing of the interface.</summary>
public enum UiDensity
{
    /// <summary>Roomy spacing.</summary>
    Comfortable,

    /// <summary>Tighter spacing that fits more on screen.</summary>
    Compact
}

/// <summary>What the window's close button does.</summary>
public enum CloseAction
{
    /// <summary>Ask each time.</summary>
    Ask,

    /// <summary>Hide to the notification area and keep working.</summary>
    MinimizeToTray,

    /// <summary>Quit the app.</summary>
    Exit
}

/// <summary>
/// App-wide preferences and the default backup settings.
/// </summary>
public sealed class AppPreferences
{
    /// <summary>Gets or sets the default backup folder.</summary>
    public string DestinationPath { get; set; } = string.Empty;

    /// <summary>Gets or sets the folder that gets a second copy of every backup, or null when that is off.</summary>
    public string? SecondCopyPath { get; set; }

    /// <summary>Gets or sets a value indicating whether a backup starts when a device connects.</summary>
    public bool AutoBackup { get; set; }

    /// <summary>Gets or sets the default copy rules.</summary>
    public BackupRules Rules { get; set; } = new();

    /// <summary>Gets or sets the recurring schedule.</summary>
    public BackupSchedule Schedule { get; set; } = new();

    /// <summary>Gets or sets the color theme.</summary>
    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>Gets or sets the accent color as #RRGGBB, or null to follow Windows.</summary>
    public string? AccentColor { get; set; }

    /// <summary>Gets or sets the interface spacing.</summary>
    public UiDensity Density { get; set; } = UiDensity.Comfortable;

    /// <summary>Gets or sets a value indicating whether Home shows library totals.</summary>
    public bool ShowStatsCard { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether Home shows automation controls.</summary>
    public bool ShowAutomationCard { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether Home shows help.</summary>
    public bool ShowHelpCard { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether a notification appears when a backup starts by itself.</summary>
    public bool NotifyOnStart { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether a notification appears when a backup completes.</summary>
    public bool NotifyOnComplete { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether a notification appears when a backup needs attention.</summary>
    public bool NotifyOnProblem { get; set; } = true;

    /// <summary>Gets or sets what the close button does.</summary>
    public CloseAction CloseAction { get; set; } = CloseAction.Ask;

    /// <summary>Gets or sets a value indicating whether the PC stays awake while copying.</summary>
    public bool KeepAwake { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether Wi-Fi backup starts listening when the app opens.</summary>
    public bool WirelessAutoStart { get; set; }

    /// <summary>Gets or sets the Wi-Fi backup port.</summary>
    public int WirelessPort { get; set; } = 52424;

    /// <summary>Gets or sets a fixed pairing PIN, or null to create a new one each time.</summary>
    public string? WirelessPin { get; set; }

    /// <summary>Gets or sets a value indicating whether the Wi-Fi pages are also served over HTTPS, for saving many files at once.</summary>
    public bool WirelessOneTap { get; set; }

    /// <summary>Gets or sets a value indicating whether the first-run guide has been finished.</summary>
    public bool FirstRunCompleted { get; set; }
}
