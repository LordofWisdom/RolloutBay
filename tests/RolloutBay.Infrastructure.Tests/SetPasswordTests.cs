using System.Text.Json;
using RolloutBay.Application.Catalog;
using RolloutBay.Application.Configuration;
using RolloutBay.Application.Setup;
using RolloutBay.Domain.Models;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

/// <summary>A set with a password: what the file shows without it, and what an attacker with the file can do.</summary>
public sealed class SetPasswordTests
{
    private const string Password = "Depo-Kapisi-42!";
    private static readonly SetKey Key = SetPassword.CreateKey(Password, SetPassword.MinIterations);

    /// <summary>What cannot be opened again must not be sealed in the first place.</summary>
    [Fact]
    public void Password_ThatCouldNeverOpenTheSet_IsRefused()
    {
        Assert.ThrowsAny<ArgumentException>(() => SetPassword.CreateKey(new string('a', SetPassword.MaxLength + 1), SetPassword.MinIterations));
        Assert.ThrowsAny<ArgumentException>(() => SetPassword.CreateKey("a long password", 5_000_001));

        using var key = SetPassword.CreateKey("a long password", SetPassword.MinIterations);
        var huge = new DepartmentProfile { Id = "s", Name = "S", WorkflowNotes = new string('x', 10 * 1024 * 1024) };
        Assert.Throws<InvalidOperationException>(() => SetPassword.Seal(huge, [], key));
    }

    /// <summary>A disposed key is all zeros. Sealing with it would lose the set and let everybody read it.</summary>
    [Fact]
    public void ClosedKey_CannotSealAnything()
    {
        var key = SetPassword.CreateKey("a long password", SetPassword.MinIterations);
        key.Dispose();
        key.Dispose();

        Assert.Throws<ObjectDisposedException>(() => SetPassword.Seal(new DepartmentProfile { Id = "s", Name = "S" }, [], key));
        Assert.Throws<ObjectDisposedException>(() => key.Copy());
        Assert.Throws<ObjectDisposedException>(() => key.Matches("a long password"));
    }

