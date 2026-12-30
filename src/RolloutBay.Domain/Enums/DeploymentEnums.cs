namespace RolloutBay.Domain.Enums;

public enum InstallerType
{
    Msi,
    ExeInnoSetup,
    ExeNsis,
    ExeWixBurn,
    ExeInstallShield,
    ExeCustom,
    MsixBundle,
    Odt,
    PowerShellScript,
    WinGet
}

public enum InstallScope
{
    PerMachine,
    PerUser
}

public enum InstallMode
{
    OfflineOnly,
    OnlineOnly,
    HybridOfflineFirst
}

public enum InstallStatus
{
    Pending,
    Validating,
    Installing,
    Succeeded,
    SucceededRebootRequired,
    SkippedAlreadyInstalled,
    SkippedDependencyFailed,
    SkippedIncompatible,
    Failed,
    Cancelled
}

public enum ErrorCategory
{
    None,
    SourceNotFound,
    AccessDenied,
    ElevationDenied,
    NetworkInterrupted,
    IntegrityVerificationFailed,
    SecurityPolicyViolation,
    IncompatibleEnvironment,
    AlreadyInstalled,
    DependencyFailed,
    Timeout,
    InstallerError,
    PostVerificationFailed,
    UnexpectedError,

    /// <summary>The app is running and could not be replaced.</summary>
    AppInUse
}

public enum ExitCodeOutcome
{
    Success,
    SuccessRebootRequired,
    AlreadyInstalled,
    RetryableBusy,
    Cancelled,
    Failure
}

public enum DetectionType
{
    RegistryUninstall,
    MsiProductCode,
    AppxPackageFamily,
    FileVersion
}

public enum LogSeverity
{
    Debug,
    Information,
    Warning,
    Error,
    Security
}

public enum UpdatePolicy
{
    AskBeforeDownload,
    AutoDownload,
    ManualOnly
}

public enum PackageOrigin
{
    CuratedPreset,
    ManualLocal,
    NasImported,
    OnlineWinGet
}
