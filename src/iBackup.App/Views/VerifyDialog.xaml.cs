namespace iBackup.App.Views;

using iBackup.App.Helpers;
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
            : problems > 0 ? $"Needs attention: {Format.Files(problems)}" : report.Unavailable == 0 ? "All files are in place" : "No problems found in the files that could be checked";

        var lines = new List<string>();
        AddLine(lines, "Match the fingerprint recorded after copying", report.Verified);
        AddLine(lines, "Have the right size, with no fingerprint to compare", report.SizeOnly);
        AddLine(lines, "Missing, perhaps moved or deleted", report.Missing.Count);
        AddLine(lines, "Changed since the backup, for example by editing", report.Changed.Count);
        AddLine(lines, "Could not be read", report.Unreadable.Count);
        AddLine(lines, $"Not checked, because a drive is not connected ({string.Join(", ", report.UnavailableDrives)})", report.Unavailable);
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

        if (report.Missing.Count > 0)
        {
            PrimaryButtonText = "Copy missing files next time";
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

    private async void OnCopyAgain(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            await _verifier.MarkMissingAsync(_report!);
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
