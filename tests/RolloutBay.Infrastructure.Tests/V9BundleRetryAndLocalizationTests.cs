using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using RolloutBay.Application.Configuration;
using RolloutBay.Application.Deployment;
using RolloutBay.Application.Localization;
using RolloutBay.Application.Reporting;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class V9BundleRetryAndLocalizationTests : IDisposable
{
    private readonly string _tempDir;

    public V9BundleRetryAndLocalizationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"rolloutbay-v9-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    // ==================== 1. CONFIGURATION BUNDLE TESTS ====================

    [Fact]
    public async Task ConfigBundle_ExportAndImport_RoundTripPreservesCatalogProfilesAndSettings()
    {
        var bundlePath = Path.Combine(_tempDir, "corp-backup.rbundle.json");
        var catalog = new SoftwareCatalog
        {
            SchemaVersion = "1.0",
            Packages =
            [
                CreateSamplePackage("pkg-chrome", "Google Chrome", "chrome.msi"),
                CreateSamplePackage("pkg-7zip", "7-Zip", "7zip.msi")
            ]
        };
        var profiles = new DepartmentProfileCatalog
        {
            SchemaVersion = "1.0",
            Profiles =
            [
                new DepartmentProfile
                {
                    Id = "dept-office",
                    Name = "Ofis Bilgisayarı",
                    NameEn = "Office PC",
                    Category = "Ofis & İdari",
                    Description = "Temel ofis paketi",
                    PackageIds = ["pkg-chrome", "pkg-7zip"]
                }
            ]
        };
        var settings = new AppSettings { Language = "tr-TR", RequireSha256Verification = true };

        await ConfigurationBundleService.ExportAsync(bundlePath, catalog, profiles, settings, note: "Branch A", appVersion: "v0.9.0-beta");
        var imported = await ConfigurationBundleService.ImportAsync(bundlePath);

        Assert.True(imported.Succeeded, imported.Message);
        Assert.NotNull(imported.Payload);
        Assert.Equal(0, imported.RemovedOrphanReferences);
        Assert.Equal(2, imported.Payload!.SoftwareCatalog.Packages.Count);
        Assert.Single(imported.Payload.ProfileCatalog.Profiles);
        Assert.Equal("Branch A", imported.Payload.Note);
        Assert.Equal("tr-TR", imported.Payload.Settings?.Language);
    }

    [Fact]
    public async Task ConfigBundle_TamperedPayload_FailsSha256Verification()
    {
        var bundlePath = Path.Combine(_tempDir, "tampered.rbundle.json");
        await ConfigurationBundleService.ExportAsync(
            bundlePath,
            new SoftwareCatalog { Packages = [CreateSamplePackage("pkg-a", "App A", "a.msi")] },
            new DepartmentProfileCatalog());

        var raw = await File.ReadAllTextAsync(bundlePath);
        var mutated = raw.Replace("App A", "Evil App", StringComparison.Ordinal);
        await File.WriteAllTextAsync(bundlePath, mutated);

        var result = await ConfigurationBundleService.ImportAsync(bundlePath);

        Assert.False(result.Succeeded);
        Assert.Contains("SHA-256", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConfigBundle_PathTraversalRelativePath_IsRejected()
    {
        var bundlePath = Path.Combine(_tempDir, "traversal.rbundle.json");
        var malicious = CreateSamplePackage("pkg-bad", "Bad App", @"..\..\Windows\System32\cmd.exe");

        await ConfigurationBundleService.ExportAsync(
            bundlePath,
            new SoftwareCatalog { Packages = [malicious] },
            new DepartmentProfileCatalog());

        var result = await ConfigurationBundleService.ImportAsync(bundlePath);

        Assert.False(result.Succeeded);
        Assert.Contains("göreli", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConfigBundle_CircularDependency_IsRejected()
    {
        var bundlePath = Path.Combine(_tempDir, "cycle.rbundle.json");
        var pkgA = CreateSamplePackage("pkg-a", "App A", "a.msi", prerequisites: ["pkg-b"]);
        var pkgB = CreateSamplePackage("pkg-b", "App B", "b.msi", prerequisites: ["pkg-a"]);

        await ConfigurationBundleService.ExportAsync(
            bundlePath,
            new SoftwareCatalog { Packages = [pkgA, pkgB] },
            new DepartmentProfileCatalog());

        var result = await ConfigurationBundleService.ImportAsync(bundlePath);

        Assert.False(result.Succeeded);
        Assert.Contains("Bağımlılık", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConfigBundle_OrphanProfilePackageReferences_AreCleanedSafely()
    {
        var bundlePath = Path.Combine(_tempDir, "orphans.rbundle.json");
        var catalog = new SoftwareCatalog { Packages = [CreateSamplePackage("pkg-valid", "Valid App", "v.msi")] };
        var profiles = new DepartmentProfileCatalog
        {
            Profiles =
            [
                new DepartmentProfile
                {
                    Id = "dept-clean",
                    Name = "Dept",
                    PackageIds = ["pkg-valid", "pkg-ghost-1", "pkg-ghost-2"]
                }
            ]
        };

        await ConfigurationBundleService.ExportAsync(bundlePath, catalog, profiles);
        var result = await ConfigurationBundleService.ImportAsync(bundlePath);

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.RemovedOrphanReferences);
        Assert.Single(result.Payload!.ProfileCatalog.Profiles[0].PackageIds);
        Assert.Equal("pkg-valid", result.Payload.ProfileCatalog.Profiles[0].PackageIds[0]);
    }

    [Fact]
    public void ConfigBundle_MergeAndReplaceModes_WorkDeterministically()
    {
        var existingCat = new SoftwareCatalog
        {
            Packages = [CreateSamplePackage("pkg-1", "App 1 Old", "1.msi"), CreateSamplePackage("pkg-keep", "Keep", "k.msi")]
        };
        var existingProf = new DepartmentProfileCatalog
        {
            Profiles = [new DepartmentProfile { Id = "p-1", Name = "Old Dept", PackageIds = ["pkg-1"] }]
        };

        var importedCat = new SoftwareCatalog
        {
            Packages = [CreateSamplePackage("pkg-1", "App 1 New", "1.msi"), CreateSamplePackage("pkg-2", "App 2", "2.msi")]
        };
        var importedProf = new DepartmentProfileCatalog
        {
            Profiles =
            [
                new DepartmentProfile { Id = "p-1", Name = "Updated Dept", PackageIds = ["pkg-1", "pkg-2"] },
                new DepartmentProfile { Id = "p-2", Name = "New Dept", PackageIds = ["pkg-2"] }
            ]
        };

        var merged = ConfigurationBundleService.Merge(existingCat, existingProf, importedCat, importedProf, replaceExisting: false);
        Assert.Equal(1, merged.AddedPackages);
        Assert.Equal(0, merged.UpdatedPackages);
        Assert.Equal(3, merged.MergedCatalog.Packages.Count);
        Assert.Equal(1, merged.AddedProfiles);
        Assert.Equal(0, merged.UpdatedProfiles);
        Assert.Equal(2, merged.MergedProfiles.Profiles.Count);
        Assert.Equal("App 1 Old", merged.MergedCatalog.Packages.Single(p => p.Id == "pkg-1").DisplayName);

        Assert.Equal("Old Dept", merged.MergedProfiles.Profiles.Single(p => p.Id == "p-1").Name);

        var replaced = ConfigurationBundleService.Merge(existingCat, existingProf, importedCat, importedProf, replaceExisting: true);
        Assert.Equal(2, replaced.MergedCatalog.Packages.Count);
        Assert.DoesNotContain(replaced.MergedCatalog.Packages, p => p.Id == "pkg-keep");
    }

    // ==================== 2. HTTP TRANSIENT RETRY & CATALOG ALLOWLIST TESTS ====================

    [Fact]
    public async Task SecureHttpDownloader_Transient503_RetriesAndSucceedsWithSha256()
    {
        var payloadBytes = Encoding.UTF8.GetBytes("RolloutBay-Verified-Installer-Payload-v0.9");
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
        var attempts = 0;

        using var handler = new SequenceHttpHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payloadBytes)
            };
        });

        using var downloader = new SecureHttpDownloader(
            allowedDomains: ["dl.google.com"],
            messageHandler: handler,
            maxTransientRetries: 2,
            retryBaseDelay: TimeSpan.FromMilliseconds(5));

        var dest = Path.Combine(_tempDir, "retry-ok.msi");
        var result = await downloader.DownloadAsync(new Uri("https://dl.google.com/chrome.msi"), dest, expectedSha);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(2, attempts);
        Assert.Equal(expectedSha, result.Sha256Hex);
        Assert.True(File.Exists(dest));
    }

    [Fact]
    public async Task SecureHttpDownloader_RateLimited429WithRetryAfter_RetriesAndSucceeds()
    {
        var payloadBytes = Encoding.UTF8.GetBytes("Rate-Limit-Recovery-OK");
        var attempts = 0;

        using var handler = new SequenceHttpHandler(_ =>
        {
            attempts++;
            if (attempts == 1)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payloadBytes) };
        });

        using var downloader = new SecureHttpDownloader(
            allowedDomains: ["dl.google.com"],
            messageHandler: handler,
            maxTransientRetries: 2,
            retryBaseDelay: TimeSpan.FromMilliseconds(5));

        var dest = Path.Combine(_tempDir, "retry-429.msi");
        var result = await downloader.DownloadAsync(new Uri("https://dl.google.com/app.msi"), dest);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task SecureHttpDownloader_NonTransient404_FailsImmediatelyWithoutRetry()
    {
        var attempts = 0;
        using var handler = new SequenceHttpHandler(_ =>
        {
            attempts++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var downloader = new SecureHttpDownloader(
            allowedDomains: ["dl.google.com"],
            messageHandler: handler,
            maxTransientRetries: 2,
            retryBaseDelay: TimeSpan.FromMilliseconds(5));

        var dest = Path.Combine(_tempDir, "not-found.msi");
        var result = await downloader.DownloadAsync(new Uri("https://dl.google.com/missing.msi"), dest);

        Assert.False(result.Succeeded);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task SecureHttpDownloader_UntrustedRedirect_BlocksImmediatelyWithoutRetry()
    {
        var attempts = 0;
        using var handler = new SequenceHttpHandler(_ =>
        {
            attempts++;
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://evil.untrusted.example/payload.exe");
            return resp;
        });

        using var downloader = new SecureHttpDownloader(
            allowedDomains: ["dl.google.com"],
            messageHandler: handler,
            maxTransientRetries: 2,
            retryBaseDelay: TimeSpan.FromMilliseconds(5));

        var dest = Path.Combine(_tempDir, "redirect-blocked.msi");
        var result = await downloader.DownloadAsync(new Uri("https://dl.google.com/start.msi"), dest);

        Assert.False(result.Succeeded);
        Assert.Equal(ErrorCategory.SecurityPolicyViolation, result.ErrorCategory);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void CuratedOnlineCatalog_AllOfficialDownloadUrls_PassSecureHttpDownloaderAllowlist()
    {
        var catalogPath = LocateCatalogFile("online-office-catalog.json");
        var entries = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(catalogPath);
        Assert.True(entries.Count >= 180, $"Expected large curated catalog, got {entries.Count}");

        using var downloader = new SecureHttpDownloader();
        var blocked = new List<string>();

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.OfficialDownloadUrl)) continue;
            if (!Uri.TryCreate(entry.OfficialDownloadUrl, UriKind.Absolute, out var uri) || !downloader.IsAllowedUrl(uri))
            {
                blocked.Add($"{entry.WingetId} -> {entry.OfficialDownloadUrl}");
            }
        }

        Assert.Empty(blocked);
    }

    // ==================== 3. PRE-FLIGHT WORKER & CACHE TESTS ====================

    [Fact]
    public void PreFlight_MissingWorkerBinary_BlocksPerMachineElevatedPackage()
    {
        var fakeEnv = new StubEnvironmentProvider();
        var missingWorkerPath = Path.Combine(_tempDir, "RolloutBay.Worker.exe");
        var cacheDir = Path.Combine(_tempDir, "cache");
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(Path.Combine(cacheDir, "app.msi"), "dummy");

        var settings = new AppSettings
        {
            Language = "tr-TR",
            LocalCacheDirectory = cacheDir,
            TargetInstallDrive = Path.GetPathRoot(_tempDir) ?? @"C:\",
            SourceLocations = [new SourceLocationConfig { Name = "Local", Path = cacheDir, Priority = 1, Enabled = true }]
        };
        var pkg = CreateSamplePackage("pkg-elev", "Elevated App", "app.msi");

        var blockedService = new PreFlightCheckService(fakeEnv, workerExePath: missingWorkerPath);
        var blockedReport = blockedService.Evaluate([pkg], [pkg.Id], settings, InstallMode.OfflineOnly);
        Assert.False(blockedReport.CanProceed);
        Assert.Contains(blockedReport.Items, i => i.CheckName == "ElevatedWorker" && !i.Passed);

        File.WriteAllText(missingWorkerPath, "worker-stub");
        var okService = new PreFlightCheckService(fakeEnv, workerExePath: missingWorkerPath);
        var okReport = okService.Evaluate([pkg], [pkg.Id], settings, InstallMode.OfflineOnly);
        Assert.True(okReport.CanProceed);
        Assert.Contains(okReport.Items, i => i.CheckName == "ElevatedWorker" && i.Passed);
    }

    [Fact]
    public void PreFlight_PreDownloadedCacheFile_PassesOfflineOnlyEvenWhenPrimarySourceIsEmpty()
    {
        var emptySource = Path.Combine(_tempDir, "empty-nas");
        var cacheDir = Path.Combine(_tempDir, "local-cache");
        Directory.CreateDirectory(emptySource);
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(Path.Combine(cacheDir, "cached-setup.msi"), "installer-bytes");

        var settings = new AppSettings
        {
            Language = "en-US",
            LocalCacheDirectory = cacheDir,
            TargetInstallDrive = Path.GetPathRoot(_tempDir) ?? @"C:\",
            SourceLocations = [new SourceLocationConfig { Name = "NAS", Path = emptySource, Priority = 1, Enabled = true }]
        };
        var pkg = CreateSamplePackage("pkg-cached", "Cached App", "cached-setup.msi");

        var service = new PreFlightCheckService(new StubEnvironmentProvider());
        var report = service.Evaluate([pkg], [pkg.Id], settings, InstallMode.OfflineOnly);

        Assert.True(report.CanProceed);
        Assert.Contains(report.Items, i => i.CheckName == "SourceAvailability" && i.Passed);
    }

    // ==================== 4. SESSION REPORT HISTORY & HTML SECURITY TESTS ====================

    [Fact]
    public async Task SessionReportBuilder_LoadHistoryAndExecutiveHtml_SortsPairsAndEncodesXss()
    {
        var reportsDir = Path.Combine(_tempDir, "reports");
        Directory.CreateDirectory(reportsDir);

        var t1 = DateTimeOffset.UtcNow.AddMinutes(-30);
        var t2 = DateTimeOffset.UtcNow.AddMinutes(-5);

        var older = new InstallSessionSummary(
            Guid.NewGuid(), "PC-OLD", "CORP\\user", InstallMode.HybridOfflineFirst, t1, t1.AddSeconds(12),
            [new InstallOutcome("a", "App A", "1.0", InstallStatus.Succeeded, InstallMode.OfflineOnly, 0, ErrorCategory.None, "OK", false, t1, t1.AddSeconds(5))]);

        var newer = new InstallSessionSummary(
            Guid.NewGuid(), "PC-<script>alert(1)</script>", "CORP\\admin", InstallMode.OnlineOnly, t2, t2.AddSeconds(20),
            [new InstallOutcome("b", "<b>Evil</b>", "2.0", InstallStatus.Failed, InstallMode.OnlineOnly, 1603, ErrorCategory.InstallerError, "<img src=x onerror=alert(1)>", false, t2, t2.AddSeconds(8))]);

        await SessionReportBuilder.WriteAllFormatsAsync(older, reportsDir, "tr-TR");
        var newerFiles = await SessionReportBuilder.WriteAllFormatsAsync(newer, reportsDir, "en-US");

        // Drop a corrupt JSON report to verify resilient loading
        await File.WriteAllTextAsync(Path.Combine(reportsDir, "report-corrupt.json"), "{ invalid json !!!");

        var history = await SessionReportBuilder.LoadHistoryAsync(reportsDir);
        Assert.Equal(2, history.Count);
        Assert.Equal(newer.SessionId, history[0].Summary.SessionId);
        Assert.NotNull(history[0].HtmlPath);

        var html = await File.ReadAllTextAsync(newerFiles.HtmlPath);
        Assert.Contains("Content-Security-Policy", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img src=x", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
    }

    // ==================== 5. STRICT 100% TR/EN LOCALIZATION PARITY ====================

    [Fact]
    public void LocalizationService_TurkishAndEnglishKeys_HaveStrict100PercentParity()
    {
        var trKeys = new HashSet<string>(LocalizationService.GetKeysForCulture("tr-TR"), StringComparer.Ordinal);
        var enKeys = new HashSet<string>(LocalizationService.GetKeysForCulture("en-US"), StringComparer.Ordinal);

        Assert.True(trKeys.Count >= 180, $"Expected comprehensive localization table, got {trKeys.Count}");

        var missingInEn = trKeys.Except(enKeys).OrderBy(k => k).ToList();
        var missingInTr = enKeys.Except(trKeys).OrderBy(k => k).ToList();

        Assert.Empty(missingInEn);
        Assert.Empty(missingInTr);

        var loc = new LocalizationService();
        foreach (var culture in new[] { "tr-TR", "en-US" })
        {
            loc.SetCulture(culture);
            foreach (var key in trKeys)
            {
                var value = loc.GetString(key);
                Assert.False(string.IsNullOrWhiteSpace(value), $"Empty value for key '{key}' in '{culture}'");
                Assert.NotEqual(key, value);
            }
        }
    }

    // ==================== TEST HELPERS ====================

    private static PackageDefinition CreateSamplePackage(
        string id,
        string displayName,
        string relativePath,
        List<string>? prerequisites = null) =>
        new()
        {
            Id = id,
            DisplayName = displayName,
            Vendor = "Test Vendor",
            Version = "1.0.0",
            Category = "Genel",
            Architectures = ["x64"],
            MinOsBuild = 19041,
            InstallerType = InstallerType.Msi,
            Scope = InstallScope.PerMachine,
            RequiresElevation = true,
            Prerequisites = prerequisites ?? [],
            Source = new PackageSource
            {
                RelativePath = relativePath,
                OfflineSupported = true,
                OnlineSupported = false
            }
        };

    private static string LocateCatalogFile(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "catalog", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate catalog/{fileName} from {AppContext.BaseDirectory}.");
    }

    private sealed class SequenceHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public SequenceHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }

    private sealed class StubEnvironmentProvider : ISystemEnvironmentProvider
    {
        public SystemEnvironmentSnapshot GetEnvironment() => new(
            MachineName: "TEST-PC",
            UserIdentity: @"CORP\tester",
            OsDescription: "Microsoft Windows 11 Enterprise",
            OsVersion: new Version(10, 0, 22631, 0),
            Architecture: "x64",
            IsElevated: false,
            JoinType: "EntraIdJoined");
    }
}
