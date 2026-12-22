namespace iBackup.App.Views;

using iBackup.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

/// <summary>
/// Scans the device and lets the user choose what to copy.
/// </summary>
public sealed partial class PreviewPage : Page
{
    /// <summary>Initializes a new instance of the <see cref="PreviewPage"/> class.</summary>
    public PreviewPage()
    {
        ViewModel = App.GetService<PreviewViewModel>();
        InitializeComponent();
    }

    /// <summary>Gets the page state.</summary>
    public PreviewViewModel ViewModel { get; }

    /// <inheritdoc/>
    protected override async void OnNavigatedTo(NavigationEventArgs e) => await ViewModel.ScanAsync();

    /// <inheritdoc/>
    protected override void OnNavigatedFrom(NavigationEventArgs e) => ViewModel.CancelScan();

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        _ = ViewModel.CopyAsync();
        App.MainWindow?.NavigateTo("home");
    }
}
