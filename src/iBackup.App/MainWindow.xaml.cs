namespace iBackup.App;

using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using iBackup.App.Helpers;
using iBackup.App.Services;
using iBackup.App.ViewModels;
using iBackup.App.Views;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;
using Windows.UI;

/// <summary>
/// The window with navigation, the notification area icon, and closing behavior.
/// </summary>
public sealed partial class MainWindow : Window
{
    private static readonly Dictionary<string, Type> Pages = new()
    {
        ["home"] = typeof(MainPage),
        ["library"] = typeof(LibraryPage),
        ["wireless"] = typeof(WirelessPage),
        ["history"] = typeof(HistoryPage),
        ["settings"] = typeof(SettingsPage)
    };

    private readonly ISettingsStore _settings;
    private readonly AppearanceService _appearance;
    private readonly MainViewModel _main;
    private readonly MenuFlyoutItem _pauseItem = new();
    private readonly TaskbarIcon _tray;
    private ContentDialog? _dialog;
    private bool _canClose;
    private bool _isQuitting;

    /// <summary>
    /// Initializes a new instance of the <see cref="MainWindow"/> class.
    /// </summary>
    public MainWindow(ISettingsStore settings, AppearanceService appearance, Notifier notifier, MainViewModel main)
    {
        _settings = settings;
        _appearance = appearance;
        _main = main;
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "iBackup.ico"));
        WindowHelper.SetMinWindowSize(this, 520, 480);
        WindowHelper.SetWindowSize(this, 1080, 820);
        AddShortcuts();
        Root.ActualThemeChanged += (_, _) => UpdateCaptionButtons();
        ApplyTheme(refresh: false);

        _tray = CreateTrayIcon();
        _tray.ForceCreate(enablesEfficiencyMode: false);
        notifier.Attach(_tray);

        AppWindow.Closing += OnClosing;
        _settings.Changed += (_, _) => DispatcherQueue.TryEnqueue(OnSettingsChanged);
        _main.PropertyChanged += (_, _) => _pauseItem.Text = _main.PauseText;

        if (_settings.Preferences.FirstRunCompleted)
        {
            NavigateTo("home");
        }
        else
        {
            NavView.IsPaneVisible = false;
            ContentFrame.Navigate(typeof(WelcomePage));
        }
    }

    /// <summary>
    /// Opens a page from the navigation pane.
    /// </summary>
    /// <param name="tag">The page.</param>
    /// <param name="parameter">Optional detail, such as a settings section.</param>
    public void NavigateTo(string tag, object? parameter = null)
    {
        NavView.IsPaneVisible = true;
        NavView.SelectedItem = NavView.MenuItems.Concat(NavView.FooterMenuItems)
            .OfType<NavigationViewItem>()
            .First(item => (string)item.Tag == tag);
        ContentFrame.Navigate(Pages[tag], parameter);
        ContentFrame.BackStack.Clear();
        UpdateBackButton();
    }

    /// <summary>
    /// Opens a page on top of the current one, with a way back.
    /// </summary>
    public void Open(Type page, object? parameter = null) => ContentFrame.Navigate(page, parameter);

    /// <summary>
    /// Returns to the previous page.
    /// </summary>
    public void GoBack()
    {
        if (ContentFrame.CanGoBack)
        {
            ContentFrame.GoBack();
        }
    }

    /// <summary>
    /// Shows a dialog. Returns None right away when another dialog is open.
    /// </summary>
    public async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (_dialog != null)
        {
            return ContentDialogResult.None;
        }

        _dialog = dialog;
        try
        {
            dialog.XamlRoot = Root.XamlRoot;
            dialog.RequestedTheme = Root.ActualTheme;
            dialog.Style ??= (Style)Application.Current.Resources["DefaultContentDialogStyle"];
            return await dialog.ShowAsync();
        }
        finally
        {
            _dialog = null;
        }
    }

    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is string tag && (ContentFrame.CurrentSourcePageType != Pages[tag] || ContentFrame.CanGoBack))
        {
            NavigateTo(tag);
        }
    }

    private void NavView_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args) => GoBack();

    private void ContentFrame_Navigated(object sender, NavigationEventArgs e) => UpdateBackButton();

    private void UpdateBackButton()
    {
        NavView.IsBackEnabled = ContentFrame.CanGoBack;
        NavView.IsBackButtonVisible = ContentFrame.CanGoBack ? NavigationViewBackButtonVisible.Visible : NavigationViewBackButtonVisible.Collapsed;
    }

    private void OnSettingsChanged()
    {
        bool stylesChanged = _appearance.ApplyResources();
        ApplyTheme(refresh: stylesChanged);

        // Open pages keep the styles they were created with.
        if (stylesChanged && ContentFrame.CurrentSourcePageType == typeof(SettingsPage))
        {
            NavigateTo("settings", "appearance");
        }
    }

    private void ApplyTheme(bool refresh)
    {
        _appearance.ApplyTheme(Root, refresh);
        UpdateCaptionButtons();
    }

    private void UpdateCaptionButtons()
    {
        // Windows colors these for its own theme, which can differ from the one chosen here.
        bool isDark = Root.ActualTheme == ElementTheme.Dark;
        var bar = AppWindow.TitleBar;
        bar.ButtonBackgroundColor = Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = isDark ? Colors.White : Colors.Black;
        bar.ButtonInactiveForegroundColor = Colors.Gray;
        bar.ButtonHoverBackgroundColor = Color.FromArgb(24, 128, 128, 128);
        bar.ButtonPressedBackgroundColor = Color.FromArgb(48, 128, 128, 128);
    }

    private void AddShortcuts()
    {
        AddShortcut(VirtualKey.Number1, VirtualKeyModifiers.Control, () => NavigateTo("home"));
        AddShortcut(VirtualKey.Number2, VirtualKeyModifiers.Control, () => NavigateTo("library"));
        AddShortcut(VirtualKey.Number3, VirtualKeyModifiers.Control, () => NavigateTo("wireless"));
        AddShortcut(VirtualKey.Number4, VirtualKeyModifiers.Control, () => NavigateTo("history"));
        AddShortcut(VirtualKey.Number5, VirtualKeyModifiers.Control, () => NavigateTo("settings"));
        AddShortcut(VirtualKey.Left, VirtualKeyModifiers.Menu, GoBack);
        AddShortcut(VirtualKey.B, VirtualKeyModifiers.Control, StartBackup);
        AddShortcut(VirtualKey.F, VirtualKeyModifiers.Control, () => (ContentFrame.Content as ISearchablePage)?.FocusSearch());
    }

    private void AddShortcut(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
    {
        var shortcut = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        shortcut.Invoked += (_, args) =>
        {
            args.Handled = true;

            // The first-run guide has no navigation yet.
            if (_settings.Preferences.FirstRunCompleted && _dialog == null)
            {
                action();
            }
        };
        Root.KeyboardAccelerators.Add(shortcut);
    }

    private void StartBackup()
    {
        if (_main.StartCommand.CanExecute(null))
        {
            NavigateTo("home");
            _main.StartCommand.Execute(null);
        }
    }

    private TaskbarIcon CreateTrayIcon()
    {
        _pauseItem.Text = _main.PauseText;
        _pauseItem.Command = _main.PauseCommand;
        var open = new RelayCommand(() => WindowHelper.ShowWindow(this));
        var menu = new MenuFlyout
        {
            Items =
            {
                new MenuFlyoutItem { Text = "Open iBackup", Command = open },
                new MenuFlyoutSeparator(),
                new MenuFlyoutItem { Text = "Back up now", Command = _main.StartCommand },
                _pauseItem,
                new MenuFlyoutSeparator(),
                new MenuFlyoutItem
                {
                    Text = "Settings",
                    Command = new RelayCommand(() =>
                    {
                        WindowHelper.ShowWindow(this);
                        if (_settings.Preferences.FirstRunCompleted)
                        {
                            NavigateTo("settings");
                        }
                    })
                },
                new MenuFlyoutItem { Text = "Quit", Command = new AsyncRelayCommand(QuitAsync) }
            }
        };
        return new TaskbarIcon
        {
            ToolTipText = "iBackup",
            Icon = new System.Drawing.Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "iBackup.ico")),
            LeftClickCommand = open,
            NoLeftClickDelay = true,
            ContextFlyout = menu
        };
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_canClose)
        {
            return;
        }

        args.Cancel = true;
        var action = _settings.Preferences.CloseAction;
        if (action == CloseAction.Ask)
        {
            var remember = new CheckBox { Content = "Remember my choice" };
            var dialog = new ContentDialog
            {
                Title = "Keep iBackup running?",
                Content = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = "Automatic and scheduled backups only work while iBackup runs in the notification area.", TextWrapping = TextWrapping.Wrap },
                        remember
                    }
                },
                PrimaryButtonText = "Keep running",
                SecondaryButtonText = "Quit",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary
            };
            action = await ShowDialogAsync(dialog) switch
            {
                ContentDialogResult.Primary => CloseAction.MinimizeToTray,
                ContentDialogResult.Secondary => CloseAction.Exit,
                _ => CloseAction.Ask
            };
            if (action != CloseAction.Ask && remember.IsChecked == true)
            {
                await _settings.UpdateAsync(preferences => preferences.CloseAction = action);
            }
        }

        if (action == CloseAction.MinimizeToTray)
        {
            AppWindow.Hide();
        }
        else if (action == CloseAction.Exit)
        {
            await QuitAsync();
        }
    }

    private async Task QuitAsync()
    {
        if (_isQuitting)
        {
            return;
        }

        if (_main.IsBusy)
        {
            WindowHelper.ShowWindow(this);
            var dialog = new ContentDialog
            {
                Title = "Stop the backup and quit?",
                Content = "Files copied so far are kept. The next backup continues with the rest.",
                PrimaryButtonText = "Stop and quit",
                CloseButtonText = "Continue backup",
                DefaultButton = ContentDialogButton.Close
            };
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary)
            {
                return;
            }
        }

        _isQuitting = true;
        AppWindow.Hide();
        _tray.Dispose();
        _canClose = true;
        await App.ShutDownAsync();
    }
}
