using System.IO.Compression;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

/// <summary>MSIX apps leave no classic uninstall entry. Every case here was seen in a real installation in Windows Sandbox.</summary>
public sealed class AppxPackageTests
{
    private const string NanaZipFamily = "40174mourinaruto.nanazip_gnj4mf6z9tkrc";
    private const string NanaZipBundle = "40174MouriNaruto.NanaZip_7.0.1935.0_neutral_~_gnj4mf6z9tkrc";
    private const string NanaZipApp = "40174MouriNaruto.NanaZip_7.0.1935.0_x64__gnj4mf6z9tkrc";

    // ==================== 1. FINDING ====================

    [Fact]
    public void ProvisionedBundle_IsAMachineWideInstallation()
    {
        var record = AppxPackageFinder.Find(NanaZipFamily, null, new FakeInventory(provisioned: [NanaZipBundle]));

        Assert.NotNull(record);
        Assert.False(record.IsPerUser);
        Assert.Equal(NanaZipBundle, record.AppxPackageFullName);
        Assert.Equal("7.0.1935.0", record.DisplayVersion);
    }

    [Fact]
    public void PackageOfTheCurrentUserOnly_IsAPerUserInstallation()
    {
        var record = AppxPackageFinder.Find(NanaZipFamily, null, new FakeInventory(currentUser: [NanaZipApp]));

        Assert.NotNull(record);
        Assert.True(record.IsPerUser);
        Assert.Equal(NanaZipApp, record.AppxPackageFullName);
    }

    [Fact]
    public void ProvisionedAndRegistered_IsRemovedForAllUsersButShowsTheVersionInUse()
    {
        // Bundles may count differently: Windows Terminal 1.25 is provisioned as 3001.25.
        var record = AppxPackageFinder.Find(
            "Microsoft.WindowsTerminal_8wekyb3d8bbwe",
            null,
            new FakeInventory(
                currentUser: ["Microsoft.WindowsTerminal_1.25.3551.0_x64__8wekyb3d8bbwe"],
                provisioned: ["Microsoft.WindowsTerminal_3001.25.3551.0_neutral_~_8wekyb3d8bbwe"]));

        Assert.NotNull(record);
        Assert.False(record.IsPerUser);
        Assert.Equal("1.25.3551.0", record.DisplayVersion);
        Assert.Equal("Microsoft.WindowsTerminal_3001.25.3551.0_neutral_~_8wekyb3d8bbwe", record.AppxPackageFullName);
    }

    [Theory]
    [InlineData("40174mourinaruto.nanazip_aaaaaaaaaaaaa")]
    [InlineData("40174mourinaruto.nana_gnj4mf6z9tkrc")]
    public void ExactFamily_NeverMatchesAnotherPublisherOrProduct(string family) =>
        Assert.Null(AppxPackageFinder.Find(family, null, new FakeInventory([NanaZipApp], [NanaZipBundle])));

    [Fact]
    public void NamePattern_FindsTheFamilyByItsBeginning()
    {
        var inventory = new FakeInventory(currentUser: ["MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe"]);

        Assert.NotNull(AppxPackageFinder.Find("MSTeams*", null, inventory));
        Assert.Null(AppxPackageFinder.Find("Teams*", null, inventory));
        Assert.Null(AppxPackageFinder.Find("*", null, inventory));
    }

    [Fact]
    public void OldPackage_DoesNotSatisfyTheMinimumVersion() =>
        Assert.Null(AppxPackageFinder.Find(NanaZipFamily, "8.0", new FakeInventory([NanaZipApp], [NanaZipBundle])));

    [Fact]
    public void WindowsInventory_ConfirmsWhatItLists()
    {
        if (!OperatingSystem.IsWindows()) return;
        var inventory = new WindowsAppxInventory();

        // The registry keeps names of removed packages. Only what Windows confirms may count as installed.
        var family = inventory.GetKnownFamilies().FirstOrDefault(f => inventory.GetCurrentUserPackages(f).Count > 0);
        if (family is null) return;

        Assert.All(inventory.GetCurrentUserPackages(family), name => Assert.Equal(family, AppxPackageFinder.FamilyOf(name), ignoreCase: true));
        Assert.Empty(inventory.GetCurrentUserPackages("RolloutBay.DoesNotExist_8wekyb3d8bbwe"));
        Assert.Empty(inventory.GetCurrentUserPackages("not a family"));
    }

