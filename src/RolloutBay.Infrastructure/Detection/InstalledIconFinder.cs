using System.Runtime.InteropServices;
using System.Security;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace RolloutBay.Infrastructure.Detection;

/// <param name="Index">Which icon of a program file; a negative number names a resource.</param>
/// <param name="IsPicture">A PNG of a Store app instead of a file with icons.</param>
public sealed record IconLocation(string Path, int Index = 0, bool IsPicture = false);

/// <summary>
/// Finds the icon that Windows itself shows for an installed app. Nothing is downloaded, so nobody learns what is installed here.
/// </summary>
public static class InstalledIconFinder
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string StoreAppsKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    /// <param name="names">Names as WinGet shows them; a long one may end with "…".</param>
    public static IReadOnlyDictionary<string, IconLocation> Find(IReadOnlyCollection<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var found = new Dictionary<string, IconLocation>(StringComparer.Ordinal);
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default) })
        {
            ReadKeys(hive, view, UninstallKey, (id, entry) =>
            {
                if (entry.GetValue("DisplayName") is not string displayName) return;
                foreach (var name in names.Where(n => !found.ContainsKey(n) && IsSameName(displayName, n)))
                {
                    if (FindForEntry(id, entry, displayName) is { } icon) found[name] = icon;
                }
            });
        }

        if (found.Count < names.Count)
        {
            ReadKeys(RegistryHive.CurrentUser, RegistryView.Default, StoreAppsKey, (_, entry) =>
            {
                if (entry.GetValue("DisplayName") is not string stored || entry.GetValue("PackageRootFolder") is not string folder) return;
                var displayName = Resolve(stored);
                foreach (var name in names.Where(n => !found.ContainsKey(n) && IsSameName(displayName, n)))
                {
                    if (FindLogo(folder) is { } logo) found[name] = new IconLocation(logo, IsPicture: true);
                }
            });
        }

        return found;
    }

    public static bool IsSameName(string displayName, string shown)
    {
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(shown);
        return shown.EndsWith('…')
            ? shown.Length > 4 && displayName.StartsWith(shown[..^1].TrimEnd(), StringComparison.OrdinalIgnoreCase)
            : string.Equals(displayName.Trim(), shown.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Reads values such as <c>"C:\App\app.exe",-101</c>. Null for anything that is not a file on a disk of this computer.</summary>
    public static IconLocation? ParseDisplayIcon(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = System.Environment.ExpandEnvironmentVariables(value).Trim();
        var index = 0;
        var comma = text.LastIndexOf(',');
        if (comma > 0 && int.TryParse(text[(comma + 1)..].Trim(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            (text, index) = (text[..comma], number);
        }

        text = text.Trim().Trim('"').Replace('/', '\\');
        return IsLocalPath(text) ? new IconLocation(text, index) : null;
    }

    /// <summary>A path to another computer would send the sign-in of the user there.</summary>
    public static bool IsLocalPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
            && path.IndexOfAny(Path.GetInvalidPathChars()) < 0
            && path.IndexOf(':', 2) < 0;
    }

    /// <summary>Windows Installer writes product codes with turned groups: {12345678-...} becomes 87654321...</summary>
    public static string? PackProductCode(string productCode)
    {
        if (!Guid.TryParseExact(productCode, "B", out var id)) return null;
        var text = id.ToString("N").ToUpperInvariant();
        var parts = new[] { 8, 4, 4, 2, 2, 2, 2, 2, 2, 2, 2 };
        var (packed, start) = (string.Empty, 0);
        foreach (var length in parts)
        {
            packed += string.Concat(text.Substring(start, length).Reverse());
            start += length;
        }

        return packed;
    }

    /// <summary>The program that is named like the app; uninstallers and helpers have other names.</summary>
    public static string? PickProgram(IEnumerable<string> programs, string displayName)
    {
        ArgumentNullException.ThrowIfNull(programs);
        var app = Letters(displayName);
        return programs
            .Select(p => (Path: p, Name: Letters(Path.GetFileNameWithoutExtension(p))))
            .Where(p => p.Name.Length > 1 && (app.StartsWith(p.Name, StringComparison.Ordinal) || p.Name.StartsWith(app, StringComparison.Ordinal)))
            .OrderBy(p => Math.Abs(p.Name.Length - app.Length))
            .Select(p => p.Path)
            .FirstOrDefault();
    }

    /// <summary>The manifest names "Logo.png", but the files are "Logo.scale-200.png" and so on.</summary>
    public static string? PickLogo(IEnumerable<string> files, string logoName)
    {
        ArgumentNullException.ThrowIfNull(files);
        var (stem, extension) = (Path.GetFileNameWithoutExtension(logoName) + ".", Path.GetExtension(logoName));
        return files
            .Where(f => Path.GetFileName(f).StartsWith(stem, StringComparison.OrdinalIgnoreCase)
                && f.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                && !f.Contains("contrast", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.Contains("scale-200", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => string.Equals(Path.GetFileName(f), logoName, StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
    }

    private static IconLocation? FindForEntry(string id, RegistryKey entry, string displayName)
    {
        if (ParseDisplayIcon(entry.GetValue("DisplayIcon") as string) is { } own && IsOnThisComputer(own.Path)) return own;

        if (PackProductCode(id) is { } packed)
        {
            using var product = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Classes\Installer\Products\{packed}");
            if (ParseDisplayIcon(product?.GetValue("ProductIcon") as string) is { } icon && IsOnThisComputer(icon.Path)) return icon;
        }

        if (entry.GetValue("InstallLocation") is not string location) return null;
        var folder = location.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
        if (!IsLocalPath(folder) || !IsFixedDisk(folder)) return null;
        var programs = new[] { folder, Path.Combine(folder, "bin") }.Where(Directory.Exists).SelectMany(f => Directory.EnumerateFiles(f, "*.exe").Take(200));
        return PickProgram(programs, displayName) is { } program ? new IconLocation(program) : null;
    }

    private static string? FindLogo(string folder)
    {
        if (!IsLocalPath(folder) || !IsFixedDisk(folder)) return null;
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024 };
        using var reader = XmlReader.Create(Path.Combine(folder, "AppxManifest.xml"), settings);
        var logo = XDocument.Load(reader).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Properties")?
            .Elements().FirstOrDefault(e => e.Name.LocalName == "Logo")?.Value.Trim();
        if (string.IsNullOrEmpty(logo)) return null;
        var path = Path.GetFullPath(Path.Combine(folder, logo));
        return path.StartsWith(folder.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase) && Directory.Exists(Path.GetDirectoryName(path))
            ? PickLogo(Directory.EnumerateFiles(Path.GetDirectoryName(path)!), Path.GetFileName(path))
            : null;
    }

    private static bool IsOnThisComputer(string path) => IsFixedDisk(path) && File.Exists(path);

    private static bool IsFixedDisk(string path) => new DriveInfo(path[..1]).DriveType == DriveType.Fixed;

    private static string Letters(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static void ReadKeys(RegistryHive hive, RegistryView view, string path, Action<string, RegistryKey> read)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var keys = root.OpenSubKey(path);
            foreach (var name in keys?.GetSubKeyNames() ?? [])
            {
                try
                {
                    using var entry = keys!.OpenSubKey(name);
                    if (entry is not null) read(name, entry);
                }
                catch (Exception ex) when (IsExpected(ex))
                {
                    // One damaged entry must not hide the icons of the others.
                }
            }
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            // Without an icon the app shows its initials.
        }
    }

    private static bool IsExpected(Exception ex) => ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or XmlException;

    private static string Resolve(string name)
    {
        if (!name.StartsWith("@{", StringComparison.Ordinal)) return name;
        var buffer = new char[512];
        return SHLoadIndirectString(name, buffer, buffer.Length, IntPtr.Zero) == 0 ? new string(buffer, 0, Math.Max(0, Array.IndexOf(buffer, '\0'))) : name;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHLoadIndirectString(string source, [Out] char[] buffer, int length, IntPtr reserved);
}
