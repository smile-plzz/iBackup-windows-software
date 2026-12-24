namespace iBackup.App;

using iBackup.App.Helpers;
using iBackup.App.Services;
using iBackup.App.ViewModels;
using iBackup.Core.Data;
using iBackup.Core.Interfaces;
using iBackup.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Serilog;

/// <summary>
/// Starts the services and the window.
/// </summary>
public partial class App : Application
{
    private IHost? _host;
    private SingleInstance? _instance;
    private Window? _errorWindow;

    /// <summary>
    /// Initializes a new instance of the <see cref="App"/> class.
    /// </summary>
    public App()
    {
        InitializeLogging();
        InitializeComponent();

        UnhandledException += (_, e) =>
        {
            Log.Error(e.Exception, "Unhandled XAML exception: {Message}", e.Message);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception (terminating: {IsTerminating})", e.IsTerminating);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error(e.Exception, "Unobserved task exception.");
            e.SetObserved();
        };
    }

    /// <summary>Gets the main window.</summary>
    public static MainWindow? MainWindow { get; private set; }

    /// <summary>
    /// Gets a registered service.
    /// </summary>
    public static T GetService<T>()
        where T : class =>
        ((App)Current)._host?.Services.GetRequiredService<T>() ?? throw new InvalidOperationException("The app has not started yet.");

    /// <summary>
    /// Stops every service and ends the process.
    /// </summary>
    public static async Task ShutDownAsync()
    {
        var app = (App)Current;
        try
        {
            await GetService<MainViewModel>().StopForExitAsync();
            GetService<IBackupSchedulerService>().Stop();
            await GetService<SecondCopyService>().StopAsync();
            await Task.Run(GetService<ILocalWirelessServer>().StopAsync);
            await Task.Run(GetService<IDeviceMonitor>().StopMonitoringAsync);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "A service did not stop cleanly.");
        }

        app._instance?.Dispose();
        await Log.CloseAndFlushAsync();
        app.Exit();
    }

    /// <inheritdoc/>
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        _instance = new SingleInstance();
        if (!_instance.IsFirst)
        {
            _instance.SignalFirst();
            Environment.Exit(0);
        }

        try
        {
            _host = CreateHost();
            var repository = GetService<IManifestRepository>();
            await repository.InitializeAsync();
            await repository.CloseInterruptedSessionsAsync();
            await GetService<ISettingsStore>().LoadAsync();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "The database could not be opened.");
            ShowStartupError(ex);
            return;
        }

        GetService<AppearanceService>().ApplyResources();

        // Home state also runs automatic backups, so it must exist even while the window is hidden.
        GetService<MainViewModel>();
        MainWindow = GetService<MainWindow>();
        bool startHidden = Environment.GetCommandLineArgs().Contains(StartupHelper.MinimizedArgument, StringComparer.OrdinalIgnoreCase)
            && GetService<ISettingsStore>().Preferences.FirstRunCompleted;
        if (!startHidden)
        {
            MainWindow.Activate();
        }

        var dispatcher = DispatcherQueue.GetForCurrentThread();
        _instance.OnSignal(() => dispatcher.TryEnqueue(() => WindowHelper.ShowWindow(MainWindow)));

#if !DEBUG
        // A copy that runs on test data must not become the one that Windows starts.
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppPaths.DataDirectoryVariable)))
        {
            StartupHelper.RepairStartup();
        }
