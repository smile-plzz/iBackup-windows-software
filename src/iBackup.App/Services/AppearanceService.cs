namespace iBackup.App.Services;

using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

/// <summary>
/// Applies the theme, accent color, and spacing.
/// </summary>
public sealed class AppearanceService(ISettingsStore settings)
{
    private static readonly (string Key, int Level)[] AccentKeys =
    [
        ("SystemAccentColor", 0),
        ("SystemAccentColorLight1", 1),
        ("SystemAccentColorLight2", 2),
        ("SystemAccentColorLight3", 3),
        ("SystemAccentColorDark1", -1),
        ("SystemAccentColorDark2", -2),
        ("SystemAccentColorDark3", -3)
    ];

    /// <summary>The WinUI brushes that show the accent, with their levels in the dark and light themes.</summary>
    private static readonly (string Key, int Dark, int Light)[] AccentBrushes =
    [
        ("AccentFillColorDefaultBrush", 2, -1),
        ("AccentFillColorSecondaryBrush", 2, -1),
        ("AccentFillColorTertiaryBrush", 2, -1),
        ("AccentFillColorSelectedTextBackgroundBrush", 0, 0),
        ("AccentTextFillColorPrimaryBrush", 3, -2),
        ("AccentTextFillColorSecondaryBrush", 3, -3),
        ("AccentTextFillColorTertiaryBrush", 2, -1),
        ("SystemFillColorAttentionBrush", 2, 0),
        ("SystemControlHighlightAccentBrush", 0, 0),
        ("SystemControlForegroundAccentBrush", 0, 0)
    ];

    private ResourceDictionary? _styles;
    private UiDensity? _density;
    private string? _accent;

    /// <summary>
    /// Loads styles for the saved density and accent color. Returns true when open pages must be created again to show a change.
    /// </summary>
    public bool ApplyResources()
    {
        var preferences = settings.Preferences;
        bool changed = false;

        if (_accent != preferences.AccentColor)
        {
            _accent = preferences.AccentColor;
            ApplyAccent(_accent);
            if (_styles != null)
            {
                RecolorBrushes(_accent);
            }

            changed = true;
        }

        if (_styles == null || _density != preferences.Density)
        {
            _density = preferences.Density;
            ApplyDensity(preferences.Density);
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Applies the theme to the window content.
    /// </summary>
    public void ApplyTheme(FrameworkElement root, bool refresh = false)
    {
        var theme = settings.Preferences.Theme switch
        {
            AppTheme.Light => ElementTheme.Light,
            AppTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        if (refresh)
        {
            // Theme brushes pick up a new accent color only when the theme changes.
            root.RequestedTheme = root.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        }

        root.RequestedTheme = theme;
    }

    private void ApplyDensity(UiDensity density)
    {
        var resources = Application.Current.Resources;
        bool compact = density == UiDensity.Compact;
        resources["CardPadding"] = new Thickness(compact ? 14 : 20);
        resources["PageMargin"] = compact ? new Thickness(20, 16, 20, 20) : new Thickness(32, 28, 32, 36);
        resources["FooterPadding"] = compact ? new Thickness(20, 10, 20, 10) : new Thickness(32, 14, 32, 14);
        resources["PageSpacing"] = compact ? 10.0 : 16.0;
        resources["RowPadding"] = new Thickness(0, compact ? 8 : 14, 0, compact ? 8 : 14);

        // Styles read the values above once, while loading.
        if (_styles != null)
        {
            resources.MergedDictionaries.Remove(_styles);
        }

        _styles = new ResourceDictionary { Source = new Uri("ms-appx:///Themes/Controls.xaml") };
        resources.MergedDictionaries.Add(_styles);
    }

    private static void ApplyAccent(string? hex)
    {
        var resources = Application.Current.Resources;
        foreach (var (key, level) in AccentKeys)
        {
            if (hex == null)
            {
                resources.Remove(key);
            }
            else
            {
                resources[key] = ToColor(AccentPalette.Shade(AccentPalette.Parse(hex), level));
            }
        }
    }

    /// <summary>
    /// Changes accent brushes that WinUI has already created. New resources alone would show only after a restart.
    /// </summary>
    private static void RecolorBrushes(string? hex)
    {
        var windows = new UISettings();
        Color GetColor(int level) => hex != null
            ? ToColor(AccentPalette.Shade(AccentPalette.Parse(hex), level))
            : windows.GetColorValue(level switch
            {
                -3 => UIColorType.AccentDark3,
                -2 => UIColorType.AccentDark2,
                -1 => UIColorType.AccentDark1,
                1 => UIColorType.AccentLight1,
                2 => UIColorType.AccentLight2,
                3 => UIColorType.AccentLight3,
                _ => UIColorType.Accent
            });

        void Recolor(ResourceDictionary dictionary)
        {
            foreach (var (theme, isDark) in new[] { ("Default", true), ("Light", false) })
            {
                if (!dictionary.ThemeDictionaries.TryGetValue(theme, out object? value) || value is not ResourceDictionary brushes)
                {
                    continue;
                }

                foreach (var (key, dark, light) in AccentBrushes)
                {
                    if (brushes.TryGetValue(key, out object? resource) && resource is SolidColorBrush brush)
                    {
                        brush.Color = GetColor(isDark ? dark : light);
                    }
                }
            }

            foreach (var merged in dictionary.MergedDictionaries)
            {
                Recolor(merged);
            }
        }

        Recolor(Application.Current.Resources);
    }

    private static Color ToColor(AccentPalette.Rgb color) => Color.FromArgb(255, color.R, color.G, color.B);
}
