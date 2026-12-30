using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using Xunit;

namespace RolloutBay.Domain.Tests;

public sealed class DependencyResolverTests
{
    [Fact]
    public void ResolveExecutionOrder_PlacesPrerequisitesBeforeDependents()
    {
        var packages = new[]
        {
            new PackageDefinition { Id = "office", DisplayName = "Office", Prerequisites = ["vc-redist"] },
            new PackageDefinition { Id = "vc-redist", DisplayName = "VC++ Redist" },
            new PackageDefinition { Id = "chrome", DisplayName = "Chrome" }
        };

        var ordered = DependencyResolver.ResolveExecutionOrder(packages, ["office", "chrome"]);

        var ids = ordered.Select(p => p.Id).ToList();
        Assert.Equal(3, ids.Count);
        Assert.True(ids.IndexOf("vc-redist") < ids.IndexOf("office"));
        Assert.Contains("chrome", ids);
    }

    [Fact]
    public void ResolveExecutionOrder_IncludesTransitivePrerequisites()
    {
        var packages = new[]
        {
            new PackageDefinition { Id = "app", DisplayName = "App", Prerequisites = ["mid"] },
            new PackageDefinition { Id = "mid", DisplayName = "Mid", Prerequisites = ["base"] },
            new PackageDefinition { Id = "base", DisplayName = "Base" }
        };

        var ordered = DependencyResolver.ResolveExecutionOrder(packages, ["app"]);

        Assert.Equal(["base", "mid", "app"], ordered.Select(p => p.Id).ToArray());
    }

    [Fact]
    public void ResolveExecutionOrder_ThrowsOnCircularDependency()
    {
        var packages = new[]
        {
            new PackageDefinition { Id = "a", DisplayName = "A", Prerequisites = ["b"] },
            new PackageDefinition { Id = "b", DisplayName = "B", Prerequisites = ["a"] }
        };

        var ex = Assert.Throws<CircularDependencyException>(() =>
            DependencyResolver.ResolveExecutionOrder(packages, ["a"]));

        Assert.Contains("a", ex.InvolvedPackageIds);
        Assert.Contains("b", ex.InvolvedPackageIds);
    }

    [Fact]
    public void ResolveExecutionOrder_ThrowsOnMissingPrerequisite()
    {
        var packages = new[]
        {
            new PackageDefinition { Id = "app", DisplayName = "App", Prerequisites = ["ghost-pkg"] }
        };

        var ex = Assert.Throws<MissingDependencyException>(() =>
            DependencyResolver.ResolveExecutionOrder(packages, ["app"]));

        Assert.Equal("app", ex.PackageId);
        Assert.Equal("ghost-pkg", ex.MissingPrerequisiteId);
    }
}
