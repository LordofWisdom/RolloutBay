using System.Security.Cryptography;
using System.Text;
using RolloutBay.Application.Configuration;
using RolloutBay.Domain.Models;

namespace RolloutBay.Application.Deployment;

/// <param name="Root">Folder the relative path must stay inside.</param>
/// <param name="RelativePath">Installer path below <paramref name="Root"/>.</param>
/// <param name="RequiresHashMatch">
/// True when several catalog packages point at this same file, so only a matching hash proves whose it is.
/// </param>
public sealed record InstallerCandidate(string Root, string RelativePath, bool RequiresHashMatch);

/// <summary>
/// Defines where installers are cached and searched, shared by pre-flight, deployment and the catalog screen
/// so they always agree. Every package caches into its own folder because vendors reuse file names.
/// </summary>
public static class InstallerSourceLayout
{
    private const int MaxReadableIdLength = 60;

    public static string GetPackageCacheDirectory(string cacheDirectory, string packageId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);

        // The hash keeps folders distinct after sanitizing and avoids reserved device names such as "con".
        var normalizedId = packageId.Trim().ToLowerInvariant();
        var readable = new string(normalizedId.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').Take(MaxReadableIdLength).ToArray());
        var suffix = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedId)))[..8];
        return Path.Combine(cacheDirectory, $"{readable}-{suffix}");
    }

    /// <summary>
    /// Lists candidate locations in priority order. Shared files that cannot be attributed to the package are omitted.
    /// </summary>
    public static IReadOnlyList<InstallerCandidate> GetOfflineCandidates(
        PackageDefinition package,
        IEnumerable<string> sourceRoots,
        string? cacheDirectory,
        IReadOnlyList<PackageDefinition> catalogPackages)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(sourceRoots);
        ArgumentNullException.ThrowIfNull(catalogPackages);

        var relativePath = package.Source.RelativePath;
        if (!package.Source.OfflineSupported || string.IsNullOrWhiteSpace(relativePath))
        {
            return [];
        }

        var candidates = new List<InstallerCandidate>();
        if (!string.IsNullOrWhiteSpace(package.Source.CustomSourceDirectory))
        {
            candidates.Add(new InstallerCandidate(package.Source.CustomSourceDirectory, relativePath, RequiresHashMatch: false));
        }

        var pathIsShared = IsSharedWithAnotherPackage(package, catalogPackages, p => NormalizeSeparators(p.Source.RelativePath));
        candidates.AddRange(sourceRoots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => new InstallerCandidate(root, relativePath, pathIsShared)));

        var fileName = Path.GetFileName(relativePath);
        if (!string.IsNullOrWhiteSpace(cacheDirectory) && !string.IsNullOrWhiteSpace(fileName))
        {
            candidates.Add(new InstallerCandidate(GetPackageCacheDirectory(cacheDirectory, package.Id), fileName, RequiresHashMatch: false));

            // Files placed directly in the cache folder by hand or by earlier versions.
            var nameIsShared = IsSharedWithAnotherPackage(package, catalogPackages, p => Path.GetFileName(p.Source.RelativePath));
            candidates.Add(new InstallerCandidate(cacheDirectory, fileName, nameIsShared));
        }

        return candidates
            .Where(c => !c.RequiresHashMatch || !string.IsNullOrWhiteSpace(package.Source.Sha256))
            .ToList();
    }

    /// <summary>The installer files of this package that exist in the configured folders, in priority order.</summary>
    public static IReadOnlyList<InstallerCandidate> FindOfflineFiles(
        PackageDefinition package, AppSettings settings, IReadOnlyList<PackageDefinition> catalogPackages)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var roots = settings.SourceLocations
            .Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Path))
            .OrderBy(s => s.Priority)
            .Select(s => s.Path);
        return GetOfflineCandidates(package, roots, settings.LocalCacheDirectory, catalogPackages)
            .Where(c => TryFileExistsUnderRoot(c.Root, c.RelativePath))
            .ToList();
    }

    private static bool TryFileExistsUnderRoot(string rootPath, string relativePath)
    {
        if (Path.IsPathRooted(relativePath) || relativePath.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var fullRoot = Path.GetFullPath(rootPath);
            var combined = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
            var normalizedRoot = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
            return combined.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(combined);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsSharedWithAnotherPackage(
        PackageDefinition package,
        IReadOnlyList<PackageDefinition> catalogPackages,
        Func<PackageDefinition, string?> keySelector)
    {
        var key = keySelector(package);
        return catalogPackages.Any(other =>
            !string.Equals(other.Id, package.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(keySelector(other), key, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeSeparators(string path) => path.Replace('/', '\\');
}
