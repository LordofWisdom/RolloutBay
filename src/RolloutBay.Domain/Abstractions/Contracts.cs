using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Domain.Abstractions;

public interface IStructuredLogger
{
    Guid SessionId { get; }

    void Log(StructuredLogEntry entry);

    void LogInfo(string operation, string message, string? packageId = null);

    void LogWarning(string operation, string message, string? packageId = null);

    void LogSecurity(string operation, string message, ErrorCategory category, string? packageId = null);

    void LogError(string operation, string message, ErrorCategory category, string? packageId = null, int? exitCode = null);
}

public interface IIntegrityVerifier
{
    Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken = default);

    Task<bool> VerifySha256Async(string filePath, string expectedSha256Hex, CancellationToken cancellationToken = default);
}

public sealed record AuthenticodeVerificationResult(
    bool IsTrusted,
    int WinTrustStatusCode,
    string? SignerSubject,
    bool PublisherMatches,
    string Message,
    bool HasDataAfterSignature = false);

public interface IAuthenticodeVerifier
{
    AuthenticodeVerificationResult VerifyFile(string filePath, string? expectedPublisher = null);
}

public sealed record StagedFileResult(
    string StagedFilePath,
    string Sha256Hex,
    long FileSizeBytes);

public interface IStagingManager : IDisposable
{
    string SessionStagingDirectory { get; }

    Task<StagedFileResult> StageFileAsync(
        string sourceFilePath,
        string packageId,
        CancellationToken cancellationToken = default);

    void CleanupSession();
}

public sealed record SourceSyncResult(
    bool Succeeded,
    string? TargetFilePath,
    string? Sha256Hex,
    bool SkippedAlreadySynced,
    ErrorCategory ErrorCategory,
    string Message);

public interface ISourceSyncService
{
    Task<SourceSyncResult> SyncFileAsync(
        string sourceFilePath,
        string destinationFilePath,
        string? expectedSha256Hex = null,
        CancellationToken cancellationToken = default);
}

public sealed record DownloadResult(
    bool Succeeded,
    string? TargetFilePath,
    string? Sha256Hex,
    long BytesDownloaded,
    ErrorCategory ErrorCategory,
    string Message);

public interface ISecureHttpDownloader
{
    bool IsAllowedUrl(Uri url);

    Task<DownloadResult> DownloadAsync(
        Uri url,
        string destinationFilePath,
        string? expectedSha256Hex = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default);
}

public sealed record PackageUpdateCheckResult(
    string PackageId,
    bool Checked,
    bool UpdateAvailable,
    string? RemoteETag,
    DateTimeOffset? RemoteLastModified,
    long? RemoteSizeBytes,
    string Message);

public interface IUpdateCheckService
{
    Task<PackageUpdateCheckResult> CheckForUpdateAsync(
        PackageDefinition package,
        CancellationToken cancellationToken = default);
}

public sealed record SoftwareDetectionResult(
    bool IsInstalled,
    string? DetectedVersion,
    string Message);

public interface IInstalledSoftwareDetector
{
    SoftwareDetectionResult Detect(DetectionRule rule);

    /// <summary>
    /// The one answer to "is this app on this PC?". The screen, the deployment engine and the worker all use it, so that an app
    /// shown as installed is never installed again.
    /// </summary>
    SoftwareDetectionResult DetectPackage(PackageDefinition package) => package.Detection is { } rule
        ? Detect(rule)
        : new SoftwareDetectionResult(false, null, $"Application '{package.DisplayName}' has no detection rule.");
}

/// <param name="RawArguments">Complete command line for programs that do not follow the usual quoting rules; replaces <paramref name="Arguments"/>.</param>
public sealed record ProcessExecutionRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    int TimeoutSeconds = 300,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null,
    string? RawArguments = null,
    bool Utf8Output = false);

public sealed record ProcessExecutionResult(
    int ExitCode,
    bool TimedOut,
    string StandardOutput,
    string StandardError,
    TimeSpan Duration);

public interface IProcessRunner
{
    Task<ProcessExecutionResult> RunAsync(
        ProcessExecutionRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record SystemEnvironmentSnapshot(
    string MachineName,
    string UserIdentity,
    string OsDescription,
    Version OsVersion,
    string Architecture,
    bool IsElevated,
    string JoinType = "Workgroup");

public interface ISystemEnvironmentProvider
{
    SystemEnvironmentSnapshot GetEnvironment();
}

public interface IInstallerAdapter
{
    bool CanHandle(InstallerType installerType);

    Task<InstallOutcome> InstallAsync(
        PackageDefinition package,
        string verifiedFilePath,
        InstallMode mode,
        CancellationToken cancellationToken = default);
}

public interface IPrivilegeExecutor
{
    Task<IReadOnlyList<InstallOutcome>> ExecuteElevatedBatchAsync(
        Guid sessionId,
        IReadOnlyList<PackageDefinition> orderedPackages,
        IReadOnlyDictionary<string, string> verifiedPackagePaths,
        InstallMode mode,
        IProgress<InstallOutcome>? progress = null,
        IProgress<InstallActivity>? activity = null,
        CancellationToken cancellationToken = default);
}

public interface ILocalizationService
{
    string CurrentCulture { get; }

    void SetCulture(string cultureCode);

    string GetString(string key);
}

public interface IDriveSafetyAnalyzer
{
    IReadOnlyList<DriveSafetyAssessment> InspectAllDrives();

    DriveSafetyAssessment InspectDrive(string driveRoot);
}
