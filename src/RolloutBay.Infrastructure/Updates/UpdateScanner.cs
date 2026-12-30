using System.ComponentModel;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Execution;

namespace RolloutBay.Infrastructure.Updates;

public enum UpdateScanProblem
{
    None,
    WinGetMissing,
    UntrustedSource,
    Failed
}

public sealed record UpdateScanResult(IReadOnlyList<AvailableUpdate> Updates, UpdateScanProblem Problem = UpdateScanProblem.None, int? ExitCode = null, int Unreadable = 0)
{
    public bool Succeeded => Problem == UpdateScanProblem.None;
}

/// <summary>Compares every app on this computer with the WinGet community source. Nothing is installed or sent.</summary>
/// <param name="onlyForEveryone">Leaves out the apps of the current user, whose entries every program of that user can change.</param>
public sealed class UpdateScanner(IProcessRunner processRunner, string? wingetExecutable, bool onlyForEveryone)
{
    /// <summary>For the person at the computer.</summary>
    public static UpdateScanner CreateDefault() => new(new ProcessJobRunner(), WinGetLocator.FindProtectedExecutable(), onlyForEveryone: false);

    public async Task<UpdateScanResult> ScanAsync(CancellationToken cancellationToken = default)
    {
        if (wingetExecutable is null)
        {
            return new UpdateScanResult([], UpdateScanProblem.WinGetMissing);
        }

        if (!await WinGetSourceTrust.IsOfficialAsync(processRunner, wingetExecutable, cancellationToken).ConfigureAwait(false))
        {
            return new UpdateScanResult([], UpdateScanProblem.UntrustedSource);
        }

        var all = await RunAsync(wingetExecutable, onlyForEveryone, cancellationToken).ConfigureAwait(false);
        if (onlyForEveryone || all.Updates.Count == 0)
        {
            return all;
        }

        // WinGet does not say for whom an app is installed, but it can leave out the apps of the user.
        var forEveryone = await RunAsync(wingetExecutable, true, cancellationToken).ConfigureAwait(false);
        return forEveryone.Succeeded
            ? all with { Updates = all.Updates.Select(u => u with { IsPerUser = forEveryone.Updates.All(e => !string.Equals(e.Id, u.Id, StringComparison.OrdinalIgnoreCase)) }).ToList() }
            : forEveryone;
    }

    private async Task<UpdateScanResult> RunAsync(string winget, bool forEveryone, CancellationToken cancellationToken)
    {
        ProcessExecutionResult run;
        try
        {
            string[] scope = forEveryone ? ["--scope", "machine"] : [];
            run = await processRunner.RunAsync(
                new ProcessExecutionRequest(
                    winget,
                    ["upgrade", "--source", "winget", "--accept-source-agreements", "--disable-interactivity", .. scope],
                    TimeoutSeconds: 300,
                    EnvironmentVariables: WinGetLocator.GetSystemAccountEnvironment(winget),
                    Utf8Output: true),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new UpdateScanResult([], UpdateScanProblem.Failed);
        }

        if (run.TimedOut || (run.ExitCode != 0 && !WinGetUpdater.IsNothingToUpdate(run.ExitCode)))
        {
            return new UpdateScanResult([], UpdateScanProblem.Failed, run.ExitCode);
        }

        var (updates, unreadable) = WinGetUpgradeTable.Read(run.StandardOutput);
        return updates.Count == 0 && unreadable > 0
            ? new UpdateScanResult([], UpdateScanProblem.Failed, run.ExitCode, unreadable)
            : new UpdateScanResult(updates.OrderBy(update => update.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), Unreadable: unreadable);
    }
}
