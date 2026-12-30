using System.IO;
using RolloutBay.Application.Catalog;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

/// <summary>The set files lie in a folder that people edit by hand and copy over the network; the start page must survive that.</summary>
public sealed class DamagedCatalogTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("rolloutbay-damaged-").FullName;
    private readonly CatalogService _service = new();

    private string Packages => Path.Combine(_folder, "packages.json");

    private string Sets => Path.Combine(_folder, "sets.json");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task EmptyEntriesInASet_AreIgnored()
    {
        await File.WriteAllTextAsync(Packages, """{"packages":[{"id":"a","displayName":"A"}]}""");
        await File.WriteAllTextAsync(Sets, """{"profiles":[null,{"id":"s","name":"S","packageIds":[null,"a"," "],"optionalPackageIds":null}]}""");

        var result = await _service.LoadAndValidateAsync(Packages, Sets);

        var set = Assert.Single(result.ProfileCatalog.Profiles);
        Assert.Equal(["a"], set.PackageIds);
        Assert.Empty(set.OptionalPackageIds);
    }

    [Fact]
    public async Task Recovery_KeepsWhatIsValid_AndTheOriginalFiles()
    {
        const string packages = """{"packages":[null,{"id":"","displayName":"X"},{"id":"a","displayName":"A"},{"id":"A","displayName":"Twice"},{"id":"b","displayName":"B","timeoutSeconds":1}]}""";
        const string sets = """{"profiles":[{"id":"s","name":"S","packageIds":["a","b","unknown"]},{"id":"S","name":"Twice"},{"id":" ","name":"No ID"}]}""";
        await File.WriteAllTextAsync(Packages, packages);
        await File.WriteAllTextAsync(Sets, sets);

        var (catalog, profiles) = await _service.RecoverAsync(Packages, Sets);

        Assert.Equal("a", Assert.Single(catalog.Packages).Id);
        var set = Assert.Single(profiles.Profiles);
        Assert.Equal("S", set.Name);
        Assert.Equal(["a"], set.PackageIds);
        // The next save would otherwise destroy what could not be read.
        Assert.Equal(packages, await File.ReadAllTextAsync(Packages + ".damaged"));
        Assert.Equal(sets, await File.ReadAllTextAsync(Sets + ".damaged"));
    }

    /// <summary>An app that needs a missing one makes the whole catalog invalid: nothing could be saved any more.</summary>
    [Fact]
    public async Task Recovery_LeavesACatalogThatCanBeSaved()
    {
        await File.WriteAllTextAsync(Packages, """
            {"packages":[{"id":"broken","displayName":"B","timeoutSeconds":1},{"id":"needs-broken","displayName":"N","prerequisites":["broken"]},
            {"id":"top","displayName":"T","prerequisites":["needs-broken"]},{"id":"x","displayName":"X","prerequisites":["y"]},{"id":"y","displayName":"Y","prerequisites":["x"]},
            {"id":"second","displayName":"S","prerequisites":["FIRST"]},{"id":"first","displayName":"F"}]}
            """);
        await File.WriteAllTextAsync(Sets, """{"profiles":[{"id":"s","name":"S","packageIds":["top","second","first"]}]}""");

        var (catalog, profiles) = await _service.RecoverAsync(Packages, Sets);
        await _service.SaveCatalogAsync(Packages, catalog);

        Assert.Equal(["second", "first"], catalog.Packages.Select(p => p.Id));
        Assert.Equal(["second", "first"], Assert.Single(profiles.Profiles).PackageIds);
    }

    /// <summary>A virus scanner or a copy over the network holds a file for a moment. Taking that for "empty" would delete all sets.</summary>
    [Fact]
    public async Task Recovery_NeverTakesAFileInUseForAnEmptyOne()
    {
        await File.WriteAllTextAsync(Packages, """{"packages":[{"id":"a","displayName":"A"}]}""");
        await File.WriteAllTextAsync(Sets, """{"profiles":[{"id":"s","name":"S","packageIds":["a"]}]}""");

        using (new FileStream(Sets, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => _service.RecoverAsync(Packages, Sets));
        }

        Assert.Single((await _service.RecoverAsync(Packages, Sets)).Profiles.Profiles);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"packages":null,"profiles":null}""")]
    public async Task Recovery_OfUnreadableFiles_StartsEmpty(string content)
    {
        await File.WriteAllTextAsync(Packages, content);
        await File.WriteAllTextAsync(Sets, content);

        var (catalog, profiles) = await _service.RecoverAsync(Packages, Sets);

        Assert.Empty(catalog.Packages);
        Assert.Empty(profiles.Profiles);
    }
}
