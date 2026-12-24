namespace iBackup.App.Views;

using iBackup.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

/// <summary>
/// Wi-Fi backup: pairing and incoming files.
/// </summary>
public sealed partial class WirelessPage : Page
{
    /// <summary>Initializes a new instance of the <see cref="WirelessPage"/> class.</summary>
    public WirelessPage()
    {
        ViewModel = App.GetService<WirelessViewModel>();
        InitializeComponent();
        Unloaded += (_, _) => Bindings.StopTracking();
        Loaded += (_, _) => Bindings.Update();
    }

    /// <summary>Gets the page state.</summary>
    public WirelessViewModel ViewModel { get; }

    private void Send_Click(object sender, RoutedEventArgs e) => App.MainWindow?.Open(typeof(SendPage));
}
