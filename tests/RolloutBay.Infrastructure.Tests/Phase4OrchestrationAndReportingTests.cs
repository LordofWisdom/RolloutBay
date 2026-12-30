using System.Security.Cryptography;
using System.Text;
using RolloutBay.Application.Configuration;
using RolloutBay.Application.Deployment;
using RolloutBay.Application.Reporting;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Diagnostics;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class Phase4OrchestrationAndReportingTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase4OrchestrationAndReportingTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "RolloutBay-P4-Orch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public void PreFlightCheckService_EvaluatesSourcesAndDependencyGraph()
    {
        var sourceDir = Path.Combine(_tempRoot, "installers");
        Directory.CreateDirectory(sourceDir);
        File.WriteAllText(Path.Combine(sourceDir, "7z.exe"), "stub");

        var catalog = new List<PackageDefinition>
        {
            new()
            {
                Id = "7zip",
                DisplayName = "7-Zip",
                MinOsBuild = 19041,
                Architectures = ["x64"],
                Source = new PackageSource { RelativePath = "7z.exe", OfflineSupported = true }
            }
        };

        var settings = new AppSettings
        {
            LocalCacheDirectory = Path.Combine(_tempRoot, "cache"),
            SourceLocations = [new SourceLocationConfig { Name = "Local", Path = sourceDir, Enabled = true, Priority = 1 }]
        };

        var env = new FakeEnvironmentProvider(new SystemEnvironmentSnapshot("PC01", "CORP\\User", "Windows 11", new Version(10, 0, 22631), "x64", false));
        var preflight = new PreFlightCheckService(env);

        var okReport = preflight.Evaluate(catalog, ["7zip"], settings, InstallMode.OfflineOnly);
        Assert.True(okReport.CanProceed);

        // Missing file fails offline pre-flight
        File.Delete(Path.Combine(sourceDir, "7z.exe"));
        var missingReport = preflight.Evaluate(catalog, ["7zip"], settings, InstallMode.OfflineOnly);
        Assert.False(missingReport.CanProceed);
    }

    [Fact]
    public async Task DeploymentOrchestrator_IsolatesErrors_PropagatesDependencyFailure_AndBatchesElevation()
    {
        var sourceDir = Path.Combine(_tempRoot, "sources");
        var cacheDir = Path.Combine(_tempRoot, "cache");
        var logsDir = Path.Combine(_tempRoot, "logs");
        Directory.CreateDirectory(sourceDir);

        var vcBytes = Encoding.UTF8.GetBytes("vc-binary");
        var appBytes = Encoding.UTF8.GetBytes("app-binary");
        var independentBytes = Encoding.UTF8.GetBytes("indep-binary");

        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "vc.exe"), vcBytes);
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "app.exe"), appBytes);
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "indep.exe"), independentBytes);

        var catalog = new List<PackageDefinition>
        {
            new()
            {
                Id = "vc-redist",
                DisplayName = "VC++ Redist",
                Version = "14.42",
                Scope = InstallScope.PerMachine,
                RequiresElevation = true,
                InstallerType = InstallerType.ExeWixBurn,
                Source = new PackageSource { RelativePath = "vc.exe", Sha256 = Convert.ToHexStringLower(SHA256.HashData(vcBytes)), OfflineSupported = true }
            },
            new()
            {
                Id = "dependent-app",
                DisplayName = "Dependent App",
                Version = "1.0",
                Scope = InstallScope.PerUser,
                RequiresElevation = false,
                Prerequisites = ["vc-redist"],
                InstallerType = InstallerType.ExeCustom,
                Source = new PackageSource { RelativePath = "app.exe", Sha256 = Convert.ToHexStringLower(SHA256.HashData(appBytes)), OfflineSupported = true }
            },
            new()
            {
                Id = "independent-app",
                DisplayName = "Independent App",
                Version = "2.0",
                Scope = InstallScope.PerUser,
                RequiresElevation = false,
                InstallerType = InstallerType.ExeCustom,
                Source = new PackageSource { RelativePath = "indep.exe", Sha256 = Convert.ToHexStringLower(SHA256.HashData(independentBytes)), OfflineSupported = true }
            }
        };

        var settings = new AppSettings
        {
            LocalCacheDirectory = cacheDir,
            RequireSha256Verification = true,
            RequireAuthenticodeSignature = false,
            SourceLocations = [new SourceLocationConfig { Name = "Local", Path = sourceDir, Enabled = true, Priority = 1 }]
        };

        using var logger = new JsonlStructuredLogger(logsDir);
        using var downloader = new SecureHttpDownloader();
        var env = new FakeEnvironmentProvider(new SystemEnvironmentSnapshot("PC01", "CORP\\User", "Windows 11", new Version(10, 0, 22631), "x64", false));
        var detector = new FakeSoftwareDetector(_ => new SoftwareDetectionResult(false, null, "Not installed"));
        var privExecutor = new FakePrivilegeExecutor((sid, pkgs, paths, mode) =>
            pkgs.Select(p => new InstallOutcome(p.Id, p.DisplayName, p.Version, InstallStatus.Failed, mode, 1603, ErrorCategory.InstallerError, "Simulated VC++ failure", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)).ToList());
        var adapter = new FakeInstallerAdapter((pkg, _, mode) =>
            new InstallOutcome(pkg.Id, pkg.DisplayName, pkg.Version, InstallStatus.Succeeded, mode, 0, ErrorCategory.None, "Installed cleanly", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

        var orchestrator = new DeploymentOrchestrator(
            env,
            detector,
            new SourceSyncService(),
            downloader,
            privExecutor,
            new Sha256IntegrityVerifier(),
            new AuthenticodeVerifier(),
            sid => new StagingManager(sid, Path.Combine(_tempRoot, "staging"), enforceAdminOnlyAcl: false),
            _ => adapter,
            logger);

        var summary = await orchestrator.ExecuteSessionAsync(
            catalog,
            ["dependent-app", "independent-app"],
            settings,
            InstallMode.OfflineOnly);

        Assert.Equal(1, privExecutor.BatchCallCount);
        Assert.Equal(3, summary.Outcomes.Count);
        Assert.Equal(InstallStatus.Failed, summary.Outcomes.Single(o => o.PackageId == "vc-redist").Status);
        Assert.Equal(InstallStatus.SkippedDependencyFailed, summary.Outcomes.Single(o => o.PackageId == "dependent-app").Status);
        Assert.Equal(InstallStatus.Succeeded, summary.Outcomes.Single(o => o.PackageId == "independent-app").Status);
        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal(1, summary.SkippedCount);
        Assert.Equal(1, summary.FailedCount);
    }

    [Fact]
    public async Task SessionReportBuilder_GeneratesJsonMarkdownAndHtmlWithEncoding()
    {
        var summary = new InstallSessionSummary(
            SessionId: Guid.NewGuid(),
            MachineName: "WORKSTATION-01",
            UserIdentity: @"CORP\alice",
            Mode: InstallMode.HybridOfflineFirst,
            StartedAtUtc: DateTimeOffset.UtcNow.AddSeconds(-10),
            FinishedAtUtc: DateTimeOffset.UtcNow,
            Outcomes:
            [
                new InstallOutcome(
                    "pkg-1", "<script>alert(1)</script>", "1.0",
                    InstallStatus.SucceededRebootRequired, InstallMode.HybridOfflineFirst,
                    3010, ErrorCategory.None, "Installed; reboot required", true,
                    DateTimeOffset.UtcNow.AddSeconds(-5), DateTimeOffset.UtcNow)
            ]);

        var reportsDir = Path.Combine(_tempRoot, "reports");
        var files = await SessionReportBuilder.WriteAllFormatsAsync(summary, reportsDir);

        Assert.True(File.Exists(files.JsonPath));
        Assert.True(File.Exists(files.MarkdownPath));
        Assert.True(File.Exists(files.HtmlPath));

        var html = await File.ReadAllTextAsync(files.HtmlPath);
        Assert.DoesNotContain("<script>alert(1)</script>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html, StringComparison.Ordinal);

        var markdown = await File.ReadAllTextAsync(files.MarkdownPath);
        Assert.Contains("Reboot Recommended: **Yes**", markdown, StringComparison.Ordinal);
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

    private sealed class FakeEnvironmentProvider(SystemEnvironmentSnapshot snapshot) : ISystemEnvironmentProvider
    {
        public SystemEnvironmentSnapshot GetEnvironment() => snapshot;
    }

    private sealed class FakeSoftwareDetector(Func<DetectionRule, SoftwareDetectionResult> handler) : IInstalledSoftwareDetector
    {
        public SoftwareDetectionResult Detect(DetectionRule rule) => handler(rule);
    }

    private sealed class FakePrivilegeExecutor(Func<Guid, IReadOnlyList<PackageDefinition>, IReadOnlyDictionary<string, string>, InstallMode, IReadOnlyList<InstallOutcome>> handler) : IPrivilegeExecutor
    {
        public int BatchCallCount { get; private set; }

        public Task<IReadOnlyList<InstallOutcome>> ExecuteElevatedBatchAsync(
            Guid sessionId,
            IReadOnlyList<PackageDefinition> orderedPackages,
            IReadOnlyDictionary<string, string> verifiedPackagePaths,
            InstallMode mode,
            IProgress<InstallOutcome>? progress = null,
            IProgress<InstallActivity>? activity = null,
            CancellationToken cancellationToken = default)
        {
            BatchCallCount++;
            return Task.FromResult(handler(sessionId, orderedPackages, verifiedPackagePaths, mode));
        }
    }

    private sealed class FakeInstallerAdapter(Func<PackageDefinition, string, InstallMode, InstallOutcome> handler) : IInstallerAdapter
    {
        public bool CanHandle(InstallerType installerType) => true;

        public Task<InstallOutcome> InstallAsync(PackageDefinition package, string verifiedFilePath, InstallMode mode, CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(package, verifiedFilePath, mode));
    }
}
