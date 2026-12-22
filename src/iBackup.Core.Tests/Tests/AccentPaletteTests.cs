namespace iBackup.Core.Tests.Tests;

using FluentAssertions;
using iBackup.Core.Services;
using Xunit;

public class AccentPaletteTests
{
    [Theory]
    [InlineData("#0A5FD0")]
    [InlineData("#FFFF00")]
    [InlineData("#000000")]
    [InlineData("#FFFFFF")]
    [InlineData("#FF0000")]
    public void EveryShade_KeepsButtonTextReadable(string hex)
    {
        var accent = AccentPalette.Parse(hex);
        for (int level = 1; level <= 3; level++)
        {
            AccentPalette.Contrast(AccentPalette.Shade(accent, level), new(0, 0, 0)).Should().BeGreaterThanOrEqualTo(4.5);
            AccentPalette.Contrast(AccentPalette.Shade(accent, -level), new(255, 255, 255)).Should().BeGreaterThanOrEqualTo(4.5);
        }
    }
}
