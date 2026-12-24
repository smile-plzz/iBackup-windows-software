namespace iBackup.App.Views;

using iBackup.App.Helpers;
using iBackup.App.ViewModels;
using iBackup.Core.Interfaces;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

/// <summary>
/// The first-run guide.
/// </summary>
public sealed partial class WelcomePage : Page
{
    /// <summary>Initializes a new instance of the <see cref="WelcomePage"/> class.</summary>
    public WelcomePage()
    {
        Main = App.GetService<MainViewModel>();
        Settings = App.GetService<SettingsViewModel>();
        InitializeComponent();
        Unloaded += (_, _) => Bindings.StopTracking();
    }

    /// <summary>Gets the device state.</summary>
    public MainViewModel Main { get; }

    /// <summary>Gets the settings being chosen.</summary>
    public SettingsViewModel Settings { get; }

    private async void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await FileDialogs.PickFolderAsync() is { } path)
        {
            await Settings.SetDestinationAsync(path);
        }
    }

    private async void Finish_Click(object sender, RoutedEventArgs e)
    {
        await App.GetService<ISettingsStore>().UpdateAsync(preferences => preferences.FirstRunCompleted = true);
        if (App.MainWindow is { } window)
        {
            await window.NavigateToAsync("home");
        }
    }
}
