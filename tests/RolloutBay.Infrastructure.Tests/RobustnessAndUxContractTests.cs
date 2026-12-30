using Xunit;
using RolloutBay.Application.Configuration;
using RolloutBay.Application.Deployment;
using RolloutBay.Application.Localization;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Sources;

namespace RolloutBay.Infrastructure.Tests;

public sealed class RobustnessAndUxContractTests : IDisposable
{
    private readonly string _tempDir;

    public RobustnessAndUxContractTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"rb-robust-{Guid.NewGuid():N}");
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
            // Best effort cleanup.
        }
    }

    [Fact]
    public async Task ConfigurationService_CorruptJson_SelfHealsAndQuarantinesBackup()
    {
        var configPath = Path.Combine(_tempDir, "settings.json");
        await File.WriteAllTextAsync(configPath, "{ corrupt-json ::: !!! not valid");

        var svc = new ConfigurationService();
        var loaded = await svc.LoadOrCreateAsync(configPath);

        Assert.NotNull(loaded);
        Assert.Equal("tr-TR", loaded.Language);
        Assert.True(File.Exists(configPath));

        var backups = Directory.GetFiles(_tempDir, "settings.json.corrupt-*.bak");
        Assert.Single(backups);

        // Subsequent load succeeds cleanly with repaired JSON.
        var reloaded = await svc.LoadOrCreateAsync(configPath);
        Assert.Equal("tr-TR", reloaded.Language);
    }

    [Fact]
    public async Task ConfigurationService_OversizedFile_SelfHealsSafely()
    {
        var configPath = Path.Combine(_tempDir, "oversized-settings.json");
        // Write > 4 MB file to trigger DoS/OOM guard.
        await using (var fs = File.Create(configPath))
        {
            fs.SetLength(5L * 1024 * 1024);
        }

        var svc = new ConfigurationService();
        var loaded = await svc.LoadOrCreateAsync(configPath);

        Assert.NotNull(loaded);
        Assert.Equal("tr-TR", loaded.Language);
        Assert.True(new FileInfo(configPath).Length < 1024 * 1024);
    }

    [Fact]
    public async Task DeploymentOrchestrator_PerUserUnexpectedException_IsIsolatedAndNextPackageSucceeds()
    {
        var installersDir = Path.Combine(_tempDir, "installers");
        Directory.CreateDirectory(installersDir);

        var file1 = Path.Combine(installersDir, "app1.exe");
        var file2 = Path.Combine(installersDir, "app2.exe");
        await File.WriteAllTextAsync(file1, "dummy-1");
        await File.WriteAllTextAsync(file2, "dummy-2");

        var pkg1 = new PackageDefinition
        {
            Id = "a-peruser-throws",
            DisplayName = "PerUser Throws",
            Version = "1.0",
            InstallerType = InstallerType.ExeCustom,
            Scope = InstallScope.PerUser,
            RequiresElevation = false,
            Source = new PackageSource { RelativePath = "app1.exe", OfflineSupported = true, OnlineSupported = false }
        };

        var pkg2 = new PackageDefinition
        {
            Id = "b-peruser-ok",
            DisplayName = "PerUser Succeeds",
            Version = "1.0",
            InstallerType = InstallerType.ExeCustom,
            Scope = InstallScope.PerUser,
            RequiresElevation = false,
            Source = new PackageSource { RelativePath = "app2.exe", OfflineSupported = true, OnlineSupported = false }
        };

        var settings = new AppSettings
        {
            LocalCacheDirectory = installersDir,
            RequireSha256Verification = false,
            RequireAuthenticodeSignature = false,
            SourceLocations = [new SourceLocationConfig { Name = "Local", Path = installersDir, Priority = 1, Enabled = true }]
        };

        var orchestrator = new DeploymentOrchestrator(
            new FakeEnvProvider(),
            new FakeDetector(),
            new SourceSyncService(),
            new FakeDownloader(),
            new FakePrivilegeExecutor(),
            new Sha256IntegrityVerifier(),
            new FakeAuthenticodeVerifier(),
            _ => new FakeStagingManager(_tempDir),
            _ => new ThrowingFirstAdapter(),
            new FakeLogger());

        var summary = await orchestrator.ExecuteSessionAsync(
            [pkg1, pkg2],
            [pkg1.Id, pkg2.Id],
            settings,
            InstallMode.OfflineOnly);

        Assert.Equal(2, summary.Outcomes.Count);
        Assert.Equal(1, summary.FailedCount);
        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal(InstallStatus.Failed, summary.Outcomes[0].Status);
        Assert.Contains("isolated", summary.Outcomes[0].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(InstallStatus.Succeeded, summary.Outcomes[1].Status);
    }

    [Fact]
    public async Task DeploymentOrchestrator_TamperedLocalCacheFile_FailsSha256IntegrityCheck()
    {
        var cacheDir = Path.Combine(_tempDir, "cache");
        Directory.CreateDirectory(cacheDir);

        var file = Path.Combine(cacheDir, "cached.exe");
        await File.WriteAllTextAsync(file, "tampered-payload");

        var pkg = new PackageDefinition
        {
            Id = "cached-pkg",
            DisplayName = "Cached Package",
            Version = "1.0",
            InstallerType = InstallerType.ExeCustom,
            Scope = InstallScope.PerUser,
            RequiresElevation = false,
            Source = new PackageSource
            {
                RelativePath = "cached.exe",
                OfflineSupported = true,
                OnlineSupported = false,
                Sha256 = new string('a', 64) // Deliberately non-matching expected hash
            }
        };

        var settings = new AppSettings
        {
            LocalCacheDirectory = cacheDir,
            RequireSha256Verification = true,
            RequireAuthenticodeSignature = false,
            AllowOnlineFallback = false,
            SourceLocations = [new SourceLocationConfig { Name = "Cache", Path = cacheDir, Priority = 1, Enabled = true }]
        };

        var orchestrator = new DeploymentOrchestrator(
            new FakeEnvProvider(),
            new FakeDetector(),
            new SourceSyncService(),
            new FakeDownloader(),
            new FakePrivilegeExecutor(),
            new Sha256IntegrityVerifier(),
            new FakeAuthenticodeVerifier(),
            _ => new FakeStagingManager(_tempDir),
            _ => new ThrowingFirstAdapter(),
            new FakeLogger());

        var summary = await orchestrator.ExecuteSessionAsync([pkg], [pkg.Id], settings, InstallMode.OfflineOnly);

        Assert.Single(summary.Outcomes);
        Assert.Equal(InstallStatus.Failed, summary.Outcomes[0].Status);
        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, summary.Outcomes[0].ErrorCategory);
    }

    [Fact]
    public void LocalizationService_AllRedesignedUiKeysExistInBothTurkishAndEnglish()
    {
        var keys = new[]
        {
            "Nav.Group.Setup", "Nav.Group.Manage", "Nav.Group.System",
            "Dashboard.Heading",
            "Dashboard.EmptyGuideTitle", "Dashboard.EmptyGuideSubtitle",
            "Departments.Subtitle",
            "Catalog.Tab.Mine", "Catalog.Tab.Folder", "Catalog.Tab.Online", "Catalog.Tab.Nas", "Catalog.Tab.Manual",
            "Settings.Subtitle", "Settings.Tab.General", "Settings.Tab.Security", "Settings.Tab.AdminLock", "Settings.Tab.About",
            "Theme.System", "Theme.Dark", "Theme.Light"
        };

        var loc = new LocalizationService();
        foreach (var key in keys)
        {
            loc.SetCulture("tr-TR");
            var tr = loc.GetString(key);
            Assert.False(string.IsNullOrWhiteSpace(tr));
            Assert.NotEqual(key, tr);

            loc.SetCulture("en-US");
            var en = loc.GetString(key);
            Assert.False(string.IsNullOrWhiteSpace(en));
            Assert.NotEqual(key, en);
        }
    }

    [Fact]
    public void OnlineCatalog_AllAppsMapToCleanPricingAndLicenseLabels()
    {
        var repoRoot = LocateRepoRoot();
        var catalogFile = Path.Combine(repoRoot, "catalog", "online-office-catalog.json");
        var entries = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(catalogFile);

        Assert.Equal(356, entries.Count);
        foreach (var entry in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(entry.Category));
            Assert.False(string.IsNullOrWhiteSpace(entry.PricingDisplay));
            Assert.False(string.IsNullOrWhiteSpace(entry.ShortLicenseDisplay));
            Assert.True(entry.ShortLicenseDisplay.Length <= 24, $"ShortLicense too long for {entry.WingetId}: '{entry.ShortLicenseDisplay}'");
        }
    }

    private static string LocateRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && current is not null; i++)
        {
            if (File.Exists(Path.Combine(current.FullName, "RolloutBay.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate RolloutBay.sln from test base directory.");
    }

    private sealed class FakeEnvProvider : ISystemEnvironmentProvider
    {
        public SystemEnvironmentSnapshot GetEnvironment() =>
            new("TEST-HOST", "TEST\\User", "Windows 11", new Version(10, 0, 26100, 0), "x64", false, "EntraIdJoined");
    }

    private sealed class FakeDetector : IInstalledSoftwareDetector
    {
        public SoftwareDetectionResult Detect(DetectionRule rule) => new(false, null, "Not installed");
    }

    private sealed class FakeDownloader : ISecureHttpDownloader
    {
        public bool IsAllowedUrl(Uri url) => true;

        public Task<DownloadResult> DownloadAsync(Uri url, string destinationFilePath, string? expectedSha256Hex = null, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DownloadResult(false, null, null, 0, ErrorCategory.SourceNotFound, "Offline test"));
    }

    private sealed class FakePrivilegeExecutor : IPrivilegeExecutor
    {
        public Task<IReadOnlyList<InstallOutcome>> ExecuteElevatedBatchAsync(Guid sessionId, IReadOnlyList<PackageDefinition> orderedPackages, IReadOnlyDictionary<string, string> verifiedPackagePaths, InstallMode mode, IProgress<InstallOutcome>? progress = null, IProgress<InstallActivity>? activity = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InstallOutcome>>([]);
    }

    private sealed class FakeAuthenticodeVerifier : IAuthenticodeVerifier
    {
        public AuthenticodeVerificationResult VerifyFile(string filePath, string? expectedPublisher = null) =>
            new(true, 0, expectedPublisher, true, "Trusted");
    }

    private sealed class FakeStagingManager(string dir) : IStagingManager
    {
        public string SessionStagingDirectory { get; } = dir;

        public Task<StagedFileResult> StageFileAsync(string sourceFilePath, string packageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new StagedFileResult(sourceFilePath, string.Empty, 10));

        public void CleanupSession() { }
        public void Dispose() { }
    }

    private sealed class ThrowingFirstAdapter : IInstallerAdapter
    {
        public bool CanHandle(InstallerType installerType) => true;

        public Task<InstallOutcome> InstallAsync(PackageDefinition package, string verifiedFilePath, InstallMode mode, CancellationToken cancellationToken = default)
        {
            if (package.Id == "a-peruser-throws")
            {
                throw new IOException("Simulated disk lock failure during PerUser execution");
            }

            return Task.FromResult(new InstallOutcome(
                package.Id,
                package.DisplayName,
                package.Version,
                InstallStatus.Succeeded,
                mode,
                0,
                ErrorCategory.None,
                "Installed cleanly",
                true,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow));
        }
    }

    private sealed class FakeLogger : IStructuredLogger
    {
        public Guid SessionId { get; } = Guid.NewGuid();
        public void Log(StructuredLogEntry entry) { }
        public void LogInfo(string operation, string message, string? packageId = null) { }
        public void LogWarning(string operation, string message, string? packageId = null) { }
        public void LogSecurity(string operation, string message, ErrorCategory category, string? packageId = null) { }
        public void LogError(string operation, string message, ErrorCategory category, string? packageId = null, int? exitCode = null) { }
    }
}
