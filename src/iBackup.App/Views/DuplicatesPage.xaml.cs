namespace iBackup.App.Views;

using iBackup.App.Helpers;
using iBackup.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

/// <summary>
/// Lists identical files, and recycles the ones the user does not want to keep.
/// </summary>
public sealed partial class DuplicatesPage : Page, IWorkingPage
{
    /// <summary>Initializes a new instance of the <see cref="DuplicatesPage"/> class.</summary>
    public DuplicatesPage()
    {
        ViewModel = App.GetService<DuplicatesViewModel>();
        InitializeComponent();
    }

    /// <summary>Gets the page state.</summary>
    public DuplicatesViewModel ViewModel { get; }

    /// <inheritdoc/>
    public (string Title, string Text)? LeaveQuestion => ViewModel switch
    {
        { IsRemoving: true } => ("Stop moving files?", "Files already moved stay in the Recycle Bin. The others stay in your backup."),
        { IsBusy: true } => ("Stop looking for duplicates?", "The search starts from the beginning the next time you open this page."),
        _ => null
    };

    /// <inheritdoc/>
    protected override async void OnNavigatedTo(NavigationEventArgs e) => await ViewModel.FindAsync();

    /// <inheritdoc/>
    protected override void OnNavigatedFrom(NavigationEventArgs e) => ViewModel.Stop();

    private void SelectAll_Click(object sender, RoutedEventArgs e) => ViewModel.SelectAll(((CheckBox)sender).IsChecked == true);

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = $"Move {Format.Files(ViewModel.SelectedFiles)} to the Recycle Bin?",
            Content = "One file of each group stays in your backup. Each file is compared again right before it is moved.",
            PrimaryButtonText = "Move to Recycle Bin",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (App.MainWindow is { } window && await window.ShowDialogAsync(dialog) == ContentDialogResult.Primary)
        {
            await ViewModel.RemoveAsync();
        }
    }
}
