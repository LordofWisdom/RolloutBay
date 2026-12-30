namespace RolloutBay.Domain.Models;

/// <summary>
/// Risk classification for a Windows drive considered as a software deployment target.
/// </summary>
public enum DriveSafetyLevel
{
    /// <summary>
    /// Primary Windows system NTFS volume with healthy free space (recommended).
    /// </summary>
    SafeRecommended = 0,

    /// <summary>
    /// Secondary local physical NTFS volume with adequate capacity.
    /// </summary>
    SecondaryAllowed = 1,

    /// <summary>
    /// Elevated risk volume (e.g., small non-system partition, potential Linux/dual-boot/VM or recovery partition).
    /// Blocked by default unless operator explicitly acknowledges the risk.
    /// </summary>
    Caution = 2,

    /// <summary>
    /// Strictly blocked for deployment (cloud virtual drives such as Google Drive, FAT32/exFAT/non-NTFS,
    /// Linux root filesystems, removable USB, network shares, or critically low free space).
    /// </summary>
    Blocked = 3
}

public sealed record DriveSafetyAssessment(
    string DriveRoot,
    string VolumeLabel,
    string DriveFormat,
    string DriveTypeName,
    string DeviceTarget,
    double FreeGb,
    double TotalGb,
    bool IsSystemDrive,
    DriveSafetyLevel SafetyLevel,
    string BadgeText,
    string SummaryReason,
    IReadOnlyList<string> RiskFindings,
    bool IsOnlyLowOnSpace = false)
{
    /// <summary>Below this the user is asked first; large office suites need the room.</summary>
    public const double RecommendedFreeGb = 20.0;

    public bool IsBlocked => SafetyLevel == DriveSafetyLevel.Blocked;

    public bool RequiresRiskConfirmation => SafetyLevel == DriveSafetyLevel.Caution;

    public double UsedPercent => TotalGb > 0 ? Math.Clamp((TotalGb - FreeGb) / TotalGb * 100.0, 0, 100) : 0;
}
