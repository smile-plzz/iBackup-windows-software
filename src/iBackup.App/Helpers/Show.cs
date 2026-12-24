namespace iBackup.App.Helpers;

using iBackup.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

/// <summary>
/// Small functions for x:Bind.
/// </summary>
public static class Show
{
    /// <summary>Visible when true.</summary>
    public static Visibility If(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Visible when false.</summary>
    public static Visibility IfNot(bool value) => If(!value);

    /// <summary>Visible when there is text.</summary>
    public static Visibility IfText(string? value) => If(!string.IsNullOrWhiteSpace(value));

    /// <summary>True when there is text.</summary>
    public static bool HasText(string? value) => !string.IsNullOrWhiteSpace(value);

    /// <summary>True when both are true.</summary>
    public static bool Both(bool first, bool second) => first && second;

    /// <summary>Negates a value.</summary>
    public static bool Not(bool value) => !value;

    /// <summary>Makes a button the main action of its page, or a quieter one.</summary>
    public static Style ActionStyle(bool isQuiet) => (Style)Application.Current.Resources[isQuiet ? "SecondaryActionStyle" : "PrimaryActionStyle"];

    /// <summary>Picks the theme color for a session status. The status is always shown as text too.</summary>
    public static Brush StatusBrush(BackupStatus status) => (Brush)Application.Current.Resources[status switch
    {
        BackupStatus.Complete => "SystemFillColorSuccessBrush",
        BackupStatus.Failed or BackupStatus.Missing => "SystemFillColorCriticalBrush",
        BackupStatus.Partial => "SystemFillColorCautionBrush",
        _ => "SystemFillColorNeutralBrush"
    }];
}
