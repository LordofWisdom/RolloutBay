using RolloutBay.Domain.Models;

namespace RolloutBay.Domain.Services;

public sealed class CircularDependencyException : Exception
{
    public IReadOnlyList<string> InvolvedPackageIds { get; }

    public CircularDependencyException(IReadOnlyList<string> involvedPackageIds)
        : base($"Circular dependency detected among packages: {string.Join(", ", involvedPackageIds)}")
    {
        InvolvedPackageIds = involvedPackageIds;
    }
}

public sealed class MissingDependencyException : Exception
{
    public string PackageId { get; }

    public string MissingPrerequisiteId { get; }

    public MissingDependencyException(string packageId, string missingPrerequisiteId)
        : base($"Package '{packageId}' depends on unknown package '{missingPrerequisiteId}'.")
    {
        PackageId = packageId;
        MissingPrerequisiteId = missingPrerequisiteId;
    }
}

/// <summary>
/// Resolves package installation order using Kahn's topological sort algorithm
/// and detects missing or circular dependencies before execution begins.
/// </summary>
public static class DependencyResolver
{
    public static IReadOnlyList<PackageDefinition> ResolveExecutionOrder(
        IEnumerable<PackageDefinition> catalogPackages,
        IEnumerable<string> selectedPackageIds,
        bool includeTransitivePrerequisites = true)
    {
        ArgumentNullException.ThrowIfNull(catalogPackages);
        ArgumentNullException.ThrowIfNull(selectedPackageIds);

        var catalogById = catalogPackages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var requiredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expansionQueue = new Queue<string>();

        foreach (var id in selectedPackageIds)
        {
            if (!catalogById.ContainsKey(id))
            {
                throw new MissingDependencyException("Selection", id);
            }

            if (requiredIds.Add(id))
            {
                expansionQueue.Enqueue(id);
            }
        }

        if (includeTransitivePrerequisites)
        {
            while (expansionQueue.Count > 0)
            {
                var currentId = expansionQueue.Dequeue();
                var package = catalogById[currentId];

                foreach (var prereqId in package.Prerequisites)
                {
                    if (!catalogById.ContainsKey(prereqId))
                    {
                        throw new MissingDependencyException(currentId, prereqId);
                    }

                    if (requiredIds.Add(prereqId))
                    {
                        expansionQueue.Enqueue(prereqId);
                    }
                }
            }
        }

        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in requiredIds)
        {
            inDegree[id] = 0;
            dependents[id] = [];
        }

        foreach (var id in requiredIds)
        {
            var package = catalogById[id];
            foreach (var prereqId in package.Prerequisites)
            {
                if (!requiredIds.Contains(prereqId))
                {
                    if (!catalogById.ContainsKey(prereqId))
                    {
                        throw new MissingDependencyException(id, prereqId);
                    }

                    continue;
                }

                dependents[prereqId].Add(id);
                inDegree[id]++;
            }
        }

        var ready = new PriorityQueue<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, degree) in inDegree)
        {
            if (degree == 0)
            {
                ready.Enqueue(id, id);
            }
        }

        var ordered = new List<PackageDefinition>(requiredIds.Count);
        while (ready.Count > 0)
        {
            var currentId = ready.Dequeue();
            ordered.Add(catalogById[currentId]);

            foreach (var dependentId in dependents[currentId])
            {
                inDegree[dependentId]--;
                if (inDegree[dependentId] == 0)
                {
                    ready.Enqueue(dependentId, dependentId);
                }
            }
        }

        if (ordered.Count != requiredIds.Count)
        {
            var cycleNodes = inDegree
                .Where(kv => kv.Value > 0)
                .Select(kv => kv.Key)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();

            throw new CircularDependencyException(cycleNodes);
        }

        return ordered;
    }
}
