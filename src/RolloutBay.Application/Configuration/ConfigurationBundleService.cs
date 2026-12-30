using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using RolloutBay.Application.Appearance;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;

namespace RolloutBay.Application.Configuration;

public sealed class ConfigurationBundlePayload
{
    public string SchemaVersion { get; set; } = "1.0";

    public DateTimeOffset ExportedUtc { get; set; } = DateTimeOffset.UtcNow;

    public string AppVersion { get; set; } = "0.9.0-beta";

    public string Note { get; set; } = string.Empty;

    public SoftwareCatalog SoftwareCatalog { get; set; } = new();

    public DepartmentProfileCatalog ProfileCatalog { get; set; } = new();

    public AppSettings? Settings { get; set; }
}

public sealed class ConfigurationBundleEnvelope
{
    public string Format { get; set; } = "RolloutBay.ConfigBundle";

    public string SchemaVersion { get; set; } = "1.0";

    public DateTimeOffset ExportedUtc { get; set; } = DateTimeOffset.UtcNow;

    public string PayloadJson { get; set; } = string.Empty;

    public string PayloadSha256Hex { get; set; } = string.Empty;
}

public sealed record BundleImportResult(
    bool Succeeded,
    ConfigurationBundlePayload? Payload,
    int RemovedOrphanReferences,
    string Message,
    string? MessageEn = null);

public sealed record BundleMergeResult(
    SoftwareCatalog MergedCatalog,
    DepartmentProfileCatalog MergedProfiles,
    int AddedPackages,
    int UpdatedPackages,
    int AddedProfiles,
    int UpdatedProfiles,
    IReadOnlyList<BundlePackageDifference> KeptDifferent,
    IReadOnlyList<BundleSetDifference> KeptDifferentSets);

/// <summary>An existing package that the bundle describes differently. Fields are text keys of what decides which program runs.</summary>
public sealed record BundlePackageDifference(string PackageId, string DisplayName, IReadOnlyList<string> Fields);

/// <summary>An existing set that the bundle describes differently. Fields are text keys.</summary>
public sealed record BundleSetDifference(DepartmentProfile Existing, IReadOnlyList<string> Fields);

