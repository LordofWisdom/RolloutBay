using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using RolloutBay.Application.Setup;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;

namespace RolloutBay.Application.Catalog;

public sealed class CatalogValidationResult
{
    public SoftwareCatalog SoftwareCatalog { get; }

    public DepartmentProfileCatalog ProfileCatalog { get; }

    public IReadOnlyList<string> Warnings { get; }

    public CatalogValidationResult(
        SoftwareCatalog softwareCatalog,
        DepartmentProfileCatalog profileCatalog,
        IReadOnlyList<string> warnings)
    {
        SoftwareCatalog = softwareCatalog;
        ProfileCatalog = profileCatalog;
        Warnings = warnings;
    }
}

public interface ICatalogService
{
    Task<CatalogValidationResult> LoadAndValidateAsync(
        string catalogPath,
        string profilesPath,
        string? localOverrideCatalogPath = null,
        CancellationToken cancellationToken = default);

    /// <summary>The passwords in the file as it is now; see <see cref="SetPassword.MarksOf"/>. Empty for a missing or damaged file.</summary>
    Task<IReadOnlySet<string>> ReadPasswordMarksAsync(string profilesPath, CancellationToken cancellationToken = default);

    /// <summary>Loads what is still valid from files that did not pass the checks, and keeps a copy of the originals.</summary>
    Task<(SoftwareCatalog Catalog, DepartmentProfileCatalog Profiles)> RecoverAsync(
        string catalogPath,
        string profilesPath,
        CancellationToken cancellationToken = default);

    Task SaveProfilesAsync(
        string profilesPath,
        DepartmentProfileCatalog profileCatalog,
        CancellationToken cancellationToken = default);

    Task SaveCatalogAsync(
        string catalogPath,
        SoftwareCatalog catalog,
        CancellationToken cancellationToken = default);
}

public sealed class CatalogService : ICatalogService
{
    private const long MaxCatalogFileSizeBytes = 16 * 1024 * 1024; // 16 MB DoS/OOM safety cap

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        MaxDepth = 32,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<CatalogValidationResult> LoadAndValidateAsync(
        string catalogPath,
        string profilesPath,
        string? localOverrideCatalogPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(profilesPath);

        var baseCatalog = await ReadJsonAsync<SoftwareCatalog>(catalogPath, cancellationToken).ConfigureAwait(false);
        var mergedPackages = new Dictionary<string, PackageDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var package in baseCatalog.Packages ?? [])
        {
            ValidatePackageDefinition(package);
            if (!mergedPackages.TryAdd(package.Id, package))
            {
                throw new InvalidOperationException($"Duplicate package ID detected in catalog: '{package.Id}'.");
            }
        }

        if (!string.IsNullOrWhiteSpace(localOverrideCatalogPath) && File.Exists(localOverrideCatalogPath))
        {
            var overrideCatalog = await ReadJsonAsync<SoftwareCatalog>(localOverrideCatalogPath, cancellationToken).ConfigureAwait(false);
            foreach (var package in overrideCatalog.Packages ?? [])
            {
                ValidatePackageDefinition(package);
                mergedPackages[package.Id] = package;
            }
        }

        var packageList = mergedPackages.Values.ToList();

        // Validate DAG integrity across the entire catalog (detect missing or circular prerequisites early).
        _ = DependencyResolver.ResolveExecutionOrder(packageList, packageList.Select(p => p.Id));

