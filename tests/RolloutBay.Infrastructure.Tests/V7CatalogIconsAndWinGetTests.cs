using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class V7CatalogIconsAndWinGetTests
{
    [Fact]
    public void OnlineOfficeCatalog_Contains80PlusApps_AllRequestedTools_ShortLicenses_AndBrandMetadata()
    {
        var catalogPath = FindCatalogFile("online-office-catalog.json");
        var entries = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(catalogPath);

        Assert.True(entries.Count >= 80, $"Expected >= 80 verified apps, got {entries.Count}.");

        var requiredIds = new[]
        {
            "9NKSQGP7F2NH",                      // WhatsApp Desktop
            "RustDesk.RustDesk",                 // RustDesk MSI
            "Opera.Opera",                       // Opera Browser
            "TeamViewer.TeamViewer.QuickSupport",// TeamViewer Portable / QuickSupport
            "Gstarsoft.DWGFastView",             // DWG FastView
            "Autodesk.DWGTrueView.2027"          // Autodesk DWG TrueView
        };

        foreach (var reqId in requiredIds)
        {
            Assert.Contains(entries, e => string.Equals(e.WingetId, reqId, StringComparison.OrdinalIgnoreCase));
        }

        var distinctCategories = entries.Select(e => e.Category).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Contains("CAD, Tasarım & Mühendislik", distinctCategories);
        Assert.True(distinctCategories.Count >= 13);

        foreach (var entry in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.ShortLicense), $"Missing ShortLicense on '{entry.DisplayName}'.");
            Assert.True(entry.ShortLicense!.Length <= 18, $"ShortLicense too long ('{entry.ShortLicense}') on '{entry.DisplayName}'.");
            Assert.False(string.IsNullOrWhiteSpace(entry.IconDomain), $"Missing IconDomain on '{entry.DisplayName}'.");
            Assert.StartsWith("#", entry.BrandColorHex, StringComparison.Ordinal);
            Assert.Equal(7, entry.BrandColorHex.Length);
            Assert.False(string.IsNullOrWhiteSpace(entry.HomepageUrl), $"Missing HomepageUrl on '{entry.DisplayName}'.");
            Assert.StartsWith("https://", entry.HomepageUrl!, StringComparison.OrdinalIgnoreCase);
        }

        // Verify WhatsApp Microsoft Store mapping
        var whatsapp = entries.Single(e => e.WingetId == "9NKSQGP7F2NH");
        Assert.True(whatsapp.IsMicrosoftStorePackage);
        var waPkg = WinGetCatalogSearchService.ToPackageDefinition(whatsapp, "tr-TR");
        Assert.Equal(InstallerType.WinGet, waPkg.InstallerType);
        Assert.Equal(InstallScope.PerUser, waPkg.Scope);
        Assert.False(waPkg.RequiresElevation);
        Assert.Equal(DetectionType.AppxPackageFamily, waPkg.Detection?.Type);
    }

    [Fact]
    public void ParseWinGetSearchTable_ParsesBothWinGetAndMicrosoftStoreEntries()
    {
        const string sampleOutput = """
            Name                        Id                            Version  Source
            ---------------------------------------------------------------------------
            WhatsApp                    9NKSQGP7F2NH                  Unknown  msstore
            Autodesk DWG TrueView 2027  Autodesk.DWGTrueView.2027     1.0.0.0  winget
            DWG FastView                Gstarsoft.DWGFastView         9.10.0   winget
            """;

        var parsed = WinGetCatalogSearchService.ParseWinGetSearchTable(sampleOutput);
        Assert.Equal(3, parsed.Count);

        var wa = parsed.Single(p => p.WingetId == "9NKSQGP7F2NH");
        Assert.True(wa.IsMicrosoftStorePackage);
        Assert.Equal("Latest", wa.Version);
        Assert.Equal("Store Lisansı", wa.ShortLicenseDisplay);

        var dwg = parsed.Single(p => p.WingetId == "Autodesk.DWGTrueView.2027");
        Assert.False(dwg.IsMicrosoftStorePackage);
        Assert.Equal("Autodesk", dwg.Vendor);
    }

    [Fact]
    public void Search_ReadsTheRowWithTheLongestId()
    {
        const string output = """
            Name                 Id                                 Version Match
            ---------------------------------------------------------------------------
            Altus                AmanHarwara.Altus                  5.11.0  Tag: whatsapp
            WhatsApp AI Pro      FernloopTechnologies.WhatsAppAIPro 2.3.15  Tag: whatsapp
            All-in-One Messenger HenrikWenz.All-in-OneMessenger     2.5.0   Tag: whatsapp
            <additional entries truncated due to result limit>
            """;

        var found = WinGetCatalogSearchService.ParseWinGetSearchTable(output, "winget");

        Assert.Equal(["AmanHarwara.Altus", "FernloopTechnologies.WhatsAppAIPro", "HenrikWenz.All-in-OneMessenger"], found.Select(f => f.WingetId).Order());
        Assert.Equal("2.3.15", found.Single(f => f.DisplayName == "WhatsApp AI Pro").Version);
    }

    [Fact]
    public void Search_IgnoresAnyOtherSource()
    {
        const string output = """
            Name     Id             Version Source
            ----------------------------------------
            Good     Vendor.Good    1.0     winget
            Planted  Vendor.Planted 9.9     evil
            """;

        Assert.Equal("Vendor.Good", Assert.Single(WinGetCatalogSearchService.ParseWinGetSearchTable(output)).WingetId);
    }

    [Fact]
    public async Task Search_NamesBothSources_AndNeverPassesAnOption()
    {
        var runner = new RecordingRunner();

        await new WinGetCatalogSearchService(runner, @"C:\protected\winget.exe").SearchLiveWinGetAsync("--manifest x");

        Assert.Equal(2, runner.Requests.Count);
        Assert.All(runner.Requests, r => Assert.Equal(@"C:\protected\winget.exe", r.FileName));
        Assert.All(runner.Requests, r => Assert.Equal("manifest x", r.Arguments[r.Arguments.ToList().IndexOf("--query") + 1]));
        Assert.Equal(["msstore", "winget"], runner.Requests.Select(r => r.Arguments[r.Arguments.ToList().IndexOf("--source") + 1]).Order());
    }

    private sealed class RecordingRunner : RolloutBay.Domain.Abstractions.IProcessRunner
    {
        public System.Collections.Concurrent.ConcurrentBag<RolloutBay.Domain.Abstractions.ProcessExecutionRequest> Requests { get; } = [];

        public Task<RolloutBay.Domain.Abstractions.ProcessExecutionResult> RunAsync(
            RolloutBay.Domain.Abstractions.ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new RolloutBay.Domain.Abstractions.ProcessExecutionResult(1, false, string.Empty, string.Empty, TimeSpan.Zero));
        }
    }

    [Fact]
    public void ParseWinGetShowOutput_ExtractsMultiLineDescriptionPublisherLicenseAndHomepage()
    {
        const string sampleShow = """
            Found WhatsApp [9NKSQGP7F2NH]
            Version: Unknown
            Publisher: WhatsApp Inc.
            Publisher Url: http://whatsapp.com/
            Description:
              WhatsApp from Meta is a 100% free messaging app.
              Private messaging across the world.
            License: ms-windows-store://pdp/?ProductId=9NKSQGP7F2NH
            Agreements:
              Pricing: Free
            Installer:
              Installer Type: msstore
            """;

        var details = WinGetCatalogSearchService.ParseWinGetShowOutput("9NKSQGP7F2NH", sampleShow);
        Assert.Equal("WhatsApp Inc.", details.Publisher);
        Assert.Equal("https://whatsapp.com/", details.HomepageUrl);
        Assert.Contains("100% free messaging app", details.Description);
        Assert.Equal("Free", details.Pricing);
        Assert.Equal("msstore", details.InstallerType);
    }

    [Fact]
    public async Task WinGetInstallerAdapter_UsesMsStoreSourceAndOmitsMachineScopeForStoreIds()
    {
        ProcessExecutionRequest? captured = null;
        var runner = new InlineRunner(req =>
        {
            captured = req;
            return new ProcessExecutionResult(0, false, "Successfully installed", string.Empty, TimeSpan.FromSeconds(1));
        });

        var adapter = new WinGetInstallerAdapter(runner);
        var storePkg = new PackageDefinition
        {
            Id = "9nksqgp7f2nh",
            DisplayName = "WhatsApp Desktop",
            Version = "Latest",
            InstallerType = InstallerType.WinGet,
            Scope = InstallScope.PerUser,
            Source = new PackageSource { WingetId = "9NKSQGP7F2NH", OnlineSupported = true }
        };

        var outcome = await adapter.InstallAsync(storePkg, string.Empty, InstallMode.OnlineOnly);
        Assert.Equal(InstallStatus.Succeeded, outcome.Status);
        Assert.NotNull(captured);
        Assert.Contains("--source", captured.Arguments);
        Assert.Contains("msstore", captured.Arguments);
        Assert.DoesNotContain("--scope", captured.Arguments);
    }

    private static string FindCatalogFile(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "catalog", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate catalog/{fileName}");
    }

    private sealed class InlineRunner(Func<ProcessExecutionRequest, ProcessExecutionResult> fn) : IProcessRunner
    {
        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(fn(request));
    }
}
