namespace iBackup.App.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using iBackup.App.Helpers;
using iBackup.Core.Interfaces;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

/// <summary>
/// One line of Wi-Fi activity.
/// </summary>
/// <param name="FileName">The file.</param>
/// <param name="Text">What happened.</param>
/// <param name="Glyph">An icon for the outcome.</param>
public sealed record WirelessActivity(string FileName, string Text, string Glyph);

/// <summary>
/// Wi-Fi page state. One instance is shared, so activity survives navigation.
/// </summary>
public sealed partial class WirelessViewModel : ObservableObject
{
    private const int ActivityLimit = 50;

    private readonly ILocalWirelessServer _server;
    private readonly ISettingsStore _settings;
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();

    [ObservableProperty]
    private BitmapImage? _qrCode;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleCommand))]
    private bool _isChanging;

    [ObservableProperty]
    private string _error = string.Empty;

    [ObservableProperty]
    private string _pairedDevice = string.Empty;

    [ObservableProperty]
    private string _currentFile = string.Empty;

    [ObservableProperty]
    private double _currentPercent;

    [ObservableProperty]
    private string _copyText = "Copy address";

    /// <summary>
    /// Initializes a new instance of the <see cref="WirelessViewModel"/> class.
    /// </summary>
    public WirelessViewModel(ILocalWirelessServer server, ISettingsStore settings)
    {
        _server = server;
        _settings = settings;
        _server.StateChanged += (_, _) => _dispatcher.TryEnqueue(Refresh);
        _server.DevicePaired += (_, name) => _dispatcher.TryEnqueue(() => PairedDevice = $"{name} is connected");
        _server.UploadProgress += (_, progress) => _dispatcher.TryEnqueue(() =>
        {
            CurrentFile = progress.FileName;
            CurrentPercent = 100.0 * progress.BytesReceived / Math.Max(1, progress.TotalBytes);
        });
        _server.FileProcessed += (_, result) => _dispatcher.TryEnqueue(() => AddActivity(result));
    }

    /// <summary>Gets recent files, newest first.</summary>
    public ObservableCollection<WirelessActivity> Activity { get; } = [];

    /// <summary>Gets a value indicating whether there is any activity.</summary>
    public bool HasActivity => Activity.Count > 0;

    /// <summary>Gets a value indicating whether phones can connect.</summary>
    public bool IsRunning => _server.IsRunning;

    /// <summary>Gets the address to type on the phone.</summary>
    public string Url => _server.Url;

    /// <summary>Gets the PIN, split in two for reading.</summary>
    public string Pin => _server.Pin.Length == 6 ? $"{_server.Pin[..3]} {_server.Pin[3..]}" : _server.Pin;

    /// <summary>Gets the button text.</summary>
    public string ToggleText => IsRunning ? "Stop" : "Turn on Wi-Fi backup";

    /// <summary>Gets where files arrive, and how they travel.</summary>
    public string DestinationNote =>
        $"Files are saved in {_settings.Preferences.DestinationPath}. They travel unencrypted inside your own network, so avoid public Wi-Fi.";

    /// <summary>
    /// Starts listening with the saved settings.
    /// </summary>
    public async Task StartAsync()
    {
        IsChanging = true;
        Error = string.Empty;
        try
        {
            var preferences = _settings.Preferences;
            bool loopbackOnly = Environment.GetEnvironmentVariable("IBACKUP_LOOPBACK_ONLY") == "1";
            var options = new WirelessOptions(preferences.DestinationPath, preferences.Rules.Clone(), preferences.WirelessPort, preferences.WirelessPin, loopbackOnly);
            await Task.Run(() => _server.StartAsync(options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Error = ex.Message;
        }
        finally
        {
            IsChanging = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanToggle))]
    private async Task ToggleAsync()
    {
        if (!IsRunning)
        {
            await StartAsync();
            return;
        }

        IsChanging = true;
        await Task.Run(_server.StopAsync);
        IsChanging = false;
    }

    private bool CanToggle => !IsChanging;

    [RelayCommand]
    private async Task CopyAsync()
    {
        var package = new DataPackage();
        package.SetText(Url);
        Clipboard.SetContent(package);
        CopyText = "Copied";
        await Task.Delay(2000);
        CopyText = "Copy address";
    }

    private async void Refresh()
    {
        CurrentFile = string.Empty;
        PairedDevice = string.Empty;
        OnPropertyChanged(string.Empty);
        if (!IsRunning)
        {
            QrCode = null;
            return;
        }

        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(_server.CreateQrCode()));
        stream.Seek(0);
        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        QrCode = image;
    }

    private void AddActivity(WirelessResult result)
    {
        CurrentFile = string.Empty;
        Activity.Insert(0, result.Outcome switch
        {
            WirelessOutcome.Saved => new WirelessActivity(result.FileName, "Saved", "\uE73E"),
            WirelessOutcome.Duplicate => new WirelessActivity(result.FileName, "Already backed up", "\uE8C8"),
            _ => new WirelessActivity(result.FileName, result.Error ?? "Not saved", "\uE783")
        });
        if (Activity.Count > ActivityLimit)
        {
            Activity.RemoveAt(ActivityLimit);
        }

        OnPropertyChanged(nameof(HasActivity));
    }
}
