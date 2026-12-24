namespace iBackup.App.Views;

using iBackup.App.Helpers;
using iBackup.Core.Interfaces;
using iBackup.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

/// <summary>
/// Finds files that were moved on the PC, shows what was found, and updates their records after confirmation.
/// </summary>
public sealed partial class RelinkDialog : ContentDialog
{
    private readonly BackupRelinker _relinker = App.GetService<BackupRelinker>();
    private readonly ISettingsStore _settings = App.GetService<ISettingsStore>();
    private readonly CancellationTokenSource _cancellation = new();
    private RelinkPlan? _plan;

    /// <summary>Initializes a new instance of the <see cref="RelinkDialog"/> class.</summary>
    public RelinkDialog()
    {
        InitializeComponent();
        Closing += (_, _) => _cancellation.Cancel();
        PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            await (_plan == null ? ChooseAsync() : ApplyAsync(_plan));
        };
        SecondaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            await ChooseAsync();
        };
    }

    private async Task ChooseAsync()
    {
        if (await FileDialogs.PickFolderAsync() is not { } folder)
        {
            return;
        }

        _plan = null;
        PrimaryButtonText = SecondaryButtonText = string.Empty;
        CloseButtonText = "Stop";
        ProblemList.Visibility = FolderChoice.Visibility = Visibility.Collapsed;
        StatusText.Text = "Looking through the folder";
        DetailText.Text = folder;
        Progress.IsIndeterminate = true;
        Progress.Visibility = Visibility.Visible;
        bool isSearching = true;
        try
        {
            var progress = new Progress<(int Checked, int Total)>(value =>
            {
                if (isSearching && value.Checked > 0)
                {
                    Progress.IsIndeterminate = false;
                    Progress.Value = 100.0 * value.Checked / value.Total;
                    StatusText.Text = $"Checked {value.Checked:N0} of {Format.Count(value.Total, "missing file", "missing files")}";
                }
            });
            var plan = await Task.Run(() => _relinker.FindAsync(folder, progress, _cancellation.Token));
            isSearching = false;
            ShowPlan(plan);
        }
        catch (OperationCanceledException)
        {
            // The dialog was closed.
        }
        catch (Exception ex)
        {
            isSearching = false;
            Serilog.Log.Error(ex, "Moved files could not be looked for.");
            ShowEnd($"The search could not finish. {ex.Message}", string.Empty);
            PrimaryButtonText = "Choose folder";
        }
    }

    private void ShowPlan(RelinkPlan plan)
    {
        if (plan.Total == 0)
        {
            ShowEnd("No files are missing", "Every file in the list is where iBackup saved it.");
            return;
        }

        _plan = plan.Found.Count > 0 ? plan : null;
        Progress.Visibility = Visibility.Collapsed;
        StatusText.Text = $"{plan.Found.Count:N0} of {Format.Count(plan.Total, "missing file", "missing files")} found";

        int byFingerprint = plan.Found.Count(file => file.HasSameFingerprint);
        var lines = new List<string>();
        AddLine(lines, "Found, with the same content", byFingerprint);
        AddLine(lines, "Found by name, size, and date only. This is weaker, because no fingerprint was recorded", plan.Found.Count - byFingerprint);
        AddLine(lines, "Same name, but not the same file. These are left alone", plan.Different.Count);
        AddLine(lines, "Not found", plan.NotFound.Count);
        DetailText.Text = string.Join("\n", lines);

        ProblemList.ItemsSource = plan.Different.Select(file => $"{file.Path}\n{file.Reason}")
            .Concat(plan.NotFound.Select(record => $"Not found: {record.DestPath}"))
            .ToList();
        ProblemList.Visibility = Show.If(plan.Different.Count + plan.NotFound.Count > 0);

        var newFolder = _settings.Devices.Select(device => device.DestinationPath).Append(_settings.Preferences.DestinationPath)
            .Select(folder => folder == null ? null : plan.FindNewFolder(folder))
            .FirstOrDefault(folder => folder != null);
        FolderText.Text = $"Also use {newFolder} as the backup folder from now on";
        FolderChoice.IsChecked = true;
        FolderChoice.Visibility = Show.If(newFolder != null);

        PrimaryButtonText = _plan == null ? "Choose another folder" : $"Update {Format.Files(plan.Found.Count)}";
        SecondaryButtonText = _plan == null ? string.Empty : "Choose another folder";
        CloseButtonText = "Cancel";
    }

    private async Task ApplyAsync(RelinkPlan plan)
    {
        IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = false;
        try
        {
            // Once confirmed, this finishes even if the dialog is closed. It takes a moment at most.
            int updated = await Task.Run(() => _relinker.ApplyAsync(plan));
            bool moveFolder = FolderChoice.Visibility == Visibility.Visible && FolderChoice.IsChecked == true;
            if (moveFolder)
            {
                await BackupRelinker.MoveBackupFoldersAsync(_settings, plan);
            }

            ShowEnd($"{Format.Files(updated)} updated", moveFolder ? "New backups go to the new folder too." : string.Empty);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Moved files could not be updated.");
            ShowEnd($"The list could not be updated. {ex.Message}", string.Empty);
        }
        finally
        {
            _plan = null;
            IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = true;
        }
    }

    private void ShowEnd(string status, string detail)
    {
        Progress.Visibility = ProblemList.Visibility = FolderChoice.Visibility = Visibility.Collapsed;
        StatusText.Text = status;
        DetailText.Text = detail;
        PrimaryButtonText = SecondaryButtonText = string.Empty;
        CloseButtonText = "Close";
        DefaultButton = ContentDialogButton.Close;
    }

    private static void AddLine(List<string> lines, string text, int count)
    {
        if (count > 0)
        {
            lines.Add($"{text}: {Format.Files(count)}");
        }
    }
}
