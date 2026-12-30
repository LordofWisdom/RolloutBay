using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;

namespace RolloutBay.Application.Setup;

/// <summary>What the setup screen shows. The user sees exactly one of these at a time.</summary>
public enum SetupStep
{
    Checking,
    Tampered,
    NoSets,
    ChooseSet,
    Ready,
    NothingToInstall,
    Blocked,
    Preparing,
    AwaitingApproval,
    Installing,
    Stopping,
    Done,
    RestartNeeded,
    ApprovalDenied,
    SomeFailed,
    Stopped
}

public enum SetupRowState
{
    Planned,
    AlreadyInstalled,
    Blocked,
    Preparing,
    Queued,
    Installing,
    Installed,
    Failed,
    WaitsForOther,
    Incompatible,
    Interrupted,
    NotInstalled
}

public sealed record SetupSituation
{
    public bool IsLoaded { get; init; }
    public bool IsTampered { get; init; }
    public int SetCount { get; init; }
    public bool HasSelection { get; init; }
    public int ToInstall { get; init; }
    public bool CanProceed { get; init; }
    public bool IsRunning { get; init; }
    public bool StopRequested { get; init; }
    public InstallActivityKind? Activity { get; init; }

    /// <summary>The latest result of every package; null before the first run.</summary>
    public IReadOnlyCollection<InstallOutcome>? Results { get; init; }
}

public static class SetupScreen
{
    public static SetupStep Decide(SetupSituation situation)
    {
        ArgumentNullException.ThrowIfNull(situation);

        if (situation.IsRunning)
        {
            return situation switch
            {
                { StopRequested: true } => SetupStep.Stopping,
                { Activity: InstallActivityKind.AwaitingApproval } => SetupStep.AwaitingApproval,
                { Activity: InstallActivityKind.Installing } => SetupStep.Installing,
                _ => SetupStep.Preparing
            };
        }

        return situation switch
        {
            { IsTampered: true } => SetupStep.Tampered,
            { Results: { } results } => DecideResult(results, situation.StopRequested),
            { IsLoaded: false } => SetupStep.Checking,
            { HasSelection: false, SetCount: 0 } => SetupStep.NoSets,
            { HasSelection: false } => SetupStep.ChooseSet,
            { ToInstall: 0 } => SetupStep.NothingToInstall,
            { CanProceed: false } => SetupStep.Blocked,
            _ => SetupStep.Ready
        };
    }

    public static SetupRowState RowState(InstallOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        return outcome.Status switch
        {
            InstallStatus.Succeeded or InstallStatus.SucceededRebootRequired => SetupRowState.Installed,
            InstallStatus.SkippedAlreadyInstalled => SetupRowState.AlreadyInstalled,
            InstallStatus.SkippedDependencyFailed => SetupRowState.WaitsForOther,
            InstallStatus.SkippedIncompatible => SetupRowState.Incompatible,
            InstallStatus.Cancelled when outcome.Message is CancelledOutcomes.WhileRunningMessage or CancelledOutcomes.UnknownStateMessage => SetupRowState.Interrupted,
            InstallStatus.Cancelled => SetupRowState.NotInstalled,
            _ => SetupRowState.Failed
        };
    }

    public static bool IsOnThisPc(InstallOutcome outcome) =>
        RowState(outcome) is SetupRowState.Installed or SetupRowState.AlreadyInstalled;

    /// <summary>Apps that another chosen app needs: the engine would add them again, so they cannot be taken off the list.</summary>
    public static IReadOnlySet<string> NeededByOthers(IEnumerable<PackageDefinition> planned) =>
        planned.SelectMany(p => p.Prerequisites).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Incompatible packages are left out: repeating them cannot help.</summary>
    public static IReadOnlyList<string> RetryIds(IEnumerable<InstallOutcome> results) =>
        results.Where(o => !IsOnThisPc(o) && o.Status != InstallStatus.SkippedIncompatible).Select(o => o.PackageId).ToList();

    /// <summary>
    /// The engine adds prerequisites by itself. Those that are already done are taken out, so that a retry never installs
    /// them a second time when a package has no detection rule.
    /// </summary>
    public static IReadOnlyList<PackageDefinition> WithoutFinishedPrerequisites(
        IEnumerable<PackageDefinition> catalog,
        IEnumerable<InstallOutcome> results)
    {
        var finished = results.Where(IsOnThisPc).Select(o => o.PackageId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return catalog.Select(p => p.Prerequisites.Any(finished.Contains) ? Copy(p, p.Prerequisites.Where(id => !finished.Contains(id)).ToList()) : p).ToList();
    }

    private static SetupStep DecideResult(IReadOnlyCollection<InstallOutcome> results, bool stopRequested)
    {
        if (results.All(IsOnThisPc))
        {
            return results.Any(o => o.Status == InstallStatus.SucceededRebootRequired) ? SetupStep.RestartNeeded : SetupStep.Done;
        }

        if (stopRequested)
        {
            return SetupStep.Stopped;
        }

        return results.Any(o => o.ErrorCategory == ErrorCategory.ElevationDenied) && results.All(o => o.Status != InstallStatus.Failed)
            ? SetupStep.ApprovalDenied
            : SetupStep.SomeFailed;
    }

    private static PackageDefinition Copy(PackageDefinition p, List<string> prerequisites) => new()
    {
        Id = p.Id,
        DisplayName = p.DisplayName,
        Vendor = p.Vendor,
        Version = p.Version,
        Category = p.Category,
        Architectures = p.Architectures,
        MinOsBuild = p.MinOsBuild,
        InstallerType = p.InstallerType,
        Scope = p.Scope,
        RequiresElevation = p.RequiresElevation,
        Source = p.Source,
        SilentArguments = p.SilentArguments,
        Prerequisites = prerequisites,
        TimeoutSeconds = p.TimeoutSeconds,
        SuccessExitCodes = p.SuccessExitCodes,
        RebootRequiredExitCodes = p.RebootRequiredExitCodes,
        Detection = p.Detection,
        LicenseNote = p.LicenseNote
    };
}
