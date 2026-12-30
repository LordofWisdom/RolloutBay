namespace RolloutBay.Domain.Models;

/// <param name="IsPerUser">Installed only for the current user, so no administrator rights are needed.</param>
/// <param name="IsOnlyOnRequest">The maker wants this app to be updated only when somebody asks for it, for example because it updates itself.</param>
public sealed record AvailableUpdate(string Id, string Name, string InstalledVersion, string NewVersion, bool IsPerUser = false, bool IsOnlyOnRequest = false)
{
    /// <summary>
    /// The names of other installed entries with the same ID. WinGet updates by ID, so a check of the old version must cover all.
    /// </summary>
    public IReadOnlyList<string> OtherNames { get; init; } = [];
}

public enum UpdateMode
{
    Off,
    Notify,
    Automatic
}

/// <summary>What the user wants to happen with updates while the application is closed.</summary>
/// <param name="Day">Null means every day.</param>
/// <param name="Hour">Local time, 0 to 23.</param>
/// <param name="WaitDays">How long a new version must be known before it is installed without asking.</param>
public sealed record UpdateInstruction(UpdateMode Mode, DayOfWeek? Day, int Hour, IReadOnlyList<string> ExcludedIds, int WaitDays = 0)
{
    public static UpdateInstruction None { get; } = new(UpdateMode.Off, null, 12, [], WaitDays: 3);

    public bool IsValid =>
        Enum.IsDefined(Mode)
        && (Day is null || Enum.IsDefined(Day.Value))
        && Hour is >= 0 and <= 23
        && WaitDays is >= 0 and <= 30
        && ExcludedIds is { Count: <= 1000 }
        && ExcludedIds.All(IsPackageId);

    /// <summary>
    /// What really happens on this computer. The instruction of the computer decides whether updates are installed; an app
    /// that is ignored in either place stays ignored.
    /// </summary>
    public static UpdateInstruction Effective(UpdateInstruction own, UpdateInstruction computer) =>
        computer.Mode == UpdateMode.Automatic
            ? computer with { ExcludedIds = computer.ExcludedIds.Union(own.ExcludedIds, StringComparer.OrdinalIgnoreCase).ToList() }
            : own.Mode == UpdateMode.Automatic ? own with { Mode = UpdateMode.Notify } : own;

    public bool Excludes(string id) => ExcludedIds.Contains(id, StringComparer.OrdinalIgnoreCase);

    /// <summary>The first character may not be a dash: WinGet would read the value as an option.</summary>
    public static bool IsPackageId(string? id) =>
        id is { Length: > 0 and <= 255 }
        && char.IsLetterOrDigit(id[0])
        && id.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '+');
}
