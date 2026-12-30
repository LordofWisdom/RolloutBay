namespace RolloutBay.Domain.Models;

public enum AdminLockState
{
    Disabled = 0,
    Locked = 1,
    Unlocked = 2,
    TamperDetected = 3
}

public sealed class AdminLockRules
{
    public bool LockDepartmentProfiles { get; init; } = true;

    public bool LockSoftwareCatalog { get; init; } = true;

    public bool LockSettings { get; init; } = true;

    public bool LockRawDiagnostics { get; init; } = true;

    public bool BlockUninstallWhenLocked { get; init; } = true;

    public bool HideWorkflowNotesWhenLocked { get; init; } = true;

    public bool LockInstallModeSelector { get; init; } = true;

    /// <summary>
    /// Auto-locks an unlocked admin session after this many idle minutes (0 = disabled, valid 0..120).
    /// </summary>
    public int AutoLockIdleMinutes { get; init; } = 10;
}

public sealed record PassphraseStrengthAssessment(
    int Score,
    bool IsAcceptable,
    string RatingLabelTr,
    string RatingLabelEn,
    string FeedbackTr,
    string FeedbackEn);

public sealed class AdminVaultPayload
{
    public string SchemaVersion { get; init; } = "1.0";

    public DateTimeOffset UpdatedUtc { get; init; } = DateTimeOffset.UtcNow;

    public SoftwareCatalog SoftwareCatalog { get; init; } = new();

    public DepartmentProfileCatalog ProfileCatalog { get; init; } = new();

    public string ProtectedSettingsJson { get; init; } = "{}";

    /// <summary>Set by the Admin Lock service. An older revision than the last known one is refused.</summary>
    public long Revision { get; init; }
}

public sealed class PublicKioskBundlePayload
{
    public string SchemaVersion { get; init; } = "1.0";

    public string PolicyId { get; init; } = string.Empty;

    public DateTimeOffset IssuedUtc { get; init; } = DateTimeOffset.UtcNow;

    public AdminLockRules Rules { get; init; } = new();

    public DepartmentProfileCatalog VisibleProfiles { get; init; } = new();

    public SoftwareCatalog ApprovedPackages { get; init; } = new();

    public string RuntimeSettingsJson { get; init; } = "{}";

    /// <summary>Set by the Admin Lock service. An older revision than the last known one is refused.</summary>
    public long Revision { get; init; }
}

public sealed record AdminLockStatusSnapshot(
    AdminLockState State,
    bool IsEnabled,
    bool IsUnlocked,
    bool IsTamperDetected,
    string? PolicyId,
    AdminLockRules Rules,
    int FailedAttempts,
    int RemainingLockoutSeconds,
    string? TamperReason);

public sealed record AdminLockEnableResult(
    bool Succeeded,
    string? RecoveryKey,
    string Message);

public sealed record AdminUnlockResult(
    bool Succeeded,
    AdminVaultPayload? Vault,
    string? NewRecoveryKey,
    int RemainingLockoutSeconds,
    int RemainingAttemptsBeforeLockout,
    string Message);
