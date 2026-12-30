using RolloutBay.Application.Configuration;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;

namespace RolloutBay.Application.Deployment;

/// <summary>
/// Coordinates the 14-step deterministic deployment pipeline:
/// dependency resolution, compatibility and idempotency checks, source sync/download,
/// batched single-UAC elevation for PerMachine packages, local execution for PerUser packages,
/// post-install verification, structured logging, and error isolation.
/// </summary>
public sealed class DeploymentOrchestrator
{
    private readonly ISystemEnvironmentProvider _environmentProvider;
    private readonly IInstalledSoftwareDetector _softwareDetector;
    private readonly ISourceSyncService _sourceSyncService;
    private readonly ISecureHttpDownloader _httpDownloader;
    private readonly IPrivilegeExecutor _privilegeExecutor;
    private readonly IIntegrityVerifier _integrityVerifier;
    private readonly IAuthenticodeVerifier _authenticodeVerifier;
    private readonly Func<Guid, IStagingManager> _stagingFactory;
    private readonly Func<InstallerType, IInstallerAdapter> _adapterResolver;
    private readonly IStructuredLogger _logger;

    public DeploymentOrchestrator(
        ISystemEnvironmentProvider environmentProvider,
        IInstalledSoftwareDetector softwareDetector,
        ISourceSyncService sourceSyncService,
        ISecureHttpDownloader httpDownloader,
        IPrivilegeExecutor privilegeExecutor,
        IIntegrityVerifier integrityVerifier,
        IAuthenticodeVerifier authenticodeVerifier,
        Func<Guid, IStagingManager> stagingFactory,
        Func<InstallerType, IInstallerAdapter> adapterResolver,
        IStructuredLogger logger)
    {
        _environmentProvider = environmentProvider ?? throw new ArgumentNullException(nameof(environmentProvider));
        _softwareDetector = softwareDetector ?? throw new ArgumentNullException(nameof(softwareDetector));
        _sourceSyncService = sourceSyncService ?? throw new ArgumentNullException(nameof(sourceSyncService));
        _httpDownloader = httpDownloader ?? throw new ArgumentNullException(nameof(httpDownloader));
        _privilegeExecutor = privilegeExecutor ?? throw new ArgumentNullException(nameof(privilegeExecutor));
        _integrityVerifier = integrityVerifier ?? throw new ArgumentNullException(nameof(integrityVerifier));
        _authenticodeVerifier = authenticodeVerifier ?? throw new ArgumentNullException(nameof(authenticodeVerifier));
        _stagingFactory = stagingFactory ?? throw new ArgumentNullException(nameof(stagingFactory));
        _adapterResolver = adapterResolver ?? throw new ArgumentNullException(nameof(adapterResolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<InstallSessionSummary> ExecuteSessionAsync(
        IReadOnlyList<PackageDefinition> catalogPackages,
        IReadOnlyList<string> selectedPackageIds,
        AppSettings settings,
        InstallMode mode,
        IProgress<InstallOutcome>? progress = null,
        IProgress<InstallActivity>? activity = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalogPackages);
        ArgumentNullException.ThrowIfNull(selectedPackageIds);
        ArgumentNullException.ThrowIfNull(settings);

        var sessionStartedAt = DateTimeOffset.UtcNow;
        var sessionId = _logger.SessionId;
        var env = _environmentProvider.GetEnvironment();

        _logger.LogInfo("SessionStart", $"Starting deployment session on '{env.MachineName}' in {mode} mode for {selectedPackageIds.Count} selected package(s).");

        var orderedPackages = DependencyResolver.ResolveExecutionOrder(catalogPackages, selectedPackageIds);
        var outcomesById = new Dictionary<string, InstallOutcome>(StringComparer.OrdinalIgnoreCase);
        var failedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var executionQueue = new List<PackageDefinition>();
        var resolvedPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Phase A: Compatibility, idempotency, and source preparation (sync or HTTPS download).
        foreach (var package in orderedPackages)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var pkgStart = DateTimeOffset.UtcNow;

            var failedPrereq = package.Prerequisites.FirstOrDefault(p => failedIds.Contains(p));
            if (failedPrereq is not null)
            {
                var skipped = new InstallOutcome(
                    package.Id,
                    package.DisplayName,
                    package.Version,
                    InstallStatus.SkippedDependencyFailed,
                    mode,
                    null,
                    ErrorCategory.DependencyFailed,
                    $"Skipped because prerequisite '{failedPrereq}' failed.",
                    false,
                    pkgStart,
                    DateTimeOffset.UtcNow);
                RecordOutcome(skipped, outcomesById, failedIds, progress);
                continue;
            }

            if (!IsCompatible(package, env))
            {
                var incompatible = new InstallOutcome(
                    package.Id,
                    package.DisplayName,
                    package.Version,
                    InstallStatus.SkippedIncompatible,
                    mode,
                    null,
                    ErrorCategory.IncompatibleEnvironment,
                    $"Incompatible environment: requires OS build >= {package.MinOsBuild} and architecture [{string.Join(", ", package.Architectures)}].",
                    false,
                    pkgStart,
                    DateTimeOffset.UtcNow);
                RecordOutcome(incompatible, outcomesById, failedIds, progress);
                continue;
            }

            var detection = _softwareDetector.DetectPackage(package);
            if (detection.IsInstalled)
            {
                var alreadyInstalled = new InstallOutcome(
                    package.Id,
                    package.DisplayName,
                    package.Version,
                    InstallStatus.SkippedAlreadyInstalled,
                    mode,
                    null,
                    ErrorCategory.AlreadyInstalled,
                    detection.Message,
                    true,
                    pkgStart,
                    DateTimeOffset.UtcNow);
                RecordOutcome(alreadyInstalled, outcomesById, failedIds, progress);
                continue;
            }

            activity?.Report(new InstallActivity(InstallActivityKind.Preparing, package.Id));
            bool resolvedOk;
            PackageDefinition resolvedPackage;
            string resolvedPath;
            ErrorCategory resolveErrorCategory;
            string resolveMessage;
            try
            {
                (resolvedOk, resolvedPackage, resolvedPath, resolveErrorCategory, resolveMessage) =
                    await ResolvePackageSourceAsync(package, catalogPackages, settings, mode, activity, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // A locked file or a lost network share concerns this package only.
                (resolvedOk, resolvedPackage, resolvedPath, resolveErrorCategory, resolveMessage) =
                    (false, package, string.Empty, ErrorCategory.SourceNotFound, $"The installer could not be prepared: {ex.Message}");
            }

            if (!resolvedOk && cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (!resolvedOk)
            {
                var failed = new InstallOutcome(
                    package.Id,
                    package.DisplayName,
                    package.Version,
                    InstallStatus.Failed,
                    mode,
                    null,
                    resolveErrorCategory,
                    resolveMessage,
                    false,
                    pkgStart,
                    DateTimeOffset.UtcNow);
                RecordOutcome(failed, outcomesById, failedIds, progress);
                continue;
            }

            executionQueue.Add(resolvedPackage);
            resolvedPaths[resolvedPackage.Id] = resolvedPath;
        }

        // Phases B and C: run elevated batches (one UAC prompt each) and per-user packages in dependency order.
        var elevationDenied = false;
        foreach (var phase in ExecutionPhasePlanner.Plan(executionQueue))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var runnable = SkipPackagesWithFailedPrerequisites(phase.Packages, mode, outcomesById, failedIds, progress);
            if (phase.Elevated && runnable.Count > 0 && !elevationDenied)
            {
                activity?.Report(new InstallActivity(InstallActivityKind.AwaitingApproval));
                await RunElevatedPhaseAsync(sessionId, runnable, resolvedPaths, mode, outcomesById, failedIds, progress, activity, cancellationToken).ConfigureAwait(false);
            }
            else if (phase.Elevated)
            {
                foreach (var package in runnable)
                {
                    // The user already declined UAC in this session; do not ask again.
                    RecordOutcome(
                        CancelledOutcomes.NotStarted(package, mode) with
                        {
                            ErrorCategory = ErrorCategory.ElevationDenied,
                            Message = "Administrator elevation (UAC) was cancelled by the user."
                        },
                        outcomesById,
                        failedIds,
                        progress);
                }
            }
            else
            {
                await RunPerUserPhaseAsync(sessionId, runnable, resolvedPaths, settings, mode, outcomesById, failedIds, progress, activity, cancellationToken).ConfigureAwait(false);
            }

            elevationDenied |= outcomesById.Values.Any(o => o.ErrorCategory == ErrorCategory.ElevationDenied);
        }

        // A cancelled session still returns a complete summary so that the report shows what was and was not done.
        if (cancellationToken.IsCancellationRequested)
        {
            foreach (var package in orderedPackages.Where(p => !outcomesById.ContainsKey(p.Id)))
            {
                RecordOutcome(CancelledOutcomes.NotStarted(package, mode), outcomesById, failedIds, progress);
            }
        }

        var orderedOutcomes = orderedPackages
            .Where(p => outcomesById.ContainsKey(p.Id))
            .Select(p => outcomesById[p.Id])
            .ToList();

        var summary = new InstallSessionSummary(
            SessionId: sessionId,
            MachineName: env.MachineName,
            UserIdentity: env.UserIdentity,
            Mode: mode,
            StartedAtUtc: sessionStartedAt,
            FinishedAtUtc: DateTimeOffset.UtcNow,
            Outcomes: orderedOutcomes);

        _logger.LogInfo(
            "SessionComplete",
            $"Deployment session completed: {summary.SucceededCount} succeeded, {summary.SkippedCount} skipped, {summary.FailedCount} failed, RebootRecommended={summary.RebootRecommended}.");

        return summary;
    }

    private List<PackageDefinition> SkipPackagesWithFailedPrerequisites(
        IReadOnlyList<PackageDefinition> packages,
        InstallMode mode,
        Dictionary<string, InstallOutcome> outcomesById,
        HashSet<string> failedIds,
        IProgress<InstallOutcome>? progress)
    {
        var runnable = new List<PackageDefinition>(packages.Count);
        foreach (var package in packages)
        {
            if (!TrySkipFailedPrerequisite(package, mode, outcomesById, failedIds, progress))
            {
                runnable.Add(package);
            }
        }

        return runnable;
    }

    private bool TrySkipFailedPrerequisite(
        PackageDefinition package,
        InstallMode mode,
        Dictionary<string, InstallOutcome> outcomesById,
        HashSet<string> failedIds,
        IProgress<InstallOutcome>? progress)
    {
        var failedPrereq = package.Prerequisites.FirstOrDefault(failedIds.Contains);
        if (failedPrereq is null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        RecordOutcome(
            new InstallOutcome(
                package.Id,
                package.DisplayName,
                package.Version,
                InstallStatus.SkippedDependencyFailed,
                mode,
                null,
                ErrorCategory.DependencyFailed,
                $"Skipped because prerequisite '{failedPrereq}' failed.",
                false,
                now,
                now),
            outcomesById,
            failedIds,
            progress);
        return true;
    }

    private async Task RunElevatedPhaseAsync(
        Guid sessionId,
        List<PackageDefinition> packages,
        Dictionary<string, string> resolvedPaths,
        InstallMode mode,
        Dictionary<string, InstallOutcome> outcomesById,
        HashSet<string> failedIds,
        IProgress<InstallOutcome>? progress,
        IProgress<InstallActivity>? activity,
        CancellationToken cancellationToken)
    {
        _logger.LogInfo("ElevatedBatch", $"Dispatching {packages.Count} PerMachine package(s) to elevated executor.");

        var startedAt = DateTimeOffset.UtcNow;
        var paths = packages
            .Where(p => !string.IsNullOrEmpty(resolvedPaths[p.Id]))
            .ToDictionary(p => p.Id, p => resolvedPaths[p.Id], StringComparer.OrdinalIgnoreCase);
        var recordedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordOnce(InstallOutcome outcome)
        {
            lock (recordedIds)
            {
                if (recordedIds.Add(outcome.PackageId))
                {
                    RecordOutcome(outcome, outcomesById, failedIds, progress);
                }
            }
        }

        var connectionLost = false;
        var missingReason = "The elevated worker ended without reporting a result; check whether the software was installed.";
        try
        {
            var outcomes = await _privilegeExecutor.ExecuteElevatedBatchAsync(
                sessionId,
                packages,
                paths,
                mode,
                progress: new InlineProgress<InstallOutcome>(RecordOnce),
                activity,
                cancellationToken).ConfigureAwait(false);

            foreach (var outcome in outcomes)
            {
                RecordOnce(outcome);
            }

            // The worker may also end quietly, without an exception on this side.
            connectionLost = !cancellationToken.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Packages without an outcome are reported as cancelled below.
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // A broken worker connection must not discard the results that were already received.
            missingReason = $"Elevated worker failure: {ex.Message}";
            connectionLost = ex is IOException or InvalidOperationException;
        }

        // Packages run in order, so only the first one without a result can have been running when the connection was lost.
        var possiblyRunning = connectionLost ? packages.Find(p => !recordedIds.Contains(p.Id)) : null;
        foreach (var package in packages)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                RecordOnce(package == possiblyRunning
                    ? CancelledOutcomes.UnknownState(package, mode, startedAt)
                    : CancelledOutcomes.NotStarted(package, mode));
                continue;
            }

            RecordOnce(connectionLost && package != possiblyRunning
                ? CancelledOutcomes.NotStartedAfterLostConnection(package, mode)
                : new InstallOutcome(
                    package.Id,
                    package.DisplayName,
                    package.Version,
                    InstallStatus.Failed,
                    mode,
                    null,
                    ErrorCategory.UnexpectedError,
                    missingReason,
                    false,
                    startedAt,
                    DateTimeOffset.UtcNow));
        }
    }

    private async Task RunPerUserPhaseAsync(
        Guid sessionId,
        List<PackageDefinition> packages,
        Dictionary<string, string> resolvedPaths,
        AppSettings settings,
        InstallMode mode,
        Dictionary<string, InstallOutcome> outcomesById,
        HashSet<string> failedIds,
        IProgress<InstallOutcome>? progress,
        IProgress<InstallActivity>? activity,
        CancellationToken cancellationToken)
    {
        IStagingManager? staging = null;
        try
        {
            foreach (var package in packages)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                // Checked again here because a prerequisite may have failed earlier in this same phase.
                if (TrySkipFailedPrerequisite(package, mode, outcomesById, failedIds, progress))
                {
                    continue;
                }

                activity?.Report(new InstallActivity(InstallActivityKind.Installing, package.Id));
                var startedAt = DateTimeOffset.UtcNow;
                InstallOutcome outcome;
                try
                {
                    staging ??= _stagingFactory(sessionId);
                    outcome = await ExecutePerUserPackageAsync(package, resolvedPaths[package.Id], settings, mode, staging, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Error isolation: a single PerUser package failure must never crash the remaining deployment queue.
                    outcome = new InstallOutcome(
                        package.Id,
                        package.DisplayName,
                        package.Version,
                        InstallStatus.Failed,
                        mode,
                        null,
                        ErrorCategory.InstallerError,
                        $"Unexpected installer failure isolated: {ex.Message}",
                        false,
                        startedAt,
                        DateTimeOffset.UtcNow);
                }

                RecordOutcome(outcome, outcomesById, failedIds, progress);
            }
        }
        finally
        {
            staging?.Dispose();
        }
    }

    private async Task<(bool Ok, PackageDefinition EffectivePackage, string ResolvedPath, ErrorCategory Error, string Message)> ResolvePackageSourceAsync(
        PackageDefinition package,
        IReadOnlyList<PackageDefinition> catalogPackages,
        AppSettings settings,
        InstallMode mode,
        IProgress<InstallActivity>? activity,
        CancellationToken cancellationToken)
    {
        var cacheDir = ResolveWritableCacheDirectory(settings.LocalCacheDirectory);
        (ErrorCategory Error, string Message)? unreadable = null;

        // 1. Try offline sources if OfflineOnly or HybridOfflineFirst.
        if (mode is InstallMode.OfflineOnly or InstallMode.HybridOfflineFirst && package.Source.OfflineSupported)
        {
            var offlineResult = await TryResolveOfflineSourceAsync(package, catalogPackages, settings, mode, cacheDir, cancellationToken).ConfigureAwait(false);
            if (offlineResult.Found)
            {
                return (offlineResult.Succeeded, package, offlineResult.TargetPath, offlineResult.Error, offlineResult.Message);
            }

            if (offlineResult.Error != ErrorCategory.SourceNotFound)
            {
                unreadable = (offlineResult.Error, offlineResult.Message);
            }
        }

        // Applies to online-only packages too: neither HTTPS nor WinGet may be used when going online is not allowed.
        if (mode == InstallMode.OfflineOnly
            || (mode == InstallMode.HybridOfflineFirst && !settings.AllowOnlineFallback))
        {
            var (error, message) = unreadable ?? (ErrorCategory.SourceNotFound, $"Offline installer not found for '{package.Id}'.");
            return (false, package, string.Empty, error, message);
        }

        // 2. Try official HTTPS download if OnlineOnly or Hybrid fallback.
        if (mode is InstallMode.OnlineOnly or InstallMode.HybridOfflineFirst
            && package.Source.OnlineSupported
            && Uri.TryCreate(package.Source.OfficialDownloadUrl, UriKind.Absolute, out var downloadUri))
        {
            var rawFileName = !string.IsNullOrWhiteSpace(package.Source.RelativePath)
                ? Path.GetFileName(package.Source.RelativePath)
                : $"{package.Id}.bin";
            var safeFileName = string.IsNullOrWhiteSpace(rawFileName) || rawFileName.Contains("..", StringComparison.Ordinal) || rawFileName.Contains(':', StringComparison.Ordinal)
                ? $"{package.Id}.bin"
                : rawFileName;
            var packageCacheDir = InstallerSourceLayout.GetPackageCacheDirectory(cacheDir, package.Id);
            Directory.CreateDirectory(packageCacheDir);
            var targetFile = Path.Combine(packageCacheDir, safeFileName);

            var reportedPercent = -1;
            var download = await _httpDownloader.DownloadAsync(
                downloadUri,
                targetFile,
                package.Source.Sha256,
                progress: activity is null
                    ? null
                    : new InlineProgress<double>(f =>
                    {
                        // Once per percent: a large download reports thousands of times.
                        var percent = (int)(f * 100);
                        if (percent == reportedPercent) return;
                        reportedPercent = percent;
                        activity.Report(new InstallActivity(InstallActivityKind.Preparing, package.Id, f));
                    }),
                cancellationToken).ConfigureAwait(false);

            if (download.Succeeded && !string.IsNullOrWhiteSpace(download.TargetFilePath))
            {
                if (CanUseWinGet(package, settings)
                    && string.IsNullOrWhiteSpace(package.Source.Sha256)
                    && await CheckDownloadAsync(package, download.TargetFilePath, settings, cancellationToken).ConfigureAwait(false) is { IsTrusted: false } trust
                    && (string.IsNullOrWhiteSpace(package.Source.ExpectedPublisher) || trust.HasDataAfterSignature))
                {
                    // Unsigned vendor installer without a pinned hash or publisher, or one whose signature leaves a part out:
                    // WinGet checks the same software against its own hash of the whole file.
                    // The rejected file is removed so that offline mode does not pick it up later.
                    TryDeleteFile(download.TargetFilePath);
                    _logger.LogInfo("SourceFallback", $"Direct download of '{package.Id}' could not be verified; using WinGet instead.");
                    return (true, ToWinGetPackage(package), string.Empty, ErrorCategory.None, "Resolved via WinGet because the direct download could not be verified.");
                }

                return (true, package, download.TargetFilePath, ErrorCategory.None, download.Message);
            }

            return (false, package, string.Empty, download.ErrorCategory, download.Message);
        }

        // 3. Optional WinGet fallback.
        if (CanUseWinGet(package, settings))
        {
            return (true, ToWinGetPackage(package), string.Empty, ErrorCategory.None, "Resolved via WinGet fallback.");
        }

        var (lastError, lastMessage) = unreadable ?? (ErrorCategory.SourceNotFound, $"No eligible source available for '{package.Id}' in {mode} mode.");
        return (false, package, string.Empty, lastError, lastMessage);
    }

    private static bool HasOnlineSource(PackageDefinition package, AppSettings settings) =>
        CanUseWinGet(package, settings)
        || (package.Source.OnlineSupported && Uri.TryCreate(package.Source.OfficialDownloadUrl, UriKind.Absolute, out _));

    private static bool CanUseWinGet(PackageDefinition package, AppSettings settings) =>
        settings.EnableWinGetFallback && !string.IsNullOrWhiteSpace(package.Source.WingetId);

    private async Task<InstallerTrustResult> CheckDownloadAsync(PackageDefinition package, string filePath, AppSettings settings, CancellationToken cancellationToken)
    {
        // Only selects the source; the file is verified again after staging, right before it runs.
        // Everything that runs with administrator rights is always verified, whatever the settings say.
        var alwaysVerified = ExecutionPhasePlanner.RunsElevated(package) || _environmentProvider.GetEnvironment().IsElevated;
        return await InstallerTrustPolicy.EvaluateAsync(
            filePath,
            package.Source,
            alwaysVerified || settings.RequireSha256Verification,
            alwaysVerified || settings.RequireAuthenticodeSignature,
            _integrityVerifier,
            _authenticodeVerifier,
            cancellationToken).ConfigureAwait(false);
    }

    private static PackageDefinition ToWinGetPackage(PackageDefinition package) =>
        new PackageDefinition
        {
            Id = package.Id,
            DisplayName = package.DisplayName,
            Vendor = package.Vendor,
            Version = package.Version,
            Category = package.Category,
            Architectures = package.Architectures,
            MinOsBuild = package.MinOsBuild,
            InstallerType = InstallerType.WinGet,
            Scope = package.Scope,
            RequiresElevation = package.RequiresElevation,
            Source = package.Source,
            SilentArguments = package.SilentArguments,
            Prerequisites = package.Prerequisites,
            TimeoutSeconds = package.TimeoutSeconds,
            SuccessExitCodes = package.SuccessExitCodes,
            RebootRequiredExitCodes = package.RebootRequiredExitCodes,
            Detection = package.Detection,
            LicenseNote = package.LicenseNote
        };

    private async Task<(bool Found, bool Succeeded, string TargetPath, ErrorCategory Error, string Message)> TryResolveOfflineSourceAsync(
        PackageDefinition package,
        IReadOnlyList<PackageDefinition> catalogPackages,
        AppSettings settings,
        InstallMode mode,
        string cacheDir,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(package.Source.RelativePath))
        {
            return (false, false, string.Empty, ErrorCategory.SourceNotFound, "Package relative path is empty.");
        }

        if (Path.IsPathRooted(package.Source.RelativePath)
            || package.Source.RelativePath.Contains("..", StringComparison.Ordinal)
            || package.Source.RelativePath.Contains(':', StringComparison.Ordinal)
            || package.Source.RelativePath.Contains('\0', StringComparison.Ordinal))
        {
            return (true, false, string.Empty, ErrorCategory.SecurityPolicyViolation, $"Unsafe relative path rejected: '{package.Source.RelativePath}'.");
        }

        var sourceRoots = settings.SourceLocations
            .Where(l => l.Enabled && !string.IsNullOrWhiteSpace(l.Path))
            .OrderBy(l => l.Priority)
            .Select(l => l.Path);

        (bool Found, bool Succeeded, string TargetPath, ErrorCategory Error, string Message)? interrupted = null;
        foreach (var location in InstallerSourceLayout.GetOfflineCandidates(package, sourceRoots, cacheDir, catalogPackages))
        {
            var fullRoot = Path.GetFullPath(location.Root);
            var candidate = Path.GetFullPath(Path.Combine(fullRoot, location.RelativePath));

            if (!IsInsideDirectory(candidate, fullRoot))
            {
                return (true, false, string.Empty, ErrorCategory.SecurityPolicyViolation, "Resolved path escapes configured source root.");
            }

            if (!File.Exists(candidate))
            {
                continue;
            }

            if (location.RequiresHashMatch
                && !await _integrityVerifier.VerifySha256Async(candidate, package.Source.Sha256!, cancellationToken).ConfigureAwait(false))
            {
                // The file belongs to another package that uses the same installer name.
                continue;
            }

            // Files already on the local cache drive are used in place instead of being copied again.
            if (IsInsideDirectory(candidate, Path.GetFullPath(cacheDir)))
            {
                if (mode == InstallMode.HybridOfflineFirst
                    && settings.AllowOnlineFallback
                    && HasOnlineSource(package, settings)
                    && string.IsNullOrWhiteSpace(package.Source.Sha256)
                    && await CheckDownloadAsync(package, candidate, settings, cancellationToken).ConfigureAwait(false) is { IsTrusted: false } trust
                    && (string.IsNullOrWhiteSpace(package.Source.ExpectedPublisher) || (trust.HasDataAfterSignature && CanUseWinGet(package, settings))))
                {
                    // An unverifiable leftover would be rejected later anyway; an online source can still work.
                    continue;
                }

                if (settings.RequireSha256Verification && !string.IsNullOrWhiteSpace(package.Source.Sha256))
                {
                    var cacheHashOk = await _integrityVerifier
                        .VerifySha256Async(candidate, package.Source.Sha256, cancellationToken)
                        .ConfigureAwait(false);
                    if (!cacheHashOk)
                    {
                        // An outdated copy must not hide that the share is unreachable, nor block an allowed online source.
                        interrupted ??= (false, false, string.Empty, ErrorCategory.IntegrityVerificationFailed, "SHA-256 verification failed for local cached installer.");
                        continue;
                    }
                }

                return (true, true, candidate, ErrorCategory.None, "Using local cache file.");
            }

            var packageCacheDir = InstallerSourceLayout.GetPackageCacheDirectory(cacheDir, package.Id);
            Directory.CreateDirectory(packageCacheDir);
            var sync = await _sourceSyncService.SyncFileAsync(
                candidate,
                Path.Combine(packageCacheDir, Path.GetFileName(candidate)),
                package.Source.Sha256,
                cancellationToken).ConfigureAwait(false);

            if (sync.ErrorCategory is ErrorCategory.NetworkInterrupted or ErrorCategory.AccessDenied)
            {
                // The share was lost or refused the file; a copy from an earlier installation may still be here.
                interrupted ??= (false, false, string.Empty, sync.ErrorCategory, sync.Message);
                continue;
            }

            return (true, sync.Succeeded, sync.TargetFilePath ?? string.Empty, sync.ErrorCategory, sync.Message);
        }

        return interrupted ?? (false, false, string.Empty, ErrorCategory.SourceNotFound, "File not found in configured offline source locations.");
    }