    // ==================== 2. REMOVING ====================

    [Fact]
    public void QuestionBeforeRemoving_NamesTheAppAsTheUserKnowsIt()
    {
        var package = new PackageDefinition { Id = "nanazip", DisplayName = "NanaZip" };

        // "40174MouriNaruto.NanaZip" tells the user nothing; the name of a classic app shows what was really found.
        Assert.Equal("NanaZip", Record(NanaZipBundle, isPerUser: false).NameForUser(package));
        Assert.Equal("NanaZip Classic", (Record(NanaZipBundle, isPerUser: false) with { DisplayName = "NanaZip Classic", AppxPackageFullName = null }).NameForUser(package));
    }

    [Fact]
    public void MachineWideApp_IsRemovedForAllUsersByAnAdministrator()
    {
        var plan = UninstallCommandBuilder.Build(Record(NanaZipBundle, isPerUser: false));

        Assert.NotNull(plan);
        Assert.True(plan.RequiresElevation);
        Assert.Contains($"-Package '{NanaZipBundle}' -AllUsers", plan.Arguments[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void PerUserApp_IsRemovedOnlyForThisUser()
    {
        var plan = UninstallCommandBuilder.Build(Record(NanaZipApp, isPerUser: true));

        Assert.NotNull(plan);
        Assert.False(plan.RequiresElevation);
        Assert.DoesNotContain("-AllUsers", plan.Arguments[^1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("App_1.0_x64__abc'; calc #")]
    [InlineData("App_1.0_x64__abc$(calc)")]
    [InlineData("App_1.0_x64__abc\u2019; calc")]
    public void ManipulatedPackageName_IsRefused(string fullName) =>
        Assert.Null(UninstallCommandBuilder.Build(Record(fullName, isPerUser: false)));

    [Theory]
    [InlineData("\"C:\\Program Files\\App\\unins000.exe\" /SILENT")]
    [InlineData("\"C:\\Program Files\\App\\unins000.exe\" /VERYSILENT /NORESTART")]
    public void InnoSetupUninstaller_ShowsNoWindowAndNeverRestartsWindows(string quietCommand)
    {
        // Inno Setup registers "/SILENT" itself; that alone may still show questions and may restart the computer.
        var plan = UninstallCommandBuilder.Build(new("App", "1", null, quietCommand, null, false, null, IsPerUser: false));

        Assert.Equal(["/NORESTART", "/SUPPRESSMSGBOXES", "/VERYSILENT"], plan!.Arguments.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Administrator_RemovesOnlyTheExactFamilyOfThePackage()
    {
        // A pattern such as "Microsoft.*" could otherwise pick any app of this computer.
        var pattern = await UninstallAsAdministratorAsync(new DetectionRule { Type = DetectionType.AppxPackageFamily, Target = "40174*" }, NanaZipBundle);
        var otherFamily = await UninstallAsAdministratorAsync(new DetectionRule { Target = "App*", AppxPackageFamily = "Manager_0pfjnqdp216hg" }, NanaZipBundle);
        var exact = await UninstallAsAdministratorAsync(new DetectionRule { Target = "App*", AppxPackageFamily = NanaZipFamily }, NanaZipBundle);

        Assert.Equal((ErrorCategory.SecurityPolicyViolation, 0), pattern);
        Assert.Equal((ErrorCategory.SecurityPolicyViolation, 0), otherFamily);
        Assert.Equal(1, exact.Runs);
    }

    [Theory]
    [InlineData("Microsoft.WindowsStore")]
    [InlineData("Microsoft.DesktopAppInstaller")]
    [InlineData("Microsoft.SecHealthUI")]
    public async Task PartsOfWindows_AreNeverRemoved(string name)
    {
        var rule = new DetectionRule { Type = DetectionType.AppxPackageFamily, Target = $"{name}_8wekyb3d8bbwe" };
        Assert.Equal((ErrorCategory.SecurityPolicyViolation, 0), await UninstallAsAdministratorAsync(rule, $"{name}_1.0.0.0_neutral_~_8wekyb3d8bbwe"));
    }

    [Fact]
    public void CopyInTheAdministratorsProfile_IsNoMachineWideInstallation()
    {
        var machine = MachinePackage();
        var user = new PackageDefinition { Id = "app", Scope = InstallScope.PerUser };

        Assert.True(InstalledSoftwareDetector.IsMissingForOtherUsers(machine, Record(NanaZipApp, isPerUser: true)));
        Assert.False(InstalledSoftwareDetector.IsMissingForOtherUsers(machine, Record(NanaZipBundle, isPerUser: false)));
        Assert.False(InstalledSoftwareDetector.IsMissingForOtherUsers(user, Record(NanaZipApp, isPerUser: true)));
        Assert.False(InstalledSoftwareDetector.IsMissingForOtherUsers(machine, null));
    }

    // ==================== 3. CATALOG ====================

    [Fact]
    public void CatalogEntryWithFamily_KeepsTheNameRuleAndAddsTheFamily()
    {
        var package = WinGetCatalogSearchService.ToPackageDefinition(Entry("M2Team.NanaZip"));

        Assert.Equal(DetectionType.RegistryUninstall, package.Detection!.Type);
        Assert.Equal(NanaZipFamily, package.Detection.AppxPackageFamily, ignoreCase: true);
    }

    [Theory]
    [InlineData("9NKSQGP7F2NH", "5319275A.WhatsAppDesktop_cv1g1gvanyjgm")]
    [InlineData("Microsoft.Teams", "MSTeams_8wekyb3d8bbwe")]
    public void StoreAndMsixEntries_AreFoundByTheirExactFamily(string wingetId, string family)
    {
        var detection = WinGetCatalogSearchService.ToPackageDefinition(Entry(wingetId)).Detection!;

        Assert.Equal(DetectionType.AppxPackageFamily, detection.Type);
        Assert.Equal(family, detection.Target, ignoreCase: true);
    }

    [Fact]
    public void EveryFamilyInTheCatalog_IsWellFormedAndUsedOnce()
    {
        var families = Catalog().Where(e => e.AppxPackageFamily is not null).Select(e => e.AppxPackageFamily!).ToList();

        Assert.True(families.Count >= 15);
        Assert.All(families, f => Assert.True(AppxPackageFinder.IsFamilyName(f), f));
        Assert.Equal(families.Count, families.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void BuiltInCopy_HasTheSameFamilies()
    {
        var families = Catalog().ToDictionary(e => e.WingetId, e => e.AppxPackageFamily);
        Assert.All(WinGetCatalogSearchService.GetCuratedOfficeDatabase(), e => Assert.Equal(families[e.WingetId], e.AppxPackageFamily));
    }

    [Fact]
    public void PackagesSavedByAnEarlierVersion_GetTheirFamily()
    {
        PackageDefinition Saved(string wingetId) => new() { Id = wingetId, Source = new PackageSource { WingetId = wingetId }, Detection = new DetectionRule { Target = "X*" } };
        var nanaZip = Saved("m2team.nanazip");
        var unknown = Saved("Vendor.Unknown");

        WinGetCatalogSearchService.AddMissingPackageFamilies([nanaZip, unknown, new PackageDefinition { Id = "local" }], Catalog());

        Assert.Equal(NanaZipFamily, nanaZip.Detection!.AppxPackageFamily, ignoreCase: true);
        Assert.Null(unknown.Detection!.AppxPackageFamily);
    }

    // ==================== 4. LOCAL MSIX FILES ====================

    [Theory]
    [InlineData("AppxManifest.xml", "Package")]
    [InlineData("AppxMetadata/AppxBundleManifest.xml", "Bundle")]
    public void PackageFile_TellsItsFamily(string manifestPath, string root)
    {
        var path = WritePackage(manifestPath, $"<{root} xmlns=\"urn:test\"><Identity Name=\"Microsoft.WindowsTerminal\" Publisher=\"CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US\" Version=\"1.0.0.0\" /></{root}>");
        try
        {
            Assert.Equal("Microsoft.WindowsTerminal_8wekyb3d8bbwe", AppxManifestReader.TryReadFamily(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("<!DOCTYPE x [<!ENTITY a \"b\">]><Package><Identity Name=\"A.B\" Publisher=\"CN=&a;\" /></Package>")]
    [InlineData("<Package><Identity Name=\"A'; calc\" Publisher=\"CN=A\" /></Package>")]
    [InlineData("<Package />")]
    [InlineData("not xml")]
    public void DamagedOrHostilePackageFile_HasNoFamily(string manifest)
    {
        var path = WritePackage("AppxManifest.xml", manifest);
        try
        {
            Assert.Null(AppxManifestReader.TryReadFamily(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Manifest_NamesTheComponentsThatTheAppNeeds()
    {
        const string manifest = """
            <Package xmlns="urn:test"><Identity Name="A.B" Publisher="CN=A" /><Dependencies>
              <TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.17763.0" />
              <PackageDependency Name="Microsoft.WindowsAppRuntime.2" MinVersion="2.3.1.0" Publisher="CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US" />
              <PackageDependency Name="Optional.One" MinVersion="1.0.0.0" Publisher="CN=A" Optional="true" />
            </Dependencies></Package>
            """;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(manifest));

        var component = Assert.Single(AppxManifestReader.ReadComponents(stream));

        Assert.Equal(new AppxComponent("Microsoft.WindowsAppRuntime.2", "Microsoft.WindowsAppRuntime.2_8wekyb3d8bbwe", "2.3.1.0"), component);
    }

    [Fact]
    public async Task ComponentThatWindowsHas_IsNeverReportedMissing()
    {
        if (!OperatingSystem.IsWindows()) return;
        var inventory = new WindowsAppxInventory();
        var alarms = inventory.GetKnownFamilies().SelectMany(inventory.GetCurrentUserPackages).Distinct()
            .SelectMany(app => inventory.GetMissingComponents(app).Select(component => (App: app, Component: component)))
            .ToList();

        // A false alarm would remove a working app. Some computers have apps that really miss a component, for example the
        // build computers of GitHub, so Windows is asked in a second, independent way.
        var windows = await AskWindowsForPackages();
        Assert.NotEmpty(windows);
        var falseAlarms = new List<string>();
        foreach (var (app, component) in alarms)
        {
            var known = windows.SingleOrDefault(p => p.FullName == app);
            var installed = windows.Where(p => p.FullName.Split('_')[0] == component).Select(p => p.FullName.Split('_')[1]).ToList();
            using var manifest = known is null ? null : File.OpenRead(Path.Combine(known.Folder, "AppxManifest.xml"));
            var needed = manifest is null ? null : AppxManifestReader.ReadComponents(manifest).Single(c => c.Name == component).MinVersion;
            if (known is null || known.Components.Contains(component)
                || installed.Any(v => needed is null || Version.Parse(v) >= Version.Parse(needed)))
            {
                falseAlarms.Add($"{app} needs {component} {needed}; Windows: status {known?.Status ?? "unknown app"}, "
                    + $"lists [{string.Join(", ", known?.Components ?? [])}], installed versions [{string.Join(", ", installed)}]");
            }
        }

        Assert.True(falseAlarms.Count == 0, string.Join("\n", falseAlarms));
    }

    private sealed record WindowsPackage(string FullName, string Status, string Folder, string[] Components);

    private static async Task<List<WindowsPackage>> AskWindowsForPackages()
    {
        const string script = "[Console]::OutputEncoding = [Text.Encoding]::UTF8; Get-AppxPackage | ForEach-Object { "
            + "$_.PackageFullName, $_.Status, $_.InstallLocation, ($_.Dependencies.Name -join ';') -join '|' }";
        var start = new System.Diagnostics.ProcessStartInfo(
            Path.Combine(System.Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-Command", script])
        {
            RedirectStandardOutput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            CreateNoWindow = true
        };
        // PowerShell 7 hands down its own module folders, which do not fit Windows PowerShell.
        start.Environment.Remove("PSModulePath");
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('|'))
            .Select(p => new WindowsPackage(p[0], p[1], p[2], p[3].Split(';', StringSplitOptions.RemoveEmptyEntries)))
            .ToList();
    }

    // ==================== 5. WINGET DEPENDENCIES ====================

    [Theory]
    [InlineData(0x8A150104)]
    [InlineData(0x8A150110)]
    public async Task DependencyWithoutMachineInstaller_IsInstalledFirstAndTheAppThenForAllUsers(uint firstExitCode)
    {
        var runner = new QueueRunner(unchecked((int)firstExitCode), 0, 0);

        var outcome = await new WinGetInstallerAdapter(runner).InstallAsync(MachinePackage(), string.Empty, InstallMode.OnlineOnly);

        Assert.Equal(InstallStatus.Succeeded, outcome.Status);
        Assert.Equal(3, runner.Requests.Count);
        Assert.DoesNotContain("--scope", runner.Requests[1].Arguments);
        Assert.Contains("machine", runner.Requests[2].Arguments);
        Assert.Contains("--skip-dependencies", runner.Requests[2].Arguments);
        Assert.All(runner.Requests, r => Assert.Equal(["--source", "winget"], r.Arguments.SkipWhile(a => a != "--source").Take(2)));
    }

    [Fact]
    public async Task AppThatTheAdministratorAlreadyHas_IsStillInstalledForAllUsers()
    {
        var runner = new QueueRunner(unchecked((int)0x8A150104), unchecked((int)0x8A15002B), 0);

        var outcome = await new WinGetInstallerAdapter(runner).InstallAsync(MachinePackage(), string.Empty, InstallMode.OnlineOnly);

        Assert.Equal(InstallStatus.Succeeded, outcome.Status);
        Assert.Contains("machine", runner.Requests[2].Arguments);
    }

    [Fact]
    public async Task AlreadyInstalledAfterTheRetry_IsLeftToTheCheckAfterInstallation()
    {
        // The retry itself put a copy into the administrator's profile, so WinGet's answer proves nothing.
        var runner = new QueueRunner(unchecked((int)0x8A150104), 0, unchecked((int)0x8A15002B));

        var outcome = await new WinGetInstallerAdapter(runner).InstallAsync(MachinePackage(), string.Empty, InstallMode.OnlineOnly);

        Assert.Equal(InstallStatus.Succeeded, outcome.Status);
    }

    [Fact]
    public async Task DependencyFailure_IsReported_WhenTheSecondTryFailsToo()
    {
        var runner = new QueueRunner(unchecked((int)0x8A150104), unchecked((int)0x8A150104));

        var outcome = await new WinGetInstallerAdapter(runner).InstallAsync(MachinePackage(), string.Empty, InstallMode.OnlineOnly);

        Assert.Equal(InstallStatus.Failed, outcome.Status);
        Assert.Equal(ErrorCategory.DependencyFailed, outcome.ErrorCategory);
        Assert.Equal(2, runner.Requests.Count);
    }

    [Fact]
    public async Task ClassicInstaller_IsNeverRepeatedWithoutScope()
    {
        // Without a scope an EXE could leave a second copy in the profile of the administrator.
        var runner = new QueueRunner(unchecked((int)0x8A150104));

        var outcome = await new WinGetInstallerAdapter(runner).InstallAsync(MachinePackage(appxFamily: null), string.Empty, InstallMode.OnlineOnly);

        Assert.Equal(ErrorCategory.DependencyFailed, outcome.ErrorCategory);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task OtherFailures_AreNotTriedAgainWithoutScope()
    {
        var runner = new QueueRunner(unchecked((int)0x8A150010));
        await new WinGetInstallerAdapter(runner).InstallAsync(MachinePackage(), string.Empty, InstallMode.OnlineOnly);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task AppThatWindowsCannotStart_IsRemovedAgainAndReported()
    {
        // 3CX needs a component that its WinGet manifest does not name. WinGet returns 0 and Windows even
        // lists the app in the Start menu, but it does not start.
        var pc = new BrokenAppComputer();

        var outcome = await pc.InstallAsync();

        Assert.Equal((InstallStatus.Failed, ErrorCategory.DependencyFailed), (outcome.Status, outcome.ErrorCategory));
        Assert.Contains("Microsoft.WindowsAppRuntime.2", outcome.Message, StringComparison.Ordinal);
        Assert.Contains("removed again", outcome.Message, StringComparison.Ordinal);
        Assert.Contains($"-Package '{NanaZipBundle}' -AllUsers", pc.Runner.Requests[1].Arguments[^1], StringComparison.Ordinal);
        Assert.False(pc.HasApp);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public async Task FailedRemoval_IsNotReportedAsRemoved(int exitCode, bool timedOut)
    {
        var pc = new BrokenAppComputer { RemovalResult = new(exitCode, timedOut, string.Empty, string.Empty, TimeSpan.Zero) };

        var outcome = await pc.InstallAsync();

        Assert.Equal(ErrorCategory.DependencyFailed, outcome.ErrorCategory);
        Assert.DoesNotContain("removed again", outcome.Message, StringComparison.Ordinal);
        Assert.Contains("could not be removed", outcome.Message, StringComparison.Ordinal);
        Assert.True(pc.HasApp);
    }

    [Fact]
    public async Task RemovalThatCannotStart_KeepsTheReason()
    {
        var pc = new BrokenAppComputer { RemovalError = new System.ComponentModel.Win32Exception(5) };

        var outcome = await pc.InstallAsync();

        Assert.Equal(ErrorCategory.DependencyFailed, outcome.ErrorCategory);
        Assert.Contains("could not be removed", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppThatSomeUserAlreadyHad_IsNeverRemoved()
    {
        // An older version or the copy of another user may have worked; removing it for all users would be a loss.
        var pc = new BrokenAppComputer { KnownBefore = true };

        var outcome = await pc.InstallAsync();

        Assert.Equal(ErrorCategory.DependencyFailed, outcome.ErrorCategory);
        Assert.Contains("already on this computer", outcome.Message, StringComparison.Ordinal);
        Assert.Single(pc.Runner.Requests);
        Assert.True(pc.HasApp);
    }

    [Fact]
    public async Task PartOfWindows_IsNotRemovedAfterAnInstallationEither()
    {
        // Nothing proves that the family in the request belongs to the WinGet ID in it.
        const string store = "Microsoft.WindowsStore_1.0.0.0_neutral_~_8wekyb3d8bbwe";
        var pc = new BrokenAppComputer { FullName = store };

        var outcome = await pc.InstallAsync("Microsoft.WindowsStore_8wekyb3d8bbwe");

        Assert.Equal(ErrorCategory.DependencyFailed, outcome.ErrorCategory);
        Assert.Single(pc.Runner.Requests);
        Assert.True(pc.HasApp);
    }

    [Fact]
    public async Task CancelledInstallation_LeavesNoUnusableApp()
    {
        // WinGet may already have put the app on the computer when the user stops it. The next run would call it installed.
        using var stop = new CancellationTokenSource();
        var pc = new BrokenAppComputer { CancelDuringInstall = stop };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pc.InstallAsync(cancellationToken: stop.Token));

        Assert.False(pc.HasApp);
        Assert.False(pc.RemovalToken.CanBeCanceled);
    }

    [Fact]
    public async Task StoppingWhileTheUnusableAppIsRemoved_DoesNotInterruptTheRemoval()
    {
        using var stop = new CancellationTokenSource();
        var pc = new BrokenAppComputer { CancelDuringRemoval = stop };

        await pc.InstallAsync(cancellationToken: stop.Token);

        Assert.False(pc.HasApp);
    }

    [Fact]
    public async Task AllAttempts_ShareOneTimeLimit()
    {
        var runner = new QueueRunner(unchecked((int)0x8A150104), 0, 0) { Duration = TimeSpan.FromSeconds(700) };

        await new WinGetInstallerAdapter(runner, appxInventory: new FakeInventory()).InstallAsync(MachinePackage(), string.Empty, InstallMode.OnlineOnly);

        Assert.Equal([7200, 6500, 5800], runner.Requests.Select(r => r.TimeoutSeconds));
    }

    [Theory]
    [InlineData(122, true)]
    [InlineData(1168, false)]
    [InlineData(5, true)]
    public void EntryOfARemovedPackage_DoesNotCountAsInstalled(int windowsAnswer, bool expected)
    {
        // Windows keeps the entry of the user after 3CX was removed for all users. Counted as installed, the next
        // attempt would leave the unusable app in place. Only "not found" (1168) proves that the package is gone.
        const string entry = "3CXDMCC.3CX_20.0.1284.0_x64__97f1hnz6y6tba";

        Assert.Equal(expected, AppxPackageFinder.IsAnyPresent("3CXDMCC.3CX_97f1hnz6y6tba", [entry], _ => windowsAnswer));
        Assert.False(AppxPackageFinder.IsAnyPresent(NanaZipFamily, [entry], _ => 122));
    }

    [Fact]
    public void WindowsInventory_KnowsThePackagesOfAllUsers()
    {
        if (!OperatingSystem.IsWindows()) return;
        var inventory = new WindowsAppxInventory();

        Assert.All(inventory.GetProvisionedPackages().Select(AppxPackageFinder.FamilyOf).OfType<string>(), f => Assert.True(inventory.MayBelongToAnyUser(f)));
        Assert.False(inventory.MayBelongToAnyUser("RolloutBay.DoesNotExist_8wekyb3d8bbwe"));
        Assert.True(inventory.MayBelongToAnyUser("not a family"), "An error is no proof that nobody has the app.");
    }

    [Fact]
    public async Task AppWithAllComponents_IsKept()
    {
        var runner = new QueueRunner(0);
        var adapter = new WinGetInstallerAdapter(runner, appxInventory: new FakeInventory([NanaZipApp], [NanaZipBundle]));

        Assert.Equal(InstallStatus.Succeeded, (await adapter.InstallAsync(MachinePackage(), string.Empty, InstallMode.OnlineOnly)).Status);
        Assert.Single(runner.Requests);
    }

    [Theory]
    [InlineData(300, 7200)]
    [InlineData(3600, 7200)]
    public async Task WinGet_GetsTimeForTheDownloadToo(int ofPackage, int expected)
    {
        // Microsoft 365 loads about 3 GB while it installs; at 1 MB/s that takes almost an hour.
        var runner = new QueueRunner(0);
        var package = new PackageDefinition { Id = "app", TimeoutSeconds = ofPackage, Source = new PackageSource { WingetId = "Vendor.App" } };

        await new WinGetInstallerAdapter(runner).InstallAsync(package, string.Empty, InstallMode.OnlineOnly);

        Assert.Equal(expected, runner.Requests[0].TimeoutSeconds);
    }

    [Theory]
    [InlineData(InstallerType.Msi, 300, 1800)]
    [InlineData(InstallerType.ExeCustom, 300, 1800)]
    [InlineData(InstallerType.ExeCustom, 3600, 3600)]
    public async Task SlowComputers_GetTimeToFinishAnInstallation(InstallerType type, int ofPackage, int expected)
    {
        // Chrome was stopped after 300 seconds on a Windows 10 that was installing its own updates.
        var runner = new QueueRunner(0);
        var package = new PackageDefinition { Id = "app", InstallerType = type, TimeoutSeconds = ofPackage, SilentArguments = ["/qn"] };
        IInstallerAdapter adapter = type == InstallerType.Msi ? new MsiInstallerAdapter(runner) : new ExeInstallerAdapter(runner);

        await adapter.InstallAsync(package, type == InstallerType.Msi ? @"C:\setup\app.msi" : @"C:\setup\app.exe", InstallMode.OfflineOnly);

        Assert.Equal(expected, runner.Requests[0].TimeoutSeconds);
    }

    [Theory]
    [InlineData(300, 1800)]
    [InlineData(3600, 3600)]
    public async Task SlowComputers_GetTimeToFinishARemoval(int ofPackage, int expected)
    {
        var runner = new QueueRunner(0);
        var record = new InstalledApplicationRecord("App", "1.0", null, "MsiExec.exe /X{23170F69-40C1-2702-2606-000001000000}", null, true, "{23170F69-40C1-2702-2606-000001000000}", false, null);

        await new SoftwareUninstallService(runner, allowPerUserRecords: false, _ => record)
            .UninstallPackageAsync(new PackageDefinition { Id = "app", TimeoutSeconds = ofPackage, Detection = new DetectionRule { Target = "App" } });

        Assert.Equal(expected, runner.Requests[0].TimeoutSeconds);
    }

    [Fact]
    public async Task SlowComputers_GetTimeToConfirmTheWinGetSource()
    {
        var runner = new QueueRunner(0);

        await RolloutBay.Infrastructure.Updates.WinGetSourceTrust.IsOfficialAsync(runner, @"C:\winget.exe");

        Assert.True(runner.Requests[0].TimeoutSeconds >= 180);
    }

    private static PackageDefinition MachinePackage(string? appxFamily = NanaZipFamily) => new() { Id = "app", Scope = InstallScope.PerMachine, Source = new PackageSource { WingetId = "Vendor.App" }, Detection = new DetectionRule { Target = "App*", AppxPackageFamily = appxFamily } };

    private static async Task<(ErrorCategory Error, int Runs)> UninstallAsAdministratorAsync(DetectionRule rule, string installed)
    {
        var runner = new QueueRunner(0);
        var service = new SoftwareUninstallService(runner, allowPerUserRecords: false, findInstalled: _ => Record(installed, isPerUser: false));
        var outcome = await service.UninstallPackageAsync(new PackageDefinition { Id = "app", Detection = rule });
        return (outcome.ErrorCategory, runner.Requests.Count);
    }

    private static InstalledApplicationRecord Record(string fullName, bool isPerUser) =>
        new("App", "1.0", null, null, null, false, null, isPerUser, fullName);

    private static OnlineCatalogEntry Entry(string wingetId) => Catalog().Single(e => e.WingetId == wingetId);

    private static IReadOnlyList<OnlineCatalogEntry> Catalog()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "RolloutBay.sln"))) root = root.Parent!;
        return WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(Path.Combine(root.FullName, "catalog", "online-office-catalog.json"));
    }

    private static string WritePackage(string manifestPath, string manifest)
    {
        var path = Path.Combine(Path.GetTempPath(), $"rb-{Guid.NewGuid():N}.msix");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry(manifestPath).Open());
        writer.Write(manifest);
        return path;
    }

    private sealed class FakeInventory(string[]? currentUser = null, string[]? provisioned = null, string[]? missing = null) : IAppxInventory
    {
        public bool MayBelongToAnyUser(string family) => GetCurrentUserPackages(family).Count > 0 || GetProvisionedPackages().Any(n => AppxPackageFinder.FamilyOf(n) == family);

        public IReadOnlyList<string> GetMissingComponents(string fullName) => missing ?? [];

        public IReadOnlyList<string> GetCurrentUserPackages(string family) =>
            (currentUser ?? []).Where(n => string.Equals(AppxPackageFinder.FamilyOf(n), family, StringComparison.OrdinalIgnoreCase)).ToList();

        public IReadOnlyList<string> GetProvisionedPackages() => provisioned ?? [];

        public IEnumerable<string> GetKnownFamilies() => (currentUser ?? []).Concat(provisioned ?? []).Select(n => AppxPackageFinder.FamilyOf(n)!);
    }

    private sealed class QueueRunner(params int[] exitCodes) : IProcessRunner
    {
        public List<ProcessExecutionRequest> Requests { get; } = [];
        public TimeSpan Duration { get; init; }

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ProcessExecutionResult(exitCodes[Requests.Count - 1], false, string.Empty, string.Empty, Duration));
        }
    }

    /// <summary>A computer on which the app gets installed without a component that it needs.</summary>
    private sealed class BrokenAppComputer : IAppxInventory
    {
        private static readonly ProcessExecutionResult Done = new(0, false, string.Empty, string.Empty, TimeSpan.Zero);

        public BrokenAppComputer() => Runner = new(this);

        public ComputerRunner Runner { get; }
        public string FullName { get; init; } = NanaZipBundle;
        public bool KnownBefore { get; init; }
        public ProcessExecutionResult RemovalResult { get; init; } = Done;
        public Exception? RemovalError { get; init; }
        public CancellationTokenSource? CancelDuringInstall { get; init; }
        public CancellationTokenSource? CancelDuringRemoval { get; init; }
        public CancellationToken RemovalToken { get; private set; }
        public bool HasApp { get; private set; }

        public Task<InstallOutcome> InstallAsync(string family = NanaZipFamily, CancellationToken cancellationToken = default) =>
            new WinGetInstallerAdapter(Runner, appxInventory: this).InstallAsync(MachinePackage(family), string.Empty, InstallMode.OnlineOnly, cancellationToken);

        public bool MayBelongToAnyUser(string family) => KnownBefore || HasApp;
        public IReadOnlyList<string> GetProvisionedPackages() => HasApp ? [FullName] : [];
        public IReadOnlyList<string> GetCurrentUserPackages(string family) => GetProvisionedPackages();
        public IReadOnlyList<string> GetMissingComponents(string fullName) => ["Microsoft.WindowsAppRuntime.2"];
        public IEnumerable<string> GetKnownFamilies() => [];

        public sealed class ComputerRunner(BrokenAppComputer pc) : IProcessRunner
        {
            public List<ProcessExecutionRequest> Requests { get; } = [];

            public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
            {
                Requests.Add(request);
                if (request.Arguments[0] == "install")
                {
                    pc.HasApp = true;
                    pc.CancelDuringInstall?.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                    return Task.FromResult(Done);
                }

                pc.RemovalToken = cancellationToken;
                pc.CancelDuringRemoval?.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                if (pc.RemovalError is not null) throw pc.RemovalError;
                if (pc.RemovalResult is { ExitCode: 0, TimedOut: false }) pc.HasApp = false;
                return Task.FromResult(pc.RemovalResult);
            }
        }
    }
}