/// <summary>
/// Exports and imports portable RolloutBay deployment configurations with a checksum against copy errors
/// (.rbundle.json) across workstations, USB media, or branch offices without ever exporting secrets.
/// </summary>
public static class ConfigurationBundleService
{
    private const long MaxBundleFileBytes = 16 * 1024 * 1024; // 16 MB DoS/OOM cap

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        MaxDepth = 32,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions CanonicalPayloadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task ExportAsync(
        string filePath,
        SoftwareCatalog catalog,
        DepartmentProfileCatalog profiles,
        AppSettings? settings = null,
        string? note = null,
        string appVersion = "0.9.0-beta",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(profiles);

        var payload = new ConfigurationBundlePayload
        {
            SchemaVersion = "1.0",
            ExportedUtc = DateTimeOffset.UtcNow,
            AppVersion = appVersion,
            Note = note?.Trim() ?? string.Empty,
            SoftwareCatalog = catalog,
            ProfileCatalog = profiles,
            Settings = settings
        };

        var payloadJson = JsonSerializer.Serialize(payload, CanonicalPayloadOptions);
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson));
        var envelope = new ConfigurationBundleEnvelope
        {
            Format = "RolloutBay.ConfigBundle",
            SchemaVersion = "1.0",
            ExportedUtc = payload.ExportedUtc,
            PayloadJson = payloadJson,
            PayloadSha256Hex = Convert.ToHexStringLower(hashBytes)
        };

        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(fs, envelope, WriteOptions, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
            throw;
        }
    }

    public static async Task<BundleImportResult> ImportAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new BundleImportResult(false, null, 0, "Belirtilen yapılandırma paketi bulunamadı.");
        }

        var fi = new FileInfo(filePath);
        if (fi.Length <= 0 || fi.Length > MaxBundleFileBytes)
        {
            return new BundleImportResult(false, null, 0, "Yapılandırma paketi boyutu geçersiz veya 16 MB sınırını aşıyor.");
        }

        ConfigurationBundleEnvelope? envelope;
        try
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            envelope = await JsonSerializer.DeserializeAsync<ConfigurationBundleEnvelope>(fs, ReadOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new BundleImportResult(false, null, 0, $"Yapılandırma paketi okunamadı: {ex.Message}");
        }

        if (envelope is null
            || !string.Equals(envelope.Format, "RolloutBay.ConfigBundle", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(envelope.PayloadJson)
            || string.IsNullOrWhiteSpace(envelope.PayloadSha256Hex))
        {
            return new BundleImportResult(false, null, 0, "Geçersiz RolloutBay yapılandırma paketi biçimi.");
        }

        // The checksum is in the same file, so it finds damage. It says nothing about who made or changed the file.
        var computed = SHA256.HashData(Encoding.UTF8.GetBytes(envelope.PayloadJson));
        if (!ConstantTimeEqualsHex(computed, envelope.PayloadSha256Hex))
        {
            return new BundleImportResult(false, null, 0, "Dosya eksik veya bozuk kopyalanmış: içeriği sağlama toplamıyla (SHA-256) uyuşmuyor.",
                "The file is incomplete or damaged: its content does not match its checksum (SHA-256).");
        }

        ConfigurationBundlePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<ConfigurationBundlePayload>(envelope.PayloadJson, ReadOptions);
        }
        catch (JsonException ex)
        {
            return new BundleImportResult(false, null, 0, $"Paket içeriği ayrıştırılamadı: {ex.Message}");
        }

        if (payload is null)
        {
            return new BundleImportResult(false, null, 0, "Paket içeriği boş.");
        }

        if (payload.SoftwareCatalog?.Packages is null
            || payload.SoftwareCatalog.Packages.Any(p => p?.Source is null || p.Prerequisites is null || p.SilentArguments is null)
            || payload.ProfileCatalog?.Profiles is null
            || payload.ProfileCatalog.Profiles.Any(p => p?.PackageIds is null))
        {
            return new BundleImportResult(
                false,
                null,
                0,
                "Dosyada zorunlu bölümler eksik; RolloutBay'den yeniden dışa aktarın.",
                "Required parts of the file are missing; export it from RolloutBay again.");
        }

        // Validate packages & deduplicate safely
        var validPackages = new Dictionary<string, PackageDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var pkg in payload.SoftwareCatalog.Packages)
        {
            if (FindProblem(pkg) is { } problem) return new BundleImportResult(false, null, 0, problem.Turkish, problem.English);

            validPackages[pkg.Id] = pkg;
        }

        var pkgList = validPackages.Values.ToList();
        try
        {
            _ = DependencyResolver.ResolveExecutionOrder(pkgList, pkgList.Select(p => p.Id));
        }
        catch (Exception ex) when (ex is CircularDependencyException or MissingDependencyException)
        {
            return new BundleImportResult(false, null, 0, $"Bağımlılık grafiği hatası: {ex.Message}");
        }

        // Sanitize profile references so orphaned package IDs never break catalog validation
        var removedOrphans = 0;
        var cleanProfiles = new List<DepartmentProfile>();
        var seenProfileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var profile in payload.ProfileCatalog.Profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Id) || !seenProfileIds.Add(profile.Id))
            {
                continue;
            }

            var keptIds = profile.PackageIds.Where(id => validPackages.ContainsKey(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            removedOrphans += profile.PackageIds.Count - keptIds.Count;

            cleanProfiles.Add(profile.AsStored() with
            {
                Name = string.IsNullOrWhiteSpace(profile.Name) ? profile.Id : profile.Name,
                NameEn = string.IsNullOrWhiteSpace(profile.NameEn) ? profile.Name : profile.NameEn,
                Category = string.IsNullOrWhiteSpace(profile.Category) ? "Genel" : profile.Category,
                Icon = SetIcons.IsKnown(profile.Icon) ? profile.Icon : string.Empty,
                PackageIds = keptIds,
                OptionalPackageIds = []
            });
        }

        if (payload.Settings is not null)
        {
            try
            {
                ConfigurationService.Validate(payload.Settings);
            }
            catch (InvalidOperationException)
            {
                payload.Settings = null;
            }
        }

        var sanitizedPayload = new ConfigurationBundlePayload
        {
            SchemaVersion = payload.SchemaVersion,
            ExportedUtc = payload.ExportedUtc,
            AppVersion = payload.AppVersion,
            Note = payload.Note,
            SoftwareCatalog = new SoftwareCatalog { SchemaVersion = payload.SoftwareCatalog.SchemaVersion, Packages = pkgList },
            ProfileCatalog = new DepartmentProfileCatalog { SchemaVersion = payload.ProfileCatalog.SchemaVersion, Profiles = cleanProfiles },
            Settings = payload.Settings
        };

        return new BundleImportResult(
            Succeeded: true,
            Payload: sanitizedPayload,
            RemovedOrphanReferences: removedOrphans,
            Message: $"{pkgList.Count} yazılım ve {cleanProfiles.Count} departman profili doğrulandı.");
    }

    /// <summary>Why an app from somebody else's file must not be used; null when nothing speaks against it.</summary>
    public static (string Turkish, string English)? FindProblem(PackageDefinition package)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (package.Source is null || package.Prerequisites is null || package.SilentArguments is null
            || package.Prerequisites.Any(string.IsNullOrWhiteSpace) || package.SilentArguments.Any(a => a is null)
            || string.IsNullOrWhiteSpace(package.Id) || string.IsNullOrWhiteSpace(package.DisplayName))
        {
            return ("Pakette geçersiz (boş ID veya ad) yazılım girdisi bulundu.", "The file contains an app without an ID or a name.");
        }

        if (package.TimeoutSeconds is < 30 or > 3600)
        {
            return ($"Yazılım zaman aşımı geçersiz aralıkta: '{package.Id}'.", $"The time limit of '{package.Id}' is out of range.");
        }

        if (!string.IsNullOrWhiteSpace(package.Source.RelativePath)
            && (Path.IsPathRooted(package.Source.RelativePath) || package.Source.RelativePath.Contains("..", StringComparison.Ordinal)))
        {
            return ($"Güvenli olmayan göreli dosya yolu reddedildi: '{package.Source.RelativePath}'.", $"Unsafe relative file path refused: '{package.Source.RelativePath}'.");
        }

        return FileDetectionTarget.IsAllowed(package.Detection)
            ? null
            : ($"'{package.Id}' için algılama dosyası yerel bir sürücüde veya bilinen bir Windows klasöründe değil.",
               $"The detection file of '{package.Id}' is not on a local drive or in a known Windows folder.");
    }

    /// <summary>
    /// Adds what is new. An existing package or set is kept unless the user confirmed its replacement: the bundle does not
    /// prove who made it, and it could quietly exchange a trusted program or add another one to a set in use.
    /// </summary>
    public static BundleMergeResult Merge(
        SoftwareCatalog existingCatalog,
        DepartmentProfileCatalog existingProfiles,
        SoftwareCatalog importedCatalog,
        DepartmentProfileCatalog importedProfiles,
        bool replaceExisting,
        IReadOnlySet<string>? replacePackageIds = null,
        IReadOnlySet<string>? replaceProfileIds = null)
    {
        ArgumentNullException.ThrowIfNull(existingCatalog);
        ArgumentNullException.ThrowIfNull(existingProfiles);
        ArgumentNullException.ThrowIfNull(importedCatalog);
        ArgumentNullException.ThrowIfNull(importedProfiles);

        if (replaceExisting)
        {
            return new BundleMergeResult(
                MergedCatalog: new SoftwareCatalog { SchemaVersion = importedCatalog.SchemaVersion, Packages = importedCatalog.Packages.ToList() },
                MergedProfiles: new DepartmentProfileCatalog { SchemaVersion = importedProfiles.SchemaVersion, Profiles = importedProfiles.Profiles.ToList() },
                AddedPackages: importedCatalog.Packages.Count,
                UpdatedPackages: 0,
                AddedProfiles: importedProfiles.Profiles.Count,
                UpdatedProfiles: 0,
                KeptDifferent: [],
                KeptDifferentSets: []);
        }

        var pkgMap = existingCatalog.Packages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var addedPkgs = 0;
        var updatedPkgs = 0;
        var keptDifferent = new List<BundlePackageDifference>();

        foreach (var pkg in importedCatalog.Packages)
        {
            if (pkgMap.TryGetValue(pkg.Id, out var existing))
            {
                if (replacePackageIds?.Contains(pkg.Id) == true)
                {
                    pkgMap[pkg.Id] = pkg;
                    updatedPkgs++;
                }
                else if (FindDifferences(existing, pkg) is { Count: > 0 } fields)
                {
                    keptDifferent.Add(new BundlePackageDifference(existing.Id, existing.DisplayName, fields));
                }
            }
            else
            {
                pkgMap[pkg.Id] = pkg;
                addedPkgs++;
            }
        }

        var profileMap = existingProfiles.Profiles.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var addedProfs = 0;
        var updatedProfs = 0;
        var keptDifferentSets = new List<BundleSetDifference>();

        foreach (var profile in importedProfiles.Profiles)
        {
            if (profileMap.TryGetValue(profile.Id, out var existing))
            {
                if (replaceProfileIds?.Contains(profile.Id) == true)
                {
                    profileMap[profile.Id] = profile;
                    updatedProfs++;
                }
                else if (FindSetDifferences(existing, profile) is { Count: > 0 } fields)
                {
                    keptDifferentSets.Add(new BundleSetDifference(existing, fields));
                }
            }
            else
            {
                profileMap[profile.Id] = profile;
                addedProfs++;
            }
        }

        return new BundleMergeResult(
            MergedCatalog: new SoftwareCatalog { SchemaVersion = existingCatalog.SchemaVersion, Packages = pkgMap.Values.ToList() },
            MergedProfiles: new DepartmentProfileCatalog { SchemaVersion = existingProfiles.SchemaVersion, Profiles = profileMap.Values.ToList() },
            AddedPackages: addedPkgs,
            UpdatedPackages: updatedPkgs,
            AddedProfiles: addedProfs,
            UpdatedProfiles: updatedProfs,
            KeptDifferent: keptDifferent,
            KeptDifferentSets: keptDifferentSets);
    }

    private static List<string> FindSetDifferences(DepartmentProfile existing, DepartmentProfile imported)
    {
        var fields = new List<string>();
        if (!existing.PackageIds.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(imported.PackageIds)) fields.Add("Settings.BundleField.Apps");
        if (existing.Protection != imported.Protection) fields.Add("Settings.BundleField.Password");
        if (existing.VisibleInLockedMode != imported.VisibleInLockedMode) fields.Add("Settings.BundleField.Visibility");
        if (TextsOf(existing) != TextsOf(imported)) fields.Add("Settings.BundleField.Texts");
        return fields;

        // The import fills empty texts in, so the same set would otherwise look different.
        static (string, string, string, string, string, string, string) TextsOf(DepartmentProfile p) =>
            (p.Name,
             string.IsNullOrWhiteSpace(p.NameEn) ? p.Name : p.NameEn,
             string.IsNullOrWhiteSpace(p.Category) ? "Genel" : p.Category,
             p.Description,
             p.DescriptionEn,
             p.WorkflowNotes,
             SetIcons.IsKnown(p.Icon) ? p.Icon : string.Empty);
    }

    internal static List<string> FindDifferences(PackageDefinition existing, PackageDefinition imported)
    {
        var fields = new List<string>();
        Compare("Type", existing.InstallerType, imported.InstallerType);
        Compare("Hash", Text(existing.Source.Sha256), Text(imported.Source.Sha256));
        Compare("Publisher", Text(existing.Source.ExpectedPublisher), Text(imported.Source.ExpectedPublisher));
        CompareLists("Arguments", existing.SilentArguments, imported.SilentArguments);
        Compare("Source", SourceOf(existing.Source), SourceOf(imported.Source));
        Compare("Detection", DetectionOf(existing.Detection), DetectionOf(imported.Detection));
        Compare("Rights", (existing.Scope, existing.RequiresElevation), (imported.Scope, imported.RequiresElevation));
        CompareLists("Prerequisites", existing.Prerequisites, imported.Prerequisites);
        return fields;

        void Compare<T>(string field, T before, T after)
        {
            if (!EqualityComparer<T>.Default.Equals(before, after)) fields.Add($"Settings.BundleField.{field}");
        }

        void CompareLists(string field, IReadOnlyList<string> before, IReadOnlyList<string> after) =>
            Compare(field, true, before.SequenceEqual(after, StringComparer.Ordinal));

        static string Text(string? value) => value?.Trim().ToUpperInvariant() ?? string.Empty;

        static object SourceOf(PackageSource s) =>
            (Text(s.RelativePath), Text(s.CustomSourceDirectory), s.OfficialDownloadUrl ?? string.Empty, Text(s.WingetId), s.WingetScopeUndeclared);

        static object? DetectionOf(DetectionRule? d) =>
            d is null ? null : (d.Type, d.Target, d.MinVersion ?? string.Empty, Text(d.AppxPackageFamily));
    }

    private static bool ConstantTimeEqualsHex(byte[] computedHash, string expectedHex)
    {
        var trimmed = expectedHex.Trim();
        if (trimmed.Length != 64) return false;
        try
        {
            var expectedBytes = Convert.FromHexString(trimmed);
            return CryptographicOperations.FixedTimeEquals(computedHash, expectedBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
