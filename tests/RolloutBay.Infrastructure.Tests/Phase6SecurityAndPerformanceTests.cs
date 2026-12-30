using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RolloutBay.Application.Catalog;
using RolloutBay.Application.Localization;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Diagnostics;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Ipc;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class Phase6SecurityAndPerformanceTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase6SecurityAndPerformanceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "RolloutBay-P6-Sec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Theory]
    [InlineData(@"..\Windows\System32\cmd.exe")]
    [InlineData(@"sub\..\..\escape.exe")]
    [InlineData(@"C:\Windows\System32\calc.exe")]
    [InlineData(@"\\attacker-nas\share\payload.exe")]
    [InlineData(@"installer.exe:hiddenstream")]
    [InlineData("installer.exe\0.txt")]
    [InlineData(@"../outside/setup.msi")]
    public void Stride_PathGuard_BlocksTraversalUncAdsAndNullByteVectors(string maliciousRelativePath)
    {
        Assert.Throws<PathSecurityException>(() => PathGuard.ResolveSafePath(_tempRoot, maliciousRelativePath));
    }

    [Theory]
    [InlineData("arg\0injected")]
    [InlineData("arg\ninjected")]
    [InlineData("arg\rinjected")]
    public async Task Stride_ProcessJobRunner_BlocksControlCharacterInjection(string badArg)
    {
        var runner = new ProcessJobRunner();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            runner.RunAsync(new ProcessExecutionRequest("cmd.exe", [badArg], TimeoutSeconds: 5)));
    }

    [Theory]
    [InlineData("https://dl.google.com.evil.com/chrome.msi")]
    [InlineData("http://dl.google.com/chrome.msi")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("ftp://7-zip.org/7z.exe")]
    [InlineData("https://evil-aka.ms/vc_redist.exe")]
    public void Stride_SecureHttpDownloader_BlocksSpoofedDomainsAndNonHttpsSchemes(string badUrl)
    {
        using var downloader = new SecureHttpDownloader();
        Assert.False(downloader.IsAllowedUrl(new Uri(badUrl)));
    }

    [Fact]
    public async Task Stride_SecureHttpDownloader_BlocksRedirectToUntrustedHost()
    {
        using var handler = new RedirectSimulatingHandler(new Uri("https://attacker.invalid/malware.exe"));
        using var downloader = new SecureHttpDownloader(messageHandler: handler);

        var dest = Path.Combine(_tempRoot, "redirect-test.msi");
        var result = await downloader.DownloadAsync(new Uri("https://dl.google.com/chrome.msi"), dest);

        Assert.False(result.Succeeded);
        Assert.Equal(ErrorCategory.SecurityPolicyViolation, result.ErrorCategory);
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task Stride_SourceSyncService_PreservesExistingValidFileWhenBadHashSyncFails()
    {
        var existingDest = Path.Combine(_tempRoot, "cache", "good.msi");
        Directory.CreateDirectory(Path.GetDirectoryName(existingDest)!);
        await File.WriteAllTextAsync(existingDest, "known-good-content");

        var corruptSource = Path.Combine(_tempRoot, "corrupt.msi");
        await File.WriteAllTextAsync(corruptSource, "tampered-content");

        var sync = new SourceSyncService();
        var result = await sync.SyncFileAsync(corruptSource, existingDest, new string('a', 64));

        Assert.False(result.Succeeded);
        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, result.ErrorCategory);
        Assert.Equal("known-good-content", await File.ReadAllTextAsync(existingDest));
        Assert.False(File.Exists(existingDest + ".part"));
    }

    [Fact]
    public async Task Stride_NamedPipeIpc_RejectsMismatchedSessionId()
    {
        var serverSession = Guid.NewGuid();
        var clientSession = Guid.NewGuid();
        var pipeName = "RolloutBay-P6-Session-" + Guid.NewGuid().ToString("N");
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

        var server = new NamedPipeIpcServer(pipeName, serverSession, nonce, expectedClientPid: System.Environment.ProcessId);
        var client = new NamedPipeIpcClient();
        var serverTask = server.ServeSingleSessionAsync((_, _, _, _) => Task.CompletedTask);

        var request = new IpcExecuteBatchRequest(clientSession, InstallMode.OfflineOnly, [], new Dictionary<string, string>());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            client.ExecuteBatchAsync(pipeName, clientSession, nonce, request));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => serverTask);
    }

    [Fact]
    public void Performance_DependencyResolver_Resolves200PackageDagQuickly()
    {
        var packages = new List<PackageDefinition>(200);
        for (var i = 0; i < 200; i++)
        {
            var prereqs = i == 0 ? Array.Empty<string>() : [$"pkg-{i - 1:D3}"];
            packages.Add(new PackageDefinition
            {
                Id = $"pkg-{i:D3}",
                DisplayName = $"Package {i}",
                Prerequisites = prereqs
            });
        }

        var sw = Stopwatch.StartNew();
        var ordered = DependencyResolver.ResolveExecutionOrder(packages, ["pkg-199"]);
        sw.Stop();

        Assert.Equal(200, ordered.Count);
        Assert.Equal("pkg-000", ordered[0].Id);
        Assert.Equal("pkg-199", ordered[199].Id);
        Assert.True(sw.ElapsedMilliseconds < 500, $"200-package DAG resolution took {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task Stress_JsonlStructuredLogger_HandlesConcurrentMultiThreadedWrites()
    {
        var logsDir = Path.Combine(_tempRoot, "concurrent-logs");
        string logPath;

        using (var logger = new JsonlStructuredLogger(logsDir))
        {
            logPath = logger.LogFilePath;

            var tasks = Enumerable.Range(0, 8).Select(threadIndex => Task.Run(() =>
            {
                for (var i = 0; i < 50; i++)
                {
                    logger.LogInfo("StressTest", $"Thread {threadIndex} message {i} password=SuperSecret{i}");
                }
            })).ToArray();

            await Task.WhenAll(tasks);
        }

        var lines = await File.ReadAllLinesAsync(logPath);
        Assert.Equal(400, lines.Length);
        foreach (var line in lines)
        {
            Assert.DoesNotContain("SuperSecret", line, StringComparison.Ordinal);
            using var doc = JsonDocument.Parse(line);
            Assert.Equal("StressTest", doc.RootElement.GetProperty("operation").GetString());
        }
    }

    [Fact]
    public void LocalizationService_ProvidesTrAndEnTranslationsForAllCoreKeys()
    {
        var keys = new[]
        {
            "App.Title", "Nav.Dashboard", "Nav.Departments", "Nav.Catalog",
            "Nav.PreFlight", "Nav.Progress", "Nav.Logs", "Nav.Reports", "Nav.Settings",
            "Action.StartInstall", "Action.CancelInstall", "Action.ExportReports"
        };

        var loc = new LocalizationService();
        foreach (var key in keys)
        {
            loc.SetCulture("tr-TR");
            var tr = loc.GetString(key);
            loc.SetCulture("en-US");
            var en = loc.GetString(key);

            Assert.False(string.IsNullOrWhiteSpace(tr));
            Assert.False(string.IsNullOrWhiteSpace(en));
            Assert.NotEqual(key, tr);
            Assert.NotEqual(key, en);
        }
    }

    [Fact]
    public async Task UpdateCheckService_DetectsNewETagAndRejectsUntrustedDomain()
    {
        using var downloader = new SecureHttpDownloader();
        using var handler = new HeadMockHandler("\"etag-v2\"");
        using var checker = new UpdateCheckService(downloader, messageHandler: handler);

        var outdatedPkg = new PackageDefinition
        {
            Id = "chrome",
            DisplayName = "Chrome",
            Source = new PackageSource
            {
                OfficialDownloadUrl = "https://dl.google.com/dl/chrome/install/chrome.msi",
                LastKnownETag = "\"etag-v1\""
            }
        };

        var updatedResult = await checker.CheckForUpdateAsync(outdatedPkg);
        Assert.True(updatedResult.Checked);
        Assert.True(updatedResult.UpdateAvailable);
        Assert.Equal("\"etag-v2\"", updatedResult.RemoteETag);

        var currentPkg = new PackageDefinition
        {
            Id = "chrome",
            DisplayName = "Chrome",
            Source = new PackageSource
            {
                OfficialDownloadUrl = "https://dl.google.com/dl/chrome/install/chrome.msi",
                LastKnownETag = "\"etag-v2\""
            }
        };

        var currentResult = await checker.CheckForUpdateAsync(currentPkg);
        Assert.True(currentResult.Checked);
        Assert.False(currentResult.UpdateAvailable);

        var untrustedPkg = new PackageDefinition
        {
            Id = "evil",
            DisplayName = "Evil",
            Source = new PackageSource { OfficialDownloadUrl = "https://evil.invalid/setup.exe" }
        };

        var rejected = await checker.CheckForUpdateAsync(untrustedPkg);
        Assert.False(rejected.Checked);
        Assert.False(rejected.UpdateAvailable);

        // Strict rule: manual/NAS software with AllowOnlineUpdateCheck = false must NEVER be queried online.
        var manualPkg = new PackageDefinition
        {
            Id = "manual-erp",
            DisplayName = "Manual ERP",
            Source = new PackageSource
            {
                OfficialDownloadUrl = "https://dl.google.com/dl/chrome/install/chrome.msi",
                Origin = PackageOrigin.ManualLocal,
                AllowOnlineUpdateCheck = false
            }
        };

        var skippedManual = await checker.CheckForUpdateAsync(manualPkg);
        Assert.False(skippedManual.Checked);
        Assert.False(skippedManual.UpdateAvailable);
        Assert.Contains("opt-in", skippedManual.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NetworkFolderScan_AndWinGetCuratedCatalog_WorkSafely()
    {
        var nasDir = Path.Combine(_tempRoot, "nas-share");
        Directory.CreateDirectory(nasDir);
        File.WriteAllText(Path.Combine(nasDir, "AppSetup.msi"), "msi");
        File.WriteAllText(Path.Combine(nasDir, "Tool.exe"), "exe");
        File.WriteAllText(Path.Combine(nasDir, "readme.txt"), "ignore");

        var scan = await LocalFolderImportService.ScanFolderAsync(nasDir);
        Assert.Equal(2, scan.Count);
        Assert.Contains(scan, s => s.FileName == "AppSetup.msi" && s.InstallerType == InstallerType.Msi);
        Assert.Contains(scan, s => s.FileName == "Tool.exe" && s.InstallerType == InstallerType.ExeCustom);

        var curated = WinGetCatalogSearchService.GetCuratedOfficeDatabase();
        Assert.True(curated.Count >= 12);

        var chromeEntry = curated.Single(e => e.WingetId == "Google.Chrome");
        var chromePkg = WinGetCatalogSearchService.ToPackageDefinition(chromeEntry);
        Assert.Equal(PackageOrigin.OnlineWinGet, chromePkg.Source.Origin);
        Assert.Equal(InstallerType.Msi, chromePkg.InstallerType);
        Assert.Contains("/qn", chromePkg.SilentArguments);

        var teamsEntry = curated.Single(e => e.WingetId == "Microsoft.Teams");
        var teamsPkg = WinGetCatalogSearchService.ToPackageDefinition(teamsEntry);
        Assert.Equal(InstallerType.MsixBundle, teamsPkg.InstallerType);

        var badNas = NasConnectionService.TestAndConnect("\\\\nas\\share\0evil");
        Assert.False(badNas.Connected);
    }

    [Fact]
    public async Task CatalogService_SavesAndReloadsProfilesAndPackagesAtomically()
    {
        var catalogPath = Path.Combine(_tempRoot, "packages.json");
        var profilesPath = Path.Combine(_tempRoot, "profiles.json");
        var service = new CatalogService();

        var catalog = new SoftwareCatalog
        {
            SchemaVersion = "1.0",
            Packages =
            [
                new PackageDefinition
                {
                    Id = "7zip",
                    DisplayName = "7-Zip",
                    Version = "26.06",
                    Category = "Arşivleme",
                    Source = new PackageSource
                    {
                        RelativePath = "7z.exe",
                        OfficialDownloadUrl = "https://www.7-zip.org/a/7z.exe",
                        UpdatePolicy = UpdatePolicy.AskBeforeDownload
                    }
                }
            ]
        };

        var profiles = new DepartmentProfileCatalog
        {
            SchemaVersion = "1.0",
            Profiles =
            [
                new DepartmentProfile
                {
                    Id = "custom-finance",
                    Name = "Finans Uzmanı",
                    Category = "Finans & Muhasebe",
                    Description = "Finans özel profili",
                    WorkflowNotes = "Kurulum sonrası ERP kontrol edilir.",
                    PackageIds = ["7zip"]
                }
            ]
        };

        await service.SaveCatalogAsync(catalogPath, catalog);
        await service.SaveProfilesAsync(profilesPath, profiles);

        var reloaded = await service.LoadAndValidateAsync(catalogPath, profilesPath);
        Assert.Single(reloaded.SoftwareCatalog.Packages);
        Assert.Single(reloaded.ProfileCatalog.Profiles);
        Assert.Equal("Finans & Muhasebe", reloaded.ProfileCatalog.Profiles[0].Category);
        Assert.Equal("Kurulum sonrası ERP kontrol edilir.", reloaded.ProfileCatalog.Profiles[0].WorkflowNotes);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore temp cleanup races.
        }
    }

    private sealed class RedirectSimulatingHandler(Uri finalUri) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes("redirected-payload")),
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, finalUri)
            };
            return Task.FromResult(response);
        }
    }

    private sealed class HeadMockHandler(string etag) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent([])
            };
            response.Headers.ETag = new EntityTagHeaderValue(etag);
            response.Content.Headers.ContentLength = 1024 * 1024;
            return Task.FromResult(response);
        }
    }
}
