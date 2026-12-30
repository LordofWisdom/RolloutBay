using System.Text.Json;
using System.Text.Json.Serialization;

namespace RolloutBay.Application.Configuration;

public interface IConfigurationService
{
    Task<AppSettings> LoadOrCreateAsync(string configFilePath, CancellationToken cancellationToken = default);

    Task SaveAsync(string configFilePath, AppSettings settings, CancellationToken cancellationToken = default);
}

/// <param name="firstLanguage">The language of new settings; a saved choice is never changed.</param>
public sealed class ConfigurationService(string firstLanguage = "tr-TR") : IConfigurationService
{
    private const long MaxConfigFileSizeBytes = 4 * 1024 * 1024; // 4 MB DoS/OOM safety cap

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        MaxDepth = 32,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<AppSettings> LoadOrCreateAsync(string configFilePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configFilePath);

        if (!File.Exists(configFilePath))
        {
            var defaults = new AppSettings { Language = firstLanguage };
            await SaveAsync(configFilePath, defaults, cancellationToken).ConfigureAwait(false);
            return defaults;
        }

        try
        {
            var fileInfo = new FileInfo(configFilePath);
            if (fileInfo.Length > MaxConfigFileSizeBytes)
            {
                throw new InvalidOperationException($"Configuration file exceeds maximum safe size (4 MB): '{configFilePath}'.");
            }

            await using var stream = new FileStream(configFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            var settings = await JsonSerializer.DeserializeAsync<AppSettings>(stream, SerializerOptions, cancellationToken).ConfigureAwait(false)
                ?? new AppSettings();

            Validate(settings);
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Self-healing: quarantine corrupted config file so the user is never locked out on startup.
            QuarantineCorruptFile(configFilePath);
            var defaults = new AppSettings { Language = firstLanguage };
            await SaveAsync(configFilePath, defaults, cancellationToken).ConfigureAwait(false);
            return defaults;
        }
    }

    public async Task SaveAsync(string configFilePath, AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configFilePath);
        ArgumentNullException.ThrowIfNull(settings);

        Validate(settings);

        var directory = Path.GetDirectoryName(Path.GetFullPath(configFilePath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{configFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, settings, SerializerOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, configFilePath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }

            throw;
        }
    }

    public static void Validate(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.DefaultTimeoutSeconds is < 30 or > 3600)
        {
            throw new InvalidOperationException("DefaultTimeoutSeconds must be between 30 and 3600 seconds.");
        }

        if (string.IsNullOrWhiteSpace(settings.Language))
        {
            settings.Language = "tr-TR";
        }
    }

    private static void QuarantineCorruptFile(string configFilePath)
    {
        try
        {
            if (!File.Exists(configFilePath))
            {
                return;
            }

            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var backupPath = $"{configFilePath}.corrupt-{stamp}.bak";
            File.Move(configFilePath, backupPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort quarantine; fallback SaveAsync will still overwrite atomically.
        }
    }
}
