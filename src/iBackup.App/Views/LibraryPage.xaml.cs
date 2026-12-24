namespace iBackup.App.Views;

using iBackup.App.Helpers;
using iBackup.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

/// <summary>
/// Backed up photos and videos. The frame keeps this page, so filters and scroll position survive navigation.
/// </summary>
public sealed partial class LibraryPage : Page, ISearchablePage
{
    /// <summary>Initializes a new instance of the <see cref="LibraryPage"/> class.</summary>
    public LibraryPage()
    {
        ViewModel = App.GetService<LibraryViewModel>();
        SecondCopy = App.GetService<SecondCopyViewModel>();
        InitializeComponent();
        Unloaded += (_, _) => Bindings.StopTracking();
        Loaded += async (_, _) =>
        {
            Bindings.Update();
            await ViewModel.LoadAsync();
        };
    }

    /// <summary>Gets the page state.</summary>
    public LibraryViewModel ViewModel { get; }

    /// <summary>Gets the state of the second copy, which outlives the page.</summary>
    public SecondCopyViewModel SecondCopy { get; }

    /// <inheritdoc/>
    public void FocusSearch() => SearchBox.Focus(FocusState.Keyboard);

    private void Grid_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not LibraryItem item)
        {
            return;
        }

        if (args.InRecycleQueue)
        {
            // Off-screen pictures would otherwise pile up in memory.
            item.Thumbnail = null;
        }
        else
        {
            _ = item.LoadThumbnailAsync();
        }
    }

    private void Item_Click(object sender, ItemClickEventArgs e) => Open((LibraryItem)e.ClickedItem);

    private void Open_Click(object sender, RoutedEventArgs e) => Open((LibraryItem)((FrameworkElement)sender).Tag);

    private void ShowInFolder_Click(object sender, RoutedEventArgs e)
    {
        var item = (LibraryItem)((FrameworkElement)sender).Tag;
        item.IsMissing = !FileDialogs.ShowInFolder(item.Record.DestPath);
    }

    private static void Open(LibraryItem item)
    {
        if (!FileDialogs.Open(item.Record.DestPath))
        {
            item.IsMissing = !File.Exists(item.Record.DestPath);
        }
    }

    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is { } window)
        {
            var result = await window.ShowDialogAsync(new VerifyDialog(ViewModel.Verifier));
            if (result == ContentDialogResult.Secondary)
            {
                await window.ShowDialogAsync(new RelinkDialog());
            }

            await ViewModel.ReloadAsync();
        }
    }

    private async void Relink_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is { } window)
        {
            await window.ShowDialogAsync(new RelinkDialog());
            await ViewModel.ReloadAsync();
        }
    }

    private void Duplicates_Click(object sender, RoutedEventArgs e) => App.MainWindow?.Open(typeof(DuplicatesPage));

    private void SafeToDelete_Click(object sender, RoutedEventArgs e) => App.MainWindow?.Open(typeof(SafeToDeletePage));
}
