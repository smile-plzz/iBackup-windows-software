namespace iBackup.App.Views;

using iBackup.App.Controls;
using iBackup.App.Helpers;
using iBackup.App.ViewModels;
using iBackup.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI;

/// <summary>
/// Settings, with search.
/// </summary>
public sealed partial class SettingsPage : Page, ISearchablePage
{
    private static readonly (string Name, string Hex)[] Accents =
    [
        ("Blue", "#0A5FD0"),
        ("Teal", "#00808A"),
        ("Green", "#1E7F3C"),
        ("Purple", "#7A4FC9"),
        ("Pink", "#C2387E"),
        ("Red", "#C8322B"),
        ("Orange", "#C25A00"),
        ("Gray", "#5B6470")
    ];

    private string? _section;

    /// <summary>Initializes a new instance of the <see cref="SettingsPage"/> class.</summary>
    public SettingsPage()
    {
        ViewModel = App.GetService<SettingsViewModel>();
        SecondCopy = App.GetService<SecondCopyViewModel>();
        InitializeComponent();
        Unloaded += (_, _) => Bindings.StopTracking();

        // The order matches FileOrganizationMode.
        LayoutBox.ItemsSource = new[] { "Year and month", "Year, month, and day", "One folder", "Custom" };
        LayoutBox.SelectedIndex = ViewModel.LayoutIndex;
        BuildAccentChoices();
        Loaded += (_, _) => ScrollToSection();
    }

    /// <summary>Gets the page state.</summary>
    public SettingsViewModel ViewModel { get; }

    /// <summary>Gets the state of the second copy, which outlives the page.</summary>
    public SecondCopyViewModel SecondCopy { get; }

    /// <inheritdoc/>
    public void FocusSearch() => SearchBox.Focus(FocusState.Keyboard);

    /// <inheritdoc/>
    protected override void OnNavigatedTo(NavigationEventArgs e) => _section = e.Parameter as string;

    private void ScrollToSection()
    {
        if (Sections.Children.OfType<Border>().FirstOrDefault(border => (string)border.Tag == _section) is { } section)
        {
            section.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = false });
        }
    }

    private void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        string search = sender.Text.Trim();
        bool anyFound = false;
        foreach (var section in Sections.Children.OfType<Border>())
        {
            var children = ((StackPanel)section.Child).Children;
            bool isTitleMatch = children.OfType<TextBlock>().First().Text.Contains(search, StringComparison.CurrentCultureIgnoreCase);
            foreach (var row in children.OfType<SettingRow>())
            {
                row.IsFound = isTitleMatch || row.Matches(search);
            }

            bool isFound = children.OfType<SettingRow>().Any(row => row.Visibility == Visibility.Visible);
            section.Visibility = Show.If(isFound);
            anyFound |= isFound;
        }

        NoResults.Visibility = Show.IfNot(anyFound);
    }

    private void Scope_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (((ComboBox)sender).SelectedItem is SettingsScope scope)
        {
            ViewModel.Scope = scope;
        }
    }

    private void FolderPattern_TextChanged(object sender, TextChangedEventArgs e) => ViewModel.PreviewFolderPattern(((TextBox)sender).Text);

    private void FilePattern_TextChanged(object sender, TextChangedEventArgs e) => ViewModel.PreviewFilePattern(((TextBox)sender).Text);

    private async void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await FileDialogs.PickFolderAsync() is { } path)
        {
            await ViewModel.SetDestinationAsync(path);
        }
    }

    private async void ChooseSecondFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await FileDialogs.PickFolderAsync() is { } path && await SecondCopy.ChooseAsync(path) is { } problem)
        {
            ShowMessage("This folder cannot hold the second copy", problem, InfoBarSeverity.Warning);
        }
    }

    private void BuildAccentChoices()
    {
        AccentChoices.Children.Clear();
        string? current = ViewModel.AccentColor;

        var windows = new Button { Content = "Windows", MinHeight = 34 };
        if (current == null)
        {
            windows.BorderBrush = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        }

        AutomationProperties.SetName(windows, current == null ? "Windows accent, selected" : "Windows accent");
        windows.Click += async (_, _) => await SetAccentAsync(null);
        AccentChoices.Children.Add(windows);

        foreach (var (name, hex) in Accents)
        {
            AccentChoices.Children.Add(CreateSwatch(name, hex, isSelected: current == hex));
        }

        bool isCustom = current != null && Accents.All(accent => accent.Hex != current);
        if (isCustom)
        {
            AccentChoices.Children.Add(CreateSwatch("Custom", current!, isSelected: true));
        }

        AccentChoices.Children.Add(CreateCustomButton(current ?? Accents[0].Hex));
    }

    private Button CreateSwatch(string name, string hex, bool isSelected)
    {
        var color = ToColor(hex);
        var swatch = new Button
        {
            Width = 34,
            Height = 34,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(17),
            Background = new SolidColorBrush(color),
            Content = isSelected ? new FontIcon { Glyph = "\uE73E", FontSize = 14, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) } : null
        };

        // The default hover color would hide the swatch.
        swatch.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(color) { Opacity = 0.85 };
        swatch.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(color) { Opacity = 0.7 };
        AutomationProperties.SetName(swatch, isSelected ? $"{name}, selected" : name);
        ToolTipService.SetToolTip(swatch, name);
        swatch.Click += async (_, _) => await SetAccentAsync(hex);
        return swatch;
    }

    private Button CreateCustomButton(string initial)
    {
        var picker = new ColorPicker
        {
            Color = ToColor(initial),
            IsAlphaEnabled = false,
            IsMoreButtonVisible = false,
            IsColorChannelTextInputVisible = false
        };
        var apply = new Button { Content = "Use this color", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var flyout = new Flyout { Content = new StackPanel { Spacing = 12, Children = { picker, apply } } };
        apply.Click += async (_, _) =>
        {
            flyout.Hide();
            await SetAccentAsync($"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}");
        };
        return new Button { Content = "Custom", MinHeight = 34, Flyout = flyout };
    }

    private static Color ToColor(string hex)
    {
        var color = AccentPalette.Parse(hex);
        return Color.FromArgb(255, color.R, color.G, color.B);
    }

    private async Task SetAccentAsync(string? color)
    {
        await ViewModel.SetAccentAsync(color);
        BuildAccentChoices();
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await FileDialogs.SaveTextAsync("iBackup settings", "Settings file", ".json", ViewModel.Export()) is { } path)
            {
                ShowMessage("Settings exported", path, InfoBarSeverity.Success);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowMessage("The file could not be saved", ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (await FileDialogs.PickFileAsync(".json") is not { } path)
        {
            return;
        }

        try
        {
            await ViewModel.ImportAsync(await File.ReadAllTextAsync(path));
            if (App.MainWindow is { } window)
            {
                await window.NavigateToAsync("settings");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            ShowMessage("These settings could not be imported", ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void Reset_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "Reset all settings?",
            Content = "Folders, rules, schedule, and appearance return to their defaults, for every device. Your files and history are kept.",
            PrimaryButtonText = "Reset",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (App.MainWindow is { } window && await window.ShowDialogAsync(dialog) == ContentDialogResult.Primary)
        {
            await ViewModel.ResetAsync();
            await window.NavigateToAsync("settings");
        }
    }

    private void Logs_Click(object sender, RoutedEventArgs e) => FileDialogs.Open(AppPaths.LogDirectory);

    private void ShowMessage(string title, string text, InfoBarSeverity severity)
    {
        Message.Title = title;
        Message.Message = text;
        Message.Severity = severity;
        Message.IsOpen = true;
        Message.StartBringIntoView();
    }
}
