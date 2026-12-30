using Xunit;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;

namespace RolloutBay.Domain.Tests;

public sealed class ExecutionPhasePlannerTests
{
    [Fact]
    public void IndependentPackages_NeedOneElevatedPhase_WhichRunsFirst()
    {
        var phases = ExecutionPhasePlanner.Plan([User("u1"), Machine("m1"), User("u2"), Machine("m2")]);

        Assert.Equal(["m1,m2", "u1,u2"], Describe(phases));
        Assert.True(phases[0].Elevated);
    }

    [Fact]
    public void ElevatedPackageNeedingPerUserPrerequisite_RunsAfterIt_WithASinglePrompt()
    {
        var phases = ExecutionPhasePlanner.Plan([Machine("m1"), User("u1"), Machine("m2", "u1")]);

        Assert.Equal(["u1", "m1,m2"], Describe(phases));
    }

    [Fact]
    public void AlternatingChain_UsesAnotherElevatedPhaseOnlyBecauseItMust()
    {
        var phases = ExecutionPhasePlanner.Plan([Machine("m1"), User("u1", "m1"), Machine("m2", "U1")]);

        Assert.Equal(["m1", "u1", "m2"], Describe(phases));
    }

    [Fact]
    public void PrerequisiteOutsideTheQueue_DoesNotBlock()
    {
        Assert.Equal(["m1"], Describe(ExecutionPhasePlanner.Plan([Machine("m1", "already-installed")])));
        Assert.Empty(ExecutionPhasePlanner.Plan([]));
    }

    [Fact]
    public void Cycle_IsRejectedInsteadOfLoopingForever() =>
        Assert.Throws<ArgumentException>(() => ExecutionPhasePlanner.Plan([Machine("a", "b"), User("b", "a")]));

    private static string[] Describe(IReadOnlyList<ExecutionPhase> phases) =>
        phases.Select(p => string.Join(',', p.Packages.Select(x => x.Id))).ToArray();

    private static PackageDefinition Machine(string id, params string[] prerequisites) =>
        new() { Id = id, Scope = InstallScope.PerMachine, RequiresElevation = true, Prerequisites = prerequisites };

    private static PackageDefinition User(string id, params string[] prerequisites) =>
        new() { Id = id, Scope = InstallScope.PerUser, RequiresElevation = false, Prerequisites = prerequisites };
}
