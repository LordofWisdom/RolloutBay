using System.Text.Json;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Ipc;
using RolloutBay.Infrastructure.Security;

namespace RolloutBay.Infrastructure.Updates;

/// <param name="FirstSeen">When a new version was seen for the first time; see <see cref="UpdateDelay"/>.</param>
public sealed record AutomaticUpdateReport(
    DateTimeOffset FinishedAtUtc,
    bool ScanSucceeded,
    IReadOnlyList<InstallOutcome> Outcomes,
    IReadOnlyDictionary<string, DateTimeOffset>? FirstSeen = null);

/// <summary>
/// Updates that Windows starts with the highest rights and without asking. Only an administrator can switch them on, the instruction is
/// kept where only administrators can change it, and the program itself must be in such a place too.
/// </summary>
public sealed class AutomaticUpdateService(IProcessRunner runner, string workerPath, string stateFolder)
{
    public const string OutcomeId = "rolloutbay.automatic-updates";

    private const string InstructionFile = "instruction.json";
    private const string ReportFile = "last-run.json";
    private const int MaxReportBytes = 4 * 1024 * 1024;

    /// <summary>Everybody may read it, so the application can show the instruction and the last result.</summary>
    public static string DefaultStateFolder { get; } = Path.Combine(ProtectedFolders.Root, "Updates");

    public static UpdateInstruction LoadInstruction(string? stateFolder = null) =>
        UpdateInstructionStore.Load(Path.Combine(stateFolder ?? DefaultStateFolder, InstructionFile));

    public static AutomaticUpdateReport? LoadReport(string? stateFolder = null)
    {
        try
        {
            var file = new FileInfo(Path.Combine(stateFolder ?? DefaultStateFolder, ReportFile));
            return file.Exists && file.Length <= MaxReportBytes
                ? JsonSerializer.Deserialize<AutomaticUpdateReport>(File.ReadAllText(file.FullName), IpcJson.Options)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>False for a portable copy: any program of the user could replace it and would then run as the system.</summary>
    public static bool IsProgramProtected(string workerPath) =>
        !ProtectedFolders.CanBeReplacedByStandardUsers(workerPath)
        && Directory.EnumerateFiles(Path.GetDirectoryName(Path.GetFullPath(workerPath))!, "*", SearchOption.AllDirectories)
            .All(file => !ProtectedFolders.CanBeReplacedByStandardUsers(file));

    /// <summary>Runs in the elevated worker.</summary>
    public async Task<InstallOutcome> ConfigureAsync(UpdateInstruction instruction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instruction);
        cancellationToken.ThrowIfCancellationRequested();
        if (!instruction.IsValid)
        {
            return Outcome(ErrorCategory.SecurityPolicyViolation, "The update instruction is not valid.");
        }

        if (instruction.Mode != UpdateMode.Automatic)
        {
            // The task goes first: without it the instruction has no effect any more.
            if (!await UpdateTasks.DeleteAsync(runner, UpdateTasks.AutomaticTaskName).ConfigureAwait(false))
            {
                return Outcome(ErrorCategory.UnexpectedError, "Windows did not remove the scheduled task.");
            }

            File.Delete(Path.Combine(stateFolder, InstructionFile));
            return Outcome(ErrorCategory.None, "Automatic updates are off.");
        }

        if (!IsProgramProtected(workerPath))
        {
            return Outcome(ErrorCategory.SecurityPolicyViolation, "Automatic updates need a copy of RolloutBay that standard users cannot change.");
        }

        ProtectedFolders.EnsureReadable(stateFolder);
        // The instruction is saved last: without it a task does nothing, but an instruction without a task would look like "on".
        if (!await UpdateTasks.CreateAsync(runner, UpdateTasks.AutomaticTaskName, UpdateTasks.CreateAutomaticXml(workerPath, instruction), stateFolder).ConfigureAwait(false))
        {
            return Outcome(ErrorCategory.UnexpectedError, "Windows did not accept the scheduled task.");
        }

        return UpdateInstructionStore.TrySave(Path.Combine(stateFolder, InstructionFile), instruction)
            ? Outcome(ErrorCategory.None, "Automatic updates are on.")
            : Outcome(ErrorCategory.UnexpectedError, "The update instruction could not be saved.");
    }

    /// <summary>Started by the Windows Task Scheduler.</summary>
    public async Task<bool> RunScheduledAsync(UpdateScanner scanner, WinGetUpdater updater, CancellationToken cancellationToken = default)
    {
        var instruction = LoadInstruction(stateFolder);
        if (instruction.Mode != UpdateMode.Automatic || !IsProgramProtected(workerPath))
        {
            return false;
        }

        ProtectedFolders.EnsureReadable(stateFolder);
        var report = await RunAsync(instruction, scanner, updater, MachineUpdatePolicy.FindProblem, LoadReport(stateFolder), cancellationToken: cancellationToken).ConfigureAwait(false);
        SaveReport(stateFolder, report);
        return report.ScanSucceeded;
    }

    public static async Task<AutomaticUpdateReport> RunAsync(
        UpdateInstruction instruction,
        UpdateScanner scanner,
        WinGetUpdater updater,
        Func<string, string?> findProblem,
        AutomaticUpdateReport? previous = null,
        TimeProvider? clock = null,
        CancellationToken cancellationToken = default)
    {
        var outcomes = new List<InstallOutcome>();
        if (instruction is not { Mode: UpdateMode.Automatic, IsValid: true })
        {
            return new AutomaticUpdateReport(DateTimeOffset.UtcNow, true, outcomes);
        }

        var scan = await scanner.ScanAsync(cancellationToken).ConfigureAwait(false);
        if (!scan.Succeeded)
        {
            // What was tried in vain must stay known, or the next run would repeat it.
            return new AutomaticUpdateReport(DateTimeOffset.UtcNow, false, previous?.Outcomes.Where(o => o.ErrorCategory == ErrorCategory.PostVerificationFailed).ToList() ?? outcomes, previous?.FirstSeen);
        }

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var seen = UpdateDelay.Remember(scan.Updates.Where(u => !instruction.Excludes(u.Id)), previous?.FirstSeen, now);

        foreach (var update in scan.Updates.Where(u => !u.IsOnlyOnRequest && !instruction.Excludes(u.Id)))
        {
            // Some installers report success without a new version number; they would run again every day.
            if (WasTriedInVain(previous, update))
            {
                outcomes.Add(Refusal(update, ErrorCategory.PostVerificationFailed, "The last run installed this version, but Windows still shows the old one."));
                continue;
            }

            if (!UpdateDelay.IsDue(update, instruction.WaitDays, seen, now, instruction.Day is not null))
            {
                continue;
            }

            if (MachineUpdatePolicy.FindProblem(update, findProblem) is { } problem)
            {
                outcomes.Add(Refusal(update, ErrorCategory.SecurityPolicyViolation, problem));
                continue;
            }

            outcomes.Add(await updater.UpdateAsync(update.Id, update.Name, update.NewVersion, cancellationToken).ConfigureAwait(false));
        }

        var confirmed = await ConfirmAsync(scanner, scan.Updates, outcomes, cancellationToken).ConfigureAwait(false);
        return new AutomaticUpdateReport(DateTimeOffset.UtcNow, true, confirmed, UpdateDelay.WithoutTried(seen, confirmed));
    }

    public static bool WasTriedInVain(AutomaticUpdateReport? previous, AvailableUpdate update) =>
        previous?.Outcomes.Any(o => o.Version == update.NewVersion
            && string.Equals(o.PackageId, update.Id, StringComparison.OrdinalIgnoreCase)
            && o.ErrorCategory == ErrorCategory.PostVerificationFailed) == true;

    /// <summary>WinGet repeats what the installer says, so the list is read again.</summary>
    public static async Task<IReadOnlyList<InstallOutcome>> ConfirmAsync(
        UpdateScanner scanner, IReadOnlyList<AvailableUpdate> before, IReadOnlyList<InstallOutcome> outcomes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scanner);
        ArgumentNullException.ThrowIfNull(outcomes);
        if (outcomes.All(o => o.Status != InstallStatus.Succeeded))
        {
            return outcomes;
        }

        var scan = await scanner.ScanAsync(cancellationToken).ConfigureAwait(false);
        return outcomes.Select(o => before.FirstOrDefault(u => IsSameApp(u.Id, o.PackageId)) is { } old ? Confirm(o, old, scan) : o).ToList();
    }

