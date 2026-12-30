using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Security;

namespace RolloutBay.Infrastructure.Execution;

/// <summary>
/// Executes silent software uninstallation with Job Object process isolation,
/// bounded MSI 1618 busy retry, and post-uninstall Registry verification.
/// </summary>
public sealed class SoftwareUninstallService
{
    private static readonly HashSet<string> PartsOfWindows = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.WindowsStore", "Microsoft.StorePurchaseApp", "Microsoft.DesktopAppInstaller", "Microsoft.SecHealthUI"
    };

    private readonly IProcessRunner _processRunner;
    private readonly bool _allowPerUserRecords;
    private readonly Func<PackageDefinition, InstalledApplicationRecord?> _findInstalled;

    /// <param name="allowPerUserRecords">
    /// False in elevated processes: any program of the user can edit the uninstall command of a per-user record.
    /// Uninstallers that standard users can replace are refused then as well.
    /// </param>
    public SoftwareUninstallService(
        IProcessRunner? processRunner = null,
        bool allowPerUserRecords = true,
        Func<PackageDefinition, InstalledApplicationRecord?>? findInstalled = null)
    {
        _processRunner = processRunner ?? new ProcessJobRunner();
        _allowPerUserRecords = allowPerUserRecords;
        _findInstalled = findInstalled ?? InstalledSoftwareDetector.FindInstalledApplicationByPackage;
    }

    // The Worker does not trust the request: a pattern could name any app, and without these Windows cannot install apps.
    internal static bool MayRemoveForAllUsers(PackageDefinition package, string fullName)
    {
        var family = AppxPackageFinder.FamilyOf(fullName);
        var isExact = family is not null
            && (string.Equals(family, package.Detection?.AppxPackageFamily, StringComparison.OrdinalIgnoreCase)
                || string.Equals(family, package.Detection?.Target, StringComparison.OrdinalIgnoreCase));
        return isExact && !PartsOfWindows.Contains(family!.Split('_')[0]);
    }

    private static bool IsSame(InstalledApplicationRecord record, string identity) =>
        string.Equals(record.Identity, identity, StringComparison.OrdinalIgnoreCase);

    /// <param name="expectedIdentity">
    /// The <see cref="InstalledApplicationRecord.Identity"/> that the person confirmed. A name pattern can match more than one app.
    /// </param>
    public async Task<InstallOutcome> UninstallPackageAsync(
        PackageDefinition package,
        string? expectedIdentity = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        var product = InstalledApplicationRecord.OfficeProductOf(expectedIdentity ?? _findInstalled(package)?.RegistryKey);
        var outcome = await UninstallOneAsync(package, expectedIdentity, cancellationToken).ConfigureAwait(false);
        while (product is not null
            && outcome.Status is InstallStatus.Succeeded or InstallStatus.SucceededRebootRequired
            && _findInstalled(package) is { OfficeProduct: { } next, RegistryKey: { } nextLanguage }
            && string.Equals(next, product, StringComparison.OrdinalIgnoreCase))
        {
            var before = outcome;
            outcome = await UninstallOneAsync(package, nextLanguage, cancellationToken).ConfigureAwait(false);
            if (outcome.Status == InstallStatus.SkippedAlreadyInstalled) return before;
            if (outcome.Status == InstallStatus.Failed) return outcome with { Message = $"{before.Message} {outcome.Message}" };
            if (before.Status == InstallStatus.SucceededRebootRequired) outcome = outcome with { Status = before.Status };
        }

        return outcome;
    }

    private async Task<InstallOutcome> UninstallOneAsync(PackageDefinition package, string? expectedIdentity, CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;

        var installedRecord = _findInstalled(package);
        if (installedRecord is null)
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.SkippedAlreadyInstalled,
                Mode: InstallMode.OfflineOnly,
                ExitCode: 0,
                ErrorCategory: ErrorCategory.None,
                Message: $"Application '{package.DisplayName}' is not currently installed.",
                VerificationPassed: true,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        if (expectedIdentity is not null && !IsSame(installedRecord, expectedIdentity))
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: InstallMode.OfflineOnly,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: $"'{installedRecord.DisplayName}' is not the application that was confirmed, so it was not removed.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        if (installedRecord.IsPerUser && !_allowPerUserRecords)
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: InstallMode.OfflineOnly,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: $"Per-user application '{installedRecord.DisplayName}' must not be uninstalled with administrator rights.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        if (!_allowPerUserRecords && installedRecord.AppxPackageFullName is { } fullName && !MayRemoveForAllUsers(package, fullName))
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: InstallMode.OfflineOnly,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: $"'{installedRecord.DisplayName}' is part of Windows or was not named exactly, so it was not removed for all users.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        var plan = UninstallCommandBuilder.Build(installedRecord);
        if (plan is null)
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: InstallMode.OfflineOnly,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: $"No safe silent uninstall command could be constructed for '{installedRecord.DisplayName}'.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        if (!File.Exists(plan.FileName))
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: InstallMode.OfflineOnly,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SourceNotFound,
                Message: $"Uninstaller executable was not found: '{plan.FileName}'.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        if ((File.GetAttributes(plan.FileName) & FileAttributes.ReparsePoint) != 0)
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: InstallMode.OfflineOnly,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: $"Uninstaller symlink/reparse point blocked for security: '{plan.FileName}'.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        if (!_allowPerUserRecords && ProtectedFolders.CanBeReplacedByStandardUsers(plan.FileName))
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: InstallMode.OfflineOnly,
                ExitCode: null,
                ErrorCategory: ErrorCategory.SecurityPolicyViolation,
                Message: $"The uninstaller can be replaced by standard users, so it was not run with administrator rights: '{plan.FileName}'.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        var request = new ProcessExecutionRequest(
            FileName: plan.FileName,
            Arguments: plan.Arguments,
            WorkingDirectory: Path.GetDirectoryName(plan.FileName),
            TimeoutSeconds: AdapterOutcomeHelper.TimeLimit(package));

        ProcessExecutionResult? lastResult = null;
        for (var attempt = 0; attempt <= 2; attempt++)
        {
            lastResult = await _processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
            if (lastResult.TimedOut || lastResult.ExitCode != 1618 || attempt == 2)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }

        if (lastResult is null || lastResult.TimedOut)
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: InstallMode.OfflineOnly,
                ExitCode: null,
                ErrorCategory: ErrorCategory.Timeout,
                Message: "Uninstall timed out and was terminated safely.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        // With a name pattern, another app can show up now that the first one is gone.
        bool IsStillPresent() => _findInstalled(package) is { } remaining
            && (installedRecord.Identity is not { } removed || IsSame(remaining, removed));

        var exitOk = lastResult.ExitCode is 0 or 3010 or 1641 or 1605
            || lastResult.ExitCode == plan.OwnSuccessCode
            || (lastResult.ExitCode == plan.RemovedWithLeftoversCode && !IsStillPresent());
        if (!exitOk)
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: InstallMode.OfflineOnly,
                ExitCode: lastResult.ExitCode,
                ErrorCategory: ErrorCategory.InstallerError,
                Message: $"Uninstaller exited with code {lastResult.ExitCode}.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        // Verify post-uninstall removal from Registry / appwiz.cpl
        if (IsStillPresent())
        {
            return new InstallOutcome(
                PackageId: package.Id,
                PackageName: package.DisplayName,
                Version: package.Version,
                Status: InstallStatus.Failed,
                Mode: InstallMode.OfflineOnly,
                ExitCode: lastResult.ExitCode,
                ErrorCategory: ErrorCategory.PostVerificationFailed,
                Message: $"Uninstaller exited ({lastResult.ExitCode}), but '{installedRecord.DisplayName}' is still registered in Windows.",
                VerificationPassed: false,
                StartedAtUtc: startedAt,
                FinishedAtUtc: DateTimeOffset.UtcNow);
        }

        var status = lastResult.ExitCode is 3010 or 1641
            ? InstallStatus.SucceededRebootRequired
            : InstallStatus.Succeeded;

        return new InstallOutcome(
            PackageId: package.Id,
            PackageName: package.DisplayName,
            Version: package.Version,
            Status: status,
            Mode: InstallMode.OfflineOnly,
            ExitCode: lastResult.ExitCode,
            ErrorCategory: ErrorCategory.None,
            Message: $"Uninstalled '{installedRecord.DisplayName}' successfully ({plan.StrategyDescription}).",
            VerificationPassed: true,
            StartedAtUtc: startedAt,
            FinishedAtUtc: DateTimeOffset.UtcNow);
    }
}
