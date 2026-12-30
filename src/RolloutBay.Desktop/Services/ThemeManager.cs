using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using RolloutBay.Application.Appearance;

namespace RolloutBay.Desktop.Services;

/// <summary>Puts the colors of <see cref="ThemePalette"/> into the application resources as frozen brushes.</summary>
public static class ThemeManager
{
    public static bool IsWindowsDark() => ThemeResolver.IsWindowsDark(Registry.GetValue(
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", null));

    public static void ApplyTheme(ResourceDictionary resources, bool isDark, bool highContrast)
    {
        ArgumentNullException.ThrowIfNull(resources);

        foreach (var color in ThemePalette.Colors)
        {
            resources[color.Key] = Frozen(highContrast
                ? SystemColor(color.HighContrast)
                : (Color)ColorConverter.ConvertFromString(isDark ? color.Dark : color.Light));
        }

        resources["ModalScrimBrush"] = Frozen(Color.FromArgb(0x8C, 0, 0, 0));
    }

    private static Color SystemColor(SystemColorRole role) => role switch
    {
        SystemColorRole.WindowText => SystemColors.WindowTextColor,
        SystemColorRole.Highlight => SystemColors.HighlightColor,
        SystemColorRole.HighlightText => SystemColors.HighlightTextColor,
        SystemColorRole.HotTrack => SystemColors.HotTrackColor,
        _ => SystemColors.WindowColor
    };

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
