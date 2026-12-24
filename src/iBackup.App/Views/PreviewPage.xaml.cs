namespace iBackup.App.Views;

using iBackup.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

/// <summary>
/// Scans the device and lets the user choose what to copy.
/// </summary>
public sealed partial class PreviewPage : Page, IWorkingPage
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
    public (string Title, string Text)? LeaveQuestion => ViewModel.IsScanning
        ? ("Stop looking for photos and videos?", "Nothing is copied yet. The search starts again the next time you open this page.")
        : null;

    /// <inheritdoc/>
    protected override async void OnNavigatedTo(NavigationEventArgs e) => await ViewModel.ScanAsync();

    /// <inheritdoc/>
    protected override void OnNavigatedFrom(NavigationEventArgs e) => ViewModel.CancelScan();

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        _ = ViewModel.CopyAsync();
        App.MainWindow?.NavigateToAsync("home");
    }
}
