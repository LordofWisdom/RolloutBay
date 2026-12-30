using System.Text.Json;
using RolloutBay.Application.Appearance;
using RolloutBay.Application.Configuration;
using RolloutBay.Application.Setup;
using RolloutBay.Domain.Models;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class SetEditorTests
{
    private static readonly DepartmentProfile Accounting = new()
    {
        Id = "accounting", Name = "Muhasebe", NameEn = "Accounting", Category = "Finans", Description = "Mali işler",
        DescriptionEn = "Finance team", WorkflowNotes = "not", Icon = "finance", PackageIds = ["a", "b"], OptionalPackageIds = ["c"]
    };

    [Theory]
    [InlineData("Ofis Bilgisayarı", "office")]
    [InlineData("Muhasebe Bilgisayarı", "accounting")]
    [InlineData("MUHASEBE", "accounting")]
    [InlineData("Depo & Operasyon", "warehouse")]
    [InlineData("Depo Ofisi", "warehouse")]
    [InlineData("IT / Teknik Servis", "it")]
    [InlineData("Bilgi İşlem", "it")]
    [InlineData("İnsan Kaynakları", "hr")]
    [InlineData("Otel Resepsiyon & Turizm", "reception")]
    [InlineData("Çağrı Merkezi", "callcenter")]
    [InlineData("Satış", "sales")]
    [InlineData("Eğitim Sınıfı", "education")]
    [InlineData("Warehouse Terminal", "warehouse")]
    public void AName_SuggestsItsIcon(string name, string expected) => Assert.Equal(expected, SetIcons.Resolve(null, name, null).Key);

    [Fact]
    public void AShortWord_IsNotFoundInsideAnother() => Assert.NotEqual("it", SetIcons.Resolve(null, "İtalya", null).Key);

    [Fact]
    public void TheChosenIcon_WinsOverTheName_AndAnUnknownOneIsIgnored()
    {
        Assert.Equal("star", SetIcons.Resolve("star", "Muhasebe", null).Key);
        Assert.Equal("accounting", SetIcons.Resolve("no-such-icon", "Muhasebe", null).Key);
        Assert.Equal("finance", SetIcons.Resolve("", "Kat 3", "Finans").Key);
    }

    [Fact]
    public void NamesThatSayNothing_DoNotAllGetTheSameIcon()
    {
        var icons = Enumerable.Range(1, 8).Select(n => SetIcons.Resolve(null, $"Lab-{n}", null).Key).Distinct().ToList();
        Assert.True(icons.Count >= 3, string.Join(", ", icons));
    }

    [Fact]
    public void Icons_AreUnique_AndAWhiteShapeIsReadableOnEveryColor()
    {
        Assert.Equal(SetIcons.All.Count, SetIcons.All.Select(i => i.Key).Distinct().Count());
        Assert.Equal(SetIcons.All.Count, SetIcons.All.Select(i => i.Shape).Distinct().Count());
        foreach (var icon in SetIcons.All)
        {
            Assert.True(1.05 / (Luminance(icon.Color) + 0.05) >= 4.5, $"{icon.Key} {icon.Color}");
        }
    }

    [Fact]
    public void AFreshlyLoadedSet_IsUnchanged_AndEveryKindOfEditIsNoticed()
    {
        var loaded = SetDraft.Of(Accounting, turkish: true);
        Assert.True(loaded.IsSameAs(loaded with { Name = " Muhasebe ", PackageIds = ["B", "a"] }));
        Assert.False(loaded.IsSameAs(loaded with { Name = "Mali İşler" }));
        Assert.False(loaded.IsSameAs(loaded with { Description = "" }));
        Assert.False(loaded.IsSameAs(loaded with { Category = "Ofis" }));
        Assert.False(loaded.IsSameAs(loaded with { Notes = "" }));
        Assert.False(loaded.IsSameAs(loaded with { VisibleInLockedMode = false }));
        Assert.False(loaded.IsSameAs(loaded with { Icon = "" }));
        Assert.False(loaded.IsSameAs(loaded with { PackageIds = ["a"] }));
    }

    [Fact]
    public void AddingAnApp_KeepsTheEnglishTextsAndEverythingElse()
    {
        var saved = (SetDraft.Of(Accounting, turkish: true) with { PackageIds = ["a", "b", "d"] }).ApplyTo(Accounting, turkish: true);
        Assert.Equal("Accounting", saved.NameEn);
        Assert.Equal("Finance team", saved.DescriptionEn);
        Assert.Equal(["c"], saved.OptionalPackageIds);
        Assert.Equal("accounting", saved.Id);
        Assert.Equal(3, saved.PackageIds.Count);
    }

    [Fact]
    public void InEnglish_TheEditorShowsTheEnglishName_AndSavingKeepsTheTurkishOne()
    {
        var draft = SetDraft.Of(Accounting, turkish: false);
        Assert.Equal("Accounting", draft.Name);
        var saved = (draft with { PackageIds = ["a"] }).ApplyTo(Accounting, turkish: false);
        Assert.Equal("Muhasebe", saved.Name);
        Assert.Equal("Mali işler", saved.Description);
    }

    [Fact]
    public void ANewName_ReplacesTheOldTranslation()
    {
        var saved = (SetDraft.Of(Accounting, turkish: true) with { Name = "Bordro" }).ApplyTo(Accounting, turkish: true);
        Assert.Equal("Bordro", saved.NameEn);
        Assert.Equal("Finance team", saved.DescriptionEn);
    }

    [Fact]
    public async Task TheIcon_SurvivesTheProfilesFileAndTheConfigurationBundle()
    {
        var json = JsonSerializer.Serialize(new DepartmentProfileCatalog { Profiles = [Accounting] });
        Assert.Equal("finance", JsonSerializer.Deserialize<DepartmentProfileCatalog>(json)!.Profiles[0].Icon);
        Assert.Equal(string.Empty, JsonSerializer.Deserialize<DepartmentProfile>("""{"Id":"x","Name":"x"}""")!.Icon);

        var bundle = Path.Combine(Path.GetTempPath(), $"rb-icon-{Guid.NewGuid():N}.rbundle.json");
        try
        {
            var sets = new DepartmentProfileCatalog { Profiles = [Accounting, Accounting with { Id = "strange", Icon = "<script>" }] };
            await ConfigurationBundleService.ExportAsync(bundle, new SoftwareCatalog(), sets, new AppSettings());
            var imported = await ConfigurationBundleService.ImportAsync(bundle);
            Assert.True(imported.Succeeded, imported.Message);
            Assert.Equal("finance", imported.Payload!.ProfileCatalog.Profiles[0].Icon);
            Assert.Equal(string.Empty, imported.Payload.ProfileCatalog.Profiles[1].Icon);
        }
        finally
        {
            File.Delete(bundle);
        }
    }

    private static double Luminance(string hex)
    {
        double Channel(int at)
        {
            var v = Convert.ToInt32(hex.Substring(at, 2), 16) / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
    }
}
