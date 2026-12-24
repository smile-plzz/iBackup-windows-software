namespace iBackup.App.Views;

using iBackup.App.Helpers;
using iBackup.App.ViewModels;
using iBackup.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

/// <summary>
/// One backup: its result, failed files, and copied files.
/// </summary>
public sealed partial class SessionPage : Page
{
    /// <summary>Initializes a new instance of the <see cref="SessionPage"/> class.</summary>
    public SessionPage()
    {
        ViewModel = App.GetService<SessionViewModel>();
        InitializeComponent();
    }

    /// <summary>Gets the page state.</summary>
    public SessionViewModel ViewModel { get; }

    /// <inheritdoc/>
    protected override async void OnNavigatedTo(NavigationEventArgs e) => await ViewModel.LoadAsync((int)e.Parameter);

    /// <inheritdoc/>
    protected override void OnNavigatedFrom(NavigationEventArgs e) => ViewModel.Close();

    private void File_Click(object sender, ItemClickEventArgs e) => FileDialogs.ShowInFolder(((BackupFileRecord)e.ClickedItem).DestPath);

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        _ = ViewModel.RetryAsync();
        App.MainWindow?.NavigateToAsync("home");
    }

    private async void Export_Click(object sender, RoutedEventArgs e) =>
        await FileDialogs.SaveTextAsync("iBackup session", "CSV file", ".csv", await ViewModel.CreateCsvAsync());
}
