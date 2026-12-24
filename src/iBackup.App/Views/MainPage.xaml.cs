namespace iBackup.App.Views;

using iBackup.App.Helpers;
using iBackup.App.ViewModels;
using iBackup.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

/// <summary>
/// Home: the device, the backup folder, and progress.
/// </summary>
public sealed partial class MainPage : Page
{
    /// <summary>Initializes a new instance of the <see cref="MainPage"/> class.</summary>
    public MainPage()
    {
        ViewModel = App.GetService<MainViewModel>();
        InitializeComponent();

        // The view model outlives the page, so a page that is gone must stop listening.
        Unloaded += (_, _) => Bindings.StopTracking();
        Loaded += (_, _) => Bindings.Update();
    }

    /// <summary>Gets the page state.</summary>
    public MainViewModel ViewModel { get; }

    private void Device_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (((ComboBox)sender).SelectedItem is DeviceInfo device && device != ViewModel.Device)
        {
            ViewModel.Device = device;
        }
    }

    private async void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await FileDialogs.PickFolderAsync() is { } path)
        {
            await ViewModel.SetDestinationAsync(path);
        }
    }

    /// <summary>Moves focus from the button that disappears to the one that takes its place.</summary>
    private void Start_Click(object sender, RoutedEventArgs e) => DispatcherQueue.TryEnqueue(() => PauseButton.Focus(FocusState.Programmatic));

    /// <summary>Gives the focus back when the backup ends. Otherwise it lands on Change folder.</summary>
    private void Pause_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsBusy)
        {
            DispatcherQueue.TryEnqueue(() => StartButton.Focus(FocusState.Programmatic));
        }
    }

    private void Preview_Click(object sender, RoutedEventArgs e) => App.MainWindow?.Open(typeof(PreviewPage));

    private void Wireless_Click(object sender, RoutedEventArgs e) => App.MainWindow?.OpenTransferAsync(isSending: false);

    private void Send_Click(object sender, RoutedEventArgs e) => App.MainWindow?.OpenTransferAsync(isSending: true);

    private void Schedule_Click(object sender, RoutedEventArgs e) => App.MainWindow?.NavigateToAsync("settings", "schedule");

    private void SeeDetails_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.MessageSessionId is { } id)
        {
            App.MainWindow?.Open(typeof(SessionPage), id);
        }
    }
}
