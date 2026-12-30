using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Execution;

namespace RolloutBay.Infrastructure.Detection;

public sealed record InstalledApplicationRecord(
    string DisplayName,
    string? DisplayVersion,
    string? Publisher,
    string? QuietUninstallString,
    string? UninstallString,
    bool IsWindowsInstaller,
    string? ProductCode,
    bool IsPerUser,
    string? AppxPackageFullName = null,
    string? RegistryKey = null)
{
    /// <summary>
    /// Names exactly one installed app, so that the app the person confirmed is the one that is removed.
    /// Two users can have different versions of an MSIX app, so its family is used.
    /// </summary>
    public string? Identity => AppxPackageFullName is null ? RegistryKey : AppxPackageFinder.FamilyOf(AppxPackageFullName);

    private static readonly Regex OfficeLanguageKey = new(
        @"^(HKEY_LOCAL_MACHINE\\SOFTWARE\\(?:WOW6432Node\\)?Microsoft\\Windows\\CurrentVersion\\Uninstall\\[A-Za-z0-9]+(?:Retail|Volume)) - [a-z]{2,3}(?:-[a-z0-9]+)+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Office registers every language of one product on its own ("O365ProPlusRetail - tr-tr"). Whoever removes Office means all of
    /// them. Only machine-wide registrations count, because only administrators can write those.
    /// </summary>
    public string? OfficeProduct => OfficeProductOf(RegistryKey);

    public static string? OfficeProductOf(string? registryKey) =>
        registryKey is not null && OfficeLanguageKey.Match(registryKey) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>An MSIX package only has a technical name, so the name from the catalog is shown for it.</summary>
    public string NameForUser(PackageDefinition package) => AppxPackageFullName is null ? DisplayName : package.DisplayName;
}

/// <summary>
/// Detects installed Windows applications via Registry Uninstall keys (HKLM/HKCU/WOW6432Node),
/// MSI ProductCode queries, Appx PackageFamilyName registry stores, and file version checks,
/// and resolves verified Registry Uninstall metadata for safe in-app uninstallation.
/// </summary>
public sealed class InstalledSoftwareDetector : IInstalledSoftwareDetector
{
    private const int InstallStateDefault = 5;
    private const uint ErrorSuccess = 0;
    private const uint ErrorNoMoreItems = 259;
    private const uint ErrorUnknownProduct = 1605;
    private const uint MsiContextMachine = 4;
    private const uint MsiContextAll = 7;

    private static readonly Regex ProductCodeGuidPattern = new(
        @"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly bool _runsAsAdministrator;

    /// <param name="runsAsAdministrator">
    /// True in the Worker: it may run under another account than the person at the computer, so an MSIX app
    /// that only its own account has does not count as installed for everyone.
    /// </param>
    public InstalledSoftwareDetector(bool runsAsAdministrator = false)
    {
        _runsAsAdministrator = runsAsAdministrator;
    }

    public static bool IsMissingForOtherUsers(PackageDefinition package, InstalledApplicationRecord? record)
    {
        ArgumentNullException.ThrowIfNull(package);
        return package.Scope == InstallScope.PerMachine && record is { IsPerUser: true, AppxPackageFullName: not null };
    }

    public SoftwareDetectionResult Detect(DetectionRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        if (string.IsNullOrWhiteSpace(rule.Target))
        {
            return new SoftwareDetectionResult(false, null, "Detection target is empty.");
        }

        return rule.Type switch
        {
            DetectionType.RegistryUninstall => DetectByRegistryUninstall(rule.Target, rule.MinVersion),
            DetectionType.MsiProductCode => DetectByMsiProductCode(rule.Target, rule.MinVersion),
            DetectionType.AppxPackageFamily => DetectByAppxPackageFamily(rule.Target, rule.MinVersion),
            DetectionType.FileVersion => DetectByFileVersion(rule.Target, rule.MinVersion),
            _ => new SoftwareDetectionResult(false, null, $"Unsupported detection type: '{rule.Type}'.")
        };
    }

    public SoftwareDetectionResult DetectPackage(PackageDefinition package)
    {
        ArgumentNullException.ThrowIfNull(package);
        var rule = CurrentRule(package);

        if (_runsAsAdministrator && IsMissingForOtherUsers(package, FindInstalledApplicationByPackage(package)))
        {
            return new SoftwareDetectionResult(false, null, $"Application '{package.DisplayName}' is installed only for the administrator account.");
        }

        if (rule is not null)
        {
            var direct = Detect(rule);
            if (direct.IsInstalled)
            {
                return direct;
            }

            if (!string.IsNullOrWhiteSpace(rule.AppxPackageFamily))
            {
                var appx = DetectByAppxPackageFamily(rule.AppxPackageFamily, rule.MinVersion);
                if (appx.IsInstalled)
                {
                    return appx;
                }
            }
        }

        var fallback = FindInstalledApplicationByPackage(package);
        if (fallback is not null)
        {
            // The name search knows no version: an app that is too old still has to be installed.
            if (!IsRequiredVersion(rule, fallback.DisplayVersion))
            {
                return new SoftwareDetectionResult(
                    false,
                    fallback.DisplayVersion,
                    $"'{fallback.DisplayName}' version '{fallback.DisplayVersion ?? "unknown"}' is below minimum '{rule?.MinVersion}'.");
            }

            return new SoftwareDetectionResult(
                IsInstalled: true,
                DetectedVersion: fallback.DisplayVersion,
                Message: $"Detected '{fallback.DisplayName}' (version: {fallback.DisplayVersion ?? "unknown"}) in Registry.");
        }

        return new SoftwareDetectionResult(false, null, $"Application '{package.DisplayName}' is not installed.");
    }

    public static InstalledApplicationRecord? FindInstalledApplication(DetectionRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(rule.Target))
        {
            return null;
        }

        return rule.Type switch
        {
            DetectionType.RegistryUninstall => FindRegistryUninstallRecord(rule.Target, rule.MinVersion),
            DetectionType.MsiProductCode => FindRegistryUninstallByProductCode(rule.Target),
            DetectionType.AppxPackageFamily => FindAppxRecord(rule.Target, rule.MinVersion),
            _ => null
        };
    }

    /// <summary>Apps that were saved with a pattern from an older catalog use the corrected one.</summary>
    public static DetectionRule? CurrentRule(PackageDefinition package)
    {
        ArgumentNullException.ThrowIfNull(package);
        var target = (package.Source?.WingetId, package.Detection?.Target) switch
        {
            // The old pattern also found GitHub CLI and GitHub Desktop.
            ("Git.Git", "Git*") => "Git",
            ("Microsoft.Office", "Microsoft 365*") => "Microsoft 365*|Kurumlar için Microsoft 365*",
            _ => null
        };
        return target is null || package.Detection is not { } saved
            ? package.Detection
            : new DetectionRule { Type = saved.Type, Target = target, MinVersion = saved.MinVersion, AppxPackageFamily = saved.AppxPackageFamily };
    }

    public static InstalledApplicationRecord? FindInstalledApplicationByPackage(PackageDefinition package)
    {
        ArgumentNullException.ThrowIfNull(package);
        var rule = CurrentRule(package);
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        if (rule is not null)
        {
            var byRule = rule.Type == DetectionType.RegistryUninstall && !string.IsNullOrWhiteSpace(rule.Target)
                ? FindRegistryUninstallRecord(rule.Target, rule.MinVersion, appName: NormalizeDisplayNameForLookup(package.DisplayName))
                : FindInstalledApplication(rule);
            if (byRule is not null)
            {
                return byRule;
            }

            if (!string.IsNullOrWhiteSpace(rule.AppxPackageFamily)
                && FindAppxRecord(rule.AppxPackageFamily, rule.MinVersion) is { } appx)
            {
                return appx;
            }

            // If detection target had no wildcard (legacy catalog entry), retry with trailing wildcard.
            if (rule.Type == DetectionType.RegistryUninstall
                && !rule.Target.Contains('*', StringComparison.Ordinal))
            {
                var wildcardRetry = FindRegistryUninstallRecord(rule.Target, rule.MinVersion, wholeWords: true);
                if (wildcardRetry is not null)
                {
                    return wildcardRetry;
                }
            }
        }

        var cleanName = NormalizeDisplayNameForLookup(package.DisplayName);
        if (!string.IsNullOrWhiteSpace(cleanName))
        {
            return FindRegistryUninstallRecord(cleanName, minVersion: null, wholeWords: true);
        }

        return null;
    }

    public static string NormalizeDisplayNameForLookup(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return string.Empty;
        }

        var cleaned = Regex.Replace(displayName, @"\s*\[[^\]]+\]", string.Empty, RegexOptions.CultureInvariant);
        cleaned = Regex.Replace(cleaned, @"\s*\([^)]*(?:x64|x86|64-bit|32-bit|MSI|MSIX|MUI|EXE)[^)]*\)", string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        cleaned = Regex.Replace(cleaned, @"\s+Enterprise\b", string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        cleaned = Regex.Replace(cleaned, @"\s+ESR\b", string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return cleaned.Trim();
    }

    public static bool IsRequiredVersion(DetectionRule? rule, string? detectedVersion) =>
        IsVersionSatisfied(detectedVersion, rule?.MinVersion);

    public static bool IsVersionSatisfied(string? detectedVersion, string? minVersion)
    {
        if (string.IsNullOrWhiteSpace(minVersion))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(detectedVersion))
        {
            return false;
        }

        if (TryParseNormalizedVersion(detectedVersion, out var actual)
            && TryParseNormalizedVersion(minVersion, out var required))
        {
            return actual >= required;
        }

        return string.Compare(detectedVersion.Trim(), minVersion.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>"|" separates several names of one app: Office is registered under a translated name.</summary>
    public static bool MatchesWildcard(string candidate, string pattern)
    {
        var names = pattern.Split('|').Select(p => Regex.Escape(p).Replace("\\*", ".*", StringComparison.Ordinal));
        var regexPattern = "^(?:" + string.Join('|', names) + ")$";
        // The pattern comes from the catalog; without backtracking, many wildcards cannot block the search.
        return Regex.IsMatch(candidate, regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }

    /// <summary>"Git" finds "Git version 2" but not "GitHub CLI", which is another application.</summary>
    public static bool StartsWithName(string candidate, string name) =>
        candidate.StartsWith(name, StringComparison.OrdinalIgnoreCase)
        && (candidate.Length == name.Length || name.Length == 0 || !char.IsLetter(name[^1]) || !char.IsLetter(candidate[name.Length]));

    /// <summary>
    /// Several installed apps can match "Zoom*". The one with the name from the catalog wins, then the shortest name:
    /// "Microsoft Edge*" means the browser and not its WebView2 runtime.
    /// </summary>
    public static bool IsCloserName(string candidate, string other, string? appName)
    {
        var candidateFits = !string.IsNullOrEmpty(appName) && StartsWithName(candidate, appName);
        var otherFits = !string.IsNullOrEmpty(appName) && StartsWithName(other, appName);
        return candidateFits != otherFits ? candidateFits : candidate.Length < other.Length;
    }

    private static SoftwareDetectionResult DetectByRegistryUninstall(string targetPattern, string? minVersion)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new SoftwareDetectionResult(false, null, "Registry detection is only supported on Windows.");
        }

        var record = FindRegistryUninstallRecord(targetPattern, minVersion)
            ?? (targetPattern.Contains('*', StringComparison.Ordinal) ? null : FindRegistryUninstallRecord(targetPattern, minVersion, wholeWords: true));
        if (record is not null)
        {
            return new SoftwareDetectionResult(
                IsInstalled: true,
                DetectedVersion: record.DisplayVersion,
                Message: $"Detected '{record.DisplayName}' (version: {record.DisplayVersion ?? "unknown"}) in Registry.");
        }

        return new SoftwareDetectionResult(false, null, $"Registry Uninstall entry matching '{targetPattern}' not found.");
    }

    private static InstalledApplicationRecord? FindRegistryUninstallRecord(string targetPattern, string? minVersion, bool wholeWords = false, string? appName = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var roots = new (RegistryKey Hive, string SubKey, bool IsPerUser)[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", false),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", false),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", true)
        };

        InstalledApplicationRecord? closest = null;
        foreach (var (hive, subKeyPath, isPerUser) in roots)
        {
            if (isPerUser && closest is not null)
            {
                // Every program can write into the user's part; it must not hide an app that is installed for everyone.
                break;
            }

            using var uninstallKey = hive.OpenSubKey(subKeyPath);
            if (uninstallKey is null)
            {
                continue;
            }

            foreach (var subKeyName in uninstallKey.GetSubKeyNames())
            {
                using var appKey = uninstallKey.OpenSubKey(subKeyName);
                if (appKey is null)
                {
                    continue;
                }

                var systemComponent = appKey.GetValue("SystemComponent");
                if (systemComponent is int sc && sc == 1)
                {
                    continue;
                }

                var displayName = appKey.GetValue("DisplayName") as string;
                if (string.IsNullOrWhiteSpace(displayName) || !(wholeWords ? StartsWithName(displayName, targetPattern) : MatchesWildcard(displayName, targetPattern)))
                {
                    continue;
                }

                var displayVersion = appKey.GetValue("DisplayVersion") as string;
                if (!IsVersionSatisfied(displayVersion, minVersion))
                {
                    continue;
                }

                var publisher = appKey.GetValue("Publisher") as string;
                var quietUninstall = appKey.GetValue("QuietUninstallString", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                var uninstall = appKey.GetValue("UninstallString", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                var isMsi = appKey.GetValue("WindowsInstaller") is int wi && wi == 1;
                var productCode = ProductCodeGuidPattern.IsMatch(subKeyName) ? subKeyName : null;

                if (closest is not null && !IsCloserName(displayName, closest.DisplayName, appName))
                {
                    continue;
                }

                closest = new InstalledApplicationRecord(
                    DisplayName: displayName,
                    DisplayVersion: displayVersion,
                    Publisher: publisher,
                    QuietUninstallString: quietUninstall,
                    UninstallString: uninstall,
                    IsWindowsInstaller: isMsi,
                    ProductCode: productCode,
                    IsPerUser: isPerUser || (productCode is not null && IsMsiInstalledPerUser(productCode)),
                    RegistryKey: appKey.Name);
            }
        }

        return closest;
    }

    private static InstalledApplicationRecord? FindRegistryUninstallByProductCode(string productCode)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var trimmed = productCode.Trim();
        var state = MsiQueryProductStateW(trimmed);
        if (state != InstallStateDefault)
        {
            return null;
        }

        var version = QueryMsiVersionString(trimmed);
        return new InstalledApplicationRecord(
            DisplayName: trimmed,
            DisplayVersion: version,
            Publisher: null,
            QuietUninstallString: null,
            UninstallString: $"msiexec.exe /x {trimmed}",
            IsWindowsInstaller: true,
            ProductCode: trimmed,
            IsPerUser: IsMsiInstalledPerUser(trimmed),
            RegistryKey: trimmed.ToUpperInvariant());
    }

    private static bool IsMsiInstalledPerUser(string productCode) => HasUserContext(index =>
    {
        var error = MsiEnumProductsExW(productCode, null, MsiContextAll, index, null, out var context, null, IntPtr.Zero);
        return (error, context);
    });

    /// <summary>
    /// msiexec prefers the copy of the user when a product is installed for the user and for the computer, and the user can
    /// change the files of that copy. A context that cannot be read therefore counts as the user's as well.
    /// </summary>
    public static bool HasUserContext(Func<uint, (uint Error, uint Context)> enumerate)
    {
        ArgumentNullException.ThrowIfNull(enumerate);
        for (uint index = 0; ; index++)
        {
            var (error, context) = enumerate(index);
            if (error is ErrorNoMoreItems or ErrorUnknownProduct) return false;
            if (error != ErrorSuccess || context != MsiContextMachine) return true;
        }
    }

    private static SoftwareDetectionResult DetectByMsiProductCode(string productCode, string? minVersion)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new SoftwareDetectionResult(false, null, "MSI detection is only supported on Windows.");
        }

        var state = MsiQueryProductStateW(productCode.Trim());
        if (state != InstallStateDefault)
        {
            return new SoftwareDetectionResult(false, null, $"MSI ProductCode '{productCode}' is not installed (state: {state}).");
        }

        var version = QueryMsiVersionString(productCode.Trim());
        if (!IsVersionSatisfied(version, minVersion))
        {
            return new SoftwareDetectionResult(
                IsInstalled: false,
                DetectedVersion: version,
                Message: $"MSI ProductCode '{productCode}' version '{version ?? "unknown"}' is below minimum '{minVersion}'.");
        }

        return new SoftwareDetectionResult(
            IsInstalled: true,
            DetectedVersion: version,
            Message: $"Detected MSI ProductCode '{productCode}' (version: {version ?? "unknown"}).");
    }

    private static SoftwareDetectionResult DetectByAppxPackageFamily(string packageFamilyName, string? minVersion)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new SoftwareDetectionResult(false, null, "Appx detection is only supported on Windows.");
        }

        var record = FindAppxRecord(packageFamilyName, minVersion);
        if (record is not null)
        {
            return new SoftwareDetectionResult(
                IsInstalled: true,
                DetectedVersion: record.DisplayVersion,
                Message: $"Detected Appx package '{record.AppxPackageFullName}'.");
        }

        return new SoftwareDetectionResult(false, null, $"Appx PackageFamilyName '{packageFamilyName}' not found.");
    }

    private static InstalledApplicationRecord? FindAppxRecord(string target, string? minVersion) =>
        OperatingSystem.IsWindows() ? AppxPackageFinder.Find(target, minVersion, new WindowsAppxInventory()) : null;

    private static SoftwareDetectionResult DetectByFileVersion(string targetPath, string? minVersion)
    {
        var expandedPath = FileDetectionTarget.IsAllowed(targetPath) ? ElevatedProcessEnvironment.ExpandKnownFolders(targetPath) : null;

        // Windows folders can be redirected to a server, and a drive letter can belong to a network share.
        if (!FileDetectionTarget.IsAllowed(expandedPath)
            || new DriveInfo(expandedPath![..1]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
        {
            return new SoftwareDetectionResult(false, null, "Detection file path is not allowed: only local drives and known Windows folders can be checked.");
        }

        if (!File.Exists(expandedPath))
        {
            return new SoftwareDetectionResult(false, null, $"Target file not found: '{expandedPath}'.");
        }

        var info = FileVersionInfo.GetVersionInfo(expandedPath);
        var version = info.FileVersion ?? info.ProductVersion;
        if (!IsVersionSatisfied(version, minVersion))
        {
            return new SoftwareDetectionResult(
                IsInstalled: false,
                DetectedVersion: version,
                Message: $"File '{expandedPath}' version '{version ?? "unknown"}' is below minimum '{minVersion}'.");
        }

        return new SoftwareDetectionResult(
            IsInstalled: true,
            DetectedVersion: version,
            Message: $"Detected file '{expandedPath}' (version: {version ?? "unknown"}).");
    }

    private static string? QueryMsiVersionString(string productCode)
    {
        var buffer = new char[128];
        var length = buffer.Length;
        var rc = MsiGetProductInfoW(productCode, "VersionString", buffer, ref length);
        return rc == 0 && length > 0 ? new string(buffer, 0, length) : null;
    }

    private static bool TryParseNormalizedVersion(string input, out Version version)
    {
        var cleaned = input.Trim();
        var match = Regex.Match(cleaned, @"^\d+(\.\d+){0,3}");
        if (!match.Success)
        {
            version = new Version(0, 0);
            return false;
        }

        var token = match.Value;
        if (!token.Contains('.', StringComparison.Ordinal))
        {
            token += ".0";
        }

        return Version.TryParse(token, out version!);
    }

    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MsiQueryProductStateW(string szProduct);

    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint MsiGetProductInfoW(
        string szProduct,
        string szAttribute,
        [Out] char[] lpValueBuf,
        ref int pcchValueBuf);

    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint MsiEnumProductsExW(
        string szProductCode,
        string? szUserSid,
        uint dwContext,
        uint dwIndex,
        [Out] char[]? szInstalledProductCode,
        out uint pdwInstalledContext,
        [Out] char[]? szSid,
        IntPtr pcchSid);
}
