namespace iBackup.App.Views;

using iBackup.App.Helpers;
using iBackup.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

/// <summary>
/// Shows which files on the phone have a checked copy on the PC. It has no way to delete anything.
/// </summary>
public sealed partial class SafeToDeletePage : Page, IWorkingPage
{
    /// <summary>Initializes a new instance of the <see cref="SafeToDeletePage"/> class.</summary>
    public SafeToDeletePage()
    {
        ViewModel = App.GetService<SafeToDeleteViewModel>();
        InitializeComponent();
    }

    /// <summary>Gets the page state.</summary>
    public SafeToDeleteViewModel ViewModel { get; }

    /// <inheritdoc/>
    public (string Title, string Text)? LeaveQuestion => ViewModel.IsBusy
        ? ("Stop the report?", "The report starts from the beginning the next time you open this page.")
        : null;

    /// <inheritdoc/>
    protected override async void OnNavigatedTo(NavigationEventArgs e) => await ViewModel.RunAsync();

    /// <inheritdoc/>
    protected override void OnNavigatedFrom(NavigationEventArgs e) => ViewModel.Stop();

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await FileDialogs.SaveTextAsync("iBackup safe to delete", "CSV file", ".csv", ViewModel.Export()) is { } path)
            {
                ShowMessage("Report exported", path, InfoBarSeverity.Success);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowMessage("The file could not be saved", ex.Message, InfoBarSeverity.Error);
        }
    }

    private void ShowMessage(string title, string text, InfoBarSeverity severity)
    {
        Message.Title = title;
        Message.Message = text;
        Message.Severity = severity;
        Message.IsOpen = true;
        Message.Visibility = Visibility.Visible;
    }
}
