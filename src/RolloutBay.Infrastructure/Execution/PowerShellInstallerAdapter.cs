using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Execution;

/// <summary>
/// Executes hash/signature-verified PowerShell installation scripts strictly via
/// <c>-NoProfile -NonInteractive -File</c> without shell string concatenation.
/// </summary>
public sealed class PowerShellInstallerAdapter : IInstallerAdapter
{
    private readonly IProcessRunner _processRunner;

    public PowerShellInstallerAdapter(IProcessRunner processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public bool CanHandle(InstallerType installerType) => installerType == InstallerType.PowerShellScript;

    public async Task<InstallOutcome> InstallAsync(
        PackageDefinition package,
        string verifiedFilePath,
        InstallMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedFilePath);

        var startedAt = DateTimeOffset.UtcNow;

        if (!string.Equals(Path.GetExtension(verifiedFilePath), ".ps1", StringComparison.OrdinalIgnoreCase))
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: mode,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: "PowerShellInstallerAdapter only accepts .ps1 script files.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        if (File.Exists(verifiedFilePath) && (File.GetAttributes(verifiedFilePath) & FileAttributes.ReparsePoint) != 0)
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: mode,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: "Symlink/reparse point rejected for PowerShell script.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        foreach (var arg in package.SilentArguments)
        {
            var t = arg.Trim();
            if (t.Equals("-Command", StringComparison.OrdinalIgnoreCase)
                || t.Equals("-c", StringComparison.OrdinalIgnoreCase)
                || t.Equals("-EncodedCommand", StringComparison.OrdinalIgnoreCase)
                || t.Equals("-enc", StringComparison.OrdinalIgnoreCase)
                || t.Equals("-ec", StringComparison.OrdinalIgnoreCase)
                || t.Equals("-ExecutionPolicy", StringComparison.OrdinalIgnoreCase))
            {
                return new InstallOutcome(
                    PackageId: package.Id,
                    PackageName: package.DisplayName,
                    Version: package.Version,
                    Status: InstallStatus.Failed,
                    Mode: mode,
                    ExitCode: null,
                    ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                    Message: $"Forbidden PowerShell host switch '{t}' rejected in script arguments.",
                    VerificationPassed: false,
                    StartedAtUtc: startedAt,
                    FinishedAtUtc: DateTimeOffset.UtcNow);
            }
        }

        var powerShellPath = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");

        var arguments = new List<string>
        {
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            verifiedFilePath
        };
        arguments.AddRange(package.SilentArguments);

        AdapterOutcomeHelper.ValidateSafeArguments(arguments);

        var request = new ProcessExecutionRequest(
            FileName: powerShellPath,
            Arguments: arguments,
            WorkingDirectory: Path.GetDirectoryName(verifiedFilePath),
            TimeoutSeconds: package.TimeoutSeconds);

        var result = await _processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        return AdapterOutcomeHelper.FromProcessResult(package, mode, result, startedAt);
    }
}
