namespace RolloutBay.Application.Appearance;

public enum ThemePreference
{
    System,
    Light,
    Dark
}

public static class ThemeResolver
{
    /// <summary>Reads the stored setting. Anything unknown follows Windows.</summary>
    public static ThemePreference Parse(string? stored) => stored?.Trim().ToUpperInvariant() switch
    {
        "LIGHT" => ThemePreference.Light,
        "DARK" => ThemePreference.Dark,
        _ => ThemePreference.System
    };

    public static bool IsDark(ThemePreference preference, bool windowsIsDark) =>
        preference == ThemePreference.Dark || (preference == ThemePreference.System && windowsIsDark);

    /// <summary>Interprets the "AppsUseLightTheme" registry value. Windows is light when it is missing.</summary>
    public static bool IsWindowsDark(object? appsUseLightTheme) => appsUseLightTheme is 0;
}
