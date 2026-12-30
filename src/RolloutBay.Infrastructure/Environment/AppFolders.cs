namespace RolloutBay.Infrastructure.Environment;

/// <summary>
/// Where the program files are and where the user's data goes. A copy installed in <c>Program Files\RolloutBay</c> cannot
/// write next to itself, so its data is in the user's profile. Any other copy is portable and keeps its data beside it.
/// </summary>
public sealed record AppFolders(string ProgramRoot, string DataRoot, bool IsInstalled)
{
    private const string AppFolderName = "RolloutBay";

    private static readonly string[] UserCatalogFiles = ["packages.sample.json", "profiles.sample.json"];

    // The policy, vault and kiosk files belong together; any of them means that this copy is already configured.
    private static readonly string[] ConfigurationFiles =
        ["settings.json", "security.policy.json", "rolloutbay.vault.enc", "rolloutbay.kiosk.signed.json"];
    private static readonly string[] PortableTraces = ["IconCache", "anchors", "crash-logs"];

    /// <summary>The built-in catalog; it is part of the program and is never copied to the user's data.</summary>
    public string OnlineCatalogFile => Path.Combine(ProgramRoot, "catalog", "online-office-catalog.json");

    /// <summary>True on the first run of an installed copy, before it has settings of its own.</summary>
    public bool CanImport => IsInstalled && !HasConfiguration(DataRoot, ConfigurationFiles);

    /// <summary>
    /// A portable copy leaves these files in the user profile of every PC on which it runs. Without them there is no reason to
    /// ask a new user about an earlier copy.
    /// </summary>
    public bool HasTracesOfPortableUse =>
        PortableTraces
            .Select(name => Path.Combine(DataRoot, name))
            .Any(folder => Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any());

    /// <summary>True when a portable copy was used in the program folder before; its data is no longer read there.</summary>
    public bool HasDataInProgramFolder => IsInstalled && HasConfiguration(ProgramRoot, ConfigurationFiles);

    /// <summary>True when that earlier copy was protected by Admin Lock, which must not be lost silently.</summary>
    public bool IsProgramFolderLocked => IsInstalled && HasConfiguration(ProgramRoot, ["security.policy.json", "rolloutbay.vault.enc"]);

    public static AppFolders Locate() => Locate(
        AppContext.BaseDirectory,
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles),
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData));

    public static AppFolders Locate(string baseDirectory, string programFiles, string localAppData)
    {
        var programRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        if (string.Equals(programRoot, Path.GetFullPath(Path.Combine(programFiles, AppFolderName)), StringComparison.OrdinalIgnoreCase))
        {
            return new AppFolders(programRoot, Path.Combine(localAppData, AppFolderName), IsInstalled: true);
        }

        // A development build runs from bin\..., a few levels below the folder that contains the catalog.
        var current = new DirectoryInfo(programRoot);
        for (var i = 0; i < 6 && current is not null; i++, current = current.Parent)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "catalog")))
            {
                return new AppFolders(current.FullName, current.FullName, IsInstalled: false);
            }
        }

        return new AppFolders(programRoot, programRoot, IsInstalled: false);
    }

    public string ResolveData(string path) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(DataRoot, path));

    /// <summary>
    /// The catalog file to read without writing anything: until the application has given the user a copy, the shipped one.
    /// </summary>
    public string FindCatalog(string path)
    {
        var file = ResolveData(path);
        var shipped = UserCatalogFiles.FirstOrDefault(name =>
            string.Equals(file, ResolveData(Path.Combine("catalog", name)), StringComparison.OrdinalIgnoreCase));
        return IsInstalled && shipped is not null && !File.Exists(file) ? Path.Combine(ProgramRoot, "catalog", shipped) : file;
    }

    /// <summary>Gives an installed copy its own editable catalog and profiles; existing files are kept.</summary>
    public void EnsureUserCatalog()
    {
        if (!IsInstalled)
        {
            return;
        }

        var target = Directory.CreateDirectory(Path.Combine(DataRoot, "catalog")).FullName;
        foreach (var name in UserCatalogFiles)
        {
            var source = Path.Combine(ProgramRoot, "catalog", name);
            var destination = Path.Combine(target, name);
            if (File.Exists(source) && !File.Exists(destination))
            {
                File.Copy(source, destination);
            }
        }
    }

    private static bool HasConfiguration(string root, string[] names) =>
        names.Any(name => File.Exists(Path.Combine(root, "config", name)));
}
