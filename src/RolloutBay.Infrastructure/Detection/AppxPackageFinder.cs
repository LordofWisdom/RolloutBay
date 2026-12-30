using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using RolloutBay.Infrastructure.Sources;

namespace RolloutBay.Infrastructure.Detection;

/// <summary>What Windows knows about installed MSIX packages.</summary>
public interface IAppxInventory
{
    /// <summary>Full names of the packages of this family that are installed for the current user.</summary>
    IReadOnlyList<string> GetCurrentUserPackages(string family);

    /// <summary>Full names of the packages that Windows installs for every user of this computer.</summary>
    IReadOnlyList<string> GetProvisionedPackages();

    /// <summary>True if any user of this computer has a package of this family, and also if that cannot be found out.</summary>
    bool MayBelongToAnyUser(string family);

    /// <summary>Names of the components that this installed package needs and the current user does not have.</summary>
    IReadOnlyList<string> GetMissingComponents(string fullName);

    /// <summary>Families that may be installed. Only the two other methods tell whether they are.</summary>
    IEnumerable<string> GetKnownFamilies();
}

/// <summary>Finds an installed MSIX package by its exact family, or by a pattern for the beginning of the family name.</summary>
public static class AppxPackageFinder
{
    private const int ErrorNotFound = 1168;

    private static readonly Regex FamilyPattern = new(
        @"\A[A-Za-z0-9.-]{3,50}_[a-hjkmnp-tv-z0-9]{13}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsFamilyName(string value) => FamilyPattern.IsMatch(value);

    /// <summary>"Name_1.2.3.4_x64__publisher" belongs to the family "Name_publisher".</summary>
    public static string? FamilyOf(string fullName)
    {
        var parts = fullName.Split('_');
        return parts.Length == 5 ? $"{parts[0]}_{parts[4]}" : null;
    }

    /// <param name="pathQuery">The error code with which Windows answers a query for the path of a package.</param>
    public static bool IsAnyPresent(string family, IEnumerable<string> fullNames, Func<string, int> pathQuery) =>
        fullNames.Any(n => string.Equals(FamilyOf(n), family, StringComparison.OrdinalIgnoreCase) && pathQuery(n) != ErrorNotFound);

    public static InstalledApplicationRecord? Find(string target, string? minVersion, IAppxInventory inventory)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(inventory);

        var wanted = target.Trim();
        if (IsFamilyName(wanted))
        {
            return FindFamily(wanted, minVersion, inventory);
        }

        if (wanted.Trim('*').Length == 0)
        {
            return null;
        }

        var pattern = wanted.EndsWith('*') ? wanted : wanted + "*";
        return inventory.GetKnownFamilies()
            .Where(f => InstalledSoftwareDetector.MatchesWildcard(f, pattern))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(f => FindFamily(f, minVersion, inventory))
            .FirstOrDefault(r => r is not null);
    }

    private static InstalledApplicationRecord? FindFamily(string family, string? minVersion, IAppxInventory inventory)
    {
        // Provisioned first: such an app has to be removed for all users, even if this user has it too.
        var provisioned = inventory.GetProvisionedPackages()
            .FirstOrDefault(n => string.Equals(FamilyOf(n), family, StringComparison.OrdinalIgnoreCase));
        var ofUser = inventory.GetCurrentUserPackages(family) is [var first, ..] ? first : null;
        var fullName = provisioned ?? ofUser;
        if (fullName is null)
        {
            return null;
        }

        // A bundle can count differently from the app in it, so the version that the user runs is shown.
        var version = (ofUser ?? fullName).Split('_')[1];
        return InstalledSoftwareDetector.IsVersionSatisfied(version, minVersion)
            ? new InstalledApplicationRecord(
                DisplayName: fullName.Split('_')[0],
                DisplayVersion: version,
                Publisher: null,
                QuietUninstallString: null,
                UninstallString: null,
                IsWindowsInstaller: false,
                ProductCode: null,
                IsPerUser: provisioned is null,
                AppxPackageFullName: fullName)
            : null;
    }
}

