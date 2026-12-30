using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;

namespace RolloutBay.Domain.Services;

/// <summary>Outcomes for packages that a stop or a lost connection kept from finishing. The cases need different follow-up.</summary>
public static class CancelledOutcomes
{
    public const string WhileRunningMessage = "Installer was stopped by the user while it was running; the software may be partially installed.";
    public const string UnknownStateMessage = "The connection to the elevated installer was lost while cancelling; check whether the software was installed.";
    public const string NotStartedMessage = "Not started because the user cancelled the session.";
    public const string ConnectionLostMessage = "Not started because the connection to the elevated installer was lost.";

    public static InstallOutcome WhileRunning(PackageDefinition package, InstallMode mode, DateTimeOffset startedAt) =>
        Create(package, mode, startedAt, WhileRunningMessage);

    public static InstallOutcome UnknownState(PackageDefinition package, InstallMode mode, DateTimeOffset startedAt) =>
        Create(package, mode, startedAt, UnknownStateMessage);

    public static InstallOutcome NotStarted(PackageDefinition package, InstallMode mode) =>
        Create(package, mode, DateTimeOffset.UtcNow, NotStartedMessage);

    public static InstallOutcome NotStartedAfterLostConnection(PackageDefinition package, InstallMode mode) =>
        Create(package, mode, DateTimeOffset.UtcNow, ConnectionLostMessage);

    private static InstallOutcome Create(PackageDefinition package, InstallMode mode, DateTimeOffset startedAt, string message) => new(
        package.Id,
        package.DisplayName,
        package.Version,
        InstallStatus.Cancelled,
        mode,
        null,
        ErrorCategory.None,
        message,
        false,
        startedAt,
        DateTimeOffset.UtcNow);
}
