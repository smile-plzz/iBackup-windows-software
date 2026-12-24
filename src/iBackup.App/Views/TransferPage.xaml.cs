namespace iBackup.App.Views;

using iBackup.App.Helpers;
using iBackup.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;

/// <summary>
/// Wi-Fi transfer in both directions. They share one server, so they also share one code and one switch.
/// </summary>
public sealed partial class TransferPage : Page
{
    /// <summary>Initializes a new instance of the <see cref="TransferPage"/> class.</summary>
    public TransferPage()
    {
        Send = App.GetService<SendViewModel>();
        InitializeComponent();
        Unloaded += (_, _) => Bindings.StopTracking();
        Loaded += async (_, _) =>
        {
            Bindings.Update();
            await Send.CheckAsync();
        };
    }

    /// <summary>Gets the connection and the direction.</summary>
    public WirelessViewModel Wireless => Send.Wireless;

    /// <summary>Gets the files for the iPhone.</summary>
    public SendViewModel Send { get; }

    private SelectorBarItem GetItem(bool isSending) => isSending ? ToPhone : ToPc;

    private void Direction_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is { } item)
        {
            Wireless.IsSending = item == ToPhone;
        }
    }

    private async void Paste_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (App.MainWindow is { } window)
        {
            await window.SendAsync(Clipboard.GetContent());
        }
    }

    private async void ChooseFiles_Click(object sender, RoutedEventArgs e) => await Send.AddAsync(await FileDialogs.PickFilesAsync());

    private async void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await FileDialogs.PickFolderAsync() is { } folder)
        {
            await Send.AddAsync([folder]);
        }
    }

    private void Remove_Click(object sender, RoutedEventArgs e) => Send.Remove((SendItem)((FrameworkElement)sender).Tag);

    private async void Items_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args) =>
        await Send.Items[args.Index].LoadThumbnailAsync();
}
