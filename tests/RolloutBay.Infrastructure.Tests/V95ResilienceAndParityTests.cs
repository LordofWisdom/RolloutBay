using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using RolloutBay.Application.Configuration;
using RolloutBay.Application.Deployment;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Environment;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed partial class V95ResilienceAndParityTests : IDisposable
{
    private readonly string _tempDir;

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex HexColorRegex();

    public V95ResilienceAndParityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"rolloutbay-v95-tests-{Guid.NewGuid():N}");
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
            // Best-effort cleanup.
        }
    }

    // ==================== 1. ORCHESTRATOR LOCAL CACHE PARITY ====================

    [Fact]
    public async Task DeploymentOrchestrator_OfflineOnly_ResolvesVerifiedInstallerFromLocalCacheDirectory()
    {
        var emptyNasDir = Path.Combine(_tempDir, "empty-nas");
        var cacheDir = Path.Combine(_tempDir, "dedicated-cache");
        Directory.CreateDirectory(emptyNasDir);
        Directory.CreateDirectory(cacheDir);

        var installerPath = Path.Combine(cacheDir, "cached-tool.msi");
        var bytes = Encoding.UTF8.GetBytes("Verified-MSI-Cache-Content-v0.9.5");
        await File.WriteAllBytesAsync(installerPath, bytes);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));

        var pkg = CreatePerUserPackage("pkg-cache-ok", "Cached Tool", "cached-tool.msi", sha256);
        var settings = new AppSettings
        {
            LocalCacheDirectory = cacheDir,
            RequireSha256Verification = true,
            RequireAuthenticodeSignature = false,
            SourceLocations = [new SourceLocationConfig { Name = "NAS", Path = emptyNasDir, Priority = 1, Enabled = true }]
        };

        var orchestrator = CreateTestOrchestrator(succeedInstall: true);
        var summary = await orchestrator.ExecuteSessionAsync([pkg], [pkg.Id], settings, InstallMode.OfflineOnly);

        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal(0, summary.FailedCount);
        Assert.Equal(InstallStatus.Succeeded, summary.Outcomes[0].Status);
    }

    [Fact]
    public async Task DeploymentOrchestrator_OfflineOnly_BlocksTamperedInstallerInLocalCacheDirectory()
    {
        var emptyNasDir = Path.Combine(_tempDir, "empty-nas-2");
        var cacheDir = Path.Combine(_tempDir, "tampered-cache");
        Directory.CreateDirectory(emptyNasDir);
        Directory.CreateDirectory(cacheDir);

        var installerPath = Path.Combine(cacheDir, "tampered-tool.msi");
        await File.WriteAllBytesAsync(installerPath, Encoding.UTF8.GetBytes("TAMPERED-PAYLOAD"));
        var expectedSha = new string('a', 64);

        var pkg = CreatePerUserPackage("pkg-cache-bad", "Tampered Tool", "tampered-tool.msi", expectedSha);
        var settings = new AppSettings
        {
            LocalCacheDirectory = cacheDir,
            RequireSha256Verification = true,
            RequireAuthenticodeSignature = false,
            SourceLocations = [new SourceLocationConfig { Name = "NAS", Path = emptyNasDir, Priority = 1, Enabled = true }]
        };

        var orchestrator = CreateTestOrchestrator(succeedInstall: true);
        var summary = await orchestrator.ExecuteSessionAsync([pkg], [pkg.Id], settings, InstallMode.OfflineOnly);

        Assert.Equal(0, summary.SucceededCount);
        Assert.Equal(1, summary.FailedCount);
        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, summary.Outcomes[0].ErrorCategory);
    }

    // ==================== 2. UPDATE CHECKER CANCELLATION VS TIMEOUT ====================

    [Fact]
    public async Task UpdateCheckService_ExplicitCancellation_PropagatesOperationCanceledException()
    {
        using var handler = new DelayOrThrowHandler(throwTimeout: false);
        using var validator = new SecureHttpDownloader(allowedDomains: ["dl.google.com"]);
        using var checker = new UpdateCheckService(validator, messageHandler: handler);

        var pkg = new PackageDefinition
        {
            Id = "chrome",
            DisplayName = "Chrome",
            Source = new PackageSource
            {
                OfficialDownloadUrl = "https://dl.google.com/chrome.msi",
                AllowOnlineUpdateCheck = true
            }
        };

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            checker.CheckForUpdateAsync(pkg, cts.Token));
    }

    [Fact]
    public async Task UpdateCheckService_HttpTimeoutWithoutCallerCancel_ReturnsGracefulUnreachableResult()
    {
        using var handler = new DelayOrThrowHandler(throwTimeout: true);
        using var validator = new SecureHttpDownloader(allowedDomains: ["dl.google.com"]);
        using var checker = new UpdateCheckService(validator, messageHandler: handler);

        var pkg = new PackageDefinition
        {
            Id = "chrome",
            DisplayName = "Chrome",
            Source = new PackageSource
            {
                OfficialDownloadUrl = "https://dl.google.com/chrome.msi",
                AllowOnlineUpdateCheck = true
            }
        };

        var result = await checker.CheckForUpdateAsync(pkg, CancellationToken.None);

        Assert.False(result.Checked);
        Assert.False(result.UpdateAvailable);
        Assert.Contains("unreachable", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ==================== 3. LOCAL FOLDER IMPORT .PART CLEANUP ON CANCEL ====================

    [Fact]
    public async Task LocalFolderImport_CancelledCopy_LeavesNoOrphanedPartFile()
    {
        var sourceDir = Path.Combine(_tempDir, "import-src");
        var targetDir = Path.Combine(_tempDir, "import-dst");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(targetDir);

        var srcFile = Path.Combine(sourceDir, "sample-setup.exe");
        await File.WriteAllBytesAsync(srcFile, new byte[64 * 1024]);

        var discovered = await LocalFolderImportService.ScanFolderAsync(sourceDir, includeSubfolders: false, computeSha256: true);
        Assert.Single(discovered);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalFolderImportService.BuildPackageAsync(
                discovered[0], "Sample", "Vendor", "1.0", "Genel", "/S",
                FolderImportMode.CopyToTargetFolder, targetDir, cancellationToken: cts.Token));

        Assert.Empty(Directory.GetFiles(targetDir, "*.part"));
    }

    // ==================== 4. DEEP 200-APP CURATED CATALOG INTEGRITY AUDIT ====================

    [Fact]
    public void CuratedOnlineCatalog_AllEntries_PassStrictSchemaAndUniquenessInvariants()
    {
        var catalogPath = LocateCatalogFile("online-office-catalog.json");
        var entries = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(catalogPath);

        Assert.True(entries.Count >= 356, $"Expected >= 355 verified entries, got {entries.Count}");

        var seenWingetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(e.WingetId));
            Assert.False(string.IsNullOrWhiteSpace(e.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(e.Vendor));
            Assert.False(string.IsNullOrWhiteSpace(e.Category));
            Assert.False(string.IsNullOrWhiteSpace(e.SummaryDisplay));
            Assert.False(string.IsNullOrWhiteSpace(e.LicenseDisplay));
            Assert.False(string.IsNullOrWhiteSpace(e.ShortLicenseDisplay));

            Assert.True(seenWingetIds.Add(e.WingetId), $"Duplicate WingetId: {e.WingetId}");
            Assert.True(seenNames.Add(e.DisplayName), $"Duplicate DisplayName: {e.DisplayName}");

            if (!string.IsNullOrWhiteSpace(e.BrandColorHex))
            {
                Assert.Matches(HexColorRegex(), e.BrandColorHex);
            }

            if (!string.IsNullOrWhiteSpace(e.HomepageUrl))
            {
                Assert.True(Uri.TryCreate(e.HomepageUrl, UriKind.Absolute, out var homeUri), $"Invalid homepage: {e.WingetId}");
                Assert.Equal(Uri.UriSchemeHttps, homeUri.Scheme);
            }

            if (!string.IsNullOrWhiteSpace(e.OfficialDownloadUrl))
            {
                Assert.True(Uri.TryCreate(e.OfficialDownloadUrl, UriKind.Absolute, out var dlUri), $"Invalid download URL: {e.WingetId}");
                Assert.Equal(Uri.UriSchemeHttps, dlUri.Scheme);
            }
        }
    }

    [Fact]
    public void CuratedOnlineCatalog_AllStarterPacksAndDepartmentTemplates_ReferenceExistingWingetIds()
    {
        var catalogPath = LocateCatalogFile("online-office-catalog.json");
        var entries = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(catalogPath);
        var validIds = new HashSet<string>(entries.Select(e => e.WingetId), StringComparer.OrdinalIgnoreCase);

        string[] requiredIds =
        [
            // Office & Accounting
            "Google.Chrome", "TheDocumentFoundation.LibreOffice", "geeksoftwareGmbH.PDF24Creator",
            "7zip.7zip", "Microsoft.Teams", "Zoom.Zoom", "Microsoft.VCRedist.2015+.x64",
            "LubosHasko.Manager", "Adobe.Acrobat.Reader.64-bit", "Notepad++.Notepad++",
            // Tourism & Hotel Front Desk
            "MicroSIP.MicroSIP", "3CX.Softphone", "DeepL.DeepL", "Cyanfish.NAPS2",
            "karakun.OpenWebStart", "Oracle.JavaRuntimeEnvironment", "Rakuten.Viber", "9NKSQGP7F2NH",
            // SMB, CAD, IT & Security
            "Canva.Canva", "eMClient.eMClient", "RustDesk.RustDesk",
            "Autodesk.DWGTrueView.2027", "Gstarsoft.DWGFastView", "FreeCAD.FreeCAD", "LibreCAD.LibreCAD", "JGraph.Draw",
            "AnyDesk.AnyDesk", "PuTTY.PuTTY", "WinSCP.WinSCP", "WiresharkFoundation.Wireshark",
            "Microsoft.PowerShell", "CrystalDewWorld.CrystalDiskInfo", "REALiX.HWiNFO",
            "Bitwarden.Bitwarden", "KeePassXCTeam.KeePassXC", "IDRIX.VeraCrypt",
            "WireGuard.WireGuard", "Mozilla.Firefox.ESR", "Brave.Brave"
        ];

        var missing = requiredIds.Where(id => !validIds.Contains(id)).ToList();
        Assert.Empty(missing);
    }

    // ==================== 5. DISK SAFETY ANALYZER MATRIX ====================

    [Theory]
    [InlineData(@"C:\", DriveType.Fixed, "Windows", "NTFS", @"\Device\HarddiskVolume3", 250.0, 500.0, true, DriveSafetyLevel.SafeRecommended)]
    [InlineData(@"E:\", DriveType.Fixed, "Data", "NTFS", @"\Device\HarddiskVolume5", 400.0, 1000.0, false, DriveSafetyLevel.SecondaryAllowed)]
    [InlineData(@"D:\", DriveType.Fixed, "Extra", "NTFS", @"\Device\HarddiskVolume4", 30.0, 45.0, false, DriveSafetyLevel.Caution)]
    [InlineData(@"G:\", DriveType.Fixed, "Google Drive", "FAT32", @"\Device\Volume{1234}", 50.0, 100.0, false, DriveSafetyLevel.Blocked)]
    [InlineData(@"F:\", DriveType.Removable, "USB", "NTFS", @"\Device\HarddiskVolume7", 60.0, 64.0, false, DriveSafetyLevel.Blocked)]
    [InlineData(@"H:\", DriveType.Fixed, "Tiny", "NTFS", @"\Device\HarddiskVolume6", 1.2, 50.0, false, DriveSafetyLevel.Blocked)]
    public void DiskSafetyAnalyzer_ClassifiesCommonEnterpriseVolumesDeterministically(
        string root,
        DriveType driveType,
        string label,
        string format,
        string deviceTarget,
        double freeGb,
        double totalGb,
        bool isSystem,
        DriveSafetyLevel expected)
    {
        var assessment = DiskSafetyAnalyzer.EvaluateMetadata(
            root, driveType, isReady: true, label, format, deviceTarget, freeGb, totalGb, isSystem, []);

        Assert.Equal(expected, assessment.SafetyLevel);
    }

    [Theory]
    [InlineData(true, 10.0, 30.0, true)]
    [InlineData(false, 10.0, 500.0, true)]
    [InlineData(false, 10.0, 30.0, false)] // small and full: may be a special partition
    [InlineData(true, 100.0, 500.0, false)]
    public void DiskSafetyAnalyzer_TellsAFullDiskFromASpecialPartition(bool isSystem, double freeGb, double totalGb, bool onlyLowSpace)
    {
        var assessment = DiskSafetyAnalyzer.EvaluateMetadata(
            @"C:\", DriveType.Fixed, isReady: true, "", "NTFS", @"\Device\HarddiskVolume1", freeGb, totalGb, isSystem, []);

        Assert.Equal(onlyLowSpace, assessment.IsOnlyLowOnSpace);
        Assert.Equal(onlyLowSpace, assessment.BadgeText.Contains("Boş Alan", StringComparison.Ordinal));
        if (onlyLowSpace) Assert.True(assessment.RequiresRiskConfirmation);
    }

    [Fact]
    public void DiskSafetyAnalyzer_BlocksLinuxRootPartition()
    {
        var assessment = DiskSafetyAnalyzer.EvaluateMetadata(
            @"D:\", DriveType.Fixed, isReady: true, "LinuxRoot", "NTFS",
            @"\Device\HarddiskVolume4", 120.0, 250.0, isSystemDrive: false,
            rootEntryNames: ["etc", "usr", "var", "home"]);

        Assert.Equal(DriveSafetyLevel.Blocked, assessment.SafetyLevel);
        Assert.True(assessment.IsBlocked);
    }

    // ==================== TEST HELPERS ====================

    private static PackageDefinition CreatePerUserPackage(string id, string name, string relPath, string sha256) =>
        new()
        {
            Id = id,
            DisplayName = name,
            Vendor = "Test",
            Version = "1.0",
            Category = "Genel",
            Architectures = ["x64"],
            MinOsBuild = 19041,
            InstallerType = InstallerType.Msi,
            Scope = InstallScope.PerUser,
            RequiresElevation = false,
            Source = new PackageSource
            {
                RelativePath = relPath,
                Sha256 = sha256,
                OfflineSupported = true,
                OnlineSupported = false
            }
        };

    private DeploymentOrchestrator CreateTestOrchestrator(bool succeedInstall)
    {
        var stageDir = Path.Combine(_tempDir, "staging");
        Directory.CreateDirectory(stageDir);

        return new DeploymentOrchestrator(
            new FakeEnvProvider(),
            new FakeDetector(),
            new SourceSyncService(),
            new SecureHttpDownloader(),
            new FakePrivilegeExecutor(),
            new Sha256IntegrityVerifier(),
            new FakeAuthenticodeVerifier(),
            _ => new FakeStagingManager(stageDir),
            _ => new FakeAdapter(succeedInstall),
            new FakeLogger());
    }

    private static string LocateCatalogFile(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "catalog", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate catalog/{fileName}.");
    }

    private sealed class DelayOrThrowHandler(bool throwTimeout) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (throwTimeout)
            {
                throw new TaskCanceledException("Simulated HTTP client timeout.");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class FakeEnvProvider : ISystemEnvironmentProvider
    {
        public SystemEnvironmentSnapshot GetEnvironment() => new(
            "TEST-PC", @"CORP\user", "Windows 11", new Version(10, 0, 22631, 0), "x64", false, "EntraIdJoined");
    }

    private sealed class FakeDetector : IInstalledSoftwareDetector
    {
        public SoftwareDetectionResult Detect(DetectionRule rule) => new(false, null, "Not installed");
    }

    private sealed class FakePrivilegeExecutor : IPrivilegeExecutor
    {
        public Task<IReadOnlyList<InstallOutcome>> ExecuteElevatedBatchAsync(
            Guid sessionId,
            IReadOnlyList<PackageDefinition> orderedPackages,
            IReadOnlyDictionary<string, string> packageSourcePaths,
            InstallMode mode,
            IProgress<InstallOutcome>? progress = null,
            IProgress<InstallActivity>? activity = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InstallOutcome>>([]);
    }

    private sealed class FakeAuthenticodeVerifier : IAuthenticodeVerifier
    {
        public AuthenticodeVerificationResult VerifyFile(string filePath, string? expectedPublisher = null) =>
            new(true, 0, expectedPublisher, true, "Verified");
    }

    private sealed class FakeStagingManager(string rootDir) : IStagingManager
    {
        public string SessionStagingDirectory => rootDir;

        public Task<StagedFileResult> StageFileAsync(string sourceFilePath, string packageId, CancellationToken cancellationToken = default)
        {
            var dest = Path.Combine(rootDir, $"{packageId}-{Path.GetFileName(sourceFilePath)}");
            File.Copy(sourceFilePath, dest, overwrite: true);
            return Task.FromResult(new StagedFileResult(dest, string.Empty, new FileInfo(dest).Length));
        }

        public void CleanupSession() { }

        public void Dispose() { }
    }

    private sealed class FakeAdapter(bool succeed) : IInstallerAdapter
    {
        public bool CanHandle(InstallerType installerType) => true;

        public Task<InstallOutcome> InstallAsync(
            PackageDefinition package,
            string verifiedFilePath,
            InstallMode mode,
            CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new InstallOutcome(
                package.Id, package.DisplayName, package.Version,
                succeed ? InstallStatus.Succeeded : InstallStatus.Failed,
                mode, succeed ? 0 : 1603,
                succeed ? ErrorCategory.None : ErrorCategory.InstallerError,
                succeed ? "OK" : "Failed", succeed, now, now));
        }
    }

    private sealed class FakeLogger : IStructuredLogger
    {
        public Guid SessionId { get; } = Guid.NewGuid();
        public void Log(StructuredLogEntry entry) { }
        public void LogInfo(string operation, string message, string? packageId = null) { }
        public void LogWarning(string operation, string message, string? packageId = null) { }
        public void LogError(string operation, string message, ErrorCategory category, string? packageId = null, int? exitCode = null) { }
        public void LogSecurity(string operation, string message, ErrorCategory category, string? packageId = null) { }
    }
}
