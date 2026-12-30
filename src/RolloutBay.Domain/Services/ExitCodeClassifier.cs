using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Domain.Services;

public sealed record ExitCodeEvaluation(
    ExitCodeOutcome Outcome,
    ErrorCategory ErrorCategory,
    string Description);

/// <summary>
/// Interprets installer process exit codes according to package overrides
/// and installer-type semantics (MSI, Inno Setup, NSIS, WiX Burn, etc.).
/// </summary>
public static class ExitCodeClassifier
{
    public static ExitCodeEvaluation Classify(PackageDefinition package, int exitCode)
    {
        ArgumentNullException.ThrowIfNull(package);

        if (package.RebootRequiredExitCodes.Contains(exitCode))
        {
            return new ExitCodeEvaluation(
                ExitCodeOutcome.SuccessRebootRequired,
                ErrorCategory.None,
                $"Installation succeeded; system restart required (exit code {exitCode}).");
        }

        if (package.SuccessExitCodes.Contains(exitCode))
        {
            return new ExitCodeEvaluation(
                ExitCodeOutcome.Success,
                ErrorCategory.None,
                $"Installation succeeded (exit code {exitCode}).");
        }

        if (exitCode == 1641)
        {
            // Windows Installer code that bundles and setup programs pass on unchanged.
            return new ExitCodeEvaluation(ExitCodeOutcome.SuccessRebootRequired, ErrorCategory.None, "Installer succeeded and started a restart (1641).");
        }

        return package.InstallerType switch
        {
            InstallerType.Msi => ClassifyMsi(exitCode),
            InstallerType.ExeWixBurn => ClassifyWixBurn(exitCode),
            InstallerType.ExeInnoSetup => ClassifyInnoSetup(exitCode),
            InstallerType.ExeNsis => ClassifyNsis(exitCode),
            _ => ClassifyGeneric(exitCode)
        };
    }

    private static ExitCodeEvaluation ClassifyMsi(int exitCode) => exitCode switch
    {
        0 => new(ExitCodeOutcome.Success, ErrorCategory.None, "MSI installation completed successfully."),
        3010 => new(ExitCodeOutcome.SuccessRebootRequired, ErrorCategory.None, "MSI succeeded; restart required (3010)."),
        1618 => new(ExitCodeOutcome.RetryableBusy, ErrorCategory.InstallerError, "Another Windows Installer transaction is already in progress (1618)."),
        1638 => new(ExitCodeOutcome.AlreadyInstalled, ErrorCategory.AlreadyInstalled, "Another version of this product is already installed (1638)."),
        1602 => new(ExitCodeOutcome.Cancelled, ErrorCategory.InstallerError, "MSI installation was cancelled (1602)."),
        1603 => new(ExitCodeOutcome.Failure, ErrorCategory.InstallerError, "Fatal error during MSI installation (1603)."),
        1619 => new(ExitCodeOutcome.Failure, ErrorCategory.SourceNotFound, "MSI package could not be opened (1619)."),
        1625 => new(ExitCodeOutcome.Failure, ErrorCategory.SecurityPolicyViolation, "Installation prohibited by system policy (1625)."),
        _ => new(ExitCodeOutcome.Failure, ErrorCategory.InstallerError, $"MSI installation failed with exit code {exitCode}.")
    };

    private static ExitCodeEvaluation ClassifyWixBurn(int exitCode) => exitCode switch
    {
        0 => new(ExitCodeOutcome.Success, ErrorCategory.None, "Bundle installation completed successfully."),
        3010 => new(ExitCodeOutcome.SuccessRebootRequired, ErrorCategory.None, "Bundle succeeded; restart required (3010)."),
        1638 => new(ExitCodeOutcome.AlreadyInstalled, ErrorCategory.AlreadyInstalled, "A newer version is already installed (1638)."),
        1602 => new(ExitCodeOutcome.Cancelled, ErrorCategory.InstallerError, "Bundle installation cancelled (1602)."),
        _ => new(ExitCodeOutcome.Failure, ErrorCategory.InstallerError, $"WiX Burn installer failed with exit code {exitCode}.")
    };

    private static ExitCodeEvaluation ClassifyInnoSetup(int exitCode) => exitCode switch
    {
        0 => new(ExitCodeOutcome.Success, ErrorCategory.None, "Inno Setup completed successfully."),
        3010 => new(ExitCodeOutcome.SuccessRebootRequired, ErrorCategory.None, "Inno Setup succeeded; restart required (3010)."),
        2 or 5 => new(ExitCodeOutcome.Cancelled, ErrorCategory.InstallerError, $"Inno Setup cancelled (exit code {exitCode})."),
        _ => new(ExitCodeOutcome.Failure, ErrorCategory.InstallerError, $"Inno Setup failed with exit code {exitCode}.")
    };

    private static ExitCodeEvaluation ClassifyNsis(int exitCode) => exitCode switch
    {
        0 => new(ExitCodeOutcome.Success, ErrorCategory.None, "NSIS installer completed successfully."),
        1 => new(ExitCodeOutcome.Cancelled, ErrorCategory.InstallerError, "NSIS installation aborted by user (1)."),
        _ => new(ExitCodeOutcome.Failure, ErrorCategory.InstallerError, $"NSIS installation failed with exit code {exitCode}.")
    };

    private static ExitCodeEvaluation ClassifyGeneric(int exitCode) => exitCode switch
    {
        0 => new(ExitCodeOutcome.Success, ErrorCategory.None, "Installer completed successfully."),
        3010 => new(ExitCodeOutcome.SuccessRebootRequired, ErrorCategory.None, "Installer succeeded; restart required (3010)."),
        _ => new(ExitCodeOutcome.Failure, ErrorCategory.InstallerError, $"Installer exited with unexpected code {exitCode}.")
    };
}
