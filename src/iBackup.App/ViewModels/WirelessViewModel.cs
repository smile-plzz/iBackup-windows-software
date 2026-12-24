namespace iBackup.App.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using iBackup.App.Helpers;
using iBackup.Core.Interfaces;
using iBackup.Core.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;

/// <summary>
/// One line of Wi-Fi activity.
/// </summary>
/// <param name="FileName">The file.</param>
/// <param name="Text">What happened.</param>
/// <param name="Glyph">An icon for the outcome.</param>
public sealed record WirelessActivity(string FileName, string Text, string Glyph);

/// <summary>
/// State of the Wi-Fi server for the Transfer page. One instance is shared, so the direction and the activity survive navigation.
/// </summary>
public sealed partial class WirelessViewModel : ObservableObject
{
    private const int ActivityLimit = 50;

    private readonly ILocalWirelessServer _server;
    private readonly ISettingsStore _settings;
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Intro), nameof(OffText), nameof(ScanText), nameof(QrCodeName), nameof(Url), nameof(Note))]
    private bool _isSending;

    [ObservableProperty]
    private BitmapImage? _qrCode;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ToggleCommand))]
    private bool _isChanging;

    [ObservableProperty]
    private string _error = string.Empty;

    [ObservableProperty]
    private string _oneTapError = string.Empty;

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

    /// <summary>Gets what the chosen direction does.</summary>
    public string Intro => IsSending
        ? "Add photos and videos here, then save them on your iPhone. Your files are not moved or changed."
        : "Back up photos and videos from your iPhone's browser. No cable and no app needed.";

    /// <summary>Gets how to begin while Wi-Fi transfer is off.</summary>
    public string OffText => (IsSending ? "It turns on when you add files." : "Turn it on, then scan the code with your iPhone.")
        + " The first time, Windows may ask for network access. Allow it on private networks.";

    /// <summary>Gets what happens after scanning the code.</summary>
    public string ScanText => "Your iPhone must be on the same Wi-Fi as this PC. " + (IsSending
        ? "The page lists your files and explains how to save each one. New files appear there by themselves."
        : "Then choose what to send. The code pairs your iPhone without the PIN.");

    /// <summary>Gets the name of the code for screen readers.</summary>
    public string QrCodeName => IsSending ? "QR code that opens your files on the iPhone" : "QR code that opens the backup page on the iPhone";

    /// <summary>Gets the address to type on the phone.</summary>
    public string Url => IsSending ? _server.ReceiveUrl : _server.Url;

    /// <summary>Gets the PIN, split in two for reading.</summary>
    public string Pin => _server.Pin.Length == 6 ? $"{_server.Pin[..3]} {_server.Pin[3..]}" : _server.Pin;

    /// <summary>Gets the PIN for screen readers.</summary>
    public string PinName => $"PIN {Pin}";

    /// <summary>Gets where files arrive, and how they travel.</summary>
    public string Note => (IsSending ? "Files" : $"Files are saved in {_settings.Preferences.DestinationPath}. They")
        + " travel unencrypted inside your own network, so avoid public Wi-Fi.";

    /// <summary>Gets or sets a value indicating whether the phone may save many files at once. Applies right away.</summary>
    public bool OneTap
    {
        get => _settings.Preferences.WirelessOneTap;
        set
        {
            if (value != OneTap)
            {
                _ = SetOneTapAsync(value);
            }
        }
    }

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
            await ApplyOneTapAsync();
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

    private async Task SetOneTapAsync(bool value)
    {
        await _settings.UpdateAsync(preferences => preferences.WirelessOneTap = value);
        await ApplyOneTapAsync();
        OnPropertyChanged(nameof(OneTap));
    }

    private async Task ApplyOneTapAsync()
    {
        OneTapError = string.Empty;
        if (!OneTap)
        {
            await Task.Run(_server.StopOneTapAsync);
            return;
        }

        // The next port up. There is no setting for it, because the phone finds it through the plain page.
        int port = _settings.Preferences.WirelessPort;
        port = port < 65535 ? port + 1 : port - 1;
        try
        {
            await Task.Run(() => _server.StartOneTapAsync(port, AppPaths.DataDirectory));
        }
        catch (IOException ex)
        {
            OneTapError = ex.Message;
        }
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

    private void Refresh()
    {
        CurrentFile = string.Empty;
        PairedDevice = string.Empty;
        OnPropertyChanged(string.Empty);
        RefreshCode();
    }

    partial void OnIsSendingChanged(bool value) => RefreshCode();

    private async void RefreshCode()
    {
        // A code for the other direction must not stay visible while the new one is drawn.
        QrCode = null;
        bool isSending = IsSending;
        if (IsRunning && await Picture.FromBytesAsync(_server.CreateQrCode(isSending)) is { } code && isSending == IsSending && IsRunning)
        {
            QrCode = code;
        }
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
