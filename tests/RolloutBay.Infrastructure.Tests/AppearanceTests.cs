using System.Globalization;
using RolloutBay.Application.Appearance;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class AppearanceTests
{
    [Theory]
    [InlineData("Dark", ThemePreference.Dark)]
    [InlineData("light", ThemePreference.Light)]
    [InlineData("System", ThemePreference.System)]
    [InlineData("", ThemePreference.System)]
    [InlineData(null, ThemePreference.System)]
    [InlineData("7", ThemePreference.System)]
    [InlineData("Sepia", ThemePreference.System)]
    public void Parse_UnknownValuesFollowWindows(string? stored, ThemePreference expected) =>
        Assert.Equal(expected, ThemeResolver.Parse(stored));

    [Theory]
    [InlineData(ThemePreference.System, true, true)]
    [InlineData(ThemePreference.System, false, false)]
    [InlineData(ThemePreference.Dark, false, true)]
    [InlineData(ThemePreference.Light, true, false)]
    public void IsDark_FollowsWindowsOnlyWhenNothingWasChosen(ThemePreference preference, bool windowsIsDark, bool expected) =>
        Assert.Equal(expected, ThemeResolver.IsDark(preference, windowsIsDark));

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(null, false)]
    [InlineData("0", false)]
    public void IsWindowsDark_ReadsAppsUseLightTheme(object? registryValue, bool expected) =>
        Assert.Equal(expected, ThemeResolver.IsWindowsDark(registryValue));

    [Fact]
    public void Palette_KeysAreUnique() =>
        Assert.Equal(ThemePalette.Colors.Count, ThemePalette.Colors.Select(c => c.Key).Distinct(StringComparer.Ordinal).Count());

    [Theory]
    // Text on the surfaces it is used on.
    [InlineData("TextPrimaryBrush", 4.5, "CanvasBrush", "CardSurfaceBrush", "SurfaceElevatedBrush", "InputSurfaceBrush", "NavHoverBrush", "NavSelectedBrush", "SuccessSurfaceBrush", "BadgeBgBrush", "WarningSurfaceBrush")]
    [InlineData("TextSecondaryBrush", 4.5, "CanvasBrush", "CardSurfaceBrush", "SurfaceElevatedBrush")]
    [InlineData("TextMutedBrush", 4.5, "CanvasBrush", "CardSurfaceBrush", "SurfaceElevatedBrush", "InputSurfaceBrush", "NavHoverBrush", "NavSelectedBrush", "SegmentedTrackBrush")]
    [InlineData("AccentTextBrush", 4.5, "CanvasBrush", "CardSurfaceBrush", "SurfaceElevatedBrush")]
    [InlineData("OnAccentBrush", 4.5, "AccentBlueBrush", "AccentBlueHoverBrush")]
    [InlineData("BadgeTextBrush", 4.5, "BadgeBgBrush")]
    [InlineData("NeutralBadgeTextBrush", 4.5, "NeutralBadgeSurfaceBrush")]
    [InlineData("SuccessGreenBrush", 4.5, "CanvasBrush", "CardSurfaceBrush", "SurfaceElevatedBrush", "SuccessSurfaceBrush")]
    [InlineData("WarningAmberBrush", 4.5, "CanvasBrush", "CardSurfaceBrush", "SurfaceElevatedBrush", "WarningSurfaceBrush")]
    [InlineData("WarningTextBrush", 4.5, "WarningSurfaceBrush")]
    [InlineData("DangerRedBrush", 4.5, "CanvasBrush", "CardSurfaceBrush", "SurfaceElevatedBrush", "DangerSurfaceBrush")]
    [InlineData("DangerTextBrush", 4.5, "DangerSurfaceBrush")]
    [InlineData("OnStatusBrush", 4.5, "SuccessGreenBrush", "WarningAmberBrush", "DangerRedBrush")]
    // Edges that show where a control is.
    [InlineData("ControlBorderBrush", 3.0, "CanvasBrush", "CardSurfaceBrush", "InputSurfaceBrush")]
    public void Palette_ForegroundIsReadableInBothThemes(string foreground, double minimum, params string[] backgrounds)
    {
        foreach (var background in backgrounds)
        {
            var f = ThemePalette.Colors.Single(c => c.Key == foreground);
            var b = ThemePalette.Colors.Single(c => c.Key == background);
            Assert.True(Contrast(f.Light, b.Light) >= minimum, $"Light: {foreground} on {background} = {Contrast(f.Light, b.Light):F2}");
            Assert.True(Contrast(f.Dark, b.Dark) >= minimum, $"Dark: {foreground} on {background} = {Contrast(f.Dark, b.Dark):F2}");
        }
    }

    private static double Contrast(string first, string second)
    {
        var (a, b) = (Luminance(first), Luminance(second));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double Luminance(string hex)
    {
        Assert.Matches("^#[0-9A-F]{6}$", hex);
        double Channel(int start)
        {
            var value = int.Parse(hex.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(1)) + (0.7152 * Channel(3)) + (0.0722 * Channel(5));
    }
}
