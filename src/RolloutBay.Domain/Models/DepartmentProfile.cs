using System.Text.Json.Serialization;

namespace RolloutBay.Domain.Models;

public sealed record DepartmentProfile
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string NameEn { get; init; } = string.Empty;

    public string Category { get; init; } = "Genel";

    public string Description { get; init; } = string.Empty;

    public string DescriptionEn { get; init; } = string.Empty;

    public string WorkflowNotes { get; init; } = string.Empty;

    /// <summary>Key of the picture somebody chose. Empty: the picture follows from the name.</summary>
    public string Icon { get; init; } = string.Empty;

    /// <summary>
    /// Controls whether standard end-users can see and deploy this department profile
    /// while Admin Lock (Kiosk Mode) is active. When false, the profile is stored exclusively
    /// inside the AES-256-GCM encrypted admin vault and completely hidden when locked.
    /// </summary>
    public bool VisibleInLockedMode { get; init; } = true;

    public IReadOnlyList<string> PackageIds { get; init; } = [];

    public IReadOnlyList<string> OptionalPackageIds { get; init; } = [];

    /// <summary>Null for a set that everybody may use.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SetProtection? Protection { get; init; }

    [JsonIgnore]
    public bool HasPassword => Protection is not null;

    /// <summary>The apps are encrypted and unknown until somebody enters the password.</summary>
    [JsonIgnore]
    public bool IsSealed => !string.IsNullOrEmpty(Protection?.Data);

    /// <summary>What a file may contain: a sealed set shows no apps, and protection without content is no protection.</summary>
    public DepartmentProfile AsStored() =>
        IsSealed ? this with { PackageIds = [], OptionalPackageIds = [], WorkflowNotes = string.Empty }
        : HasPassword ? this with { Protection = null }
        : this;
}

public sealed class DepartmentProfileCatalog
{
    public string SchemaVersion { get; init; } = "1.0";

    public IReadOnlyList<DepartmentProfile> Profiles { get; init; } = [];
}