    /// <summary>
    /// An app that is listed with the same old version was not updated. Another version or another scope is a second copy
    /// with the same ID, which gets its turn in the next run.
    /// </summary>
    public static InstallOutcome Confirm(InstallOutcome outcome, AvailableUpdate before, UpdateScanResult scan)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(scan);
        return outcome.Status == InstallStatus.Succeeded
            && scan.Updates.Any(u => IsSameApp(u.Id, outcome.PackageId) && u.NewVersion == outcome.Version
                && u.InstalledVersion == before.InstalledVersion && u.IsPerUser == before.IsPerUser)
                ? outcome with
                {
                    Status = InstallStatus.Failed,
                    ErrorCategory = ErrorCategory.PostVerificationFailed,
                    VerificationPassed = false,
                    Message = "The installer reported success, but Windows still shows the old version."
                }
                : outcome;
    }

    private static bool IsSameApp(string id, string otherId) => string.Equals(id, otherId, StringComparison.OrdinalIgnoreCase);

    internal static void SaveReport(string folder, AutomaticUpdateReport report) =>
        File.WriteAllText(Path.Combine(folder, ReportFile), JsonSerializer.Serialize(report, IpcJson.Options));

    internal static InstallOutcome Refusal(AvailableUpdate update, ErrorCategory category, string message)
    {
        var now = DateTimeOffset.UtcNow;
        return new InstallOutcome(update.Id, update.Name, update.NewVersion, InstallStatus.Failed, InstallMode.OnlineOnly, null, category, message, false, now, now);
    }

    private static InstallOutcome Outcome(ErrorCategory category, string message)
    {
        var now = DateTimeOffset.UtcNow;
        var isDone = category == ErrorCategory.None;
        return new InstallOutcome(OutcomeId, "RolloutBay", string.Empty, isDone ? InstallStatus.Succeeded : InstallStatus.Failed, InstallMode.OnlineOnly, null, category, message, isDone, now, now);
    }
}
