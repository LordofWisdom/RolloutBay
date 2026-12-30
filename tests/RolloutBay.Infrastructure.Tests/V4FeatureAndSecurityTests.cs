using RolloutBay.Application.Configuration;
using RolloutBay.Application.Deployment;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Diagnostics;
using RolloutBay.Infrastructure.Environment;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class V4FeatureAndSecurityTests
{
    [Fact]
    public void DiskSafetyAnalyzer_Blocks_GoogleDrive_CloudAndFat32()
    {
        var result = DiskSafetyAnalyzer.EvaluateMetadata(
            driveRoot: @"G:\",
            driveType: DriveType.Fixed,
            isReady: true,
            volumeLabel: "Google Drive",
            driveFormat: "FAT32",
            deviceTarget: @"\Device\Volume{042dcf0d-1a8b-3c45-87b7-1a3469d2a54b}",
            freeGb: 398.8,
            totalGb: 918.7,
            isSystemDrive: false,
            rootEntryNames: ["My Drive"]);

        Assert.Equal(DriveSafetyLevel.Blocked, result.SafetyLevel);
        Assert.True(result.IsBlocked);
        Assert.True(result.RiskFindings.Count >= 3);
    }

    [Fact]
    public void DiskSafetyAnalyzer_Flags_SmallNonSystemPartition_AsCaution()
    {
        var result = DiskSafetyAnalyzer.EvaluateMetadata(
            driveRoot: @"D:\",
            driveType: DriveType.Fixed,
            isReady: true,
            volumeLabel: "New Volume",
            driveFormat: "NTFS",
            deviceTarget: @"\Device\HarddiskVolume5",
            freeGb: 17.1,
            totalGb: 45.0,
            isSystemDrive: false,
            rootEntryNames: ["ubuntu-24.04.iso"]);

        Assert.Equal(DriveSafetyLevel.Caution, result.SafetyLevel);
        Assert.True(result.RequiresRiskConfirmation);
        Assert.False(result.IsBlocked);
    }

    [Fact]
    public void DiskSafetyAnalyzer_Blocks_LinuxRootFilesystem()
    {
        var result = DiskSafetyAnalyzer.EvaluateMetadata(
            driveRoot: @"L:\",
            driveType: DriveType.Fixed,
            isReady: true,
            volumeLabel: "LinuxRoot",
            driveFormat: "NTFS",
            deviceTarget: @"\Device\HarddiskVolume6",
            freeGb: 120.0,
            totalGb: 250.0,
            isSystemDrive: false,
            rootEntryNames: ["etc", "usr", "var", "home"]);

        Assert.Equal(DriveSafetyLevel.Blocked, result.SafetyLevel);
    }

    [Fact]
    public void DiskSafetyAnalyzer_Allows_SystemNtfsDrive_AsSafeRecommended()
    {
        var result = DiskSafetyAnalyzer.EvaluateMetadata(
            driveRoot: @"C:\",
            driveType: DriveType.Fixed,
            isReady: true,
            volumeLabel: string.Empty,
            driveFormat: "NTFS",
            deviceTarget: @"\Device\HarddiskVolume3",
            freeGb: 419.8,
            totalGb: 918.7,
            isSystemDrive: true,
            rootEntryNames: ["Windows", "Program Files", "Users"]);

        Assert.Equal(DriveSafetyLevel.SafeRecommended, result.SafetyLevel);
        Assert.False(result.IsBlocked);
        Assert.False(result.RequiresRiskConfirmation);
    }

    [Fact]
    public void PreFlight_Blocks_BlockedOrUnconfirmedCautionDrive()
    {
        var env = new StubEnvProvider();
        var stubAnalyzer = new StubDriveAnalyzer(
            DiskSafetyAnalyzer.EvaluateMetadata(
                @"G:\", DriveType.Fixed, true, "Google Drive", "FAT32", @"\Device\Volume{123}", 300, 900, false, []));

        var tempDir = Path.Combine(Path.GetTempPath(), $"rb-preflight-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeSetup = Path.Combine(tempDir, "app.msi");
            File.WriteAllText(fakeSetup, "dummy");

            var pkg = new PackageDefinition
            {
                Id = "test-app",
                DisplayName = "Test App",
                Architectures = ["x64"],
                MinOsBuild = 19041,
                Source = new PackageSource
                {
                    RelativePath = "app.msi",
                    CustomSourceDirectory = tempDir,
                    OfflineSupported = true
                }
            };

            var settings = new AppSettings
            {
                TargetInstallDrive = @"G:\",
                AllowCautionTargetDrive = false
            };

            var service = new PreFlightCheckService(env, null, stubAnalyzer);
            var report = service.Evaluate([pkg], ["test-app"], settings, InstallMode.OfflineOnly);

            Assert.False(report.CanProceed);
            Assert.Contains(report.Items, i => i.CheckName == "TargetDriveSafety" && !i.Passed);
            Assert.Contains(report.Items, i => i.CheckName == "SourceAvailability" && i.Passed);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalFolderImportService_ScansAndImports_WithManualOptOutDefault()
    {
        var srcDir = Path.Combine(Path.GetTempPath(), $"rb-import-src-{Guid.NewGuid():N}");
        var dstDir = Path.Combine(Path.GetTempPath(), $"rb-import-dst-{Guid.NewGuid():N}");
        Directory.CreateDirectory(srcDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(srcDir, "7z2409-x64.msi"), "fake-msi-payload");
            await File.WriteAllTextAsync(Path.Combine(srcDir, "NotepadPlusPlus_8.7.5_x64.exe"), "fake-exe-payload");

            var scanned = await LocalFolderImportService.ScanFolderAsync(srcDir, includeSubfolders: true, computeSha256: true);
            Assert.Equal(2, scanned.Count);
            Assert.All(scanned, s => Assert.False(string.IsNullOrWhiteSpace(s.Sha256Hex)));

            // Mode 1: Use existing location
            var first = scanned.First(s => s.FileName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));
            var pkgExisting = await LocalFolderImportService.BuildPackageAsync(
                first, first.DisplayName, first.Vendor, first.Version, first.Category, first.SuggestedSilentArgs,
                FolderImportMode.UseExistingLocation, null);

            Assert.Equal(srcDir, pkgExisting.Source.CustomSourceDirectory);
            Assert.Equal(PackageOrigin.ManualLocal, pkgExisting.Source.Origin);
            Assert.False(pkgExisting.Source.AllowOnlineUpdateCheck);
            Assert.Equal(InstallerType.Msi, pkgExisting.InstallerType);

            // Mode 2: Copy to target folder
            var second = scanned.First(s => s.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            var pkgCopied = await LocalFolderImportService.BuildPackageAsync(
                second, "Notepad++", "Don Ho", "8.7.5", "Editör", "/S",
                FolderImportMode.CopyToTargetFolder, dstDir);

            Assert.Equal(dstDir, pkgCopied.Source.CustomSourceDirectory);
            Assert.True(File.Exists(Path.Combine(dstDir, second.FileName)));
            Assert.False(pkgCopied.Source.AllowOnlineUpdateCheck);
        }
        finally
        {
            if (Directory.Exists(srcDir)) Directory.Delete(srcDir, recursive: true);
            if (Directory.Exists(dstDir)) Directory.Delete(dstDir, recursive: true);
        }
    }

    [Fact]
    public void DiagnosticSanitizer_Masks_PersonalCorporateAndDeviceIdentifiersByDefault()
    {
        var env = new SystemEnvironmentSnapshot(
            MachineName: "FIN-PC-042",
            UserIdentity: @"ACMECORP\deniz.ornek",
            OsDescription: "Microsoft Windows 11 Pro",
            OsVersion: new Version(10, 0, 26100, 0),
            Architecture: "x64",
            IsElevated: false);

        var logs = new List<DiagnosticLogItem>
        {
            new("19:30:11", "Hata", "NasBağlantı", "office-odt",
                @"Failed on FIN-PC-042 for ACMECORP\deniz.ornek reading \\192.168.10.25\AcmeApps\setup.exe from C:\Users\deniz.ornek\Desktop\AcmeSecret token=supersecret123 email admin@acmecorp.com SID S-1-5-21-3623811015-3361044348-30300820-1013 MAC AA:BB:CC:DD:EE:FF host dc01.acme.local")
        };

        var ctx = new DiagnosticSanitizationContext(
            MachineName: "FIN-PC-042",
            UserName: "deniz.ornek",
            UserDomainName: "ACMECORP",
            CustomRedactionTerms: ["AcmeSecret"]);

        var report = DiagnosticSanitizer.BuildGitHubIssueReport(
            env,
            "v0.2.0-beta",
            "Önce Yerel / NAS, Yoksa İnternet (Önerilen)",
            logs,
            "AcmeSecret paketi FIN-PC-042 cihazında açılmadı",
            ctx,
            maskSensitiveData: true);

        Assert.True(report.TotalRedactionsCount >= 8);
        Assert.DoesNotContain("FIN-PC-042", report.MarkdownBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("deniz.ornek", report.MarkdownBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ACMECORP", report.MarkdownBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("192.168.10.25", report.MarkdownBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AcmeApps", report.MarkdownBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AcmeSecret", report.MarkdownBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("supersecret123", report.MarkdownBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("admin@acmecorp.com", report.MarkdownBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("S-1-5-21-", report.MarkdownBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AA:BB:CC:DD:EE:FF", report.MarkdownBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dc01.acme.local", report.MarkdownBody, StringComparison.OrdinalIgnoreCase);
        Assert.False(report.HasConfiguredIssueTracker);
        Assert.Null(report.GitHubNewIssueUrl);

        var configuredReport = DiagnosticSanitizer.BuildGitHubIssueReport(
            env, "v0.2.1-beta", "Önce Yerel / NAS", logs, null, ctx, true, "https://github.com/LordofWisdom/RolloutBay");
        Assert.True(configuredReport.HasConfiguredIssueTracker);
        Assert.StartsWith("https://github.com/LordofWisdom/RolloutBay/issues/new", configuredReport.GitHubNewIssueUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void WinGetCatalogSearchService_ResolvesLocalizedFirefoxMsi_WithRegistryDetection()
    {
        var entries = WinGetCatalogSearchService.GetCuratedOfficeDatabase();
        var firefox = entries.Single(e => e.WingetId == "Mozilla.Firefox.ESR");

        Assert.True(firefox.SupportsExplicitLanguageChoice);

        var trPkg = WinGetCatalogSearchService.ToPackageDefinition(firefox, "tr-TR");
        Assert.Equal(InstallerType.Msi, trPkg.InstallerType);
        Assert.Contains("/win64/tr/", trPkg.Source.OfficialDownloadUrl, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".msi", trPkg.Source.OfficialDownloadUrl, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(trPkg.Detection);
        Assert.Equal(DetectionType.RegistryUninstall, trPkg.Detection.Type);
        Assert.Equal("Mozilla Firefox*", trPkg.Detection.Target);

        var enPkg = WinGetCatalogSearchService.ToPackageDefinition(firefox, "en-US");
        Assert.Contains("/win64/en-US/", enPkg.Source.OfficialDownloadUrl, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubEnvProvider : ISystemEnvironmentProvider
    {
        public SystemEnvironmentSnapshot GetEnvironment() =>
            new("TEST-HOST", @"TEST\user", "Windows 11", new Version(10, 0, 26100, 0), "x64", false);
    }

    private sealed class StubDriveAnalyzer(DriveSafetyAssessment fixedAssessment) : IDriveSafetyAnalyzer
    {
        public IReadOnlyList<DriveSafetyAssessment> InspectAllDrives() => [fixedAssessment];
        public DriveSafetyAssessment InspectDrive(string driveRoot) => fixedAssessment;
    }
}
