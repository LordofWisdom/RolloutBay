using RolloutBay.Domain.Models;

namespace RolloutBay.Domain.Services;

/// <summary>Consecutive packages that run in the same security context.</summary>
public sealed record ExecutionPhase(bool Elevated, IReadOnlyList<PackageDefinition> Packages);

/// <summary>
/// Groups dependency-ordered packages into elevated and per-user phases so that a prerequisite always runs first.
/// Every elevated phase costs one UAC prompt, so the plan with the fewest elevated phases is chosen.
/// </summary>
public static class ExecutionPhasePlanner
{
    public static bool RunsElevated(PackageDefinition package) =>
        package.RequiresElevation && package.Scope == Enums.InstallScope.PerMachine;

    public static IReadOnlyList<ExecutionPhase> Plan(IReadOnlyList<PackageDefinition> orderedPackages)
    {
        ArgumentNullException.ThrowIfNull(orderedPackages);

        var elevatedFirst = Build(orderedPackages, startElevated: true);
        var perUserFirst = Build(orderedPackages, startElevated: false);
        return perUserFirst.Count(p => p.Elevated) < elevatedFirst.Count(p => p.Elevated) ? perUserFirst : elevatedFirst;
    }

    private static List<ExecutionPhase> Build(IReadOnlyList<PackageDefinition> orderedPackages, bool startElevated)
    {
        var phases = new List<ExecutionPhase>();
        var remaining = orderedPackages.ToList();
        var pendingIds = remaining.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var elevated = startElevated;
        var emptyPhases = 0;

        while (remaining.Count > 0)
        {
            var phase = new List<PackageDefinition>();
            foreach (var package in remaining)
            {
                // Input order guarantees that a prerequisite in the same phase has already been taken.
                if (RunsElevated(package) == elevated && !package.Prerequisites.Any(pendingIds.Contains))
                {
                    phase.Add(package);
                    pendingIds.Remove(package.Id);
                }
            }

            if (phase.Count > 0)
            {
                phases.Add(new ExecutionPhase(elevated, phase));
                remaining.RemoveAll(phase.Contains);
                emptyPhases = 0;
            }
            else if (++emptyPhases == 2)
            {
                throw new ArgumentException("Packages must be in dependency order without cycles.", nameof(orderedPackages));
            }

            elevated = !elevated;
        }

        return phases;
    }
}
