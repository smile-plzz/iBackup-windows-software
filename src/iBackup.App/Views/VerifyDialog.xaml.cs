namespace iBackup.App.Views;

using iBackup.App.Helpers;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

/// <summary>
/// Checks saved files and reports what is missing or different.
/// </summary>
public sealed partial class VerifyDialog : ContentDialog
{
    private readonly BackupVerifier _verifier;
    private readonly CancellationTokenSource _cancellation = new();
    private VerificationReport? _report;

    /// <summary>Initializes a new instance of the <see cref="VerifyDialog"/> class.</summary>
    public VerifyDialog(BackupVerifier verifier)
    {
        _verifier = verifier;
        InitializeComponent();
        Opened += async (_, _) => await RunAsync();
        Closing += (_, _) => _cancellation.Cancel();
        PrimaryButtonClick += OnCopyAgain;
    }

    private async Task RunAsync()
    {
        try
        {
            int shown = -1;
            var progress = new Progress<(int Checked, int Total)>(value =>
            {
                int percent = value.Checked * 100 / Math.Max(1, value.Total);
                if (_report == null && percent != shown)
                {
                    shown = percent;
                    Progress.IsIndeterminate = false;
                    Progress.Value = percent;
                    StatusText.Text = $"Checked {value.Checked:N0} of {Format.Files(value.Total)}";
                }
            });
            _report = await Task.Run(() => _verifier.VerifyAsync(progress, _cancellation.Token));
            ShowReport(_report);
        }
        catch (OperationCanceledException)
        {
            // The dialog was closed.
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Verification failed.");
            Progress.Visibility = Visibility.Collapsed;
            StatusText.Text = $"The check could not finish. {ex.Message}";
            CloseButtonText = "Close";
        }
    }

    private void ShowReport(VerificationReport report)
    {
        Progress.Visibility = Visibility.Collapsed;
        CloseButtonText = "Close";
        int problems = report.Missing.Count + report.Changed.Count + report.Unreadable.Count;
        StatusText.Text = report.Total == 0
            ? "There are no backed up files to check yet."
            : problems > 0 ? $"Needs attention: {Format.Files(problems)}" : report.Unavailable.Count == 0 ? "All files are in place" : "No problems found in the files that could be checked";

        var lines = new List<string>();
        AddLine(lines, "Match the fingerprint recorded after copying", report.Verified);
        AddLine(lines, "Were marked as missing, and are back in their place", report.Restored);
        AddLine(lines, "Have the right size, with no fingerprint to compare", report.SizeOnly);
        AddLine(lines, "Missing, perhaps moved or deleted", report.Missing.Count);
        AddLine(lines, "Changed since the backup, for example by editing", report.Changed.Count);
        AddLine(lines, "Of these, empty or shorter than when they were saved", report.Shorter.Count);
        AddLine(lines, "Could not be read", report.Unreadable.Count);
        AddLine(lines, $"Not checked, because a drive is not connected ({string.Join(", ", report.UnavailableDrives)})", report.Unavailable.Count);
        DetailText.Text = string.Join("\n", lines);
        DetailText.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (problems > 0)
        {
            ProblemList.ItemsSource = report.Missing.Select(file => $"Missing: {file.DestPath}")
                .Concat(report.Changed.Select(file => $"Changed: {file.DestPath}"))
                .Concat(report.Unreadable.Select(file => $"Unreadable: {file.DestPath}"))
                .ToList();
            ProblemList.Visibility = Visibility.Visible;
        }

        if (report.Unavailable.Count > 0)
        {
            UnavailableText.Text = $"{string.Join(", ", report.UnavailableDrives)} may only be unplugged. If so, connect it and check again. " +
                "If the drive is lost, its files can be copied from the phone again.";
            UnavailablePanel.Visibility = Visibility.Visible;
        }

        if (report.Changed.Count > 0)
        {
            ChangedText.Text = "Did you edit the changed files? Then leave them as they are. If not, they may be damaged, and the originals can be " +
                "copied from the phone again. The files on this PC are not replaced. The new copies go beside them, with a number in the name.";
            ChangedPanel.Visibility = Visibility.Visible;
        }

        if (report.Missing.Count > 0)
        {
            PrimaryButtonText = "Copy them next time";
            SecondaryButtonText = "Find moved files";
        }
    }

    private static void AddLine(List<string> lines, string text, int count)
    {
        if (count > 0)
        {
            lines.Add($"{text}: {Format.Files(count)}");
        }
    }

    private async void OnCopyUnavailable(object sender, RoutedEventArgs e) =>
        await CopyAgainAsync(_report!.Unavailable, UnavailableButton, UnavailableText);

    private async void OnCopyChanged(object sender, RoutedEventArgs e) =>
        await CopyAgainAsync(_report!.Changed, ChangedButton, ChangedText);

    private async Task CopyAgainAsync(IReadOnlyCollection<BackupFileRecord> records, Button button, TextBlock text)
    {
        button.IsEnabled = false;
        try
        {
            await Task.Run(() => _verifier.MarkMissingAsync(records));
            text.Text = $"The next backup copies {Format.Files(records.Count)} again, if they are still on the phone.";
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Files could not be marked to be copied again.");
            text.Text = $"The list could not be updated. {ex.Message}";
            button.IsEnabled = true;
        }
    }

    private async void OnCopyAgain(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            await _verifier.MarkMissingAsync(_report!.Missing);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Missing files could not be marked.");
            args.Cancel = true;
            StatusText.Text = $"The list could not be updated. {ex.Message}";
        }
        finally
        {
            deferral.Complete();
        }
    }
}