    private async Task<InstallOutcome> ExecutePerUserPackageAsync(
        PackageDefinition package,
        string sourcePath,
        AppSettings settings,
        InstallMode mode,
        IStagingManager staging,
        CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var verifiedPath = string.Empty;

        if (package.InstallerType != InstallerType.WinGet)
        {
            var staged = await staging.StageFileAsync(sourcePath, package.Id, cancellationToken).ConfigureAwait(false);
            verifiedPath = staged.StagedFilePath;

            // If the app itself runs as administrator, so does this installer; the user-writable settings must not weaken the check.
            var alwaysVerified = _environmentProvider.GetEnvironment().IsElevated;
            var trust = await InstallerTrustPolicy.EvaluateAsync(
                verifiedPath,
                package.Source,
                alwaysVerified || settings.RequireSha256Verification,
                alwaysVerified || settings.RequireAuthenticodeSignature,
                _integrityVerifier,
                _authenticodeVerifier,
                cancellationToken).ConfigureAwait(false);
            if (!trust.IsTrusted)
            {
                return new InstallOutcome(
                    package.Id,
                    package.DisplayName,
                    package.Version,
                    InstallStatus.Failed,
                    mode,
                    null,
                    ErrorCategory.IntegrityVerificationFailed,
                    trust.Message,
                    false,
                    startedAt,
                    DateTimeOffset.UtcNow);
            }
        }

        // Verification may outlast a cancel request; from here on a cancel means "stopped while running".
        cancellationToken.ThrowIfCancellationRequested();
        var adapter = _adapterResolver(package.InstallerType);
        InstallOutcome outcome;
        try
        {
            outcome = await adapter.InstallAsync(package, verifiedPath, mode, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CancelledOutcomes.WhileRunning(package, mode, startedAt);
        }

        if (outcome.Status is InstallStatus.Succeeded or InstallStatus.SucceededRebootRequired
            && package.Detection is not null)
        {
            var postCheck = _softwareDetector.DetectPackage(package);
            if (!postCheck.IsInstalled)
            {
                outcome = outcome with
                {
                    Status = InstallStatus.Failed,
                    ErrorCategory = ErrorCategory.PostVerificationFailed,
                    VerificationPassed = false,
                    Message = $"Post-install verification failed: {postCheck.Message}"
                };
            }
        }

        return outcome;
    }

    private void RecordOutcome(
        InstallOutcome outcome,
        Dictionary<string, InstallOutcome> outcomesById,
        HashSet<string> failedIds,
        IProgress<InstallOutcome>? progress)
    {
        outcomesById[outcome.PackageId] = outcome;

        if (outcome.Status is InstallStatus.Failed or InstallStatus.Cancelled or InstallStatus.SkippedDependencyFailed or InstallStatus.SkippedIncompatible)
        {
            failedIds.Add(outcome.PackageId);
        }

        if (outcome.ErrorCategory is ErrorCategory.SecurityPolicyViolation or ErrorCategory.IntegrityVerificationFailed)
        {
            _logger.LogSecurity("PackageInstall", outcome.Message, outcome.ErrorCategory, outcome.PackageId);
        }
        else if (outcome.Status is InstallStatus.Failed or InstallStatus.Cancelled)
        {
            _logger.LogError("PackageInstall", outcome.Message, outcome.ErrorCategory, outcome.PackageId, outcome.ExitCode);
        }
        else
        {
            _logger.LogInfo("PackageInstall", $"{outcome.Status}: {outcome.Message}", outcome.PackageId);
        }

        progress?.Report(outcome);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Often still held by antivirus; the file is verified again before any later use.
        }
    }

    private static bool IsInsideDirectory(string fullPath, string fullDirectory)
    {
        var prefix = Path.EndsInDirectorySeparator(fullDirectory) ? fullDirectory : fullDirectory + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveWritableCacheDirectory(string configuredDirectory)
    {
        var preferred = string.IsNullOrWhiteSpace(configuredDirectory)
            ? Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "RolloutBay",
                "Cache")
            : Path.GetFullPath(configuredDirectory);

        try
        {
            Directory.CreateDirectory(preferred);
            var probe = Path.Combine(preferred, $".rb-write-probe-{Guid.NewGuid():N}");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return preferred;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            var fallback = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "RolloutBay",
                "Cache");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private static bool IsCompatible(PackageDefinition package, SystemEnvironmentSnapshot env)
    {
        var archOk = package.Architectures.Count == 0
            || package.Architectures.Any(a => string.Equals(a, env.Architecture, StringComparison.OrdinalIgnoreCase));
        var buildOk = env.OsVersion.Build >= package.MinOsBuild;
        return archOk && buildOk;
    }
}
