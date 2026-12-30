using System.Text.Json;

namespace RolloutBay.Application.Appearance;

public sealed record AppearanceChoice(ThemePreference Theme, string Language);

/// <summary>
/// The user's own light/dark and language choice. Kept apart from the settings, which may be signed and locked,
/// and read before the first window is drawn. Contains nothing that influences an installation.
/// </summary>
public static class AppearanceStore
{
    private const int MaxFileBytes = 4096;

    public static AppearanceChoice? Load(string filePath)
    {
        try
        {
            var file = new FileInfo(filePath);
            if (!file.Exists || file.Length > MaxFileBytes)
            {
                return null;
            }

            using var json = JsonDocument.Parse(File.ReadAllText(filePath));
            return json.RootElement.ValueKind != JsonValueKind.Object
                ? null
                : new AppearanceChoice(ThemeResolver.Parse(ReadText(json, "theme")), ReadText(json, "language") == "en-US" ? "en-US" : "tr-TR");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Returns false when the file cannot be written; the choice then lasts until the application closes.</summary>
    public static bool TrySave(string filePath, AppearanceChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            File.WriteAllText(filePath, JsonSerializer.Serialize(new { theme = choice.Theme.ToString(), language = choice.Language }));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? ReadText(JsonDocument json, string name) =>
        json.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
}
