using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Execution;

/// <summary>
/// Installs MSIX / AppX / MSIXBundle packages using Add-AppxProvisionedPackage (PerMachine)
/// or Add-AppxPackage (PerUser) via non-interactive PowerShell with a static zero-interpolation
/// command receiving the verified path strictly through a dedicated environment variable
/// (eliminating ASCII &amp; Unicode smart-quote command injection completely).
/// </summary>
public sealed class MsixInstallerAdapter : IInstallerAdapter
{
    private const string PackagePathEnvVar = "RB_MSIX_PATH";

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".msix", ".msixbundle", ".appx", ".appxbundle"
    };

    private readonly IProcessRunner _processRunner;

    public MsixInstallerAdapter(IProcessRunner processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public bool CanHandle(InstallerType installerType) => installerType == InstallerType.MsixBundle;

    public async Task<InstallOutcome> InstallAsync(
        PackageDefinition package,
        string verifiedFilePath,
        InstallMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedFilePath);

        var startedAt = DateTimeOffset.UtcNow;

        var ext = Path.GetExtension(verifiedFilePath);
        if (!AllowedExtensions.Contains(ext))
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: mode,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: $"MsixInstallerAdapter rejected unsupported extension '{ext}'.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        // Static zero-interpolation command: path is delivered strictly via RB_MSIX_PATH env var,
        // neutralizing ASCII single quotes AND PowerShell Unicode smart-quote (U+2018..U+201B) parser breaks!
        var psCommand = package.Scope == InstallScope.PerMachine
            ? $"$ErrorActionPreference = 'Stop'; Add-AppxProvisionedPackage -Online -PackagePath $env:{PackagePathEnvVar} -SkipLicense | Out-Null"
            : $"$ErrorActionPreference = 'Stop'; Add-AppxPackage -Path $env:{PackagePathEnvVar}";

        var powerShellPath = Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");

        var arguments = new List<string>
        {
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-Command",
            psCommand
        };

        AdapterOutcomeHelper.ValidateSafeArguments(arguments);
        AdapterOutcomeHelper.ValidateSafeArguments([verifiedFilePath]);

        var envVars = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PackagePathEnvVar] = verifiedFilePath
        };

        var request = new ProcessExecutionRequest(
            FileName: powerShellPath,
            Arguments: arguments,
            WorkingDirectory: Path.GetDirectoryName(verifiedFilePath),
            TimeoutSeconds: AdapterOutcomeHelper.TimeLimit(package),
            EnvironmentVariables: envVars);

        var result = await _processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        return AdapterOutcomeHelper.FromProcessResult(package, mode, result, startedAt);
    }
}
