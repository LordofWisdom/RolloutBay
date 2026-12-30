using System.Text.RegularExpressions;
using Microsoft.Win32;
using Folder = System.Environment.SpecialFolder;

namespace RolloutBay.Infrastructure.Execution;

/// <summary>
/// Builds the environment for programs started with administrator rights from machine settings only.
/// Any program of the user can edit the user's own variables, and several of them (PATH, PSModulePath, TEMP,
/// COR_PROFILER, DOTNET_STARTUP_HOOKS) decide which code a process loads.
/// </summary>
public static partial class ElevatedProcessEnvironment
{
    private const string MachineEnvironmentKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    /// <param name="tempDirectory">Must be writable by administrators only; see <see cref="Security.ProtectedFolders.EnsureTemp"/>.</param>
    public static IReadOnlyDictionary<string, string> Create(string tempDirectory)
    {
        var machine = new List<(string Name, string Value, bool Expand)>();
        using (var key = Registry.LocalMachine.OpenSubKey(MachineEnvironmentKey))
        {
            foreach (var name in key?.GetValueNames() ?? [])
            {
                if (name.Length > 0 && key!.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value)
                {
                    machine.Add((name, value, key.GetValueKind(name) == RegistryValueKind.ExpandString));
                }
            }
        }

        var known = KnownFolders();
        known["TEMP"] = tempDirectory;
        known["TMP"] = tempDirectory;

        // Machine-wide module folders only. The Windows folder comes first; the default order starts in the user's Documents.
        known["PSModulePath"] = string.Join(
            Path.PathSeparator,
            Path.Combine(known["SystemRoot"], @"System32\WindowsPowerShell\v1.0\Modules"),
            Path.Combine(known["ProgramFiles"], @"WindowsPowerShell\Modules"));
        return Merge(machine, known);
    }

    /// <summary>Machine variables may refer to each other; the known values always win.</summary>
    public static IReadOnlyDictionary<string, string> Merge(
        IEnumerable<(string Name, string Value, bool Expand)> machine,
        IReadOnlyDictionary<string, string> known)
    {
        var result = new Dictionary<string, string>(known, StringComparer.OrdinalIgnoreCase);
        var ordered = machine.OrderBy(v => v.Expand).ToList();
        foreach (var (name, value, expand) in ordered)
        {
            result.TryAdd(name, expand ? Expand(value, result) : value);
        }

        return result;
    }

    /// <summary>
    /// Replaces references to Windows folders without looking at the environment, which the user can override.
    /// </summary>
    public static string ExpandKnownFolders(string value) => Expand(value, KnownFolders());

    private static Dictionary<string, string> KnownFolders()
    {
        // Folder paths come from the Windows API, because the variables of the same name can be overridden by the user.
        var windows = System.Environment.GetFolderPath(Folder.Windows);
        var programFiles = System.Environment.GetFolderPath(Folder.ProgramFiles);
        var commonFiles = System.Environment.GetFolderPath(Folder.CommonProgramFiles);
        var programData = System.Environment.GetFolderPath(Folder.CommonApplicationData);
        var profile = System.Environment.GetFolderPath(Folder.UserProfile);
        var systemDrive = Path.GetPathRoot(windows)!.TrimEnd('\\');
        var profileDrive = Path.GetPathRoot(profile)!.TrimEnd('\\');

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = windows,
            ["windir"] = windows,
            ["SystemDrive"] = systemDrive,
            ["ProgramFiles"] = programFiles,
            ["ProgramW6432"] = programFiles,
            ["ProgramFiles(x86)"] = System.Environment.GetFolderPath(Folder.ProgramFilesX86),
            ["CommonProgramFiles"] = commonFiles,
            ["CommonProgramW6432"] = commonFiles,
            ["CommonProgramFiles(x86)"] = System.Environment.GetFolderPath(Folder.CommonProgramFilesX86),
            ["ProgramData"] = programData,
            ["ALLUSERSPROFILE"] = programData,
            ["PUBLIC"] = Path.GetDirectoryName(System.Environment.GetFolderPath(Folder.CommonDocuments)) ?? string.Empty,
            ["USERPROFILE"] = profile,
            ["HOMEDRIVE"] = profileDrive,
            ["HOMEPATH"] = profile[profileDrive.Length..],
            ["APPDATA"] = System.Environment.GetFolderPath(Folder.ApplicationData),
            ["LOCALAPPDATA"] = System.Environment.GetFolderPath(Folder.LocalApplicationData),
            ["USERNAME"] = System.Environment.UserName,
            ["USERDOMAIN"] = System.Environment.UserDomainName,
            ["COMPUTERNAME"] = System.Environment.MachineName
        };
    }

    private static string Expand(string value, Dictionary<string, string> variables) =>
        VariableReference().Replace(value, match => variables.GetValueOrDefault(match.Groups[1].Value, match.Value));

    [GeneratedRegex("%([^%]+)%")]
    private static partial Regex VariableReference();
}
