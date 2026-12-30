using System.Security.Cryptography;
using System.Text;
using RolloutBay.Application.Configuration;
using RolloutBay.Application.Deployment;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

/// <summary>
/// Regression tests: installers without a hash or publisher must not run unverified, packages sharing an
/// installer file name must never receive each other's file, and offline mode must never reach the internet.
/// </summary>
public sealed class InstallerTrustAndSourceIsolationTests : IDisposable
{
    private const string SharedName = "windowsdesktop-runtime-win-x64.exe";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"rolloutbay-trust-{Guid.NewGuid():N}");
    private readonly string _sourceDir;
    private readonly string _cacheDir;
    private readonly RecordingAdapter _adapter = new();

    public InstallerTrustAndSourceIsolationTests()
    {
        _sourceDir = Path.Combine(_tempDir, "source");
        _cacheDir = Path.Combine(_tempDir, "cache");
        Directory.CreateDirectory(_sourceDir);
        Directory.CreateDirectory(_cacheDir);
    }

    public void Dispose()
    {
        UrlEchoDownloader.LockedFile?.Dispose();
        UrlEchoDownloader.LockedFile = null;
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    // ==================== 1. INSTALLER TRUST ====================

    [Fact]
    public async Task UnsignedInstaller_WithoutHashOrPublisher_IsRejectedBeforeExecution()
    {
        await File.WriteAllTextAsync(Path.Combine(_sourceDir, "app.exe"), "unsigned");

        var summary = await RunAsync([Package("app", "app.exe")], InstallMode.OfflineOnly, new AuthenticodeVerifier());

        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, summary.Outcomes.Single().ErrorCategory);
        Assert.Empty(_adapter.InstalledContent);
    }

    [Fact]
    public async Task SignedInstaller_WithoutHashOrPublisher_IsInstalled()
    {
        await File.WriteAllTextAsync(Path.Combine(_sourceDir, "app.exe"), "signed");

        var summary = await RunAsync([Package("app", "app.exe")], InstallMode.OfflineOnly, new StubAuthenticode(trusted: true));

        Assert.Equal(1, summary.SucceededCount);
    }

    [Fact]
    public async Task UnsignedInstaller_WithMatchingPinnedHash_IsInstalled()
    {
        await File.WriteAllTextAsync(Path.Combine(_sourceDir, "app.exe"), "approved");

        var summary = await RunAsync(
            [Package("app", "app.exe", sha256: Hash("approved"))],
            InstallMode.OfflineOnly,
            new StubAuthenticode(trusted: false));

        Assert.Equal(1, summary.SucceededCount);
    }

    [Fact]
    public async Task UnpinnedInstaller_WhenOnlyHashCheckIsEnabled_IsRejected()
    {
        await File.WriteAllTextAsync(Path.Combine(_sourceDir, "app.exe"), "unknown");

        var summary = await RunAsync(
            [Package("app", "app.exe")],
            InstallMode.OfflineOnly,
            new StubAuthenticode(trusted: true),
            s => s.RequireAuthenticodeSignature = false);

        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, summary.Outcomes.Single().ErrorCategory);
    }

    [Fact]
    public async Task UnverifiableDownload_IsInstalledThroughWinGet_AndRemovedFromCache()
    {
        var summary = await RunAsync(
            [Package("app", "app.msi", url: "https://vendor.example/app.msi", wingetId: "Vendor.App")],
            InstallMode.OnlineOnly,
            new StubAuthenticode(trusted: false));

        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal(InstallerType.WinGet, _adapter.InstalledTypes["app"]);
        Assert.Empty(Directory.GetFiles(_cacheDir, "app.msi", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SignedDownload_IsInstalledDirectly_EvenWhenWinGetIsAvailable()
    {
        await RunAsync(
            [Package("app", "app.msi", url: "https://vendor.example/app.msi", wingetId: "Vendor.App")],
            InstallMode.OnlineOnly,
            new StubAuthenticode(trusted: true));

        Assert.Equal("https://vendor.example/app.msi", _adapter.InstalledContent["app"]);
    }

    [Theory]
    [InlineData("Vendor Inc.", true)]
    [InlineData(null, false)]
    public async Task UnverifiableDownload_IsRejected_WhenPublisherIsPinnedOrWinGetIsDisabled(string? publisher, bool wingetEnabled)
    {
        var summary = await RunAsync(
            [Package("app", "app.msi", null, "https://vendor.example/app.msi", "Vendor.App", publisher)],
            InstallMode.OnlineOnly,
            new StubAuthenticode(trusted: false),
            s => s.EnableWinGetFallback = wingetEnabled);

        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, summary.Outcomes.Single().ErrorCategory);
        Assert.Empty(_adapter.InstalledContent);
    }

    // ==================== 2. SAME FILE NAME, DIFFERENT PACKAGES ====================

    [Theory]
    [InlineData(InstallMode.OnlineOnly)]
    [InlineData(InstallMode.HybridOfflineFirst)]
    public async Task PackagesSharingAFileName_EachInstallTheirOwnDownload(InstallMode mode)
    {
        PackageDefinition[] catalog =
        [
            Package("runtime-10", SharedName, url: "https://aka.ms/10"),
            Package("runtime-8", SharedName, url: "https://aka.ms/8")
        ];

        // The default configuration uses the same folder as both source and cache.
        await RunAsync(catalog, mode, new StubAuthenticode(trusted: true), s => s.SourceLocations[0].Path = _cacheDir);

        Assert.Equal("https://aka.ms/10", _adapter.InstalledContent["runtime-10"]);
        Assert.Equal("https://aka.ms/8", _adapter.InstalledContent["runtime-8"]);
    }

    [Fact]
    public async Task PackagesSharingAFileName_InDifferentSourceFolders_KeepTheirOwnFile()
    {
        foreach (var id in new[] { "one", "two" })
        {
            Directory.CreateDirectory(Path.Combine(_sourceDir, id));
            await File.WriteAllTextAsync(Path.Combine(_sourceDir, id, "setup.exe"), id);
        }

        await RunAsync(
            [Package("one", @"one\setup.exe"), Package("two", @"two\setup.exe")],
            InstallMode.OfflineOnly,
            new StubAuthenticode(trusted: true));

        Assert.Equal("one", _adapter.InstalledContent["one"]);
        Assert.Equal("two", _adapter.InstalledContent["two"]);
    }

    [Fact]
    public async Task SharedFileOfUnknownOwner_IsNotUsed_AndPreFlightAgrees()
    {
        await File.WriteAllTextAsync(Path.Combine(_cacheDir, SharedName), "whose?");
        PackageDefinition[] catalog = [Package("runtime-10", SharedName), Package("runtime-8", SharedName)];

        var summary = await RunAsync(catalog, InstallMode.OfflineOnly, new StubAuthenticode(trusted: true));
        var report = new PreFlightCheckService(new StubEnvironment()).Evaluate(catalog, ["runtime-8"], Settings(), InstallMode.OfflineOnly);

        Assert.All(summary.Outcomes, o => Assert.Equal(ErrorCategory.SourceNotFound, o.ErrorCategory));
        Assert.Contains(report.Items, i => i.CheckName == "SourceAvailability" && !i.Passed);
    }

    [Fact]
    public async Task SharedFile_IsUsedOnlyByThePackageWhoseHashMatches()
    {
        await File.WriteAllTextAsync(Path.Combine(_cacheDir, SharedName), "eight");
        PackageDefinition[] catalog =
        [
            Package("runtime-10", SharedName, sha256: Hash("ten")),
            Package("runtime-8", SharedName, sha256: Hash("eight"))
        ];

        await RunAsync(catalog, InstallMode.OfflineOnly, new StubAuthenticode(trusted: true));

        Assert.Equal("eight", Assert.Single(_adapter.InstalledContent, kv => kv.Key == "runtime-8").Value);
        Assert.DoesNotContain("runtime-10", _adapter.InstalledContent.Keys);
    }

    [Fact]
    public async Task DownloadedFile_IsFoundAgainByOfflineModeAndPreFlight()
    {
        PackageDefinition[] catalog = [Package("app", "app.exe", url: "https://aka.ms/app")];
        await RunAsync(catalog, InstallMode.OnlineOnly, new StubAuthenticode(trusted: true));
        _adapter.InstalledContent.Clear();

        var report = new PreFlightCheckService(new StubEnvironment()).Evaluate(catalog, ["app"], Settings(), InstallMode.OfflineOnly);
        await RunAsync(catalog, InstallMode.OfflineOnly, new StubAuthenticode(trusted: true));

        Assert.Contains(report.Items, i => i.CheckName == "SourceAvailability" && i.Passed);
        Assert.Equal("https://aka.ms/app", _adapter.InstalledContent["app"]);
    }

    // ==================== 3. OFFLINE MODE STAYS OFFLINE ====================

    [Theory]
    [InlineData(InstallMode.OfflineOnly, true)]
    [InlineData(InstallMode.HybridOfflineFirst, false)]
    public async Task WinGetOnlyPackage_IsNotInstalled_WhenOnlineSourcesAreNotAllowed(InstallMode mode, bool allowOnlineFallback)
    {
        var package = new PackageDefinition
        {
            Id = "winget-only",
            DisplayName = "WinGet Only",
            InstallerType = InstallerType.WinGet,
            Scope = InstallScope.PerUser,
            RequiresElevation = false,
            Source = new PackageSource { WingetId = "Vendor.App", OfflineSupported = false, OnlineSupported = true }
        };

        var summary = await RunAsync([package], mode, new StubAuthenticode(trusted: true), s => s.AllowOnlineFallback = allowOnlineFallback);

        Assert.Equal(ErrorCategory.SourceNotFound, summary.Outcomes.Single().ErrorCategory);
        Assert.Empty(_adapter.InstalledContent);
    }

    [Fact]
    public async Task WinGetAdapter_RefusesToRunInOfflineOnlyMode()
    {
        var runner = new CountingRunner();
        var package = new PackageDefinition { Id = "app", Source = new PackageSource { WingetId = "Vendor.App" } };

        var outcome = await new WinGetInstallerAdapter(runner).InstallAsync(package, string.Empty, InstallMode.OfflineOnly);

        Assert.Equal(InstallStatus.Failed, outcome.Status);
        Assert.Equal(0, runner.Calls);
    }

    [Theory]
    [InlineData(0x80072EE7, ErrorCategory.NetworkInterrupted)]
    [InlineData(0x8A150008, ErrorCategory.NetworkInterrupted)]
    [InlineData(0x8A150010, ErrorCategory.InstallerError)]
    public async Task WinGetAdapter_SeparatesNetworkFailuresFromInstallerFailures(uint exitCode, ErrorCategory expected)
    {
        var package = new PackageDefinition { Id = "app", Source = new PackageSource { WingetId = "Vendor.App" } };

        var outcome = await new WinGetInstallerAdapter(new CountingRunner(unchecked((int)exitCode))).InstallAsync(package, string.Empty, InstallMode.OnlineOnly);

        Assert.Equal(InstallStatus.Failed, outcome.Status);
        Assert.Equal(expected, outcome.ErrorCategory);
    }

    [Theory]
    [InlineData(0x8A150061, InstallStatus.SkippedAlreadyInstalled)]
    [InlineData(0x8A15002B, InstallStatus.SkippedAlreadyInstalled)]
    [InlineData(0x8A15010D, InstallStatus.SkippedAlreadyInstalled)]
    [InlineData(0x8A15010E, InstallStatus.SkippedAlreadyInstalled)]
    [InlineData(0x8A150109, InstallStatus.SucceededRebootRequired)]
    [InlineData(0x8A15010B, InstallStatus.SucceededRebootRequired)]
    public async Task WinGetAdapter_ReportsInstalledAndRestartCodesTruthfully(uint exitCode, InstallStatus expected)
    {
        var package = new PackageDefinition { Id = "app", Source = new PackageSource { WingetId = "Vendor.App" } };

        var outcome = await new WinGetInstallerAdapter(new CountingRunner(unchecked((int)exitCode))).InstallAsync(package, string.Empty, InstallMode.OnlineOnly);

        Assert.Equal(expected, outcome.Status);
        Assert.True(outcome.VerificationPassed);
    }

    // ==================== 4. LEFTOVER, LOCKED AND REPLACED FILES ====================

    [Fact]
    public async Task UnverifiableFileLeftInTheCache_DoesNotBlockWinGet()
    {
        await File.WriteAllTextAsync(Path.Combine(_cacheDir, "app.msi"), "left by an earlier version");

        var summary = await RunAsync(
            [Package("app", "app.msi", url: "https://vendor.example/app.msi", wingetId: "Vendor.App")],
            InstallMode.HybridOfflineFirst,
            new StubAuthenticode(trusted: false));

        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal(InstallerType.WinGet, _adapter.InstalledTypes["app"]);
    }

    [Fact]
    public async Task RejectedDownload_LockedByAnotherProgram_StillFallsBackToWinGet()
    {
        var summary = await RunAsync(
            [Package("app", "app.msi", url: "https://vendor.example/locked.msi", wingetId: "Vendor.App")],
            InstallMode.OnlineOnly,
            new StubAuthenticode(trusted: false));

        Assert.Equal(1, summary.SucceededCount);
    }

    [Fact]
    public async Task FileErrorWhilePreparingOnePackage_DoesNotAbortTheOthers()
    {
        var summary = await RunAsync(
            [Package("bad", "bad.exe", url: "https://vendor.example/throws.exe"), Package("good", "good.exe", url: "https://vendor.example/good.exe")],
            InstallMode.OnlineOnly,
            new StubAuthenticode(trusted: true));

        Assert.Equal(InstallStatus.Failed, summary.Outcomes.Single(o => o.PackageId == "bad").Status);
        Assert.Equal(InstallStatus.Succeeded, summary.Outcomes.Single(o => o.PackageId == "good").Status);
    }

    [Theory]
    [InlineData(false, "approved")]
    [InlineData(true, "https://vendor.example/new.msi")]
    public async Task UpdateDownload_ReplacesTheApprovedFile_OnlyWhenItIsTrusted(bool trusted, string expectedContent)
    {
        var target = Path.Combine(_cacheDir, "app.msi");
        await File.WriteAllTextAsync(target, "approved");

        var result = await ApprovedInstallerDownload.DownloadAsync(
            new UrlEchoDownloader(), new StubAuthenticode(trusted), new Uri("https://vendor.example/new.msi"), target, null, null, requireSignature: true);

        Assert.Equal(trusted, result.Succeeded);
        Assert.Equal(expectedContent, await File.ReadAllTextAsync(target));
        Assert.Single(Directory.GetFileSystemEntries(_cacheDir));
    }

    [Fact]
    public void PreFlight_DoesNotCallASharedFileReady_BeforeItsHashIsChecked()
    {
        File.WriteAllText(Path.Combine(_cacheDir, SharedName), "eight");
        PackageDefinition[] catalog = [Package("runtime-10", SharedName, sha256: Hash("ten")), Package("runtime-8", SharedName, sha256: Hash("eight"))];
        var settings = Settings();
        settings.Language = "en-US";

        var report = new PreFlightCheckService(new StubEnvironment()).Evaluate(catalog, ["runtime-10"], settings, InstallMode.OfflineOnly);

        Assert.DoesNotContain(report.Items, i => i.Message.Contains("Local installer ready", StringComparison.Ordinal));
        Assert.Contains(report.Items, i => i.Message.Contains("SHA-256", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ElevatedPackage_UsesWinGet_WhenOnlyTheWorkerWouldRejectTheDownload()
    {
        var executor = new RecordingExecutor();
        var package = Package("app", "app.msi", url: "https://vendor.example/app.msi", wingetId: "Vendor.App", elevated: true);

        await RunAsync(
            [package],
            InstallMode.OnlineOnly,
            new StubAuthenticode(trusted: false),
            s => { s.RequireSha256Verification = false; s.RequireAuthenticodeSignature = false; },
            executor);

        Assert.Equal(InstallerType.WinGet, Assert.Single(executor.Received).InstallerType);
    }

    [Fact]
    public async Task UnverifiableCachedFile_WithoutAnOnlineSource_ReportsTheRealReason()
    {
        await File.WriteAllTextAsync(Path.Combine(_cacheDir, "inhouse.exe"), "unsigned");

        var summary = await RunAsync([Package("inhouse", "inhouse.exe")], InstallMode.HybridOfflineFirst, new StubAuthenticode(trusted: false));

        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, summary.Outcomes.Single().ErrorCategory);
    }

    [Theory]
    [InlineData(InstallerType.ExeWixBurn)]
    [InlineData(InstallerType.ExeInnoSetup)]
    [InlineData(InstallerType.ExeNsis)]
    [InlineData(InstallerType.ExeCustom)]
    public void RestartStartedByTheInstaller_IsASuccess(InstallerType type) =>
        Assert.Equal(ExitCodeOutcome.SuccessRebootRequired, ExitCodeClassifier.Classify(new PackageDefinition { Id = "app", InstallerType = type, RebootRequiredExitCodes = [] }, 1641).Outcome);

    // ==================== INDEPENDENT SECURITY REVIEW ====================

    [Fact]
    public async Task ElevatedApp_VerifiesPerUserInstallers_EvenWhenTheUserEditableSettingsAreOff()
    {
        await File.WriteAllTextAsync(Path.Combine(_sourceDir, "app.exe"), "unsigned");

        var summary = await RunAsync(
            [Package("app", "app.exe")],
            InstallMode.OfflineOnly,
            new StubAuthenticode(trusted: false),
            s => { s.RequireSha256Verification = false; s.RequireAuthenticodeSignature = false; },
            elevatedApp: true);

        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, summary.Outcomes.Single().ErrorCategory);
        Assert.Empty(_adapter.InstalledContent);
    }

    [Theory]
    [InlineData("acme tool", "acme_tool")]
    [InlineData("acme", "acme")]
    public async Task StagedInstaller_NeverSharesAFolderWithAnotherStagedFile(string firstId, string secondId)
    {
        var library = Path.Combine(_sourceDir, "version.dll");
        var setup = Path.Combine(_sourceDir, "setup.exe");
        await File.WriteAllTextAsync(library, "rejected");
        await File.WriteAllTextAsync(setup, "signed");
        using var staging = new StagingManager(Guid.NewGuid(), Path.Combine(_tempDir, "staging"), enforceAdminOnlyAcl: false);

        await staging.StageFileAsync(library, firstId);
        var staged = await staging.StageFileAsync(setup, secondId);

        // A rejected DLL next to a signed installer would be loaded by it.
        Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(staged.StagedFilePath)!));
    }

    [Fact]
    public async Task ElevatedChildProcess_DoesNotInheritVariablesTheUserControls()
    {
        string[] planted = ["COR_RBTEST", "DOTNET_RBTEST", "NODE_RBTEST"];
        foreach (var name in planted) System.Environment.SetEnvironmentVariable(name, "planted");
        try
        {
            var powerShell = Path.Combine(System.Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var result = await new ProcessJobRunner(isElevated: true, createElevatedTemp: () => _cacheDir).RunAsync(new ProcessExecutionRequest(
                powerShell,
                ["-NoProfile", "-NonInteractive", "-Command", "Get-ChildItem env: | ForEach-Object { $_.Name + '=' + $_.Value }; 'MODULE=' + (Get-Command Add-AppxProvisionedPackage).Module.Path"],
                EnvironmentVariables: new Dictionary<string, string> { ["RB_MSIX_PATH"] = "kept" }));

            var lines = result.StandardOutput.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            string Value(string name) => lines.Single(l => l.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))[(name.Length + 1)..];
            var profile = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);

            Assert.DoesNotContain(lines, l => l.Contains("RBTEST", StringComparison.Ordinal));
            Assert.DoesNotContain(profile, Value("PSModulePath"), StringComparison.OrdinalIgnoreCase);
            // Never C:\\Windows\\Temp: every local account can write there.
            Assert.Equal(_cacheDir, Value("TEMP"));
            Assert.Equal(_cacheDir, Value("TMP"));
            Assert.DoesNotContain('%', Value("Path"));
            Assert.Contains(System.Environment.SystemDirectory, Value("Path"), StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(System.Environment.SystemDirectory, Value("MODULE"), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(profile, Value("USERPROFILE"), ignoreCase: true);
            Assert.Equal("kept", Value("RB_MSIX_PATH"));
        }
        finally
        {
            foreach (var name in planted) System.Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Theory]
    [InlineData("CN=Zoomify LLC, O=Zoomify LLC, C=US", "Zoom", false)]
    [InlineData("CN=Microsoft Tools Ltd, C=XX", "Microsoft", false)]
    [InlineData("CN=\"Google\"\" Evil\", C=XX", "Google", false)]
    [InlineData("CN=\"Zoom Video Communications, Inc.\", C=US", "zoom video communications, inc.", true)]
    public void PublisherMustMatchTheWholeSignerName(string subject, string expected, bool matches) =>
        Assert.Equal(matches, AuthenticodeVerifier.MatchesPublisherRdn(subject, expected));

    // ==================== TENTH-MAN REVIEW ====================

    [Theory]
    [InlineData("%windir%\\system32\\sdbinst.exe /S", "windir", System.Environment.SpecialFolder.Windows)]
    [InlineData("\"%ProgramFiles%\\App\\unins000.exe\" /S", "ProgramFiles", System.Environment.SpecialFolder.ProgramFiles)]
    public void UninstallCommand_IgnoresFolderVariablesTheUserOverrides(string command, string variable, System.Environment.SpecialFolder expected)
    {
        var original = System.Environment.GetEnvironmentVariable(variable);
        System.Environment.SetEnvironmentVariable(variable, _tempDir);
        try
        {
            var plan = UninstallCommandBuilder.Build(new InstalledApplicationRecord("App", "1", null, command, null, false, null, false));

            Assert.StartsWith(System.Environment.GetFolderPath(expected), plan!.FileName, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(variable, original);
        }
    }

    [Fact]
    public async Task ElevatedUninstall_RefusesAProgramThatStandardUsersCanReplace()
    {
        var uninstaller = Path.Combine(_sourceDir, "unins000.exe");
        await File.WriteAllTextAsync(uninstaller, "replaceable");
        var record = new InstalledApplicationRecord("App", "1", null, $"\"{uninstaller}\" /SILENT", null, false, null, IsPerUser: false);
        var runner = new CountingRunner();

        var outcome = await new SoftwareUninstallService(runner, allowPerUserRecords: false, _ => record).UninstallPackageAsync(Package("app", "app.exe"));

        Assert.Equal(ErrorCategory.SecurityPolicyViolation, outcome.ErrorCategory);
        Assert.Equal(0, runner.Calls);
    }

    [Fact]
    public void WindowsAndProgramFiles_AreNotReportedAsReplaceable()
    {
        Assert.False(ProtectedFolders.CanBeReplacedByStandardUsers(Path.Combine(System.Environment.SystemDirectory, "msiexec.exe")));
        Assert.True(ProtectedFolders.CanBeReplacedByStandardUsers(Path.Combine(_sourceDir, "missing.exe")));
        Assert.StartsWith(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), ProtectedFolders.Root, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MsiProperty_WithSpaces_ReachesWindowsInstaller()
    {
        var package = new PackageDefinition { Id = "app", InstallerType = InstallerType.Msi, TimeoutSeconds = 10, SilentArguments = ["/qn", @"INSTALLDIR=C:\Program Files\Example App\"] };

        var outcome = await new MsiInstallerAdapter(new ProcessJobRunner()).InstallAsync(package, Path.Combine(_tempDir, "does not exist.msi"), InstallMode.OfflineOnly);

        // 1619: Windows Installer understood the command line and only then missed the package.
        Assert.Equal(1619, outcome.ExitCode);
    }

    [Fact]
    public void MachineVariables_MayReferToOtherMachineVariables_ButNeverReplaceKnownFolders()
    {
        var result = ElevatedProcessEnvironment.Merge(
            [("Path", @"%JAVA_HOME%\bin;%SystemRoot%\x;%UNKNOWN%", true), ("JAVA_HOME", @"C:\Java", false), ("LITERAL", "%SystemRoot%", false), ("SystemRoot", @"C:\evil", false)],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["SystemRoot"] = @"C:\Windows" });

        Assert.Equal(@"C:\Java\bin;C:\Windows\x;%UNKNOWN%", result["Path"]);
        Assert.Equal("%SystemRoot%", result["LITERAL"]);
        Assert.Equal(@"C:\Windows", result["SystemRoot"]);
    }

    // ==================== CATALOG PUBLISHERS ====================

    [Fact]
    public void CatalogPublisher_ReachesThePackage()
    {
        var file = Path.Combine(_tempDir, "catalog.json");
        File.WriteAllText(file, """{"entries":[{"wingetId":"Vendor.App","displayName":"App","vendor":"Vendor","version":"1","category":"c","sourceLabel":"s","officialDownloadUrl":"https://vendor.example/app.exe","expectedPublisher":"Vendor, Inc."}]}""");

        var package = WinGetCatalogSearchService.ToPackageDefinition(WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(file).Single());

        Assert.Equal("Vendor, Inc.", package.Source.ExpectedPublisher);
    }

    [Theory]
    [InlineData(true, InstallerType.WinGet)]
    [InlineData(false, null)]
    public async Task DownloadWithDataBehindItsSignature_GoesToWinGet_WhichChecksTheWholeFile(bool wingetEnabled, InstallerType? installed)
    {
        var package = Package("app", "app.exe", url: "https://vendor.example/app.exe", wingetId: "Vendor.App", publisher: "Vendor");

        await RunAsync([package], InstallMode.OnlineOnly, new DataBehindSignature(), s => s.EnableWinGetFallback = wingetEnabled);

        Assert.Equal(installed, _adapter.InstalledTypes.TryGetValue("app", out var type) ? type : null);
    }

    [Fact]
    public async Task CachedFileWithDataBehindItsSignature_DoesNotBlockWinGet()
    {
        var package = Package("app", "app.exe", url: "https://vendor.example/app.exe", wingetId: "Vendor.App", publisher: "Vendor");
        var cached = Path.Combine(InstallerSourceLayout.GetPackageCacheDirectory(_cacheDir, "app"), "app.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
        await File.WriteAllTextAsync(cached, "from an older version");

        await RunAsync([package], InstallMode.HybridOfflineFirst, new DataBehindSignature());

        Assert.Equal(InstallerType.WinGet, _adapter.InstalledTypes["app"]);
    }

    [Fact]
    public async Task PinnedHash_CoversTheWholeFile_SoDataBehindTheSignatureIsAllowed()
    {
        const string url = "https://vendor.example/app.exe";
        var package = Package("app", "app.exe", sha256: Hash(url), url: url, publisher: "Vendor");

        await RunAsync([package], InstallMode.OnlineOnly, new DataBehindSignature());

        Assert.Equal(InstallerType.ExeCustom, _adapter.InstalledTypes["app"]);
    }

    [Fact]
    public void EveryDirectDownload_HasAPublisher_UnlessItsVendorDoesNotSign()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "RolloutBay.sln"))) root = root.Parent!;
        var catalog = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(Path.Combine(root.FullName, "catalog", "online-office-catalog.json"));
        var direct = catalog.Where(e => e.OfficialDownloadUrl is not null).ToList();

        // Checked against the real files on 2026-12-26. A publisher here would block the switch to WinGet.
        Assert.Equal(["7zip.7zip", "ShareX.ShareX"], direct.Where(e => e.ExpectedPublisher is null).Select(e => e.WingetId).Order(StringComparer.Ordinal));
        // Its file carries data behind the signature (S26), so only WinGet can check it.
        Assert.DoesNotContain(direct, e => e.WingetId == "Opera.Opera");
        // Started without its configuration, the Office setup reports success and installs nothing.
        Assert.DoesNotContain(direct, e => e.WingetId == "Microsoft.Office");
        // Certificates of many unrelated people share this organisation name.
        Assert.DoesNotContain(direct, e => e.ExpectedPublisher == "Open Source Developer");
        // The built-in copy is used when the file is missing and must not be weaker.
        var publishers = direct.ToDictionary(e => e.WingetId, e => e.ExpectedPublisher);
        Assert.All(
            WinGetCatalogSearchService.GetCuratedOfficeDatabase().Where(e => e.OfficialDownloadUrl is not null),
            e => Assert.Equal(publishers[e.WingetId], e.ExpectedPublisher));
        var patterns = catalog.ToDictionary(e => e.WingetId, e => e.DetectionDisplayName);
        Assert.All(WinGetCatalogSearchService.GetCuratedOfficeDatabase(), e => Assert.Equal(patterns[e.WingetId], e.DetectionDisplayName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnreadableNetworkFile_FallsBackToTheCopyFromAnEarlierInstallation(bool hasCopy)
    {
        var package = Package("app", "app.exe");
        var source = Path.Combine(_sourceDir, "app.exe");
        await File.WriteAllTextAsync(source, "share");
        if (hasCopy)
        {
            var cache = Directory.CreateDirectory(InstallerSourceLayout.GetPackageCacheDirectory(_cacheDir, package.Id)).FullName;
            await File.WriteAllTextAsync(Path.Combine(cache, "app.exe"), "earlier copy");
        }

        // A file that nobody else may open behaves like a share that is lost while it is read.
        await using var locked = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None);
        var summary = await RunAsync([package], InstallMode.OfflineOnly, new StubAuthenticode(trusted: true));

        Assert.Equal(hasCopy ? "earlier copy" : null, _adapter.InstalledContent.GetValueOrDefault("app"));
        Assert.Equal(hasCopy ? ErrorCategory.None : ErrorCategory.NetworkInterrupted, summary.Outcomes.Single().ErrorCategory);
    }

    [Fact]
    public async Task UnreadableNetworkFile_IsReportedEvenWhenTheEarlierCopyIsOutdated()
    {
        var package = Package("app", "app.exe", sha256: Hash("share"));
        var source = Path.Combine(_sourceDir, "app.exe");
        await File.WriteAllTextAsync(source, "share");
        var cache = Directory.CreateDirectory(InstallerSourceLayout.GetPackageCacheDirectory(_cacheDir, package.Id)).FullName;
        await File.WriteAllTextAsync(Path.Combine(cache, "app.exe"), "outdated copy");

        await using var locked = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.None);
        var summary = await RunAsync([package], InstallMode.OfflineOnly, new StubAuthenticode(trusted: true));

        Assert.Empty(_adapter.InstalledContent);
        Assert.Equal(ErrorCategory.NetworkInterrupted, summary.Outcomes.Single().ErrorCategory);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OutdatedCopy_WhileTheShareIsOff_LeavesTheOnlineSourceUsable(bool online)
    {
        const string Url = "https://example.com/app.exe";
        var package = Package("app", "app.exe", sha256: Hash(Url), url: Url);
        var cache = Directory.CreateDirectory(InstallerSourceLayout.GetPackageCacheDirectory(_cacheDir, package.Id)).FullName;
        await File.WriteAllTextAsync(Path.Combine(cache, "app.exe"), "outdated copy");

        var summary = await RunAsync([package], online ? InstallMode.HybridOfflineFirst : InstallMode.OfflineOnly, new StubAuthenticode(trusted: true));

        Assert.Equal(online ? Url : null, _adapter.InstalledContent.GetValueOrDefault("app"));
        Assert.Equal(online ? ErrorCategory.None : ErrorCategory.IntegrityVerificationFailed, summary.Outcomes.Single().ErrorCategory);
    }

    // ==================== HELPERS ====================

    private static string Hash(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static PackageDefinition Package(string id, string relativePath, string? sha256 = null, string? url = null, string? wingetId = null, string? publisher = null, bool elevated = false) => new()
    {
        Id = id,
        DisplayName = id,
        InstallerType = InstallerType.ExeCustom,
        Scope = elevated ? InstallScope.PerMachine : InstallScope.PerUser,
        RequiresElevation = elevated,
        Source = new PackageSource
        {
            RelativePath = relativePath,
            Sha256 = sha256,
            WingetId = wingetId,
            ExpectedPublisher = publisher,
            OfficialDownloadUrl = url,
            OfflineSupported = true,
            OnlineSupported = url is not null
        }
    };

    private AppSettings Settings() => new()
    {
        LocalCacheDirectory = _cacheDir,
        SourceLocations = [new SourceLocationConfig { Name = "Local", Path = _sourceDir }]
    };

    private async Task<InstallSessionSummary> RunAsync(
        IReadOnlyList<PackageDefinition> catalog,
        InstallMode mode,
        IAuthenticodeVerifier authenticode,
        Action<AppSettings>? configure = null,
        IPrivilegeExecutor? executor = null,
        bool elevatedApp = false)
    {
        var settings = Settings();
        configure?.Invoke(settings);
        using var logger = new RolloutBay.Infrastructure.Diagnostics.JsonlStructuredLogger(Path.Combine(_tempDir, "logs"));
        var orchestrator = new DeploymentOrchestrator(
            new StubEnvironment(elevatedApp),
            new NothingInstalled(),
            new SourceSyncService(),
            new UrlEchoDownloader(),
            executor ?? new NoElevation(),
            new Sha256IntegrityVerifier(),
            authenticode,
            sid => new StagingManager(sid, Path.Combine(_tempDir, "staging"), enforceAdminOnlyAcl: false),
            _ => _adapter,
            logger);
        return await orchestrator.ExecuteSessionAsync(catalog, catalog.Select(p => p.Id).ToList(), settings, mode);
    }

    private sealed class RecordingAdapter : IInstallerAdapter
    {
        public Dictionary<string, string> InstalledContent { get; } = [];

        public Dictionary<string, InstallerType> InstalledTypes { get; } = [];

        public bool CanHandle(InstallerType installerType) => true;

        public Task<InstallOutcome> InstallAsync(PackageDefinition package, string verifiedFilePath, InstallMode mode, CancellationToken cancellationToken = default)
        {
            InstalledContent[package.Id] = verifiedFilePath.Length == 0 ? string.Empty : File.ReadAllText(verifiedFilePath);
            InstalledTypes[package.Id] = package.InstallerType;
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new InstallOutcome(package.Id, package.DisplayName, package.Version, InstallStatus.Succeeded, mode, 0, ErrorCategory.None, "OK", true, now, now));
        }
    }

    /// <summary>Writes the requested URL as file content so tests can tell which download was installed.</summary>
    private sealed class UrlEchoDownloader : ISecureHttpDownloader
    {
        public static FileStream? LockedFile { get; set; }

        public bool IsAllowedUrl(Uri url) => true;

        public async Task<DownloadResult> DownloadAsync(Uri url, string destinationFilePath, string? expectedSha256Hex = null, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFilePath)!);
            if (url.AbsoluteUri.Contains("throws", StringComparison.Ordinal)) throw new IOException("disk error");
            await File.WriteAllTextAsync(destinationFilePath, url.AbsoluteUri, cancellationToken);
            if (url.AbsoluteUri.Contains("locked", StringComparison.Ordinal)) LockedFile = File.Open(destinationFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return new DownloadResult(true, destinationFilePath, Hash(url.AbsoluteUri), 1, ErrorCategory.None, "OK");
        }
    }

    private sealed class StubAuthenticode(bool trusted) : IAuthenticodeVerifier
    {
        public AuthenticodeVerificationResult VerifyFile(string filePath, string? expectedPublisher = null) =>
            new(trusted, trusted ? 0 : -1, null, trusted, trusted ? "Trusted" : "Authenticode signature verification failed");
    }

    private sealed class DataBehindSignature : IAuthenticodeVerifier
    {
        public AuthenticodeVerificationResult VerifyFile(string filePath, string? expectedPublisher = null) =>
            new(false, 0, null, true, "Data after the signature", HasDataAfterSignature: true);
    }

    private sealed class StubEnvironment(bool elevated = false) : ISystemEnvironmentProvider
    {
        public SystemEnvironmentSnapshot GetEnvironment() => new("PC", @"CORP\user", "Windows 11", new Version(10, 0, 22631), "x64", elevated);
    }

    private sealed class NothingInstalled : IInstalledSoftwareDetector
    {
        public SoftwareDetectionResult Detect(DetectionRule rule) => new(false, null, "Not installed");
    }

    private sealed class NoElevation : IPrivilegeExecutor
    {
        public Task<IReadOnlyList<InstallOutcome>> ExecuteElevatedBatchAsync(Guid sessionId, IReadOnlyList<PackageDefinition> orderedPackages, IReadOnlyDictionary<string, string> verifiedPackagePaths, InstallMode mode, IProgress<InstallOutcome>? progress = null, IProgress<InstallActivity>? activity = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not expected.");
    }

    private sealed class RecordingExecutor : IPrivilegeExecutor
    {
        public List<PackageDefinition> Received { get; } = [];

        public Task<IReadOnlyList<InstallOutcome>> ExecuteElevatedBatchAsync(Guid sessionId, IReadOnlyList<PackageDefinition> orderedPackages, IReadOnlyDictionary<string, string> verifiedPackagePaths, InstallMode mode, IProgress<InstallOutcome>? progress = null, IProgress<InstallActivity>? activity = null, CancellationToken cancellationToken = default)
        {
            Received.AddRange(orderedPackages);
            return Task.FromResult<IReadOnlyList<InstallOutcome>>([]);
        }
    }

    private sealed class CountingRunner(int exitCode = 0) : IProcessRunner
    {
        public int Calls { get; private set; }

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ProcessExecutionResult(exitCode, false, string.Empty, string.Empty, TimeSpan.Zero));
        }
    }
}
