using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Updates;

namespace RolloutBay.Infrastructure.Ipc;

/// <summary>
/// Runs the batches received by the elevated worker, one package at a time.
/// Lives outside the worker executable so it can be tested without elevation.
/// </summary>
public sealed class WorkerBatchExecutor
{
    private readonly IStagingManager _stagingManager;
    private readonly IIntegrityVerifier _integrityVerifier;
    private readonly IAuthenticodeVerifier _authenticodeVerifier;
    private readonly Func<PackageDefinition, SoftwareDetectionResult> _detectPackage;
    private readonly Func<InstallerType, IInstallerAdapter> _resolveAdapter;

    public WorkerBatchExecutor(
        IStagingManager stagingManager,
        IIntegrityVerifier integrityVerifier,
        IAuthenticodeVerifier authenticodeVerifier,
        Func<PackageDefinition, SoftwareDetectionResult> detectPackage,
        Func<InstallerType, IInstallerAdapter> resolveAdapter)
    {
        _stagingManager = stagingManager;
        _integrityVerifier = integrityVerifier;
        _authenticodeVerifier = authenticodeVerifier;
        _detectPackage = detectPackage;
        _resolveAdapter = resolveAdapter;
    }

    public static async Task ExecuteUninstallBatchAsync(
        SoftwareUninstallService uninstallService,
        IpcExecuteBatchRequest request,
        Func<InstallOutcome, Task> emitOutcome,
        CancellationToken cancellationToken)
    {
        foreach (var package in request.OrderedPackages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startedAt = DateTimeOffset.UtcNow;
            InstallOutcome outcome;
            if (request.UninstallTargets?.GetValueOrDefault(package.Id) is not { Length: > 0 } confirmed)
            {
                await emitOutcome(new InstallOutcome(
                    package.Id,
                    package.DisplayName,
                    package.Version,
                    InstallStatus.Failed,
                    request.Mode,
                    null,
                    ErrorCategory.SecurityPolicyViolation,
                    "The request does not name exactly which installed application to remove.",
                    false,
                    startedAt,
                    DateTimeOffset.UtcNow)).ConfigureAwait(false);
                continue;
            }

            try
            {
                outcome = await uninstallService.UninstallPackageAsync(package, confirmed, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                outcome = new InstallOutcome(
                    package.Id,
                    package.DisplayName,
                    package.Version,
                    InstallStatus.Failed,
                    request.Mode,
                    null,
                    ErrorCategory.InstallerError,
                    $"Unexpected uninstall failure isolated: {ex.Message}",
                    false,
                    startedAt,
                    DateTimeOffset.UtcNow);
            }

            await emitOutcome(outcome).ConfigureAwait(false);
        }
    }

    /// <summary>An installed app is not in the catalog, so its WinGet ID stands for it.</summary>
    public static PackageDefinition ToPackage(AvailableUpdate update) => new()
    {
        Id = update.Id,
        DisplayName = update.Name,
        Version = update.NewVersion
    };

    /// <summary>
    /// The caller has no administrator rights, so it only names IDs. What is installed for everyone, and whether its old
    /// uninstaller may run with administrator rights, is found out here.
    /// </summary>
    public static async Task ExecuteUpdateBatchAsync(
        UpdateScanner scanner,
        WinGetUpdater updater,
        Func<string, string?> findProblem,
        IpcExecuteBatchRequest request,
        Func<InstallOutcome, Task> emitOutcome,
        Func<string, Task> emitStarted,
        CancellationToken cancellationToken)
    {
        var scan = await scanner.ScanAsync(cancellationToken).ConfigureAwait(false);
        foreach (var package in request.OrderedPackages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startedAt = DateTimeOffset.UtcNow;
            await emitStarted(package.Id).ConfigureAwait(false);
            var requested = new AvailableUpdate(package.Id, package.DisplayName, string.Empty, package.Version);
            var update = scan.Updates.FirstOrDefault(u => string.Equals(u.Id, package.Id, StringComparison.OrdinalIgnoreCase));
            var refusal = !scan.Succeeded ? AutomaticUpdateService.Refusal(requested, ErrorCategory.NetworkInterrupted, "WinGet could not list the installed apps.")
                : update is null ? AutomaticUpdateService.Refusal(requested, ErrorCategory.SecurityPolicyViolation, "WinGet has no update for an app with this ID that is installed for everyone.")
                : MachineUpdatePolicy.FindProblem(update, findProblem) is { } problem ? AutomaticUpdateService.Refusal(update, ErrorCategory.SecurityPolicyViolation, problem)
                : null;
            if (refusal is not null)
            {
                await emitOutcome(refusal).ConfigureAwait(false);
                continue;
            }

            try
            {
                await emitOutcome(await updater.UpdateAsync(update!.Id, update.Name, update.NewVersion, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await emitOutcome(CancelledOutcomes.WhileRunning(package, request.Mode, startedAt)).ConfigureAwait(false);
                throw;
            }
        }
    }

    public async Task ExecuteInstallBatchAsync(
        IpcExecuteBatchRequest request,
        Func<InstallOutcome, Task> emitOutcome,
        Func<string, Task> emitStarted,
        CancellationToken cancellationToken)
    {
        var failedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var package in request.OrderedPackages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var startedAt = DateTimeOffset.UtcNow;

            var failedPrereq = package.Prerequisites.FirstOrDefault(p => failedPackages.Contains(p));
            if (failedPrereq is not null)
            {
                failedPackages.Add(package.Id);
                await emitOutcome(new InstallOutcome(
                    package.Id,
                    package.DisplayName,
                    package.Version,
                    InstallStatus.SkippedDependencyFailed,
                    request.Mode,
                    null,
                    ErrorCategory.DependencyFailed,
                    $"Skipped because prerequisite '{failedPrereq}' failed.",
                    false,
                    startedAt,
                    DateTimeOffset.UtcNow)).ConfigureAwait(false);
                continue;
            }

            if (package.Detection is not null)
            {
                var preCheck = _detectPackage(package);
                if (preCheck.IsInstalled)
                {
                    await emitOutcome(new InstallOutcome(
                        package.Id,
                        package.DisplayName,
                        package.Version,
                        InstallStatus.SkippedAlreadyInstalled,
                        request.Mode,
                        null,
                        ErrorCategory.AlreadyInstalled,
                        preCheck.Message,
                        true,
                        startedAt,
                        DateTimeOffset.UtcNow)).ConfigureAwait(false);
                    continue;
                }
            }

            await emitStarted(package.Id).ConfigureAwait(false);
            InstallOutcome outcome;
            try
            {
                string verifiedPath;
                if (package.InstallerType == InstallerType.WinGet)
                {
                    verifiedPath = string.Empty;
                }
                else
                {
                    if (!request.PackageSourcePaths.TryGetValue(package.Id, out var sourcePath) || !File.Exists(sourcePath))
                    {
                        failedPackages.Add(package.Id);
                        await emitOutcome(new InstallOutcome(
                            package.Id,
                            package.DisplayName,
                            package.Version,
                            InstallStatus.Failed,
                            request.Mode,
                            null,
                            ErrorCategory.SourceNotFound,
                            $"Source installer file not found for '{package.Id}'.",
                            false,
                            startedAt,
                            DateTimeOffset.UtcNow)).ConfigureAwait(false);
                        continue;
                    }

                    // TOCTOU protection: stage to the admin-only folder first, then verify.
                    var staged = await _stagingManager.StageFileAsync(sourcePath, package.Id, cancellationToken).ConfigureAwait(false);
                    verifiedPath = staged.StagedFilePath;

                    // Always enforced: the unelevated caller must not be able to switch verification off.
                    var trust = await InstallerTrustPolicy.EvaluateAsync(
                        verifiedPath,
                        package.Source,
                        requireSha256: true,
                        requireAuthenticode: true,
                        _integrityVerifier,
                        _authenticodeVerifier,
                        cancellationToken).ConfigureAwait(false);
                    if (!trust.IsTrusted)
                    {
                        failedPackages.Add(package.Id);
                        await emitOutcome(new InstallOutcome(
                            package.Id,
                            package.DisplayName,
                            package.Version,
                            InstallStatus.Failed,
                            request.Mode,
                            null,
                            ErrorCategory.IntegrityVerificationFailed,
                            trust.Message,
                            false,
                            startedAt,
                            DateTimeOffset.UtcNow)).ConfigureAwait(false);
                        continue;
                    }
                }

                // Verification may outlast a cancel request; from here on a cancel means "stopped while running".
                cancellationToken.ThrowIfCancellationRequested();
                var adapter = _resolveAdapter(package.InstallerType);
                try
                {
                    outcome = await adapter.InstallAsync(package, verifiedPath, request.Mode, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await emitOutcome(CancelledOutcomes.WhileRunning(package, request.Mode, startedAt)).ConfigureAwait(false);
                    throw;
                }

                // Post-install verification when installer succeeded and detection rule exists.
                if (outcome.Status is InstallStatus.Succeeded or InstallStatus.SucceededRebootRequired
                    && package.Detection is not null)
                {
                    var postCheck = _detectPackage(package);
                    if (!postCheck.IsInstalled)
                    {
                        outcome = outcome with
                        {
                            Status = InstallStatus.Failed,
                            ErrorCategory = ErrorCategory.PostVerificationFailed,
                            VerificationPassed = false,
                            Message = $"Installer exited successfully ({outcome.ExitCode}), but post-install verification failed: {postCheck.Message}"
                        };
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or PathSecurityException or System.ComponentModel.Win32Exception)
            {
                // Error isolation: a single PerMachine package failure must never abort remaining elevated packages.
                outcome = new InstallOutcome(
                    package.Id,
                    package.DisplayName,
                    package.Version,
                    InstallStatus.Failed,
                    request.Mode,
                    null,
                    ex is PathSecurityException ? ErrorCategory.SecurityPolicyViolation : ErrorCategory.InstallerError,
                    $"Isolated package failure: {ex.Message}",
                    false,
                    startedAt,
                    DateTimeOffset.UtcNow);
            }

            if (outcome.Status is InstallStatus.Failed or InstallStatus.Cancelled)
            {
                failedPackages.Add(package.Id);
            }

            await emitOutcome(outcome).ConfigureAwait(false);
        }
    }
}
