using System.Diagnostics;
using System.Text.RegularExpressions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Security;

namespace RolloutBay.Infrastructure.Sources;

public enum FolderImportMode
{
    /// <summary>
    /// Reference installers directly from their current folder without duplicating files.
    /// </summary>
    UseExistingLocation = 0,

    /// <summary>
    /// Copy installers atomically into a target repository folder (e.g. local installers/ directory).
    /// </summary>
    CopyToTargetFolder = 1
}

public sealed record DiscoveredLocalInstaller(
    string FullPath,
    string SourceFolder,
    string RelativePath,
    string FileName,
    string SuggestedId,
    string DisplayName,
    string Vendor,
    string Version,
    string Category,
    InstallerType InstallerType,
    string SuggestedSilentArgs,
    long SizeBytes,
    string? Sha256Hex);

/// <summary>
/// Scans a user-chosen local folder (e.g. Desktop setup folder or USB/network folder)
/// and extracts rich package metadata (ProductName, CompanyName, FileVersion, silent arguments,
/// and optional SHA-256) automatically so operators can batch-import installers in one click.
/// </summary>
public static partial class LocalFolderImportService
{
    public const int MaxFiles = 500;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe",
        ".msi",
        ".msix",
        ".msixbundle",
        ".ps1"
    };

    [GeneratedRegex(@"[\._\-\s]+v?(\d+\.\d+(?:\.\d+){0,2})", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex VersionFromFileNameRegex();

    [GeneratedRegex(@"(?i)(?:setup|installer|install|x64|x86|amd64|arm64|win64|win32|enterprise|standalone|offline|full|en-us|tr-tr)", RegexOptions.CultureInvariant)]
    private static partial Regex InstallerNoiseRegex();

    public static async Task<IReadOnlyList<DiscoveredLocalInstaller>> ScanFolderAsync(
        string folderPath,
        bool includeSubfolders = true,
        bool computeSha256 = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return [];
        }

        var fullRoot = Path.GetFullPath(folderPath.Trim());
        var results = new List<DiscoveredLocalInstaller>();
        var verifier = computeSha256 ? new Sha256IntegrityVerifier() : null;

        var searchOption = includeSubfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = EnumerateSafe(fullRoot, searchOption);

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var ext = Path.GetExtension(file);
            if (!SupportedExtensions.Contains(ext))
            {
                continue;
            }

            if (await DescribeAsync(fullRoot, file, verifier, cancellationToken).ConfigureAwait(false) is { } item)
            {
                results.Add(item);
            }

            if (results.Count >= MaxFiles)
            {
                break;
            }
        }

        return GiveDistinctNames(results).OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task<DiscoveredLocalInstaller?> DescribeAsync(
        string root,
        string file,
        Sha256IntegrityVerifier? verifier,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length == 0 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            var type = MapInstallerType(info.Extension);
            var (displayName, vendor, version) = ExtractMetadata(file, info.Name);
            return new DiscoveredLocalInstaller(
                FullPath: file,
                SourceFolder: root,
                RelativePath: Path.GetRelativePath(root, file),
                FileName: info.Name,
                SuggestedId: BuildSafeId(displayName, info.Name),
                DisplayName: displayName,
                Vendor: vendor,
                Version: version,
                Category: GuessCategory(displayName, vendor, info.Name),
                InstallerType: type,
                SuggestedSilentArgs: GuessSilentArguments(type, displayName, vendor, info.Name),
                SizeBytes: info.Length,
                Sha256Hex: verifier is null ? null : await verifier.ComputeSha256Async(file, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Locked, or on a share that is gone: it could not be installed either.
            return null;
        }
    }

    // The id follows from the name, so two files of one product (x64 and x86, for example) would replace each other.
    private static IEnumerable<DiscoveredLocalInstaller> GiveDistinctNames(IReadOnlyList<DiscoveredLocalInstaller> items)
    {
        var shared = items.GroupBy(i => i.SuggestedId, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return items.Select(item =>
        {
            if (!shared.Contains(item.SuggestedId))
            {
                return item;
            }

            var name = $"{item.DisplayName} ({Path.ChangeExtension(item.RelativePath, null)})";
            return item with { DisplayName = name, SuggestedId = BuildSafeId(name, item.FileName) };
        });
    }

    /// <summary>
    /// Converts a discovered (and optionally operator-edited) installer into a PackageDefinition.
    /// When CopyToTargetFolder is requested, copies atomically using a .part temporary file.
    /// Manual/local imported packages strictly default to AllowOnlineUpdateCheck = false.
    /// </summary>
    public static async Task<PackageDefinition> BuildPackageAsync(
        DiscoveredLocalInstaller item,
        string displayName,
        string vendor,
        string version,
        string category,
        string silentArgsText,
        FolderImportMode importMode,
        string? targetCopyDirectory,
        PackageOrigin origin = PackageOrigin.ManualLocal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        // Later changes to the file, for example on a network share, must not reach a computer unnoticed.
        var sha256 = item.Sha256Hex
            ?? await new Sha256IntegrityVerifier().ComputeSha256Async(item.FullPath, cancellationToken).ConfigureAwait(false);

        var cleanName = string.IsNullOrWhiteSpace(displayName) ? item.DisplayName : displayName.Trim();
        var packageId = BuildSafeId(cleanName, item.FileName);
        var finalRelativePath = item.RelativePath;
        string? customSourceDir = item.SourceFolder;

        if (importMode == FolderImportMode.CopyToTargetFolder)
        {
            if (string.IsNullOrWhiteSpace(targetCopyDirectory))
            {
                throw new InvalidOperationException("Target copy directory must be specified.");
            }

            var fullTargetDir = Path.GetFullPath(targetCopyDirectory);
            Directory.CreateDirectory(fullTargetDir);

            // Preserve clean filename safely under target directory (prevent traversal).
            var safeFileName = Path.GetFileName(item.FileName);
            var destination = PathGuard.ResolveSafePath(fullTargetDir, safeFileName);
            var isInPlace = string.Equals(Path.GetFullPath(item.FullPath), destination, StringComparison.OrdinalIgnoreCase);
            var isAlreadyCopied = !isInPlace && await HasHashAsync(destination, sha256, cancellationToken).ConfigureAwait(false);
            if (!isInPlace && !isAlreadyCopied && File.Exists(destination))
            {
                // Many installers are called setup.exe; the file that is already there may belong to another app.
                var ownFolder = PathGuard.ResolveSafePath(fullTargetDir, packageId);
                Directory.CreateDirectory(ownFolder);
                destination = PathGuard.ResolveSafePath(ownFolder, safeFileName);
                isAlreadyCopied = await HasHashAsync(destination, sha256, cancellationToken).ConfigureAwait(false);
            }

            var partPath = destination + ".part";
            if (!isInPlace && !isAlreadyCopied)
            {
                try
                {
                    await using (var src = new FileStream(item.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true))
                    await using (var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072, useAsync: true))
                    {
                        await src.CopyToAsync(dst, cancellationToken).ConfigureAwait(false);
                    }

                    File.Move(partPath, destination, overwrite: true);
                }
                catch
                {
                    if (File.Exists(partPath))
                    {
                        try { File.Delete(partPath); } catch (IOException) { }
                    }

                    throw;
                }
            }

            finalRelativePath = Path.GetRelativePath(fullTargetDir, destination);
            customSourceDir = fullTargetDir;
        }

        var args = ParseSilentArguments(silentArgsText, item.InstallerType);
        var lookupName = InstalledSoftwareDetector.NormalizeDisplayNameForLookup(cleanName);
        var appxFamily = item.InstallerType == InstallerType.MsixBundle
            ? AppxManifestReader.TryReadFamily(item.FullPath)
            : null;
        var detection = appxFamily is not null
            ? new DetectionRule { Type = DetectionType.AppxPackageFamily, Target = appxFamily }
            : !string.IsNullOrWhiteSpace(lookupName)
            ? new DetectionRule
            {
                Type = item.InstallerType == InstallerType.MsixBundle
                    ? DetectionType.AppxPackageFamily
                    : DetectionType.RegistryUninstall,
                Target = lookupName + "*"
            }
            : null;

        return new PackageDefinition
        {
            Id = packageId,
            DisplayName = cleanName,
            Vendor = string.IsNullOrWhiteSpace(vendor) ? "Yerel Kurulum" : vendor.Trim(),
            Version = string.IsNullOrWhiteSpace(version) ? "1.0" : version.Trim(),
            Category = string.IsNullOrWhiteSpace(category) ? "Yerel Yazılımlar" : category.Trim(),
            Architectures = ["x64"],
            MinOsBuild = 19041,
            InstallerType = item.InstallerType,
            Scope = InstallScope.PerMachine,
            RequiresElevation = true,
            SilentArguments = args,
            Prerequisites = [],
            TimeoutSeconds = 600,
            SuccessExitCodes = [0],
            RebootRequiredExitCodes = [3010],
            Detection = detection,
            Source = new PackageSource
            {
                RelativePath = finalRelativePath,
                CustomSourceDirectory = customSourceDir,
                Sha256 = sha256,
                OfflineSupported = true,
                OnlineSupported = false,
                Origin = origin,
                AllowOnlineUpdateCheck = false, // Strictly OFF unless operator explicitly enables!
                UpdatePolicy = UpdatePolicy.ManualOnly
            }
        };
    }

    private static async Task<bool> HasHashAsync(string file, string sha256, CancellationToken cancellationToken) =>
        File.Exists(file) && await new Sha256IntegrityVerifier().VerifySha256Async(file, sha256, cancellationToken).ConfigureAwait(false);

    public static (string DisplayName, string Vendor, string Version) ExtractMetadata(string filePath, string fileName)
    {
        string? productName = null;
        string? companyName = null;
        string? productVersion = null;

        if (string.Equals(Path.GetExtension(fileName), ".msi", StringComparison.OrdinalIgnoreCase))
        {
            var msi = MsiProperties.Read(filePath);
            productName = CleanMetadataField(msi.ProductName);
            companyName = CleanMetadataField(msi.Manufacturer);
            productVersion = CleanMetadataField(msi.ProductVersion);
        }

        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(filePath);
            productName ??= CleanMetadataField(fvi.ProductName) ?? CleanMetadataField(fvi.FileDescription);
            companyName ??= CleanMetadataField(fvi.CompanyName);
            productVersion ??= CleanMetadataField(fvi.ProductVersion) ?? CleanMetadataField(fvi.FileVersion);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException)
        {
            // Fall back to filename heuristics below.
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(productVersion))
        {
            var versionMatch = VersionFromFileNameRegex().Match(stem);
            if (versionMatch.Success)
            {
                productVersion = versionMatch.Groups[1].Value;
            }
        }

        if (string.IsNullOrWhiteSpace(productName))
        {
            var cleaned = VersionFromFileNameRegex().Replace(stem, string.Empty);
            cleaned = InstallerNoiseRegex().Replace(cleaned, " ");
            cleaned = cleaned.Replace('_', ' ').Replace('-', ' ').Replace('.', ' ');
            cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
            productName = string.IsNullOrWhiteSpace(cleaned) ? stem : cleaned;
        }

        if (string.IsNullOrWhiteSpace(companyName))
        {
            companyName = "Yerel / Kurum İçi";
        }

        if (string.IsNullOrWhiteSpace(productVersion))
        {
            productVersion = "Yerel";
        }
        else if (productVersion.Length > 24)
        {
            // Keep clean semver prefix if FileVersionInfo includes commit hash/extra text.
            var firstToken = productVersion.Split([' ', '+', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(firstToken))
            {
                productVersion = firstToken;
            }
        }

        return (productName, companyName, productVersion);
    }

    public static string GuessSilentArguments(InstallerType type, string displayName, string vendor, string fileName)
    {
        if (type == InstallerType.Msi)
        {
            return "/qn /norestart";
        }

        if (type == InstallerType.MsixBundle)
        {
            return string.Empty;
        }

        if (type == InstallerType.PowerShellScript)
        {
            return "-NoProfile -ExecutionPolicy Bypass";
        }

        var combined = $"{displayName} {vendor} {fileName}";
        if (combined.Contains("7-zip", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("7z", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("notepad++", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("npp", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("vlc", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("firefox", StringComparison.OrdinalIgnoreCase))
        {
            return "/S";
        }

        if (combined.Contains("vc_redist", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("visual c++", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("dotnet", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("desktop-runtime", StringComparison.OrdinalIgnoreCase))
        {
            return "/install /quiet /norestart";
        }

        if (combined.Contains("vscode", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("git-", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("inno", StringComparison.OrdinalIgnoreCase))
        {
            return "/VERYSILENT /NORESTART";
        }

        if (combined.Contains("adobe", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("acrobat", StringComparison.OrdinalIgnoreCase))
        {
            return "/sAll /rs /rps /msi EULA_ACCEPT=YES";
        }

        return "/S";
    }

    public static string GuessCategory(string displayName, string vendor, string fileName)
    {
        var text = $"{displayName} {vendor} {fileName}";
        if (text.Contains("chrome", StringComparison.OrdinalIgnoreCase)
            || text.Contains("firefox", StringComparison.OrdinalIgnoreCase)
            || text.Contains("edge", StringComparison.OrdinalIgnoreCase)
            || text.Contains("brave", StringComparison.OrdinalIgnoreCase))
        {
            return "Tarayıcı";
        }

        if (text.Contains("office", StringComparison.OrdinalIgnoreCase)
            || text.Contains("libreoffice", StringComparison.OrdinalIgnoreCase)
            || text.Contains("word", StringComparison.OrdinalIgnoreCase)
            || text.Contains("excel", StringComparison.OrdinalIgnoreCase))
        {
            return "Ofis & Üretkenlik";
        }

        if (text.Contains("acrobat", StringComparison.OrdinalIgnoreCase)
            || text.Contains("pdf", StringComparison.OrdinalIgnoreCase)
            || text.Contains("foxit", StringComparison.OrdinalIgnoreCase))
        {
            return "PDF & Belge";
        }

        if (text.Contains("7-zip", StringComparison.OrdinalIgnoreCase)
            || text.Contains("7z", StringComparison.OrdinalIgnoreCase)
            || text.Contains("winrar", StringComparison.OrdinalIgnoreCase)
            || text.Contains("peazip", StringComparison.OrdinalIgnoreCase))
        {
            return "Arşivleme & Yardımcı";
        }

        if (text.Contains("teams", StringComparison.OrdinalIgnoreCase)
            || text.Contains("zoom", StringComparison.OrdinalIgnoreCase)
            || text.Contains("slack", StringComparison.OrdinalIgnoreCase)
            || text.Contains("webex", StringComparison.OrdinalIgnoreCase))
        {
            return "İletişim & Toplantı";
        }

        if (text.Contains("visual c++", StringComparison.OrdinalIgnoreCase)
            || text.Contains("vc_redist", StringComparison.OrdinalIgnoreCase)
            || text.Contains(".net", StringComparison.OrdinalIgnoreCase)
            || text.Contains("dotnet", StringComparison.OrdinalIgnoreCase)
            || text.Contains("java", StringComparison.OrdinalIgnoreCase))
        {
            return "Sistem Çalışma Zamanı";
        }

        if (text.Contains("vpn", StringComparison.OrdinalIgnoreCase)
            || text.Contains("forti", StringComparison.OrdinalIgnoreCase)
            || text.Contains("anyconnect", StringComparison.OrdinalIgnoreCase)
            || text.Contains("putty", StringComparison.OrdinalIgnoreCase)
            || text.Contains("wireshark", StringComparison.OrdinalIgnoreCase))
        {
            return "Ağ & Güvenlik";
        }

        return "Yerel Yazılımlar";
    }

    private static string[] ParseSilentArguments(string text, InstallerType type)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return type == InstallerType.Msi ? ["/qn", "/norestart"] : [];
        }

        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string? CleanMetadataField(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= 1 ? null : trimmed;
    }

    private static InstallerType MapInstallerType(string ext) =>
        ext.ToLowerInvariant() switch
        {
            ".msi" => InstallerType.Msi,
            ".msix" or ".msixbundle" => InstallerType.MsixBundle,
            ".ps1" => InstallerType.PowerShellScript,
            _ => InstallerType.ExeCustom
        };

    private static string BuildSafeId(string displayName, string fileName)
    {
        var raw = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileNameWithoutExtension(fileName) : displayName;
        var chars = raw.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();
        var collapsed = Regex.Replace(new string(chars), "-+", "-").Trim('-');
        return string.IsNullOrWhiteSpace(collapsed) ? $"local-{Guid.NewGuid():N}"[..14] : collapsed;
    }

    private static IEnumerable<string> EnumerateSafe(string root, SearchOption option)
    {
        var pending = new Stack<(string Dir, int Depth)>();
        pending.Push((root, 0));
        var maxDepth = option == SearchOption.AllDirectories ? 3 : 0;

        while (pending.Count > 0)
        {
            var (current, depth) = pending.Pop();
            string[] files;
            try
            {
                files = Directory.GetFiles(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var f in files)
            {
                yield return f;
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            string[] dirs;
            try
            {
                dirs = Directory.GetDirectories(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var d in dirs)
            {
                try
                {
                    if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                pending.Push((d, depth + 1));
            }
        }
    }
}
