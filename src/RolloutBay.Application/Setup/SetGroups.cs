namespace RolloutBay.Application.Setup;

public sealed record SetGroup<T>(string Title, IReadOnlyList<T> Sets)
{
    public bool HasTitle => Title.Length > 0;
}

/// <summary>Sorts the sets under the name of their group, in the order in which the groups first appear.</summary>
public static class SetGroups
{
    /// <summary>One group without a title when headings would only repeat the names: all in one group, or each in its own.</summary>
    public static IReadOnlyList<SetGroup<T>> Arrange<T>(IReadOnlyCollection<T> sets, Func<T, string> groupOf)
    {
        ArgumentNullException.ThrowIfNull(sets);
        ArgumentNullException.ThrowIfNull(groupOf);
        if (sets.Count == 0) return [];

        var groups = sets.GroupBy(s => groupOf(s).Trim(), StringComparer.CurrentCultureIgnoreCase).Select(g => new SetGroup<T>(g.Key, g.ToList())).ToList();
        return groups.Count == 1 || groups.Count == sets.Count ? [new SetGroup<T>(string.Empty, sets.ToList())] : groups;
    }
}
