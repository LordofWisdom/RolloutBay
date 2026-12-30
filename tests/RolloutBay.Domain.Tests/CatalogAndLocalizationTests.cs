using RolloutBay.Application.Catalog;
using RolloutBay.Application.Configuration;
using RolloutBay.Application.Localization;
using RolloutBay.Domain.Enums;
using Xunit;

namespace RolloutBay.Domain.Tests;

public sealed class CatalogAndLocalizationTests
{
    [Fact]
    public async Task SampleCatalogAndProfiles_LoadAndValidateWithoutErrors()
    {
        var repoRoot = FindRepoRoot();
        var packagesPath = Path.Combine(repoRoot, "catalog", "packages.sample.json");
        var profilesPath = Path.Combine(repoRoot, "catalog", "profiles.sample.json");

        var service = new CatalogService();
        var result = await service.LoadAndValidateAsync(packagesPath, profilesPath);

        Assert.Empty(result.SoftwareCatalog.Packages);
        Assert.Equal(4, result.ProfileCatalog.Profiles.Count);
        Assert.Empty(result.Warnings);
        Assert.Contains(result.ProfileCatalog.Profiles, p => p.Id == "office");
        Assert.Contains(result.ProfileCatalog.Profiles, p => p.Id == "accounting");
        Assert.Contains(result.ProfileCatalog.Profiles, p => p.Id == "warehouse");
        Assert.True(File.Exists(Path.Combine(repoRoot, "catalog", "online-office-catalog.json")));
    }

    [Theory]
    [InlineData("tr-TR", "tr-TR")]
    [InlineData("tr-CY", "tr-TR")]
    [InlineData("en-GB", "en-US")]
    [InlineData("de-DE", "en-US")]
    public async Task FirstStart_UsesTheLanguageOfWindows(string windows, string expected)
    {
        var folder = Directory.CreateTempSubdirectory("rolloutbay-cfg-").FullName;
        try
        {
            var service = new ConfigurationService(LocalizationService.LanguageFor(System.Globalization.CultureInfo.GetCultureInfo(windows)));
            var file = Path.Combine(folder, "config.json");

            Assert.Equal(expected, (await service.LoadOrCreateAsync(file)).Language);

            // A choice that was saved before is kept.
            await File.WriteAllTextAsync(file, "{\"language\":\"tr-TR\"}");
            Assert.Equal("tr-TR", (await service.LoadOrCreateAsync(file)).Language);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ConfigurationService_SavesAndReloadsAtomically()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"rolloutbay-cfg-{Guid.NewGuid():N}");
        var configPath = Path.Combine(tempDir, "config.json");

        try
        {
            var svc = new ConfigurationService();
            var settings = await svc.LoadOrCreateAsync(configPath);
            settings.Language = "en-US";
            settings.DefaultInstallMode = InstallMode.OfflineOnly;
            settings.DefaultTimeoutSeconds = 900;

            await svc.SaveAsync(configPath, settings);
            var reloaded = await svc.LoadOrCreateAsync(configPath);

            Assert.Equal("en-US", reloaded.Language);
            Assert.Equal(InstallMode.OfflineOnly, reloaded.DefaultInstallMode);
            Assert.Equal(900, reloaded.DefaultTimeoutSeconds);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void LocalizationService_SwitchesBetweenTurkishAndEnglish()
    {
        var loc = new LocalizationService();

        Assert.Equal("tr-TR", loc.CurrentCulture);
        Assert.Equal("Departman Profilleri", loc.GetString("Nav.Departments"));

        loc.SetCulture("en-US");
        Assert.Equal("en-US", loc.CurrentCulture);
        Assert.Equal("Department Profiles", loc.GetString("Nav.Departments"));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "catalog", "packages.sample.json")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing catalog/packages.sample.json.");
    }
}
