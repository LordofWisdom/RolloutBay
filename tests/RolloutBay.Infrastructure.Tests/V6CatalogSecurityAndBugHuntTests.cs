using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class V6CatalogSecurityAndBugHuntTests
{
    private static readonly StringComparer TurkishComparer =
        StringComparer.Create(CultureInfo.GetCultureInfo("tr-TR"), ignoreCase: true);

    [Fact]
    public void OnlineOfficeCatalog_Has55PlusEntries_AlphabeticalByCategoryAndName_WithPricingLicenseAndAllowedUrls()
    {
        var catalogPath = FindCatalogFile("online-office-catalog.json");
        var entries = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(catalogPath);

        Assert.True(entries.Count >= 55, $"Expected >= 55 verified apps, got {entries.Count}.");

        // 1. Strictly sorted alphabetically by Category then DisplayName (Turkish locale)
        for (var i = 1; i < entries.Count; i++)
        {
            var prev = entries[i - 1];
            var curr = entries[i];
            var catCmp = TurkishComparer.Compare(prev.Category, curr.Category);
            Assert.True(catCmp <= 0, $"Categories out of order: '{prev.Category}' before '{curr.Category}'.");
            if (catCmp == 0)
            {
                var nameCmp = TurkishComparer.Compare(prev.DisplayName, curr.DisplayName);
                Assert.True(nameCmp <= 0, $"Apps out of order in '{curr.Category}': '{prev.DisplayName}' before '{curr.DisplayName}'.");
            }
        }

        // 2. PricingTier, LicenseType, Summary, wildcard Detection, and 100% Allowlist URL coverage
        using var downloader = new SecureHttpDownloader();
        var allowedTiers = new HashSet<string>(StringComparer.Ordinal)
        {
            "Ücretsiz (Açık Kaynak)",
            "Ücretsiz",
            "Freemium",
            "Ücretli / Kurumsal Lisans"
        };

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            Assert.True(seenIds.Add(entry.WingetId), $"Duplicate WingetId: '{entry.WingetId}'.");
            Assert.False(string.IsNullOrWhiteSpace(entry.PricingTier), $"Missing PricingTier on '{entry.DisplayName}'.");
            Assert.Contains(entry.PricingTier, allowedTiers);
            Assert.False(string.IsNullOrWhiteSpace(entry.LicenseType), $"Missing LicenseType on '{entry.DisplayName}'.");
            Assert.False(string.IsNullOrWhiteSpace(entry.Summary), $"Missing Summary on '{entry.DisplayName}'.");

            if (!string.IsNullOrWhiteSpace(entry.OfficialDownloadUrl))
            {
                Assert.True(Uri.TryCreate(entry.OfficialDownloadUrl, UriKind.Absolute, out var uri));
                Assert.True(
                    downloader.IsAllowedUrl(uri),
                    $"OfficialDownloadUrl for '{entry.DisplayName}' is NOT covered by SecureHttpDownloader allowlist: {entry.OfficialDownloadUrl}");
            }

            if (entry.LocalizedDownloadUrls is not null)
            {
                foreach (var kv in entry.LocalizedDownloadUrls)
                {
                    Assert.True(Uri.TryCreate(kv.Value, UriKind.Absolute, out var locUri));
                    Assert.True(
                        downloader.IsAllowedUrl(locUri),
                        $"Localized URL ({kv.Key}) for '{entry.DisplayName}' is NOT in allowlist: {kv.Value}");
                }
            }

            var pkg = WinGetCatalogSearchService.ToPackageDefinition(entry, "tr-TR");
            Assert.NotNull(pkg.Detection);
            Assert.False(string.IsNullOrWhiteSpace(pkg.LicenseNote));
            if (pkg.Detection.Type == DetectionType.RegistryUninstall && entry.WingetId != "Git.Git")
            {
                Assert.EndsWith("*", pkg.Detection.Target, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task SecureHttpDownloader_BlocksIntermediateRedirectHopToUntrustedHost_WithoutContactingEvilHost()
    {
        var contactedHosts = new List<string>();
        using var handler = new DelegateHttpHandler(req =>
        {
            contactedHosts.Add(req.RequestUri!.Host);
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://evil-attacker.example/payload.exe");
            return redirect;
        });

        using var downloader = new SecureHttpDownloader(messageHandler: handler);
        var tempFile = Path.Combine(Path.GetTempPath(), $"rb-ssrf-{Guid.NewGuid():N}.bin");

        try
        {
            var result = await downloader.DownloadAsync(
                new Uri("https://download.mozilla.org/installer.msi"),
                tempFile);

            Assert.False(result.Succeeded);
            Assert.Contains("allowlist", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("evil-attacker.example", contactedHosts, StringComparer.OrdinalIgnoreCase);
            Assert.False(File.Exists(tempFile));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task SecureHttpDownloader_BlocksHttpsToHttpRedirectDowngrade_BeforeFollowing()
    {
        var contactedSchemes = new List<string>();
        using var handler = new DelegateHttpHandler(req =>
        {
            contactedSchemes.Add(req.RequestUri!.Scheme);
            var redirect = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
            redirect.Headers.Location = new Uri("http://dl.google.com/chrome/install.msi");
            return redirect;
        });

        using var downloader = new SecureHttpDownloader(messageHandler: handler);
        var tempFile = Path.Combine(Path.GetTempPath(), $"rb-downgrade-{Guid.NewGuid():N}.bin");

        try
        {
            var result = await downloader.DownloadAsync(
                new Uri("https://dl.google.com/chrome/install.msi"),
                tempFile);

            Assert.False(result.Succeeded);
            Assert.DoesNotContain("http", contactedSchemes, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task UpdateCheckService_FallsBackFromHttp405HeadToRangeGet_AndExtractsETagAndTotalSize()
    {
        var seenMethods = new List<HttpMethod>();
        using var handler = new DelegateHttpHandler(req =>
        {
            seenMethods.Add(req.Method);
            if (req.Method == HttpMethod.Head)
            {
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            }

            var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent([0x4D])
            };
            partial.Headers.ETag = new EntityTagHeaderValue("\"v2-release-etag\"");
            partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, 10485760);
            return partial;
        });

        using var downloader = new SecureHttpDownloader();
        using var checker = new UpdateCheckService(downloader, messageHandler: handler);

        var pkg = new PackageDefinition
        {
            Id = "test-app",
            DisplayName = "Test App",
            Version = "1.0",
            Source = new PackageSource
            {
                OfficialDownloadUrl = "https://github.com/org/repo/releases/download/v2/app.msi",
                AllowOnlineUpdateCheck = true,
                LastKnownETag = "\"v1-old-etag\""
            }
        };

        var res = await checker.CheckForUpdateAsync(pkg);

        Assert.True(res.Checked);
        Assert.True(res.UpdateAvailable);
        Assert.Equal("\"v2-release-etag\"", res.RemoteETag);
        Assert.Equal(10485760L, res.RemoteSizeBytes);
        Assert.Contains(HttpMethod.Head, seenMethods);
        Assert.Contains(HttpMethod.Get, seenMethods);
    }

    [Fact]
    public async Task LocalFolderImportService_AttachesWildcardDetectionRuleOnImportedPackages()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"rb-folder-detect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var msiPath = Path.Combine(tempDir, "AcmeApp_x64_2.1.msi");
            await File.WriteAllBytesAsync(msiPath, [0x01, 0x02, 0x03, 0x04]);

            var discovered = await LocalFolderImportService.ScanFolderAsync(tempDir, includeSubfolders: false, computeSha256: true);
            Assert.Single(discovered);

            var pkg = await LocalFolderImportService.BuildPackageAsync(
                discovered[0],
                "Acme App (x64)",
                "Acme Corp",
                "2.1",
                "Genel",
                "/qn /norestart",
                FolderImportMode.UseExistingLocation,
                targetCopyDirectory: null);

            Assert.NotNull(pkg.Detection);
            Assert.Equal(DetectionType.RegistryUninstall, pkg.Detection.Type);
            Assert.EndsWith("*", pkg.Detection.Target, StringComparison.Ordinal);
            Assert.False(pkg.Source.AllowOnlineUpdateCheck);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static string FindCatalogFile(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "catalog", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate catalog/{fileName} from {AppContext.BaseDirectory}.");
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
