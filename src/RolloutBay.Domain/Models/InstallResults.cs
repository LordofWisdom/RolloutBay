using RolloutBay.Domain.Enums;

namespace RolloutBay.Domain.Models;

public sealed record InstallOutcome(
    string PackageId,
    string PackageName,
    string Version,
    InstallStatus Status,
    InstallMode Mode,
    int? ExitCode,
    ErrorCategory ErrorCategory,
    string Message,
    bool VerificationPassed,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc)
{
    public const string WinGetMissingMessage = "WinGet is not available for the administrator account.";

    public TimeSpan Duration => FinishedAtUtc - StartedAtUtc;
}

public enum InstallActivityKind
{
    /// <summary>The installer is being found, downloaded or copied.</summary>
    Preparing = 0,

    /// <summary>Windows is asking for administrator approval.</summary>
    AwaitingApproval = 1,

    /// <summary>The package is being verified and installed.</summary>
    Installing = 2
}

/// <summary>
/// What a session is doing right now. For display only: nothing may be decided from it,
/// because results come exclusively from <see cref="InstallOutcome"/>.
/// </summary>
/// <param name="Fraction">Download progress between 0 and 1, when the size is known.</param>
public sealed record InstallActivity(InstallActivityKind Kind, string? PackageId = null, double? Fraction = null);

public sealed record InstallSessionSummary(
    Guid SessionId,
    string MachineName,
    string UserIdentity,
    InstallMode Mode,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc,
    IReadOnlyList<InstallOutcome> Outcomes)
{
    public int SucceededCount => Outcomes.Count(o => o.Status is InstallStatus.Succeeded or InstallStatus.SucceededRebootRequired);

    public int RebootRequiredCount => Outcomes.Count(o => o.Status == InstallStatus.SucceededRebootRequired);

    public int SkippedCount => Outcomes.Count(o => o.Status is InstallStatus.SkippedAlreadyInstalled
        or InstallStatus.SkippedDependencyFailed
        or InstallStatus.SkippedIncompatible);

    public int FailedCount => Outcomes.Count(o => o.Status == InstallStatus.Failed);

    public int CancelledCount => Outcomes.Count(o => o.Status == InstallStatus.Cancelled);

    public bool RebootRecommended => RebootRequiredCount > 0;
}

public sealed record StructuredLogEntry(
    DateTimeOffset TimestampUtc,
    Guid SessionId,
    LogSeverity Severity,
    string Operation,
    string? PackageId,
    string? PackageVersion,
    InstallMode? InstallMode,
    string Message,
    int? ExitCode = null,
    ErrorCategory ErrorCategory = ErrorCategory.None,
    bool? VerificationPassed = null,
    long? DurationMs = null);