        var profileCatalog = await ReadJsonAsync<DepartmentProfileCatalog>(profilesPath, cancellationToken).ConfigureAwait(false);
        profileCatalog = Tidy(profileCatalog);
        var warnings = packageList
            .Where(package => !FileDetectionTarget.IsAllowed(package.Detection))
            .Select(package => $"Package '{package.Id}' has a detection file outside local drives and known Windows folders; the rule is ignored.")
            .ToList();
        var seenProfileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var profile in profileCatalog.Profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Id) || !seenProfileIds.Add(profile.Id))
            {
                throw new InvalidOperationException($"Invalid or duplicate department profile ID: '{profile.Id}'.");
            }

            foreach (var pkgId in profile.PackageIds)
            {
                if (!mergedPackages.ContainsKey(pkgId))
                {
                    throw new InvalidOperationException($"Profile '{profile.Id}' references unknown package ID '{pkgId}'.");
                }
            }

            foreach (var optPkgId in profile.OptionalPackageIds)
            {
                if (!mergedPackages.ContainsKey(optPkgId))
                {
                    warnings.Add($"Profile '{profile.Id}' references unknown optional package ID '{optPkgId}'.");
                }
            }
        }

        var finalCatalog = new SoftwareCatalog
        {
            SchemaVersion = baseCatalog.SchemaVersion,
            Packages = packageList
        };

        return new CatalogValidationResult(finalCatalog, profileCatalog, warnings);
    }

    public async Task<IReadOnlySet<string>> ReadPasswordMarksAsync(string profilesPath, CancellationToken cancellationToken = default)
    {
        try
        {
            return File.Exists(profilesPath)
                ? SetPassword.MarksOf(Tidy(await ReadJsonAsync<DepartmentProfileCatalog>(profilesPath, cancellationToken).ConfigureAwait(false)))
                : new HashSet<string>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new HashSet<string>();
        }
    }

    public async Task<(SoftwareCatalog Catalog, DepartmentProfileCatalog Profiles)> RecoverAsync(
        string catalogPath,
        string profilesPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(profilesPath);
        var catalog = await ReadOrEmptyAsync<SoftwareCatalog>(catalogPath, cancellationToken).ConfigureAwait(false);
        var profiles = await ReadOrEmptyAsync<DepartmentProfileCatalog>(profilesPath, cancellationToken).ConfigureAwait(false);

        var valid = (catalog.Packages ?? []).Where(IsValid).DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToList();
        // An app whose prerequisites are missing or need each other would make every later save fail.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (valid.Where(p => !known.Contains(p.Id) && p.Prerequisites.All(known.Contains)).ToList() is { Count: > 0 } usable) known.UnionWith(usable.Select(p => p.Id));
        var packages = valid.Where(p => known.Contains(p.Id)).ToList();
        var sets = Tidy(profiles).Profiles
            .Where(p => !string.IsNullOrWhiteSpace(p.Id))
            .DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .Select(p => p with { PackageIds = p.PackageIds.Where(known.Contains).ToList(), OptionalPackageIds = p.OptionalPackageIds.Where(known.Contains).ToList() })
            .ToList();
        return (new SoftwareCatalog { SchemaVersion = catalog.SchemaVersion, Packages = packages }, new DepartmentProfileCatalog { SchemaVersion = profiles.SchemaVersion, Profiles = sets });
    }

    /// <summary>
    /// A file with unreadable content counts as empty. The next save replaces it, so its content is kept beside it. A file that
    /// cannot be opened is not empty: that is an error.
    /// </summary>
    private static async Task<T> ReadOrEmptyAsync<T>(string path, CancellationToken cancellationToken) where T : new()
    {
        if (!File.Exists(path)) return new T();
        const int Tries = 5;
        for (var tried = 1; ; tried++)
        {
            try
            {
                File.Copy(path, path + ".damaged", overwrite: true);
                break;
            }
            catch (UnauthorizedAccessException)
            {
                break; // Without write access nothing can be saved here either, so nothing gets lost.
            }
            catch (IOException) when (tried < Tries)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false); // A virus scanner or a copy holds it for a moment.
            }
        }

        try
        {
            return await ReadJsonAsync<T>(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new T();
        }
    }

    /// <summary>JSON can hold null where the code expects a value; such an entry names nothing and is left out.</summary>
    private static DepartmentProfileCatalog Tidy(DepartmentProfileCatalog catalog) => new()
    {
        SchemaVersion = catalog.SchemaVersion,
        Profiles = (catalog.Profiles ?? []).Where(p => p is not null).Select(p => (p with { PackageIds = Named(p.PackageIds), OptionalPackageIds = Named(p.OptionalPackageIds) }).AsStored()).ToList()
    };

    private static List<string> Named(IReadOnlyList<string>? ids) => (ids ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).ToList();

    private static bool IsValid(PackageDefinition package)
    {
        try
        {
            ValidatePackageDefinition(package);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static readonly JsonSerializerOptions WriteSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task SaveProfilesAsync(
        string profilesPath,
        DepartmentProfileCatalog profileCatalog,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilesPath);
        ArgumentNullException.ThrowIfNull(profileCatalog);

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profileCatalog.Profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Id) || !seenIds.Add(profile.Id))
            {
                throw new InvalidOperationException($"Invalid or duplicate department profile ID: '{profile.Id}'.");
            }
        }

        await WriteJsonAtomicallyAsync(profilesPath, profileCatalog, cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveCatalogAsync(
        string catalogPath,
        SoftwareCatalog catalog,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogPath);
        ArgumentNullException.ThrowIfNull(catalog);

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in catalog.Packages)
        {
            ValidatePackageDefinition(package);
            if (!seenIds.Add(package.Id))
            {
                throw new InvalidOperationException($"Duplicate package ID detected in catalog: '{package.Id}'.");
            }
        }

        _ = DependencyResolver.ResolveExecutionOrder(catalog.Packages, catalog.Packages.Select(p => p.Id));
        await WriteJsonAtomicallyAsync(catalogPath, catalog, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteJsonAtomicallyAsync<T>(string path, T payload, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, payload, WriteSerializerOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, path, overwrite: true);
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

    private static void ValidatePackageDefinition(PackageDefinition package)
    {
        if (string.IsNullOrWhiteSpace(package?.Id))
        {
            throw new InvalidOperationException("Package ID cannot be empty.");
        }

        if (string.IsNullOrWhiteSpace(package.DisplayName))
        {
            throw new InvalidOperationException($"Package '{package.Id}' must have a DisplayName.");
        }

        if (package.TimeoutSeconds is < 30 or > 3600)
        {
            throw new InvalidOperationException($"Package '{package.Id}' has invalid TimeoutSeconds ({package.TimeoutSeconds}).");
        }
    }

    private static async Task<T> ReadJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Required catalog file was not found: '{path}'.", path);
        }

        var fileInfo = new FileInfo(path);
        if (fileInfo.Length > MaxCatalogFileSizeBytes)
        {
            throw new InvalidOperationException($"Catalog file exceeds maximum allowed size (16 MB): '{path}'.");
        }

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        return await JsonSerializer.DeserializeAsync<T>(stream, SerializerOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Failed to deserialize JSON content from '{path}'.");
    }
}