#endif

        await StartServicesAsync();
        Log.Information("iBackup started (hidden: {Hidden}).", startHidden);
    }

    private static async Task StartServicesAsync()
    {
        try
        {
            await Task.Run(() => GetService<IDeviceMonitor>().StartMonitoringAsync());
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Device monitoring could not start.");
            GetService<MainViewModel>().ShowMessage(
                "iBackup cannot detect your iPhone", "Restart iBackup. If this continues, restart Windows.", InfoBarSeverity.Error);
        }

        // The view model comes first, so it also hears about an update that continues right away.
        GetService<SecondCopyViewModel>();
        await GetService<SecondCopyService>().StartAsync(GetService<IBackupEngine>(), GetService<ILocalWirelessServer>());
        GetService<IBackupSchedulerService>().Start();
        if (GetService<ISettingsStore>().Preferences.WirelessAutoStart)
        {
            await GetService<WirelessViewModel>().StartAsync();
        }
    }

    private static void InitializeLogging()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
                .WriteTo.File(
                    Path.Combine(AppPaths.LogDirectory, "ibackup-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Logging could not start: {ex}");
        }
    }

    private static IHost CreateHost() => Host.CreateDefaultBuilder()
        .UseSerilog()
        .ConfigureServices(services =>
        {
            services.AddSingleton<IManifestRepository, ManifestRepository>();
            services.AddSingleton<ISettingsStore, SettingsStore>();
            services.AddSingleton<IRecycleBin, WindowsRecycleBin>();
            services.AddSingleton<BackupStore>();
            services.AddSingleton<IBackupEngine, BackupEngine>();
            services.AddSingleton<IBackupSchedulerService, BackupSchedulerService>();
            services.AddSingleton<ILocalWirelessServer, LocalWirelessServer>();
            services.AddSingleton<BackupVerifier>();
            services.AddSingleton<BackupRelinker>();
            services.AddSingleton<DuplicateFinder>();
            services.AddSingleton<SafeToDeleteChecker>();
            services.AddSingleton<SecondCopier>();
            services.AddSingleton<SecondCopyService>();
            AddDeviceServices(services);

            services.AddSingleton<AppearanceService>();
            services.AddSingleton<Notifier>();
            services.AddSingleton<MainViewModel>();
            services.AddSingleton<WirelessViewModel>();
            services.AddSingleton<SendViewModel>();
            services.AddSingleton<SecondCopyViewModel>();
            services.AddTransient<SettingsViewModel>();
            services.AddTransient<HistoryViewModel>();
            services.AddTransient<SessionViewModel>();
            services.AddTransient<PreviewViewModel>();
            services.AddTransient<LibraryViewModel>();
            services.AddTransient<DuplicatesViewModel>();
            services.AddTransient<SafeToDeleteViewModel>();
            services.AddSingleton<MainWindow>();
        })
        .Build();

    private static void AddDeviceServices(IServiceCollection services)
    {
#if DEBUG
        if (Environment.GetEnvironmentVariable("IBACKUP_SIMULATE") == "1")
        {
            services.AddSingleton<Simulation.SimulatedPhone>();
            services.AddSingleton<IDeviceMonitor>(provider => provider.GetRequiredService<Simulation.SimulatedPhone>());
            services.AddSingleton<IMediaScanner>(provider => provider.GetRequiredService<Simulation.SimulatedPhone>());
            services.AddSingleton<IFileTransferService>(provider => provider.GetRequiredService<Simulation.SimulatedPhone>());
            return;
        }
#endif
        services.AddSingleton<DeviceConnections>();
        services.AddSingleton<IDeviceMonitor, DeviceMonitorService>();
        services.AddSingleton<IMediaScanner, MediaScannerService>();
        services.AddSingleton<IFileTransferService, FileTransferService>();
    }

    private void ShowStartupError(Exception exception)
    {
        var quit = new Button { Content = "Quit" };
        quit.Click += (_, _) => Environment.Exit(1);
        var folder = new Button { Content = "Open data folder" };
        folder.Click += (_, _) => FileDialogs.Open(AppPaths.DataDirectory);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { folder, quit } };
        var message = $"Your photos are not affected. Close other copies of iBackup and try again.\n\n{exception.Message}\n\n{AppPaths.DataDirectory}";
        _errorWindow = new Window
        {
            Title = "iBackup",
            Content = new StackPanel
            {
                Padding = new Thickness(32),
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = "iBackup could not open its database", FontSize = 20, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                    buttons
                }
            }
        };
        _errorWindow.Closed += (_, _) => Environment.Exit(1);
        WindowHelper.SetWindowSize(_errorWindow, 640, 420);
        _errorWindow.Activate();
    }
}
