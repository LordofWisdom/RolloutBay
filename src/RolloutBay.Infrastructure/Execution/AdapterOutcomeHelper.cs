using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;

namespace RolloutBay.Infrastructure.Execution;

internal static class AdapterOutcomeHelper
{
    /// <summary>Stopping an installer halfway does more harm than waiting; the user can stop it at any time.</summary>
    private const int MinimumTimeoutSeconds = 1800;

    /// <summary>WinGet also downloads the app, and Microsoft 365 loads about 3 GB on its own.</summary>
    private const int MinimumDownloadTimeoutSeconds = 7200;

    public static int DownloadTimeLimit(PackageDefinition package) => Math.Max(package.TimeoutSeconds, MinimumDownloadTimeoutSeconds);

    public static int TimeLimit(PackageDefinition package) => Math.Max(package.TimeoutSeconds, MinimumTimeoutSeconds);

    public static InstallOutcome FromProcessResult(
        PackageDefinition package,
        InstallMode mode,
        ProcessExecutionResult result,
        DateTimeOffset startedAtUtc)
    {
        var finishedAtUtc = DateTimeOffset.UtcNow;

        if (result.TimedOut)
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: mode,
                ExitCode: null,
                ErrorCategory: ErrorCategory.Timeout,
                Message: $"Installation timed out after {(int)result.Duration.TotalSeconds}s and was terminated via Job Object.",
                VerificationPassed: false,
                StartedAtUtc: startedAtUtc,
                FinishedAtUtc: finishedAtUtc);
        }

        var evaluation = ExitCodeClassifier.Classify(package, result.ExitCode);
        var status = evaluation.Outcome switch
        {
            ExitCodeOutcome.Success => InstallStatus.Succeeded,
            ExitCodeOutcome.SuccessRebootRequired => InstallStatus.SucceededRebootRequired,
            ExitCodeOutcome.AlreadyInstalled => InstallStatus.SkippedAlreadyInstalled,
            ExitCodeOutcome.Cancelled => InstallStatus.Cancelled,
            _ => InstallStatus.Failed
        };

        return new InstallOutcome(
            PackageId: package.Id,
            PackageName: package.DisplayName,
            Version: package.Version,
            Status: status,
            Mode: mode,
            ExitCode: result.ExitCode,
            ErrorCategory: evaluation.ErrorCategory,
            Message: evaluation.Description,
            VerificationPassed: status is InstallStatus.Succeeded or InstallStatus.SucceededRebootRequired or InstallStatus.SkippedAlreadyInstalled,
            StartedAtUtc: startedAtUtc,
            FinishedAtUtc: finishedAtUtc);
    }

    public static void ValidateSafeArguments(IEnumerable<string> arguments)
    {
        foreach (var arg in arguments)
        {
            foreach (var ch in arg)
            {
                // Reject ASCII control chars (except tab), DEL, and Unicode BiDi override/isolate spoofing chars.
                if ((ch < 0x20 && ch != '\t')
                    || ch == 0x7F
                    || ch is >= '\u202A' and <= '\u202E'
                    || ch is >= '\u2066' and <= '\u2069')
                {
                    throw new InvalidOperationException("Installer argument contains forbidden control or BiDi spoofing characters.");
                }
            }
        }
    }
}
