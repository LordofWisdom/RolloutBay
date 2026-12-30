using System.ComponentModel;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Execution;

namespace RolloutBay.Infrastructure.Updates;

/// <summary>Updates one installed app with WinGet, which checks the hash of every download itself.</summary>
/// <param name="onlyForEveryone">
/// Required with administrator rights. WinGet would otherwise also follow the entries of the current user, and an entry names the
/// uninstaller that runs before the update: any program of that user could then have its own command run as administrator.
/// </param>
public sealed class WinGetUpdater(IProcessRunner processRunner, string? wingetExecutable, bool onlyForEveryone)
{
    private const int TimeoutSeconds = 1800;

    public async Task<InstallOutcome> UpdateAsync(string id, string name, string newVersion, CancellationToken cancellationToken = default)
    {
        var startedAt = DateTimeOffset.UtcNow;
        InstallOutcome Outcome(InstallStatus status, ErrorCategory category, string message, int? exitCode = null) =>
            new(id, name, newVersion, status, InstallMode.OnlineOnly, exitCode, category, message,
                status is InstallStatus.Succeeded or InstallStatus.SucceededRebootRequired, startedAt, DateTimeOffset.UtcNow);

        if (!UpdateInstruction.IsPackageId(id))
        {
            return Outcome(InstallStatus.Failed, ErrorCategory.SecurityPolicyViolation, "Invalid WinGet package ID.");
        }

        if (wingetExecutable is null)
        {
            return Outcome(InstallStatus.Failed, ErrorCategory.SourceNotFound, "WinGet is not available for this account.");
        }

        if (!await WinGetSourceTrust.IsOfficialAsync(processRunner, wingetExecutable, cancellationToken).ConfigureAwait(false))
        {
            return Outcome(InstallStatus.Failed, ErrorCategory.IntegrityVerificationFailed, WinGetSourceTrust.UntrustedMessage);
        }

        ProcessExecutionResult run;
        try
        {
            string[] scope = onlyForEveryone ? ["--scope", "machine"] : [];
            run = await processRunner.RunAsync(
                new ProcessExecutionRequest(
                    wingetExecutable,
                    ["upgrade", "--id", id, "--exact", "--silent", "--source", "winget", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity", .. scope],
                    TimeoutSeconds: TimeoutSeconds,
                    EnvironmentVariables: WinGetLocator.GetSystemAccountEnvironment(wingetExecutable),
                    Utf8Output: true),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return Outcome(InstallStatus.Failed, ErrorCategory.InstallerError, $"WinGet could not be started: {ex.Message}");
        }

        if (run.TimedOut)
        {
            return Outcome(InstallStatus.Failed, ErrorCategory.Timeout, $"WinGet did not finish within {TimeoutSeconds}s and was stopped.");
        }

        var (status, category) = Explain(run.ExitCode);
        return Outcome(status, category, $"WinGet returned 0x{run.ExitCode:X8}.", run.ExitCode);
    }

    internal static bool IsNothingToUpdate(int exitCode) => unchecked((uint)exitCode) is 0x8A150014 or 0x8A15002B;

    private static (InstallStatus Status, ErrorCategory Category) Explain(int exitCode) => unchecked((uint)exitCode) switch
    {
        0 => (InstallStatus.Succeeded, ErrorCategory.None),
        0x8A150109 or 0x8A15010B => (InstallStatus.SucceededRebootRequired, ErrorCategory.None),
        0x8A15002B or 0x8A15004F => (InstallStatus.SkippedAlreadyInstalled, ErrorCategory.None),
        0x8A150101 or 0x8A150103 or 0x8A150111 => (InstallStatus.Failed, ErrorCategory.AppInUse),
        0x8A150011 or 0x8A15002D => (InstallStatus.Failed, ErrorCategory.IntegrityVerificationFailed),
        0x8A150014 => (InstallStatus.Failed, ErrorCategory.SourceNotFound),
        0x8A150104 or 0x8A150110 => (InstallStatus.Failed, ErrorCategory.DependencyFailed),
        0x8A15010C => (InstallStatus.Cancelled, ErrorCategory.None),
        _ when WinGetInstallerAdapter.IsNetworkFailure(exitCode) => (InstallStatus.Failed, ErrorCategory.NetworkInterrupted),
        _ => (InstallStatus.Failed, ErrorCategory.InstallerError)
    };
}
