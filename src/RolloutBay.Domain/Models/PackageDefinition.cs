using RolloutBay.Domain.Enums;

namespace RolloutBay.Domain.Models;

public sealed class PackageSource
{
    public string RelativePath { get; init; } = string.Empty;

    public string? CustomSourceDirectory { get; init; }

    public string? OfficialDownloadUrl { get; init; }

    public string? WingetId { get; init; }

    /// <summary>True when the WinGet manifest declares no install scope; WinGet then rejects any explicit scope.</summary>
    public bool WingetScopeUndeclared { get; init; }

    public string? Sha256 { get; init; }

    public string? ExpectedPublisher { get; init; }

    public bool OfflineSupported { get; init; } = true;

    public bool OnlineSupported { get; init; }

    public UpdatePolicy UpdatePolicy { get; init; } = UpdatePolicy.AskBeforeDownload;

    public PackageOrigin Origin { get; init; } = PackageOrigin.CuratedPreset;

    public bool AllowOnlineUpdateCheck { get; init; } = true;

    public string? LastKnownETag { get; init; }

    public DateTimeOffset? LastCheckedUtc { get; init; }
}

public sealed class DetectionRule
{
    public DetectionType Type { get; init; } = DetectionType.RegistryUninstall;

    public string Target { get; init; } = string.Empty;

    public string? MinVersion { get; init; }

    /// <summary>
    /// Exact package family, for example "Microsoft.WindowsTerminal_8wekyb3d8bbwe". Set it for apps that may also be
    /// installed as MSIX: those leave no classic uninstall entry, so a rule by display name cannot find them.
    /// </summary>
    public string? AppxPackageFamily { get; set; }
}

public sealed class PackageDefinition
{
    public string Id { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string Vendor { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string Category { get; init; } = string.Empty;

    public IReadOnlyList<string> Architectures { get; init; } = ["x64"];

    public int MinOsBuild { get; init; } = 19041;

    public InstallerType InstallerType { get; init; } = InstallerType.ExeCustom;

    public InstallScope Scope { get; init; } = InstallScope.PerMachine;

    public bool RequiresElevation { get; init; } = true;

    public PackageSource Source { get; init; } = new();

    public IReadOnlyList<string> SilentArguments { get; init; } = [];

    public IReadOnlyList<string> Prerequisites { get; init; } = [];

    public int TimeoutSeconds { get; init; } = 300;

    public IReadOnlyList<int> SuccessExitCodes { get; init; } = [0];

    public IReadOnlyList<int> RebootRequiredExitCodes { get; init; } = [3010];

    public DetectionRule? Detection { get; init; }

    public string LicenseNote { get; init; } = string.Empty;

    /// <summary>A copy in which only the given values differ.</summary>
    public PackageDefinition With(PackageSource? source = null, IReadOnlyList<string>? silentArguments = null, string? displayName = null) => new()
    {
        Id = Id,
        DisplayName = displayName ?? DisplayName,
        Vendor = Vendor,
        Version = Version,
        Category = Category,
        Architectures = Architectures,
        MinOsBuild = MinOsBuild,
        InstallerType = InstallerType,
        Scope = Scope,
        RequiresElevation = RequiresElevation,
        Source = source ?? Source,
        SilentArguments = silentArguments ?? SilentArguments,
        Prerequisites = Prerequisites,
        TimeoutSeconds = TimeoutSeconds,
        SuccessExitCodes = SuccessExitCodes,
        RebootRequiredExitCodes = RebootRequiredExitCodes,
        Detection = Detection,
        LicenseNote = LicenseNote
    };
}

public sealed class SoftwareCatalog
{
    public string SchemaVersion { get; init; } = "1.0";

    public IReadOnlyList<PackageDefinition> Packages { get; init; } = [];
}
