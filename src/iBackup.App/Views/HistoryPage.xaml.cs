namespace iBackup.App.Views;

using iBackup.App.Helpers;
using iBackup.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

/// <summary>
/// The list of past backups.
/// </summary>
public sealed partial class HistoryPage : Page
{
    /// <summary>Initializes a new instance of the <see cref="HistoryPage"/> class.</summary>
    public HistoryPage()
    {
        ViewModel = App.GetService<HistoryViewModel>();
        InitializeComponent();
        Loaded += async (_, _) => await ViewModel.LoadAsync();
    }

    /// <summary>Gets the page state.</summary>
    public HistoryViewModel ViewModel { get; }

    private void Session_Click(object sender, ItemClickEventArgs e) =>
        App.MainWindow?.Open(typeof(SessionPage), ((SessionItem)e.ClickedItem).Session.Id);

    private async void Export_Click(object sender, RoutedEventArgs e) =>
        await FileDialogs.SaveTextAsync($"iBackup history {DateTime.Now:yyyy-MM-dd}", "CSV file", ".csv", await ViewModel.CreateCsvAsync());
}
