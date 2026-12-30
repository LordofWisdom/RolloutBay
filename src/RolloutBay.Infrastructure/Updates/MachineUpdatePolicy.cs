using Microsoft.Win32;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Security;

namespace RolloutBay.Infrastructure.Updates;

/// <summary>The commands with which an installed app removes itself. An update often starts them.</summary>
public sealed record MachineAppRecord(bool IsMsi, string? UninstallString, string? QuietUninstallString);

/// <summary>
/// Many updates first run the uninstaller of the old version. With administrator rights that is allowed only when a standard user
/// cannot replace that program; the application follows the same rule when it removes an app itself.
/// </summary>
public static class MachineUpdatePolicy
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Null when the app may be updated with administrator rights.</summary>
    public static string? FindProblem(string displayName) =>
        FindProblem(FindRecords(displayName, ReadRecords()), ProtectedFolders.CanBeReplacedByStandardUsers);

    /// <summary>Checks every installed entry that this update may replace.</summary>
    public static string? FindProblem(AvailableUpdate update, Func<string, string?> findProblem)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(findProblem);
        return update.OtherNames.Prepend(update.Name).Select(findProblem).FirstOrDefault(problem => problem is not null);
    }

    /// <summary>WinGet shortens a long name with an ellipsis. All apps that begin like it are returned then, and all must pass.</summary>
    public static IReadOnlyList<MachineAppRecord> FindRecords(string displayName, IEnumerable<(string Name, MachineAppRecord Record)> installed)
    {
        var name = displayName.Trim();
        return installed
            .Where(app => name.EndsWith('\u2026')
                ? app.Name.Trim().StartsWith(name[..^1].TrimEnd(), StringComparison.OrdinalIgnoreCase)
                : string.Equals(app.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))
            .Select(app => app.Record)
            .ToList();
    }

    public static string? FindProblem(IReadOnlyCollection<MachineAppRecord> records, Func<string, bool> canBeReplaced)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(canBeReplaced);
        if (records.Count == 0)
        {
            return "The app is not in the list of apps that are installed for everyone.";
        }

        foreach (var command in records.Where(r => !r.IsMsi)
            .SelectMany(r => new[] { r.UninstallString, r.QuietUninstallString })
            .Where(c => !string.IsNullOrWhiteSpace(c)))
        {
            if (UninstallCommandBuilder.BuildExeUninstallPlan(command!, isAlreadyQuiet: true, requiresElevation: true) is not { } plan)
            {
                return "The uninstaller of the old version could not be identified.";
            }

            if (canBeReplaced(plan.FileName))
            {
                return $"The uninstaller of the old version can be replaced by standard users: '{plan.FileName}'.";
            }
        }

        return null;
    }

    private static List<(string Name, MachineAppRecord Record)> ReadRecords()
    {
        var records = new List<(string Name, MachineAppRecord Record)>();
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var apps = machine.OpenSubKey(UninstallKey);
            foreach (var key in apps?.GetSubKeyNames() ?? [])
            {
                using var app = apps!.OpenSubKey(key);
                if (app?.GetValue("DisplayName") is string name)
                {
                    records.Add((name, new MachineAppRecord(
                        app.GetValue("WindowsInstaller") is 1 && Guid.TryParse(key, out _),
                        app.GetValue("UninstallString") as string,
                        app.GetValue("QuietUninstallString") as string)));
                }
            }
        }

        return records;
    }
}
