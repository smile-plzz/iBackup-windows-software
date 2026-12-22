namespace iBackup.Core.Services;

using System.Globalization;

/// <summary>
/// Derives readable light and dark shades from one accent color.
/// </summary>
public static class AccentPalette
{
    private const double ReadableContrast = 4.5;

    /// <summary>An opaque color.</summary>
    /// <param name="R">Red.</param>
    /// <param name="G">Green.</param>
    /// <param name="B">Blue.</param>
    public readonly record struct Rgb(byte R, byte G, byte B)
    {
        /// <summary>Gets the WCAG relative luminance.</summary>
        public double Luminance => (0.2126 * Linear(R)) + (0.7152 * Linear(G)) + (0.0722 * Linear(B));

        private static double Linear(byte channel)
        {
            double value = channel / 255.0;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
    }

    /// <summary>Parses #RRGGBB.</summary>
    public static Rgb Parse(string hex)
    {
        ArgumentNullException.ThrowIfNull(hex);
        int value = int.Parse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return new Rgb((byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }

    /// <summary>
    /// Creates the shade for a level. Positive levels suit dark backgrounds, and negative levels suit light ones.
    /// </summary>
    /// <param name="accent">The chosen color.</param>
    /// <param name="level">From -3 (darkest) to 3 (lightest).</param>
    public static Rgb Shade(Rgb accent, int level)
    {
        if (level == 0)
        {
            return accent;
        }

        var target = level > 0 ? new Rgb(255, 255, 255) : new Rgb(0, 0, 0);
        double amount = Math.Abs(level) * (level > 0 ? 0.18 : 0.12);
        var shade = Mix(accent, target, amount);

        // Buttons put black text on light shades and white text on dark ones.
        while (Contrast(shade, level > 0 ? new Rgb(0, 0, 0) : new Rgb(255, 255, 255)) < ReadableContrast)
        {
            shade = Mix(shade, target, 0.08);
        }

        return shade;
    }

    /// <summary>Computes the WCAG contrast ratio of two colors.</summary>
    public static double Contrast(Rgb first, Rgb second)
    {
        double lighter = Math.Max(first.Luminance, second.Luminance);
        double darker = Math.Min(first.Luminance, second.Luminance);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static Rgb Mix(Rgb color, Rgb target, double amount)
    {
        byte Blend(byte from, byte to) => (byte)Math.Round(from + ((to - from) * amount));
        return new Rgb(Blend(color.R, target.R), Blend(color.G, target.G), Blend(color.B, target.B));
    }
}
