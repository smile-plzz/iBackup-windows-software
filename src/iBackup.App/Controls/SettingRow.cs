namespace iBackup.App.Controls;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

/// <summary>
/// One setting: a title and description beside its control, or above it when space is tight.
/// </summary>
public sealed class SettingRow : ContentControl
{
    private const double NarrowWidth = 460;

    /// <summary>Identifies the <see cref="Header"/> property.</summary>
    public static readonly DependencyProperty HeaderProperty =
        DependencyProperty.Register(nameof(Header), typeof(string), typeof(SettingRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Description"/> property.</summary>
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description), typeof(string), typeof(SettingRow), new PropertyMetadata(string.Empty, (row, _) => ((SettingRow)row).UpdateParts()));

    /// <summary>Identifies the <see cref="Keywords"/> property.</summary>
    public static readonly DependencyProperty KeywordsProperty =
        DependencyProperty.Register(nameof(Keywords), typeof(string), typeof(SettingRow), new PropertyMetadata(string.Empty));

    /// <summary>Identifies the <see cref="Stacked"/> property.</summary>
    public static readonly DependencyProperty StackedProperty =
        DependencyProperty.Register(nameof(Stacked), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));

    /// <summary>Identifies the <see cref="IsRelevant"/> property.</summary>
    public static readonly DependencyProperty IsRelevantProperty = DependencyProperty.Register(
        nameof(IsRelevant), typeof(bool), typeof(SettingRow), new PropertyMetadata(true, (row, _) => ((SettingRow)row).UpdateVisibility()));

    private bool _isFound = true;
    private ContentPresenter? _presenter;
    private TextBlock? _description;

    /// <summary>Initializes a new instance of the <see cref="SettingRow"/> class.</summary>
    public SettingRow() => SizeChanged += (_, _) => UpdateParts();

    /// <summary>Gets or sets the title.</summary>
    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    /// <summary>Gets or sets the explanation under the title.</summary>
    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    /// <summary>Gets or sets extra words that settings search should match.</summary>
    public string Keywords
    {
        get => (string)GetValue(KeywordsProperty);
        set => SetValue(KeywordsProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the control always sits below the text.</summary>
    public bool Stacked
    {
        get => (bool)GetValue(StackedProperty);
        set => SetValue(StackedProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether other settings make this one apply.</summary>
    public bool IsRelevant
    {
        get => (bool)GetValue(IsRelevantProperty);
        set => SetValue(IsRelevantProperty, value);
    }

    /// <summary>Gets or sets a value indicating whether the current search includes this row.</summary>
    public bool IsFound
    {
        get => _isFound;
        set
        {
            _isFound = value;
            UpdateVisibility();
        }
    }

    /// <summary>
    /// Returns true when the row matches a search.
    /// </summary>
    public bool Matches(string search) =>
        $"{Header} {Description} {Keywords}".Contains(search, StringComparison.CurrentCultureIgnoreCase);

    /// <inheritdoc/>
    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _presenter = GetTemplateChild("Presenter") as ContentPresenter;
        _description = GetTemplateChild("DescriptionText") as TextBlock;

        // The visible title doubles as the control's accessible name.
        if (Content is FrameworkElement element && element is not Panel && string.IsNullOrEmpty(AutomationProperties.GetName(element)))
        {
            AutomationProperties.SetName(element, Header);
            AutomationProperties.SetHelpText(element, Description);
        }

        if (Content is ToggleSwitch toggle)
        {
            // The default minimum width leaves a gap at the right edge.
            toggle.MinWidth = 0;
        }

        UpdateParts();
    }

    private void UpdateVisibility() => Visibility = IsRelevant && IsFound ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateParts()
    {
        if (_description != null)
        {
            _description.Visibility = string.IsNullOrEmpty(Description) ? Visibility.Collapsed : Visibility.Visible;
        }

        if (_presenter != null)
        {
            bool below = Stacked || (ActualWidth > 0 && ActualWidth < NarrowWidth && Content is not ToggleSwitch);
            Grid.SetRow(_presenter, below ? 1 : 0);
            Grid.SetColumn(_presenter, below ? 0 : 1);
            Grid.SetColumnSpan(_presenter, below ? 2 : 1);
            _presenter.HorizontalAlignment = below ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
            _presenter.HorizontalContentAlignment = Stacked ? HorizontalAlignment.Stretch : below ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        }
    }
}
