using RolloutBay.Application.Configuration;
using RolloutBay.Application.Deployment;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class InstallerLanguageTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("rb-lang-").FullName;

    public static TheoryData<string> LocalizedEntries =>
        [.. ShippedCatalog().Where(e => e.SupportsExplicitLanguageChoice).Select(e => e.WingetId)];

    [Theory]
    [MemberData(nameof(LocalizedEntries))]
    public void AppAddedInOneLanguage_IsInstalledExactlyAsIfAddedInTheOther(string wingetId)
    {
        // A new catalog entry with its own files per language fails here until InstallerLanguage knows its rule.
        var turkish = Add(wingetId, "tr-TR");
        var english = Add(wingetId, "en-US");

        AssertSameInstaller(english, Apply(turkish, "en-US"));
        AssertSameInstaller(turkish, Apply(english, "tr-TR"));
        AssertSameInstaller(turkish, Apply(turkish, "tr-TR"));
        Assert.Equal(turkish.Id, Apply(turkish, "en-US").Id);
        Assert.Equal(turkish.DisplayName, english.DisplayName);
        Assert.DoesNotContain("[", turkish.DisplayName, StringComparison.Ordinal);
    }

    [Fact]
    public void PackageSavedWithAnOlderVersion_KeepsItsVersion()
    {
        var saved = Package("https://download-installer.cdn.mozilla.net/pub/firefox/releases/140.1.0esr/win64/tr/Firefox%20Setup%20140.1.0esr.msi", "Firefox Setup 140.1.0esr-tr.msi");

        var english = Apply(saved, "en-US");

        Assert.Equal("https://download-installer.cdn.mozilla.net/pub/firefox/releases/140.1.0esr/win64/en-US/Firefox%20Setup%20140.1.0esr.msi", english.Source.OfficialDownloadUrl);
        Assert.Equal("Firefox Setup 140.1.0esr-en.msi", english.Source.RelativePath);
        Assert.Equal(saved.Source.ExpectedPublisher, english.Source.ExpectedPublisher);
    }

    [Theory]
    [InlineData("https://example.com/pub/firefox/releases/1/win64/tr/a.msi")]
    [InlineData("https://download-installer.cdn.mozilla.net.example.com/pub/firefox/releases/1/win64/tr/a.msi")]
    [InlineData("http://download-installer.cdn.mozilla.net/pub/firefox/releases/1/win64/tr/a.msi")]
    [InlineData("https://download-installer.cdn.mozilla.net/pub/firefox/releases/1/win64/de/a.msi")]
    [InlineData("https://dl.google.com/dl/chrome/install/googlechromestandaloneenterprise64.msi")]
    public void UnknownAddress_IsNeverRewritten(string url)
    {
        var package = Package(url, "a.msi");
        Assert.Same(package, Apply(package, "en-US"));
    }

    [Fact]
    public void ApprovedFile_IsNotExchanged()
    {
        var hashed = Add("Mozilla.Firefox.ESR", "tr-TR", sha256: new string('a', 64));
        Assert.Equal(hashed.Source.OfficialDownloadUrl, Apply(hashed, "en-US").Source.OfficialDownloadUrl);

        var ownFolder = Add("Mozilla.Firefox.ESR", "tr-TR", customFolder: _folder);
        Assert.Equal(ownFolder.Source.RelativePath, Apply(ownFolder, "en-US").Source.RelativePath);
    }

    [Theory]
    [InlineData(InstallMode.OfflineOnly, true)]
    [InlineData(InstallMode.HybridOfflineFirst, false)]
    public void WithoutInternet_TheOtherLanguageIsUsedOnlyWhenItsFileIsThere(InstallMode mode, bool onlineAllowed)
    {
        var turkish = Add("Mozilla.Firefox.ESR", "tr-TR");
        var settings = Settings();
        settings.AllowOnlineFallback = onlineAllowed;

        Assert.Equal(turkish.Source.RelativePath, InstallerLanguage.Apply([turkish], "en-US", settings, mode).Single().Source.RelativePath);

        var english = Add("Mozilla.Firefox.ESR", "en-US");
        File.WriteAllText(Path.Combine(_folder, english.Source.RelativePath), "x");
        AssertSameInstaller(english, InstallerLanguage.Apply([turkish], "en-US", settings, mode).Single());
    }

    [Theory]
    [InlineData("WinRAR (x64) [Türkçe]", "WinRAR (x64)")]
    [InlineData("WinRAR (x64) [English]", "WinRAR (x64)")]
    [InlineData("Muhasebe [Yeni]", "Muhasebe [Yeni]")]
    public void OldNameWithALanguage_LosesOnlyTheLanguage(string saved, string shown) =>
        Assert.Equal(shown, InstallerLanguage.WithoutLanguageInName(saved));

    [Fact]
    public void OldName_IsCleanedOnlyForAppsWhoseLanguageCanChange()
    {
        var known = Package("https://www.win-rar.com/fileadmin/winrar-versions/winrar/winrar-x64-711tr.exe", "winrar.exe", "WinRAR [Türkçe]");
        var own = Package("https://example.com/a.exe", "a.exe", "Kendi uygulamam [Türkçe]");

        var cleaned = InstallerLanguage.WithoutLanguageInNames([known, own]);

        Assert.Equal("WinRAR", cleaned[0].DisplayName);
        Assert.Same(own, cleaned[1]);
    }

    [Fact]
    public void Preparation_SaysWhereEachAppComesFrom()
    {
        var local = Package("https://example.com/a.exe", "a.exe", id: "a");
        var online = Package("https://example.com/b.exe", "b.exe", id: "b");
        File.WriteAllText(Path.Combine(_folder, "a.exe"), "x");

        var report = new PreFlightCheckService(new FakeEnvironment()).Evaluate([local, online], ["a", "b"], Settings(), InstallMode.HybridOfflineFirst);

        Assert.Equal(InstallerOrigin.InstallerFolder, report.Items.Single(i => i.PackageId == "a").Origin);
        Assert.Equal(InstallerOrigin.Internet, report.Items.Single(i => i.PackageId == "b").Origin);

        var onlineOnly = new PreFlightCheckService(new FakeEnvironment()).Evaluate([local], ["a"], Settings(), InstallMode.OnlineOnly);
        Assert.Equal(InstallerOrigin.Internet, onlineOnly.Items.Single(i => i.PackageId == "a").Origin);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static IReadOnlyList<OnlineCatalogEntry> ShippedCatalog()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "RolloutBay.sln"))) root = root.Parent;
        return WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(Path.Combine(root.FullName, "catalog", "online-office-catalog.json"));
    }

    private PackageDefinition Apply(PackageDefinition package, string language) =>
        InstallerLanguage.Apply([package], language, Settings(), InstallMode.HybridOfflineFirst).Single();

    private AppSettings Settings() => new()
    {
        LocalCacheDirectory = Path.Combine(_folder, "cache"),
        SourceLocations = [new SourceLocationConfig { Path = _folder, Enabled = true }]
    };

    private static PackageDefinition Add(string wingetId, string language, string? sha256 = null, string? customFolder = null)
    {
        var added = WinGetCatalogSearchService.ToPackageDefinition(
            ShippedCatalog().Single(e => e.WingetId == wingetId), language);
        return added.With(source: new PackageSource
        {
            RelativePath = added.Source.RelativePath,
            OfficialDownloadUrl = added.Source.OfficialDownloadUrl,
            WingetId = added.Source.WingetId,
            ExpectedPublisher = added.Source.ExpectedPublisher,
            OnlineSupported = true,
            Sha256 = sha256,
            CustomSourceDirectory = customFolder
        });
    }

    private static PackageDefinition Package(string url, string file, string name = "App", string id = "app") => new()
    {
        Id = id,
        DisplayName = name,
        Source = new PackageSource { OfficialDownloadUrl = url, RelativePath = file, OnlineSupported = true, ExpectedPublisher = "Mozilla Corporation" }
    };

    private static void AssertSameInstaller(PackageDefinition expected, PackageDefinition actual)
    {
        Assert.Equal(expected.Source.OfficialDownloadUrl, actual.Source.OfficialDownloadUrl);
        Assert.Equal(expected.Source.RelativePath, actual.Source.RelativePath);
        Assert.Equal(expected.SilentArguments, actual.SilentArguments);
        Assert.Equal(expected.Source.WingetId, actual.Source.WingetId);
    }

    private sealed class FakeEnvironment : ISystemEnvironmentProvider
    {
        public SystemEnvironmentSnapshot GetEnvironment() =>
            new("TEST-HOST", @"TEST\user", "Windows 11", new Version(10, 0, 26100, 0), "x64", false);
    }
}
