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
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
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
        ["transfer"] = typeof(TransferPage),
        ["history"] = typeof(HistoryPage),
        ["settings"] = typeof(SettingsPage)
    };

    private readonly ISettingsStore _settings;
    private readonly AppearanceService _appearance;
    private readonly MainViewModel _main;
    private readonly SendViewModel _send;
    private readonly MenuFlyoutItem _pauseItem = new();
    private readonly TaskbarIcon _tray;
    private string _tag = "home";
    private ContentDialog? _dialog;
    private bool _moveFocus;
    private bool _canClose;
    private bool _isQuitting;

    /// <summary>
    /// Initializes a new instance of the <see cref="MainWindow"/> class.
    /// </summary>
    public MainWindow(ISettingsStore settings, AppearanceService appearance, Notifier notifier, MainViewModel main, SendViewModel send)
    {
        _settings = settings;
        _appearance = appearance;
        _main = main;
        _send = send;
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "iBackup.ico"));
        WindowHelper.SetMinWindowSize(this, 520, 480);
        WindowHelper.SetWindowSize(this, 1080, 820);
        AddShortcuts();

        // Lists handle the pointer themselves, and the back button of the mouse must work over them too.
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Root_PointerPressed), handledEventsToo: true);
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
            _ = NavigateToAsync("home");
        }
        else
        {
            NavView.IsPaneVisible = false;
            ContentFrame.Navigate(typeof(WelcomePage));
        }
    }

    /// <summary>Gets a value indicating whether pages can change: the first-run guide is done, and no dialog is open.</summary>
    private bool IsReady => _settings.Preferences.FirstRunCompleted && _dialog == null;

    /// <summary>
    /// Opens a page from the navigation pane. Returns false when the user stays to let a page finish its work.
    /// </summary>
    /// <param name="tag">The page.</param>
    /// <param name="parameter">Optional detail, such as a settings section.</param>
    public async Task<bool> NavigateToAsync(string tag, object? parameter = null)
    {
        bool canLeave = await CanLeaveAsync();
        if (canLeave)
        {
            _tag = tag;
            NavView.IsPaneVisible = true;
            ContentFrame.Navigate(Pages[tag], parameter);
            ContentFrame.BackStack.Clear();
            UpdateBackButton();
        }

        // Selecting an item moves the mark at once, so it also has to move back when the user stays.
        NavView.SelectedItem = NavView.MenuItems.Concat(NavView.FooterMenuItems)
            .OfType<NavigationViewItem>()
            .First(item => (string)item.Tag == _tag);
        return canLeave;
    }

    /// <summary>
    /// Opens Transfer in one direction.
    /// </summary>
    public async Task OpenTransferAsync(bool isSending)
    {
        _send.Wireless.IsSending = isSending;
        await SelectAsync("transfer");
    }

    /// <summary>
    /// Opens Transfer and offers dropped or pasted files to the iPhone.
    /// </summary>
    public async Task SendAsync(DataPackageView data)
    {
        if (IsReady)
        {
            // Reading starts first, because dropped data is only available during the drop.
            var adding = _send.AddAsync(data);
            await OpenTransferAsync(isSending: true);
            await adding;
        }
    }

    /// <summary>
    /// Opens a page on top of the current one, with a way back.
    /// </summary>
    public void Open(Type page, object? parameter = null) => ContentFrame.Navigate(page, parameter);

    /// <summary>
    /// Returns to the previous page.
    /// </summary>
    public async Task GoBackAsync()
    {
        if (ContentFrame.CanGoBack && await CanLeaveAsync())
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

    /// <summary>
    /// Follows a click or shortcut. A page that is already open stays as it is, and pages on top of it close.
    /// </summary>
    private Task<bool> SelectAsync(string tag) =>
        ContentFrame.CurrentSourcePageType == Pages[tag] ? Task.FromResult(true) : NavigateToAsync(tag);

    private async Task<bool> CanLeaveAsync()
    {
        if (ContentFrame.Content is not IWorkingPage { LeaveQuestion: { } question })
        {
            return true;
        }

        var dialog = new ContentDialog
        {
            Title = question.Title,
            Content = question.Text,
            PrimaryButtonText = "Stop and leave",
            CloseButtonText = "Stay",
            DefaultButton = ContentDialogButton.Close
        };
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary;
    }

    private async void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is string tag)
        {
            await SelectAsync(tag);
        }
    }

    private async void NavView_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args) => await GoBackAsync();

    private async void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsReady && e.GetCurrentPoint(Root).Properties.IsXButton1Pressed)
        {
            e.Handled = true;
            await GoBackAsync();
        }
    }

    private void Root_DragEnter(object sender, DragEventArgs e)
    {
        if (IsReady && e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            DropHint.Visibility = Visibility.Visible;
        }
    }

    private void DropHint_DragOver(object sender, DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Send to iPhone";
    }

    private void DropHint_DragLeave(object sender, DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;

    private async void DropHint_Drop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        await SendAsync(e.DataView);
    }

    private void ContentFrame_Navigating(object sender, NavigatingCancelEventArgs e)
    {
        // There is no focus yet while the window is being created.
        var focused = Root.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        bool hasFocus = focused != null;
        while (focused != null && focused != ContentFrame && focused != Root)
        {
            focused = VisualTreeHelper.GetParent(focused);
        }

        // A menu of the page is a popup outside the window's own tree, so its parents lead neither to the page nor to Root.
        _moveFocus = hasFocus && focused != Root;
    }

    private void ContentFrame_Navigated(object sender, NavigationEventArgs e)
    {
        UpdateBackButton();
        if (_moveFocus && e.Content is FrameworkElement page)
        {
            page.Loaded += FocusPage;
        }
    }

    /// <summary>
    /// Focus that was in the page that closed would otherwise fall back to the start of the window.
    /// </summary>
    private void FocusPage(object sender, RoutedEventArgs e)
    {
        var page = (FrameworkElement)sender;
        page.Loaded -= FocusPage;
        if (FocusManager.FindFirstFocusableElement(page) is { } first)
        {
            _ = FocusManager.TryFocusAsync(first, FocusState.Programmatic);
        }
    }

    private void UpdateBackButton() => NavView.IsBackEnabled = ContentFrame.CanGoBack;

    private void OnSettingsChanged()
    {
        bool stylesChanged = _appearance.ApplyResources();
        ApplyTheme(refresh: stylesChanged);

        // Open pages, and the ones the frame keeps, stay in the styles they were created with.
        if (stylesChanged)
        {
            int size = ContentFrame.CacheSize;
            ContentFrame.CacheSize = 0;
            ContentFrame.CacheSize = size;
            if (ContentFrame.CurrentSourcePageType == typeof(SettingsPage))
            {
                _ = NavigateToAsync("settings", "appearance");
            }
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
        AddShortcut(VirtualKey.Number1, VirtualKeyModifiers.Control, () => _ = SelectAsync("home"));
        AddShortcut(VirtualKey.Number2, VirtualKeyModifiers.Control, () => _ = SelectAsync("library"));
        AddShortcut(VirtualKey.Number3, VirtualKeyModifiers.Control, () => _ = SelectAsync("transfer"));
        AddShortcut(VirtualKey.Number4, VirtualKeyModifiers.Control, () => _ = SelectAsync("history"));
        AddShortcut(VirtualKey.Number5, VirtualKeyModifiers.Control, () => _ = SelectAsync("settings"));
        AddShortcut(VirtualKey.Left, VirtualKeyModifiers.Menu, () => _ = GoBackAsync());
        AddShortcut(VirtualKey.B, VirtualKeyModifiers.Control, StartBackup);
        AddShortcut(VirtualKey.F, VirtualKeyModifiers.Control, () => (ContentFrame.Content as ISearchablePage)?.FocusSearch());
    }

    private void AddShortcut(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
    {
        var shortcut = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        shortcut.Invoked += (_, args) =>
        {
            args.Handled = true;
            if (IsReady)
            {
                action();
            }
        };
        Root.KeyboardAccelerators.Add(shortcut);
    }

    private async void StartBackup()
    {
        if (_main.StartCommand.CanExecute(null) && await SelectAsync("home"))
        {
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
                new MenuFlyoutItem { Text = "Send to iPhone", Command = new RelayCommand(() => ShowAndRun(() => _ = OpenTransferAsync(isSending: true))) },
                new MenuFlyoutSeparator(),
                new MenuFlyoutItem { Text = "Settings", Command = new RelayCommand(() => ShowAndRun(() => _ = SelectAsync("settings"))) },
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

    private void ShowAndRun(Action action)
    {
        WindowHelper.ShowWindow(this);
        if (IsReady)
        {
            action();
        }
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
