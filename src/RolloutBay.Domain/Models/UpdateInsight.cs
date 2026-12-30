using RolloutBay.Domain.Services;

namespace RolloutBay.Domain.Models;

/// <summary>How much an update matters, most urgent first. The order is also the order of the groups on the screen.</summary>
public enum UpdateImportance
{
    ExploitedSecurity,
    CriticalSecurity,
    Security,
    Improvement,
    Unknown
}

/// <summary>The rating scale of CVSS 3 and 4, as the vulnerability database itself shows it.</summary>
public enum VulnerabilitySeverity
{
    Critical,
    High,
    Medium,
    Low,
    NotRated
}

/// <summary>Versions with a known vulnerability. Without any bound every version is affected.</summary>
public sealed record AffectedVersions(string? Exactly = null, string? From = null, string? Before = null, string? UpTo = null, string? After = null)
{
    public bool Contains(SoftwareVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return Is(Exactly, order => order == 0, version)
            && Is(From, order => order >= 0, version)
            && Is(After, order => order > 0, version)
            && Is(Before, order => order < 0, version)
            && Is(UpTo, order => order <= 0, version);
    }

    /// <summary>A bound that cannot be read must not lead to a claim, so nothing is inside it.</summary>
    private static bool Is(string? bound, Func<int, bool> test, SoftwareVersion version) =>
        bound is null || (SoftwareVersion.TryParse(bound, out var parsed) && test(version.CompareTo(parsed)));
}

/// <param name="Score">CVSS base score from 0 to 10; 0 when nobody has rated it yet.</param>
/// <param name="IsExploited">Listed by the US agency CISA as used in real attacks.</param>
public sealed record KnownVulnerability(string Id, double Score, bool IsExploited, IReadOnlyList<AffectedVersions> Affected)
{
    public VulnerabilitySeverity Severity => Score switch
    {
        >= 9.0 => VulnerabilitySeverity.Critical,
        >= 7.0 => VulnerabilitySeverity.High,
        >= 4.0 => VulnerabilitySeverity.Medium,
        > 0 => VulnerabilitySeverity.Low,
        _ => VulnerabilitySeverity.NotRated
    };

    public bool Affects(SoftwareVersion version) => Affected.Any(a => a.Contains(version));

    /// <summary>
    /// True only when the database names the version with the fix. "Affected up to 3.5" does not say that 3.6 is better: often
    /// nobody has looked at 3.6 yet.
    /// </summary>
    public bool IsFixedBy(SoftwareVersion installed, SoftwareVersion next) =>
        !Affects(next) && Affected.Where(a => a.Contains(installed)).ToList() is { Count: > 0 } ranges && ranges.TrueForAll(a => a.Before is not null);
}

/// <summary>What the publisher says about the new version.</summary>
public sealed record ReleaseNotes(string Text, string? Url, IReadOnlyList<string> Tags)
{
    public static ReleaseNotes None { get; } = new(string.Empty, null, []);
}

/// <summary>What an update changes, and how that is known.</summary>
/// <param name="Fixed">Known vulnerabilities of the installed version for which the new version contains the fix.</param>
/// <param name="Unconfirmed">Other known vulnerabilities of the installed version; nobody says that the new version fixes them.</param>
/// <param name="NotesNameSecurity">The publisher mentions a security fix.</param>
/// <param name="IsDatabaseChecked">The vulnerability database knows this product and the installed version could be compared.</param>
public sealed record UpdateInsight(
    UpdateImportance Importance,
    IReadOnlyList<KnownVulnerability> Fixed,
    IReadOnlyList<KnownVulnerability> Unconfirmed,
    bool NotesNameSecurity,
    bool IsDatabaseChecked,
    ReleaseNotes Notes);
