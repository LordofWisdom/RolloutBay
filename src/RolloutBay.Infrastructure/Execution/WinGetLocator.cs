using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml.Linq;

namespace RolloutBay.Infrastructure.Execution;

/// <summary>
/// Finds winget.exe inside the installed App Installer package. That folder is writable only by Windows itself,
/// unlike the per-user alias folder on PATH, where any user process could place its own winget.exe.
/// </summary>
public static class WinGetLocator
{
    private const string PackageFamilyName = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorSuccess = 0;

    /// <summary>Returns the full path, or null when no protected copy exists.</summary>
    public static string? FindProtectedExecutable()
    {
        var packagesRoot = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles),
            "WindowsApps");

        return GetRegisteredPackageDirectories()
            .Concat(GetInstalledPackageDirectories(packagesRoot))
            .Where(directory => IsProtectedPackageDirectory(directory, packagesRoot))
            .Select(directory => Path.Combine(directory, "winget.exe"))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// The system account has no registered App Installer, so Windows does not add the folders of its components, and winget.exe ends
    /// with "DLL not found". They are protected in the same way as winget.exe itself. Null for every other account.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? GetSystemAccountEnvironment(string wingetExecutable)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.IsSystem
            ? new Dictionary<string, string>
            {
                // No other folder of the machine PATH: some programs add folders that every user can write to.
                ["PATH"] = string.Join(
                    Path.PathSeparator,
                    [.. FindComponentDirectories(wingetExecutable), System.Environment.SystemDirectory, System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows)])
            }
            : null;
    }

    /// <summary>The newest installed version of every framework package that the manifest of App Installer names.</summary>
    public static IReadOnlyList<string> FindComponentDirectories(string wingetExecutable)
    {
        try
        {
            var package = new DirectoryInfo(Path.GetDirectoryName(wingetExecutable)!);
            var architecture = package.Name.Split('_')[2];
            var names = XDocument.Load(Path.Combine(package.FullName, "AppxManifest.xml"))
                .Descendants()
                .Where(e => e.Name.LocalName == "PackageDependency")
                .Select(e => (string?)e.Attribute("Name"))
                .OfType<string>()
                .Where(name => name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
                .ToList();
            return names
                .Select(name => package.Parent!.GetDirectories($"{name}_*_{architecture}__8wekyb3d8bbwe").MaxBy(d => PackageVersion(d.Name))?.FullName)
                .OfType<string>()
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or IndexOutOfRangeException)
        {
            return [];
        }
    }

    private static Version PackageVersion(string directoryName) =>
        Version.TryParse(directoryName.Split('_')[1], out var version) ? version : new Version(0, 0);

    public static bool IsProtectedPackageDirectory(string directory, string root) =>
        string.Equals(
            Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory))),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
            StringComparison.OrdinalIgnoreCase);

    private static List<string> GetRegisteredPackageDirectories()
    {
        var directories = new List<string>();
        uint count = 0;
        uint bufferLength = 0;
        if (GetPackagesByPackageFamily(PackageFamilyName, ref count, null, ref bufferLength, null) != ErrorInsufficientBuffer || count == 0)
        {
            return directories;
        }

        var names = new IntPtr[count];
        var buffer = new char[bufferLength];
        var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned); // The returned names point into this buffer.
        try
        {
            if (GetPackagesByPackageFamily(PackageFamilyName, ref count, names, ref bufferLength, buffer) != ErrorSuccess)
            {
                return directories;
            }

            foreach (var fullName in names.Take((int)count).Select(name => Marshal.PtrToStringUni(name)).OfType<string>())
            {
                uint pathLength = 1024;
                var path = new char[pathLength];
                if (GetPackagePathByFullName(fullName, ref pathLength, path) == ErrorSuccess)
                {
                    directories.Add(new string(path, 0, Array.IndexOf(path, '\0')));
                }
            }
        }
        finally
        {
            pinned.Free();
        }

        return directories;
    }

    /// <summary>Covers administrator accounts that never signed in and so have no registered App Installer.</summary>
    private static IEnumerable<string> GetInstalledPackageDirectories(string packagesRoot)
    {
        try
        {
            return Directory.GetDirectories(packagesRoot, "Microsoft.DesktopAppInstaller_*__8wekyb3d8bbwe")
                .OrderByDescending(d => PackageVersion(Path.GetFileName(d)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetPackagesByPackageFamily(
        string packageFamilyName,
        ref uint count,
        [Out] IntPtr[]? packageFullNames,
        ref uint bufferLength,
        [Out] char[]? buffer);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetPackagePathByFullName(string packageFullName, ref uint pathLength, [Out] char[] path);
}
