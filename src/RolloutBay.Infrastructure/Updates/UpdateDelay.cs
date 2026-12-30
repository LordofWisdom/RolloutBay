using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Updates;

/// <summary>
/// A faulty or manipulated version is usually withdrawn within days. WinGet does not say when a version appeared,
/// so the time counts from the first run that saw it. An app with frequent releases would wait for ever, so it gets its
/// newest version after twice the time (with a weekly run after two weeks at the earliest).
/// </summary>
public static class UpdateDelay
{
    // The task does not start at exactly the same minute every day.
    private static readonly TimeSpan Tolerance = TimeSpan.FromHours(2);

    public static IReadOnlyDictionary<string, DateTimeOffset> Remember(
        IEnumerable<AvailableUpdate> updates, IReadOnlyDictionary<string, DateTimeOffset>? known, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(updates);
        var seen = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var key in updates.SelectMany(u => new[] { Key(u), AppKey(u.Id) }))
        {
            // A date in the future comes from a wrong clock and would block the update until then.
            seen[key] = known is not null && known.TryGetValue(key, out var first) && first <= now ? first : now;
        }

        return seen;
    }

    public static bool IsDue(AvailableUpdate update, int waitDays, IReadOnlyDictionary<string, DateTimeOffset> seen, DateTimeOffset now, bool isWeekly = false)
    {
        ArgumentNullException.ThrowIfNull(seen);
        var appDays = 2 * (isWeekly ? Math.Max(waitDays, 7) : waitDays);
        return waitDays <= 0 || IsOlder(Key(update), waitDays) || IsOlder(AppKey(update.Id), appDays);

        bool IsOlder(string key, int days) => seen.TryGetValue(key, out var first) && now - first >= TimeSpan.FromDays(days) - Tolerance;
    }

    /// <summary>After an attempt the time of the app starts from zero; after a failed one, the same version keeps its own time.</summary>
    public static IReadOnlyDictionary<string, DateTimeOffset> WithoutTried(
        IReadOnlyDictionary<string, DateTimeOffset> seen, IEnumerable<InstallOutcome> outcomes)
    {
        var tried = outcomes.Select(o => AppKey(o.PackageId)).ToHashSet(StringComparer.Ordinal);
        return seen.Where(s => !tried.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
    }

    private static string AppKey(string id) => id.ToUpperInvariant();

    private static string Key(AvailableUpdate update) => $"{update.Id}|{update.NewVersion}".ToUpperInvariant();
}