    [Fact]
    public void StoredForm_HidesTheAppsOfTheSetAndKeepsSharedOnesUsable()
    {
        var (catalog, sets) = Store([App("shared"), App("runtime"), App("secret", "secret-base"), App("secret-base"), App("loose")],
            [Set("open", "shared"), Set("locked", "shared", "secret") with { WorkflowNotes = "gizli not" }]);

        Assert.Equal(["loose", "runtime", "shared"], catalog.Packages.Select(p => p.Id).Order());
        var stored = sets.Profiles[1];
        Assert.Empty(stored.PackageIds);
        Assert.Empty(stored.WorkflowNotes);
        Assert.Equal("locked name", stored.Name);
        Assert.True(stored.IsSealed);
        var file = JsonSerializer.Serialize(sets) + JsonSerializer.Serialize(catalog);
        Assert.DoesNotContain("secret", file, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("gizli", file, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["shared"], sets.Profiles[0].PackageIds);
    }

    [Fact]
    public void AppNeededByAnOpenApp_StaysReadable()
    {
        var (catalog, _) = Store([App("editor", "runtime"), App("runtime")], [Set("open", "editor"), Set("locked", "runtime")]);

        Assert.Equal(["editor", "runtime"], catalog.Packages.Select(p => p.Id).Order());
    }

    [Fact]
    public void RightPassword_BringsEverythingBack()
    {
        var (_, sets) = Store([App("a", "b"), App("b")], [Set("locked", "a") with { WorkflowNotes = "not", OptionalPackageIds = ["b"] }]);

        var opened = SetPassword.TryOpen(sets.Profiles[0], Password);

        Assert.NotNull(opened);
        Assert.Equal(["a"], opened.Set.PackageIds);
        Assert.Equal(["b"], opened.Set.OptionalPackageIds);
        Assert.Equal("not", opened.Set.WorkflowNotes);
        Assert.False(opened.Set.IsSealed);
        Assert.True(opened.Set.HasPassword);
        Assert.Equal(["a", "b"], opened.Packages.Select(p => p.Id).Order());

        // Saving again must not need the password again, and the old password must still work.
        var (_, again) = SetPassword.ForStorage(Catalog(opened.Packages), Sets(opened.Set), new Dictionary<string, SetKey> { ["locked"] = opened.Key });
        Assert.NotNull(SetPassword.TryOpen(again.Profiles[0], Password));
        Assert.NotEqual(sets.Profiles[0].Protection!.Nonce, again.Profiles[0].Protection!.Nonce);
    }

    [Theory]
    [InlineData("depo-kapisi-42!")]
    [InlineData("Depo-Kapisi-42! ")]
    [InlineData("")]
    public void WrongPassword_OpensNothing(string wrong)
    {
        var (_, sets) = Store([App("a")], [Set("locked", "a")]);

        Assert.Null(SetPassword.TryOpen(sets.Profiles[0], wrong));
    }

    [Fact]
    public void ChangedPassword_ReplacesTheOldOne()
    {
        var newKey = SetPassword.CreateKey("Baska-Parola-7?", SetPassword.MinIterations);
        var (_, sets) = SetPassword.ForStorage(Catalog([App("a")]), Sets(Set("locked", "a") with { Protection = SetProtection.Pending }), new Dictionary<string, SetKey> { ["LOCKED"] = newKey });

        Assert.Null(SetPassword.TryOpen(sets.Profiles[0], Password));
        Assert.NotNull(SetPassword.TryOpen(sets.Profiles[0], "Baska-Parola-7?"));
    }

    [Fact]
    public void Key_KnowsItsOwnPasswordOnly()
    {
        Assert.True(Key.Matches(Password));
        Assert.True(Key.Copy().Matches(Password));
        Assert.False(Key.Matches("Depo-Kapisi-43!"));
        Assert.False(Key.Matches(""));
    }

    [Fact]
    public void ContentMovedToAnotherSet_DoesNotOpen()
    {
        var (_, sets) = Store([App("a"), App("b")], [Set("locked", "a")]);

        Assert.Null(SetPassword.TryOpen(sets.Profiles[0] with { Id = "other" }, Password));
    }

    [Fact]
    public void EditedOrHostileContent_IsRefusedQuickly()
    {
        var (_, sets) = Store([App("a")], [Set("locked", "a")]);
        var good = sets.Profiles[0];
        var data = Convert.FromBase64String(good.Protection!.Data);
        data[0] ^= 1;

        SetProtection[] hostile =
        [
            good.Protection with { Data = Convert.ToBase64String(data) },
            good.Protection with { Data = "%%%" },
            good.Protection with { Salt = "" },
            good.Protection with { Nonce = "AAAA" },
            good.Protection with { Tag = "AAAA" },
            good.Protection with { Tag = null! },
            good.Protection with { Iterations = 1 },
            good.Protection with { Iterations = int.MaxValue }, // Would block the computer for minutes.
            SetProtection.Pending,
        ];

        foreach (var protection in hostile) Assert.Null(SetPassword.TryOpen(good with { Protection = protection }, Password));
    }

    [Fact]
    public void SetWithoutItsKey_StaysAsItIs_AndIsNeverWrittenInTheClear()
    {
        var (_, sets) = Store([App("a")], [Set("locked", "a")]);
        var none = new Dictionary<string, SetKey>();

        var (_, kept) = SetPassword.ForStorage(Catalog([]), sets, none);
        Assert.Equal(sets.Profiles[0].Protection, kept.Profiles[0].Protection);
        Assert.NotNull(SetPassword.TryOpen(kept.Profiles[0], Password));

        var open = SetPassword.TryOpen(sets.Profiles[0], Password)!.Set;
        Assert.Throws<InvalidOperationException>(() => SetPassword.ForStorage(Catalog([App("a")]), Sets(open), none));
    }

    [Fact]
    public void ClosingASet_TakesAwayOnlyWhatNoOtherOpenSetUses()
    {
        var catalog = Catalog([App("shared"), App("both"), App("mine", "mine-base"), App("mine-base"), App("loose")]);
        var sets = Sets(
            Set("open", "shared"),
            Set("locked", "shared", "both", "mine") with { Protection = SetProtection.Pending },
            Set("other", "both") with { Protection = SetProtection.Pending });
        var keys = new Dictionary<string, SetKey> { ["locked"] = Key, ["other"] = Key.Copy() };

        var (closed, remove) = SetPassword.Close("locked", catalog, sets, keys);

        Assert.True(closed.IsSealed);
        Assert.Equal(["mine", "mine-base"], remove.Order());
        Assert.Equal(["both", "mine", "mine-base", "shared"], SetPassword.TryOpen(closed, Password)!.Packages.Select(p => p.Id).Order());
    }

    [Fact]
    public void LockedSet_KeepsItsSharedApps_WhenTheyLeaveTheCatalog()
    {
        var (_, sets) = Store([App("shared"), App("mine")], [Set("open", "shared"), Set("locked", "shared", "mine")]);
        var opened = SetPassword.TryOpen(sets.Profiles[1], Password)!;

        // Meanwhile "shared" was deleted, or moved into another set with a password.
        var joined = SetPassword.Join(Catalog([App("other")]), opened, useSetVersions: false);

        Assert.NotNull(joined);
        Assert.Equal(["mine", "other", "shared"], joined.Packages.Select(p => p.Id).Order());
    }

    /// <summary>An import cannot see the apps of a locked set, so an app with the same ID enters the catalog without a warning.</summary>
    [Fact]
    public void AppThatDiffersFromTheOneInTheSet_IsReportedAndCanBeReplaced()
    {
        var (_, sets) = Store([App("mine"), App("same")], [Set("locked", "mine", "same")]);
        var opened = SetPassword.TryOpen(sets.Profiles[0], Password)!;
        var foreign = App("MINE").With(source: new PackageSource { RelativePath = "other.exe" });
        var catalog = Catalog([foreign, App("same")]);

        var difference = Assert.Single(SetPassword.Differences(catalog, opened));
        Assert.Equal("mine", difference.PackageId);
        Assert.Contains("Settings.BundleField.Source", difference.Fields);
        Assert.Equal("mine.exe", SetPassword.Join(catalog, opened, useSetVersions: true)!.Packages.Single(p => p.Id == "mine").Source.RelativePath);
        Assert.Same(foreign, SetPassword.Join(catalog, opened, useSetVersions: false)!.Packages[0]);
    }

    [Fact]
    public void AppsThatCouldNeverBeSaved_AreNotLetIn()
    {
        var loop = SetPassword.TryOpen(SetPassword.Seal(Set("locked", "a"), [App("a", "b"), App("b", "a")], Key), Password)!;
        Assert.Null(SetPassword.Join(Catalog([]), loop, useSetVersions: false));
        var missing = SetPassword.TryOpen(SetPassword.Seal(Set("locked", "a"), [App("a", "gone")], Key), Password)!;
        Assert.Null(SetPassword.Join(Catalog([]), missing, useSetVersions: false));

        var empty = SetPassword.TryOpen(SetPassword.Seal(Set("locked", "a"), [App("a", [null!])], Key), Password)!;
        Assert.Empty(empty.Packages);
    }

    [Fact]
    public async Task PasswordFromAnotherWindow_IsNoticedBeforeItGetsLost()
    {
        var file = Path.Combine(Path.GetTempPath(), $"rb-{Guid.NewGuid():N}.json");
        try
        {
            var service = new CatalogService();
            Assert.Empty(await service.ReadPasswordMarksAsync(file));

            var (_, sets) = Store([App("a"), App("b")], [Set("locked", "a"), Set("open", "b")]);
            await service.SaveProfilesAsync(file, sets);

            Assert.Equal(SetPassword.MarksOf(sets), await service.ReadPasswordMarksAsync(file));
            Assert.Single(SetPassword.MarksOf(sets));
            // The next save of the same password keeps its mark; a new password has another one.
            Assert.Equal(SetPassword.MarksOf(sets), SetPassword.MarksOf(Store([App("a")], [Set("locked", "a")]).Sets));
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Somebody can send a file with a set and tell the password. Its apps pass the same checks as any imported app.</summary>
    [Fact]
    public void AppThatAnImportWouldRefuse_IsNotTakenFromASetEither()
    {
        var hostile = App("evil").With(source: new PackageSource { RelativePath = @"..\..\Windows\evil.exe" });
        Assert.NotNull(ConfigurationBundleService.FindProblem(hostile));

        var sealedSet = SetPassword.Seal(Set("locked", "evil", "good"), [hostile, App("good")], Key);
        var opened = SetPassword.TryOpen(sealedSet, Password)!;
        Assert.Equal(["good"], opened.Packages.Select(p => p.Id));

        // The own app with such a path is not lost: it stays in the readable catalog.
        var (catalog, _) = Store([hostile], [Set("locked", "evil")]);
        Assert.Equal(["evil"], catalog.Packages.Select(p => p.Id));
    }

    [Fact]
    public async Task ReadableAppsInAFileWithALockedSet_AreIgnoredAndTheFileStillLoads()
    {
        var folder = Directory.CreateTempSubdirectory("rb-set-").FullName;
        try
        {
            var (catalog, sets) = Store([App("a"), App("b")], [Set("locked", "a")]);
            var service = new CatalogService();
            var (packagesFile, setsFile) = (Path.Combine(folder, "p.json"), Path.Combine(folder, "s.json"));
            await service.SaveCatalogAsync(packagesFile, catalog);
            await service.SaveProfilesAsync(setsFile, sets);

            var loaded = await service.LoadAndValidateAsync(packagesFile, setsFile);
            Assert.True(loaded.ProfileCatalog.Profiles[0].IsSealed);
            Assert.NotNull(SetPassword.TryOpen(loaded.ProfileCatalog.Profiles[0], Password));

            await File.WriteAllTextAsync(setsFile, (await File.ReadAllTextAsync(setsFile)).Replace("\"packageIds\": []", "\"packageIds\": [\"b\"]", StringComparison.Ordinal));
            Assert.Empty((await service.LoadAndValidateAsync(packagesFile, setsFile)).ProfileCatalog.Profiles[0].PackageIds);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ExportedSet_StaysLockedOnTheOtherComputer()
    {
        var file = Path.Combine(Path.GetTempPath(), $"rb-{Guid.NewGuid():N}.rbundle.json");
        try
        {
            var (catalog, sets) = Store([App("a"), App("b")], [Set("locked", "a"), Set("open", "b")]);
            await ConfigurationBundleService.ExportAsync(file, catalog, sets, new AppSettings(), "", "1");
            var imported = (await ConfigurationBundleService.ImportAsync(file)).Payload!;

            Assert.NotNull(SetPassword.TryOpen(imported.ProfileCatalog.Profiles[0], Password));

            // Replacing a locked set by an open one of the same name must be visible to the user.
            var merge = ConfigurationBundleService.Merge(catalog, sets, catalog, Sets(Set("locked")), replaceExisting: false);
            Assert.Contains("Settings.BundleField.Password", merge.KeptDifferentSets.Single().Fields);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void RepeatedWrongPasswords_HaveToWaitLongerAndLonger()
    {
        var now = DateTimeOffset.UnixEpoch;
        var gate = new SetPasswordGate(() => now);
        for (var i = 0; i < 4; i++) gate.Failed("a");
        Assert.Equal(TimeSpan.Zero, gate.WaitFor("a"));

        gate.Failed("a");
        Assert.Equal(TimeSpan.FromSeconds(30), gate.WaitFor("A"));
        Assert.Equal(TimeSpan.Zero, gate.WaitFor("b"));
        now += TimeSpan.FromSeconds(30);
        Assert.Equal(TimeSpan.Zero, gate.WaitFor("a"));

        gate.Failed("a");
        Assert.Equal(TimeSpan.FromMinutes(1), gate.WaitFor("a"));
        for (var i = 0; i < 60; i++) gate.Failed("a");
        Assert.Equal(TimeSpan.FromMinutes(15), gate.WaitFor("a"));

        gate.Succeeded("a");
        Assert.Equal(TimeSpan.Zero, gate.WaitFor("a"));
    }

    [Fact]
    public void Groups_GetHeadingsOnlyWhenTheySortSomething()
    {
        var single = SetGroups.Arrange([Set("a") with { Category = "Ofis" }, Set("b") with { Category = "Depo" }], s => s.Category);
        Assert.Equal("", Assert.Single(single).Title);
        Assert.Equal(2, single[0].Sets.Count);

        var grouped = SetGroups.Arrange(
            [Set("a") with { Category = "Ofis" }, Set("b") with { Category = "Depo" }, Set("c") with { Category = "ofis " }], s => s.Category);
        Assert.Equal(["Ofis", "Depo"], grouped.Select(g => g.Title));
        Assert.Equal(["a", "c"], grouped[0].Sets.Select(s => s.Id));

        Assert.Equal("", Assert.Single(SetGroups.Arrange([Set("a"), Set("b")], s => s.Category)).Title);
        Assert.Empty(SetGroups.Arrange(Array.Empty<DepartmentProfile>(), s => s.Category));
    }

    private static (SoftwareCatalog Catalog, DepartmentProfileCatalog Sets) Store(PackageDefinition[] apps, DepartmentProfile[] sets) =>
        SetPassword.ForStorage(
            Catalog(apps),
            Sets([.. sets.Select(s => s.Id == "locked" ? s with { Protection = SetProtection.Pending } : s)]),
            new Dictionary<string, SetKey> { ["locked"] = Key });

    private static SoftwareCatalog Catalog(IEnumerable<PackageDefinition> apps) => new() { Packages = apps.ToList() };

    private static DepartmentProfileCatalog Sets(params DepartmentProfile[] sets) => new() { Profiles = sets };

    private static DepartmentProfile Set(string id, params string[] apps) => new() { Id = id, Name = id + " name", PackageIds = apps };

    private static PackageDefinition App(string id, params string[] prerequisites) =>
        new() { Id = id, DisplayName = id, Prerequisites = prerequisites, Source = new PackageSource { RelativePath = id + ".exe" } };
}
