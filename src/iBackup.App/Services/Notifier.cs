namespace iBackup.App.Services;

using H.NotifyIcon;
using H.NotifyIcon.Core;
using iBackup.Core.Interfaces;
using Serilog;

/// <summary>
/// Shows Windows notifications, following the user's choices.
/// </summary>
public sealed class Notifier(ISettingsStore settings)
{
    private TaskbarIcon? _icon;

    /// <summary>Connects the notification area icon that notifications come from.</summary>
    public void Attach(TaskbarIcon icon) => _icon = icon;

    /// <summary>Announces a backup that started by itself.</summary>
    public void Started(string title, string message) => Send(settings.Preferences.NotifyOnStart, title, message, NotificationIcon.Info);

    /// <summary>Announces a finished backup.</summary>
    public void Completed(string title, string message) => Send(settings.Preferences.NotifyOnComplete, title, message, NotificationIcon.Info);

    /// <summary>Announces something the user needs to act on.</summary>
    public void Problem(string title, string message) => Send(settings.Preferences.NotifyOnProblem, title, message, NotificationIcon.Warning);

    private void Send(bool isWanted, string title, string message, NotificationIcon icon)
    {
        if (!isWanted || _icon == null)
        {
            return;
        }

        try
        {
            _icon.ShowNotification(title, message, icon);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "A notification could not be shown.");
        }
    }
}