public sealed class WindowsAppxInventory : IAppxInventory
{
    private const int ErrorInsufficientBuffer = 122;
    private const string AllUserStore = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore";

    public IReadOnlyList<string> GetCurrentUserPackages(string family) => QueryCurrentUserPackages(family) ?? [];

    /// <summary>Null if Windows did not answer: that is not the same as "none".</summary>
    private static string[]? QueryCurrentUserPackages(string family)
    {
        ArgumentNullException.ThrowIfNull(family);
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        // The list can grow between the two calls, for example during a Store update.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            uint count = 0;
            uint length = 0;
            var result = GetPackagesByPackageFamily(family, ref count, null, ref length, null);
            if (result != ErrorInsufficientBuffer)
            {
                return result == 0 ? [] : null;
            }

            var pointers = new IntPtr[count];
            var buffer = new char[length];
            result = GetPackagesByPackageFamily(family, ref count, pointers, ref length, buffer);
            if (result == 0)
            {
                return new string(buffer, 0, (int)length).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            }

            if (result != ErrorInsufficientBuffer)
            {
                return null;
            }
        }

        return null;
    }

    public IReadOnlyList<string> GetProvisionedPackages() =>
        OperatingSystem.IsWindows() ? SubKeyNames(Registry.LocalMachine, AllUserStore + @"\Applications") : [];

    public bool MayBelongToAnyUser(string family)
    {
        if (!OperatingSystem.IsWindows() || QueryCurrentUserPackages(family) is not { Length: 0 })
        {
            return true;
        }

        try
        {
            // Besides "Applications" there is one key per user, named after the SID. It also keeps removed packages.
            var names = SubKeyNames(Registry.LocalMachine, AllUserStore)
                .Where(k => k == "Applications" || k.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
                .SelectMany(k => SubKeyNames(Registry.LocalMachine, $@"{AllUserStore}\{k}"));
            return AppxPackageFinder.IsAnyPresent(family, names, n =>
            {
                uint length = 0;
                return GetPackagePathByFullName(n, ref length, null);
            });
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }

    public IReadOnlyList<string> GetMissingComponents(string fullName)
    {
        uint length = 0;
        if (!OperatingSystem.IsWindows() || GetPackagePathByFullName(fullName, ref length, null) != ErrorInsufficientBuffer)
        {
            return [];
        }

        var buffer = new char[length];
        if (GetPackagePathByFullName(fullName, ref length, buffer) != 0)
        {
            return [];
        }

        try
        {
            using var manifest = File.OpenRead(Path.Combine(new string(buffer).TrimEnd('\0'), "AppxManifest.xml"));
            return AppxManifestReader.ReadComponents(manifest)
                .Where(c => QueryCurrentUserPackages(c.Family) is { } found
                    && !found.Any(p => InstalledSoftwareDetector.IsVersionSatisfied(p.Split('_')[1], c.MinVersion)))
                .Select(c => c.Name)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            // Unknown is not missing: a working app must never be removed because of this check.
            return [];
        }
    }

    // This registry list also keeps packages that were removed long ago, so it only supplies candidates.
    public IEnumerable<string> GetKnownFamilies() =>
        !OperatingSystem.IsWindows()
            ? []
            : SubKeyNames(Registry.CurrentUser, @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages")
                .Concat(GetProvisionedPackages())
                .Select(AppxPackageFinder.FamilyOf)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string[] SubKeyNames(RegistryKey hive, string path)
    {
        using var key = hive.OpenSubKey(path);
        return key?.GetSubKeyNames() ?? [];
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetPackagePathByFullName(string packageFullName, ref uint pathLength, [Out] char[]? path);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetPackagesByPackageFamily(
        string packageFamilyName,
        ref uint count,
        [Out] IntPtr[]? packageFullNames,
        ref uint bufferLength,
        [Out] char[]? buffer);
}
