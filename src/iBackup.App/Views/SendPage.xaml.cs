namespace iBackup.App.Views;

using iBackup.App.Helpers;
using iBackup.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

/// <summary>
/// Send to iPhone: files dropped here can be fetched by a paired phone.
/// </summary>
public sealed partial class SendPage : Page
{
    /// <summary>Initializes a new instance of the <see cref="SendPage"/> class.</summary>
    public SendPage()
    {
        ViewModel = App.GetService<SendViewModel>();
        InitializeComponent();
        Unloaded += (_, _) => Bindings.StopTracking();
        Loaded += async (_, _) =>
        {
            Bindings.Update();
            await ViewModel.CheckAsync();
        };
    }

    /// <summary>Gets the page state.</summary>
    public SendViewModel ViewModel { get; }

    private void Page_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Send to iPhone";
            Highlight(true);
        }
    }

    private void Page_DragLeave(object sender, DragEventArgs e) => Highlight(false);

    private async void Page_Drop(object sender, DragEventArgs e)
    {
        Highlight(false);
        await ViewModel.AddAsync(e.DataView);
    }

    private void Highlight(bool isOver) => DropMark.Visibility = Show.If(isOver);

    private async void ChooseFiles_Click(object sender, RoutedEventArgs e) => await ViewModel.AddAsync(await FileDialogs.PickFilesAsync());

    private async void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await FileDialogs.PickFolderAsync() is { } folder)
        {
            await ViewModel.AddAsync([folder]);
        }
    }

    private void Remove_Click(object sender, RoutedEventArgs e) => ViewModel.Remove((SendItem)((FrameworkElement)sender).Tag);

    private async void Items_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args) =>
        await ViewModel.Items[args.Index].LoadThumbnailAsync();
}
