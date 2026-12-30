using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RolloutBay.Application.Catalog;
using RolloutBay.Application.Configuration;
using RolloutBay.Application.Localization;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Diagnostics;
using RolloutBay.Infrastructure.Environment;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

/// <summary>One group of tests for each confirmed finding of the security review of 27 December 2026.</summary>
public sealed class RedTeamFindingsTests : IDisposable
{
    private const string Passphrase = "Strong!Pass2026";
    private const string NewPassphrase = "Another!Pass2027";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), $"rb-findings-{Guid.NewGuid():N}");
    private readonly string _workspace;
    private readonly string _anchors;

    public RedTeamFindingsTests()
    {
        _workspace = Directory.CreateDirectory(Path.Combine(_temp, "ws")).FullName;
        _anchors = Path.Combine(_temp, "anchors");
    }

    public void Dispose()
    {
        foreach (var file in new DirectoryInfo(_temp).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            file.Attributes = FileAttributes.Normal;
        }

        Directory.Delete(_temp, recursive: true);
    }

    // ==================== R3: a bundle never replaces trusted packages silently ====================

    [Fact]
    public void BundleMerge_KeepsTheExistingPackage_AndNamesWhatDiffers()
    {
        var existing = Catalog(Package("app", "Trusted", new string('a', 64), "Trusted Ltd"), Package("same", "Same", null, null));
        var imported = Catalog(Package("APP", "Trusted", new string('b', 64), null), Package("same", "Renamed only", null, null), Package("new", "New", null, null));

        var merged = Merge(existing, imported);

        Assert.Equal(new string('a', 64), merged.MergedCatalog.Packages.Single(p => p.Id == "app").Source.Sha256);
        Assert.Equal((1, 0), (merged.AddedPackages, merged.UpdatedPackages));
        var difference = Assert.Single(merged.KeptDifferent);
        Assert.Equal("app", difference.PackageId);
        Assert.Equal(["Settings.BundleField.Hash", "Settings.BundleField.Publisher"], difference.Fields);
    }

    [Fact]
    public void BundleMerge_ReplacesOnlyTheConfirmedPackages()
    {
        var existing = Catalog(Package("one", "One", new string('a', 64), null), Package("two", "Two", new string('a', 64), null));
        var imported = Catalog(Package("one", "One", new string('b', 64), null), Package("two", "Two", new string('b', 64), null));

        var merged = Merge(existing, imported, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "one" });

        Assert.Equal(new string('b', 64), merged.MergedCatalog.Packages.Single(p => p.Id == "one").Source.Sha256);
        Assert.Equal(new string('a', 64), merged.MergedCatalog.Packages.Single(p => p.Id == "two").Source.Sha256);
        Assert.Equal(1, merged.UpdatedPackages);
        Assert.Equal("two", Assert.Single(merged.KeptDifferent).PackageId);
    }

    [Fact]
    public void BundleMerge_ReportsEveryFieldThatDecidesWhatRuns()
    {
        var plain = new PackageDefinition { Id = "app", DisplayName = "App", InstallerType = InstallerType.Msi };
        var different = new PackageDefinition
        {
            Id = "app",
            DisplayName = "App",
            InstallerType = InstallerType.WinGet,
            Scope = InstallScope.PerUser,
            SilentArguments = ["/x"],
            Prerequisites = ["other"],
            Source = new PackageSource { WingetId = "Evil.App", Sha256 = new string('b', 64), ExpectedPublisher = "Evil" },
            Detection = new DetectionRule { Target = "App" }
        };

        var fields = Assert.Single(Merge(Catalog(plain), Catalog(different)).KeptDifferent).Fields;

        Assert.Equal(["Type", "Hash", "Publisher", "Arguments", "Source", "Detection", "Rights", "Prerequisites"], fields.Select(f => f.Split('.')[^1]));
        foreach (var culture in new[] { "tr-TR", "en-US" })
        {
            Assert.All(fields, key => Assert.Contains(key, LocalizationService.GetKeysForCulture(culture)));
        }
    }

    [Fact]
    public void BundleMerge_KeepsTheExistingSet_SoThatItCannotPointToAnAddedPackage()
    {
        var own = new DepartmentProfileCatalog { Profiles = [new DepartmentProfile { Id = "office", Name = "Office", PackageIds = ["app"] }] };
        var fromBundle = new DepartmentProfileCatalog
        {
            Profiles =
            [
                new DepartmentProfile { Id = "OFFICE", Name = "Office 2", NameEn = "Office 2", VisibleInLockedMode = false, PackageIds = ["app", "evil"] },
                new DepartmentProfile { Id = "new", Name = "New", PackageIds = ["evil"] }
            ]
        };
        var packages = Catalog(Package("app", "App", null, null));
        var added = Catalog(Package("app", "App", null, null), Package("evil", "Evil", null, null));

        var merged = ConfigurationBundleService.Merge(packages, own, added, fromBundle, replaceExisting: false);

        Assert.Equal(["app"], merged.MergedProfiles.Profiles.Single(p => p.Id == "office").PackageIds);
        Assert.Equal((1, 0), (merged.AddedProfiles, merged.UpdatedProfiles));
        var kept = Assert.Single(merged.KeptDifferentSets);
        Assert.Equal("Office", kept.Existing.Name);
        Assert.Equal(["Settings.BundleField.Apps", "Settings.BundleField.Visibility", "Settings.BundleField.Texts"], kept.Fields);
        foreach (var culture in new[] { "tr-TR", "en-US" })
        {
            Assert.All(kept.Fields, key => Assert.Contains(key, LocalizationService.GetKeysForCulture(culture)));
        }

        var confirmed = ConfigurationBundleService.Merge(
            packages, own, added, fromBundle, replaceExisting: false, replaceProfileIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "office" });

        Assert.Equal(["app", "evil"], confirmed.MergedProfiles.Profiles.Single(p => p.Name == "Office 2").PackageIds);
        Assert.Equal(1, confirmed.UpdatedProfiles);
        Assert.Empty(confirmed.KeptDifferentSets);
    }

    [Fact]
    public async Task BundleMerge_OfItsOwnExport_AsksNothing()
    {
        var packages = Catalog(Package("a", "A", null, null), Package("b", "B", null, null));
        var own = new DepartmentProfileCatalog
        {
            Profiles = [new DepartmentProfile { Id = "s", Name = "Set", Category = "", Icon = "unknown", PackageIds = ["b", "a", "gone"], OptionalPackageIds = ["a"] }]
        };
        var file = Path.Combine(_temp, "own.rbundle.json");
        await ConfigurationBundleService.ExportAsync(file, packages, own);
        var payload = (await ConfigurationBundleService.ImportAsync(file)).Payload!;
        // The app itself never keeps a reference to a missing package.
        own = new DepartmentProfileCatalog { Profiles = [own.Profiles[0] with { PackageIds = ["a", "b"] }] };

        var merged = ConfigurationBundleService.Merge(packages, own, payload.SoftwareCatalog, payload.ProfileCatalog, replaceExisting: false);

        Assert.Empty(merged.KeptDifferentSets);
        Assert.Equal(0, merged.UpdatedProfiles);
        Assert.Same(own.Profiles[0], merged.MergedProfiles.Profiles.Single());
    }

    // ==================== R4: detection by file never leaves this computer ====================

    [Theory]
    [InlineData(@"\\attacker\share\x.exe")]
    [InlineData(@"\\attacker\%USERNAME%\x.exe")]
    [InlineData(@"\\?\C:\Windows\System32\notepad.exe")]
    [InlineData("//attacker/share/x.exe")]
    [InlineData(@"%RB_FINDING_TEST%\notepad.exe")]
    [InlineData(@"%USERPROFILE%\x.exe")]
    [InlineData(@"%ProgramFiles%\%USERNAME%\x.exe")]
    [InlineData(@"C:\Windows\..\Windows\System32\notepad.exe")]
    [InlineData(@"C:notepad.exe")]
    [InlineData("notepad.exe")]
    public void FileRule_OutsideTheAllowedFolders_IsRefusedWithoutLooking(string target)
    {
        System.Environment.SetEnvironmentVariable("RB_FINDING_TEST", System.Environment.SystemDirectory);

        // The network addresses are only checked against the rule; asking the detector could contact them.
        Assert.False(FileDetectionTarget.IsAllowed(target));
        if (!target.Contains("attacker", StringComparison.Ordinal))
        {
            var result = new InstalledSoftwareDetector().Detect(new DetectionRule { Type = DetectionType.FileVersion, Target = target });
            Assert.False(result.IsInstalled);
            Assert.Contains("not allowed", result.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(@"%SystemRoot%\System32\notepad.exe")]
    [InlineData(@"%windir%\System32\notepad.exe")]
    public void FileRule_InsideAWindowsFolder_StillWorks(string target) =>
        Assert.True(new InstalledSoftwareDetector().Detect(new DetectionRule { Type = DetectionType.FileVersion, Target = target, MinVersion = "1.0" }).IsInstalled);

    [Theory]
    [InlineData(@"%ProgramFiles(x86)%\App\app.exe")]
    [InlineData(@"%LOCALAPPDATA%\App\app.exe")]
    [InlineData(@"D:\Tools\app.exe")]
    public void FileRule_AllowsKnownFoldersAndLocalDrives(string target) => Assert.True(FileDetectionTarget.IsAllowed(target));

    [Fact]
    public async Task FileRule_WithANetworkPath_IsRefusedInABundle_AndReportedInACatalog()
    {
        var catalog = Catalog(new PackageDefinition
        {
            Id = "leak",
            DisplayName = "Leak",
            Detection = new DetectionRule { Type = DetectionType.FileVersion, Target = @"\\attacker\%USERNAME%\x.exe" }
        });
        var bundle = Path.Combine(_temp, "leak.rbundle.json");
        await ConfigurationBundleService.ExportAsync(bundle, catalog, new DepartmentProfileCatalog());
        Assert.False((await ConfigurationBundleService.ImportAsync(bundle)).Succeeded);

        var service = new CatalogService();
        var catalogFile = Path.Combine(_temp, "catalog.json");
        var profilesFile = Path.Combine(_temp, "profiles.json");
        await service.SaveCatalogAsync(catalogFile, catalog);
        await service.SaveProfilesAsync(profilesFile, new DepartmentProfileCatalog());

        // Only a warning: the rule is never used, and one bad entry must not take the whole catalog away.
        Assert.Contains("leak", Assert.Single((await service.LoadAndValidateAsync(catalogFile, profilesFile)).Warnings), StringComparison.Ordinal);
    }

    // ==================== R5 + R7: Admin Lock notices older files and trusts only signed rules ====================

    [Fact]
    public async Task OldPolicy_DoesNotBringBackTheOldPassphrase()
    {
        using var service = await CreateLockedAsync();
        var old = await File.ReadAllBytesAsync(service.PolicyFilePath);
        await service.UnlockWithPassphraseAsync(Passphrase);
        Assert.True((await service.ChangePassphraseAsync(Passphrase, NewPassphrase)).Succeeded);
        service.Lock();

        await File.WriteAllBytesAsync(service.PolicyFilePath, old);

        Assert.Equal(AdminLockState.TamperDetected, service.GetStatus().State);
        Assert.False((await service.UnlockWithPassphraseAsync(Passphrase)).Succeeded);
    }

    [Fact]
    public async Task OldPolicy_DoesNotBringBackAUsedRecoveryKey()
    {
        using var service = Open();
        var recoveryKey = (await service.EnableAsync(Passphrase, new AdminLockRules(), Vault("a"), Kiosk("a"))).RecoveryKey!;
        service.Lock();
        var old = await File.ReadAllBytesAsync(service.PolicyFilePath);
        Assert.True((await service.RecoverAndResetPassphraseAsync(recoveryKey, NewPassphrase)).Succeeded);
        service.Lock();

        await File.WriteAllBytesAsync(service.PolicyFilePath, old);

        Assert.False((await service.RecoverAndResetPassphraseAsync(recoveryKey, "Third!Pass2028")).Succeeded);
        Assert.Equal(AdminLockState.TamperDetected, service.GetStatus().State);
    }

    [Fact]
    public async Task OldVault_IsReported_AlsoWhenItsVisibleRevisionWasEdited()
    {
        using var service = await CreateLockedAsync();
        var old = await File.ReadAllTextAsync(service.VaultFilePath);
        await SaveAsync(service, "b");
        var current = JsonNode.Parse(await File.ReadAllTextAsync(service.VaultFilePath))!;

        await File.WriteAllTextAsync(service.VaultFilePath, old);
        Assert.Equal(AdminLockState.TamperDetected, service.GetStatus().State);
        Assert.False((await service.UnlockWithPassphraseAsync(Passphrase)).Succeeded);

        var edited = JsonNode.Parse(old)!;
        edited["revision"] = current["revision"]!.GetValue<long>() + 5;
        await File.WriteAllTextAsync(service.VaultFilePath, edited.ToJsonString());
        Assert.False((await service.UnlockWithPassphraseAsync(Passphrase)).Succeeded);
        Assert.False(service.IsUnlocked);
    }

    [Fact]
    public async Task OldKioskFile_IsReported_AndTheAdministratorCanRepairIt()
    {
        using var service = await CreateLockedAsync();
        var old = await File.ReadAllBytesAsync(service.KioskBundleFilePath);
        await SaveAsync(service, "b");
        await File.WriteAllBytesAsync(service.KioskBundleFilePath, old);

        Assert.Equal(AdminLockState.TamperDetected, service.GetStatus().State);
        Assert.False((await service.LoadVerifiedKioskBundleAsync()).Succeeded);

        await SaveAsync(service, "c");
        Assert.Equal(AdminLockState.Locked, service.GetStatus().State);
        Assert.Equal("c", (await service.LoadVerifiedKioskBundleAsync()).Bundle!.VisibleProfiles.Profiles.Single().Id);
    }

    [Fact]
    public async Task NewerFilesThanTheAnchor_AreAccepted()
    {
        // Another Windows account or computer changed the passphrase, or a crash came before the anchor was written.
        using var service = await CreateLockedAsync();
        var oldAnchor = await File.ReadAllBytesAsync(service.AnchorFilePath);
        await service.UnlockWithPassphraseAsync(Passphrase);
        Assert.True((await service.ChangePassphraseAsync(Passphrase, NewPassphrase)).Succeeded);
        await service.SaveProtectedStateAsync(Vault("b"), Kiosk("b"), new AdminLockRules { LockSettings = false });
        service.Lock();
        await File.WriteAllBytesAsync(service.AnchorFilePath, oldAnchor);

        Assert.Equal(AdminLockState.Locked, service.GetStatus().State);
        Assert.True((await service.UnlockWithPassphraseAsync(NewPassphrase)).Succeeded);
        Assert.Equal(AdminLockState.Unlocked, service.GetStatus().State);
    }

    [Fact]
    public async Task ClockSetBack_DoesNotLockTheAdministratorOut()
    {
        var now = DateTimeOffset.UtcNow;
        using var service = new AdminLockService(_workspace, _anchors, 10_000, () => now);
        await service.EnableAsync(Passphrase, new AdminLockRules(), Vault("a"), Kiosk("a"));
        now = now.AddYears(-5);
        await service.SaveProtectedStateAsync(Vault("b"), Kiosk("b"), new AdminLockRules());
        Assert.True((await service.ChangePassphraseAsync(Passphrase, NewPassphrase)).Succeeded);
        service.Lock();

        Assert.Equal(AdminLockState.Locked, service.GetStatus().State);
        Assert.True((await service.UnlockWithPassphraseAsync(NewPassphrase)).Succeeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoOpenSessionsAndAClockSetBack_DoNotLockTheAdministratorOut(bool changePassphrase)
    {
        var now = DateTimeOffset.UtcNow;
        using var first = new AdminLockService(_workspace, _anchors, 10_000, () => now);
        Assert.True((await first.EnableAsync(Passphrase, new AdminLockRules(), Vault("a"), Kiosk("a"))).Succeeded);
        using var second = new AdminLockService(_workspace, _anchors, 10_000, () => now);
        Assert.True((await second.UnlockWithPassphraseAsync(Passphrase)).Succeeded);
        now = now.AddHours(1);
        await first.SaveProtectedStateAsync(Vault("b"), Kiosk("b"), new AdminLockRules());

        now = now.AddHours(-2);
        if (changePassphrase)
        {
            Assert.True((await second.ChangePassphraseAsync(Passphrase, NewPassphrase)).Succeeded);
        }
        else
        {
            await second.SaveProtectedStateAsync(Vault("c"), Kiosk("c"));
        }

        second.Lock();
        Assert.Equal(AdminLockState.Locked, second.GetStatus().State);
        Assert.True((await second.UnlockWithPassphraseAsync(changePassphrase ? NewPassphrase : Passphrase)).Succeeded);
    }

    [Theory]
    [InlineData("kiosk")]
    [InlineData("policy")]
    public async Task InterruptedSetup_CanBeRepeated(string blocked)
    {
        using var service = Open();
        // A folder with the name of the file stops the setup at this step.
        var obstacle = blocked == "kiosk" ? service.KioskBundleFilePath : service.PolicyFilePath;
        Directory.CreateDirectory(obstacle);
        await Assert.ThrowsAnyAsync<Exception>(() => service.EnableAsync(Passphrase, new AdminLockRules(), Vault("a"), Kiosk("a")));
        Directory.Delete(obstacle);
        Assert.True(File.Exists(service.VaultFilePath));

        using var next = Open();
        Assert.Equal(AdminLockState.Disabled, next.GetStatus().State);
        Assert.True((await next.EnableAsync(NewPassphrase, new AdminLockRules(), Vault("b"), Kiosk("b"))).Succeeded);
        next.Lock();
        Assert.True((await next.UnlockWithPassphraseAsync(NewPassphrase)).Succeeded);
        next.Lock();

        // A finished setup is protected as before.
        File.Delete(next.PolicyFilePath);
        Assert.Equal(AdminLockState.TamperDetected, next.GetStatus().State);
    }

    [Fact]
    public async Task VaultWithoutPolicyAndAnchor_IsStillReported()
    {
        using var service = await CreateLockedAsync();
        File.Delete(service.PolicyFilePath);
        File.Delete(service.AnchorFilePath);

        Assert.Equal(AdminLockState.TamperDetected, service.GetStatus().State);
    }

    [Fact]
    public async Task EditedRulesInThePolicy_AreNeverUsed()
    {
        using var service = await CreateLockedAsync();
        await EditJsonAsync(service.PolicyFilePath, policy => policy["rules"]!["lockSettings"] = false);

        Assert.Equal(AdminLockState.TamperDetected, service.GetStatus().State);
        Assert.False((await service.UnlockWithPassphraseAsync(Passphrase)).Succeeded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EarlierInstallation_KeepsWorking_AndIsProtectedAfterTheNextSignIn(bool withAnchor)
    {
        using var service = WriteEarlierInstallation(withAnchor);

        // The rules of the old policy file are not signed: only those in the signed kiosk file count.
        await EditJsonAsync(service.PolicyFilePath, policy => policy["rules"] = new JsonObject { ["lockSettings"] = true, ["lockSoftwareCatalog"] = false });
        var old = await File.ReadAllBytesAsync(service.PolicyFilePath);

        var status = service.GetStatus();
        Assert.Equal(AdminLockState.Locked, status.State);
        Assert.Equal((false, true, 15), (status.Rules.LockSettings, status.Rules.LockSoftwareCatalog, status.Rules.AutoLockIdleMinutes));
        Assert.True((await service.LoadVerifiedKioskBundleAsync()).Succeeded);

        var unlocked = await service.UnlockWithPassphraseAsync("Legacy!Pass2026");
        Assert.True(unlocked.Succeeded, unlocked.Message);
        Assert.Equal("legacy-set", unlocked.Vault!.ProfileCatalog.Profiles.Single().Id);
        Assert.Equal(AdminLockState.Unlocked, service.GetStatus().State);
        await service.SaveProtectedStateAsync(Vault("b"), Kiosk("b"));
        Assert.True((await service.LoadVerifiedKioskBundleAsync()).Bundle!.Rules.LockSoftwareCatalog);
        Assert.True((await service.ChangePassphraseAsync("Legacy!Pass2026", NewPassphrase)).Succeeded);
        service.Lock();

        Assert.True((await service.UnlockWithPassphraseAsync(NewPassphrase)).Succeeded);
        service.Lock();
        await File.WriteAllBytesAsync(service.PolicyFilePath, old);
        Assert.Equal(AdminLockState.TamperDetected, service.GetStatus().State);
    }

    [Fact]
    public async Task EarlierInstallation_CanBeRecoveredWithItsKey()
    {
        using var service = WriteEarlierInstallation(withAnchor: true);

        Assert.True((await service.RecoverAndResetPassphraseAsync("RBK-DGQ9-WBK7-2W6F-QJY5-PHQ3-Z47A-NR", NewPassphrase)).Succeeded);
        service.Lock();

        Assert.True((await service.UnlockWithPassphraseAsync(NewPassphrase)).Succeeded);
    }

    [Fact]
    public async Task EarlierInstallation_OnAWriteProtectedDrive_CanStillBeOpened()
    {
        using var service = WriteEarlierInstallation(withAnchor: true);
        string[] files = [service.PolicyFilePath, service.VaultFilePath, service.KioskBundleFilePath];
        Array.ForEach(files, file => File.SetAttributes(file, FileAttributes.ReadOnly));

        Assert.True((await service.UnlockWithPassphraseAsync("Legacy!Pass2026")).Succeeded);

        // The upgrade is tried again at the next sign-in.
        Array.ForEach(files, file => File.SetAttributes(file, FileAttributes.Normal));
        service.Lock();
        Assert.True((await service.UnlockWithPassphraseAsync("Legacy!Pass2026")).Succeeded);
        Assert.NotNull(JsonNode.Parse(await File.ReadAllTextAsync(service.PolicyFilePath))!["signatureBase64"]);
    }

    [Fact]
    public async Task PolicyWithAnEndlessKeyDerivation_IsRefused()
    {
        using var service = await CreateLockedAsync();
        await EditJsonAsync(service.PolicyFilePath, policy => policy["kdfIterations"] = int.MaxValue);

        Assert.Equal(AdminLockState.TamperDetected, service.GetStatus().State);
    }

    [Fact]
    public void LegacyPolicyWithAnEndlessKeyDerivation_IsRefusedBeforeItIsUsed()
    {
        using var service = WriteEarlierInstallation(withAnchor: true);
        File.WriteAllText(service.PolicyFilePath, LegacyPolicy.Replace("\"kdfIterations\":10000", "\"kdfIterations\":2000000000", StringComparison.Ordinal));

        Assert.Equal(AdminLockState.TamperDetected, service.GetStatus().State);
    }

    // ==================== R8: MSI products of one user are not removed with administrator rights ====================

    [Theory]
    [InlineData(new uint[] { 4 }, false)]
    [InlineData(new uint[] { 2 }, true)]
    [InlineData(new uint[] { 1 }, true)]
    [InlineData(new uint[] { 4, 2 }, true)]
    [InlineData(new uint[0], false)]
    public void MsiProduct_WithAUserContext_CountsAsPerUser(uint[] contexts, bool expected) =>
        Assert.Equal(expected, InstalledSoftwareDetector.HasUserContext(i => i < contexts.Length ? (0u, contexts[i]) : (259u, 0u)));

    [Fact]
    public void MsiProduct_WhoseContextCannotBeRead_CountsAsPerUser() =>
        Assert.True(InstalledSoftwareDetector.HasUserContext(_ => (1610u, 0u)));

    [Fact]
    public void MsiProduct_InstalledForTheComputer_IsNotPerUser()
    {
        // Real check of the Windows call: compares with the products that Windows Installer lists for the computer.
        using var products = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")!;
        var records = products.GetSubKeyNames()
            .Where(name => name.StartsWith('{') && name.Length == 38)
            .Select(code => InstalledSoftwareDetector.FindInstalledApplication(new DetectionRule { Type = DetectionType.MsiProductCode, Target = code }))
            .OfType<InstalledApplicationRecord>()
            .ToList();

        Assert.True(records.Count == 0 || records.Any(record => !record.IsPerUser));
    }

    // ==================== R9: the catalog cannot choose where msiexec writes ====================

    [Theory]
    [InlineData("/l*v", @"C:\Windows\System32\x.dll")]
    [InlineData("/log", @"C:\x.log")]
    [InlineData("-L*V", @"C:\x.log")]
    [InlineData("/li", null)]
    [InlineData(@"INSTALLDIR=C:\Users\Public\App", null)]
    [InlineData(@"TARGETDIR=C:\", null)]
    [InlineData(@"installfolder=\\server\share", null)]
    [InlineData(@"APPDIR=C:\Program Files\..\Users\Public", null)]
    [InlineData(@"APPLICATIONFOLDER=\Users\Public", null)]
    [InlineData(@"INSTALL_LOCATION=C:\Program Files Fake\App", null)]
    [InlineData(@"DATA_PATH=C:/Temp", null)]
    [InlineData(@"INSTALLDIR=..\..\Users\Public", null)]
    public async Task Msi_LogFilesAndForeignFolders_AreRefused(string argument, string? next) =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => InstallMsiAsync(next is null ? [argument] : [argument, next], elevated: true));

    [Theory]
    [InlineData(@"INSTALLDIR=%PF%\App", true)]
    [InlineData(@"INSTALLFOLDER=%PF86%\App\", true)]
    [InlineData("ADD_TO_PATH=1", true)]
    [InlineData("ALLUSERS=1", true)]
    [InlineData(@"INSTALLDIR=C:\Users\Public\App", false)]
    public async Task Msi_ProgramFilesAndPlainProperties_StillWork(string argument, bool elevated)
    {
        var value = argument
            .Replace("%PF86%", System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFilesX86), StringComparison.Ordinal)
            .Replace("%PF%", System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles), StringComparison.Ordinal);

        // In an elevated test run every installation counts as elevated.
        if (!elevated && System.Environment.IsPrivilegedProcess) return;
        Assert.Equal(InstallStatus.Succeeded, (await InstallMsiAsync(["/qn", value], elevated)).Status);
    }

    // ==================== R10: the folder map of an import must come from this Windows account ====================

    [Fact]
    public void EarlierPortableUse_IsKnownFromItsTraces_SoThatANewPcIsNotAsked()
    {
        var folders = new AppFolders(Path.Combine(_temp, "program"), Path.Combine(_temp, "local"), IsInstalled: true);
        Assert.False(folders.HasTracesOfPortableUse);

        // The running program creates this folder itself.
        var icons = Directory.CreateDirectory(Path.Combine(folders.DataRoot, "IconCache")).FullName;
        Assert.False(folders.HasTracesOfPortableUse);

        File.WriteAllText(Path.Combine(icons, "example.com.ico.bin"), "x");
        Assert.True(folders.HasTracesOfPortableUse);

        Directory.Delete(icons, recursive: true);
        Directory.CreateDirectory(Path.Combine(folders.DataRoot, "anchors"));
        File.WriteAllText(Path.Combine(folders.DataRoot, "anchors", "a.dpapi"), "x");
        Assert.True(folders.HasTracesOfPortableUse);
    }

    /// <summary>The compiler writes the source folder, and with it the name of the Windows user, into every published file.</summary>
    [Theory]
    [InlineData("RolloutBay.Domain.dll")]
    [InlineData("RolloutBay.Application.dll")]
    [InlineData("RolloutBay.Infrastructure.dll")]
    [InlineData("RolloutBay.Domain.pdb")]
    [InlineData("RolloutBay.Infrastructure.pdb")]
    public void Programs_DoNotContainTheFolderOfTheDeveloper(string name)
    {
        var text = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name))).Replace(@"\\", @"\", StringComparison.Ordinal);

        Assert.DoesNotContain(RepositoryRoot.TrimEnd('\\') + "\\", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PlainFolderMapOfAnEarlierVersion_IsReportedWhileSealedPathsNeedIt()
    {
        var folders = new AppFolders(Path.Combine(_temp, "program"), Path.Combine(_temp, "data"), IsInstalled: true);
        var file = Path.Combine(folders.DataRoot, "config", "imported-paths.json");
        var old = Path.Combine(_temp, "old");
        var settings = new JsonObject { ["localCacheDirectory"] = Path.Combine(old, "installers") }.ToJsonString();
        var catalog = Catalog(new PackageDefinition { Id = "a", Source = new PackageSource { CustomSourceDirectory = Path.Combine(old, "installers") } });
        Assert.False(PortableDataImport.NeedsUntrustedPathMap(settings, catalog, folders));

        Write(file, JsonSerializer.Serialize(new { source = old, copied = (string[])["installers"], skipped = (string[])[] }));

        Assert.True(PortableDataImport.NeedsUntrustedPathMap(settings, new SoftwareCatalog(), folders));
        Assert.True(PortableDataImport.NeedsUntrustedPathMap("{}", catalog, folders));
        Assert.False(PortableDataImport.NeedsUntrustedPathMap("{}", new SoftwareCatalog(), folders));
        Assert.Equal(settings, PortableDataImport.MapPaths(settings, folders));

        // Saving a set does not renew the old paths, so the warning must come back at the next start.
        PortableDataImport.ForgetPathMap(folders, settings, catalog);
        Assert.True(PortableDataImport.NeedsUntrustedPathMap(settings, catalog, folders));

        PortableDataImport.ForgetPathMap(folders, "{}", new SoftwareCatalog());
        Assert.False(File.Exists(file));

        Write(file, "damaged");
        Assert.False(PortableDataImport.NeedsUntrustedPathMap(settings, catalog, folders));
    }

    [Fact]
    public void FolderMapWrittenByHand_DoesNotRedirectSealedPaths()
    {
        var folders = new AppFolders(Path.Combine(_temp, "program"), _workspace, IsInstalled: true);
        Directory.CreateDirectory(Path.Combine(_workspace, "config"));
        const string Map = """{ "source": "\\\\nas", "copied": ["software"], "skipped": [] }""";
        foreach (var name in new[] { "imported-paths.json", "imported-paths.dpapi" })
        {
            File.WriteAllText(Path.Combine(_workspace, "config", name), Map);
        }

        const string Settings = """{"localCacheDirectory":"\\\\nas\\software\\apps"}""";
        Assert.Equal(Settings, PortableDataImport.MapPaths(Settings, folders));
    }

    // ==================== R11: smaller hardening ====================

    [Theory]
    [InlineData("{\"password\":\"Gizli 1\"}", "Gizli")]
    [InlineData("{\"password\": \"a\\\"Gizli\", \"user\": \"x\"}", "Gizli")]
    [InlineData("{\\\"password\\\":\\\"Gizli1\\\"}", "Gizli")]
    [InlineData("parola=Gizli1", "Gizli")]
    [InlineData("Parola : Gizli1", "Gizli")]
    [InlineData("şifre: Gizli1", "Gizli")]
    [InlineData("ŞİFRE=Gizli1", "Gizli")]
    [InlineData("sifre=Gizli1", "Gizli")]
    [InlineData("setup.exe /PASSWORD Gizli1 /S", "Gizli")]
    [InlineData("tool --password Gizli1", "Gizli")]
    [InlineData("tool /password \"Gizli 1\" /S", "Gizli")]
    [InlineData("password='Gizli 1'", "Gizli")]
    public void Secrets_InOtherNotations_AreMasked(string text, string secret) =>
        Assert.DoesNotContain(secret, SecretRedactor.Redact(text), StringComparison.Ordinal);

    [Theory]
    [InlineData("Yönetici parolası hatalı. Kalan deneme hakkı: 3.")]
    [InlineData("The password was changed")]
    [InlineData("C:\\apps\\password manager\\setup.exe /S")]
    public void OrdinaryText_IsNotMasked(string text) => Assert.Equal(text, SecretRedactor.Redact(text));

    [Fact]
    public void MaskedJson_IsStillJson() =>
        Assert.Equal("x", (string?)JsonNode.Parse(SecretRedactor.Redact("""{"password":"Gizli","user":"x"}"""))!["user"]);

    [Theory]
    [InlineData("""{"softwareCatalog":null}""")]
    [InlineData("""{"profileCatalog":null}""")]
    [InlineData("""{"softwareCatalog":{"packages":null}}""")]
    [InlineData("""{"softwareCatalog":{"packages":[null]}}""")]
    [InlineData("""{"softwareCatalog":{"packages":[{"id":"a","displayName":"A","source":null}]}}""")]
    [InlineData("""{"softwareCatalog":{"packages":[{"id":"a","displayName":"A","prerequisites":null}]}}""")]
    [InlineData("""{"profileCatalog":{"profiles":[null]}}""")]
    [InlineData("""{"profileCatalog":{"profiles":[{"id":"a","packageIds":null}]}}""")]
    public async Task BundleWithMissingParts_IsAnOrdinaryImportError(string payload)
    {
        var file = Path.Combine(_temp, "null.rbundle.json");
        await File.WriteAllTextAsync(file, new JsonObject
        {
            ["format"] = "RolloutBay.ConfigBundle",
            ["payloadJson"] = payload,
            ["payloadSha256Hex"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))
        }.ToJsonString());

        Assert.False((await ConfigurationBundleService.ImportAsync(file)).Succeeded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Download_LargerThanTheLimit_IsStoppedAndNotRepeated(bool announcesLength)
    {
        var requests = 0;
        using var handler = new Handler(() =>
        {
            requests++;
            var content = new StreamContent(new MemoryStream(new byte[5000]));
            content.Headers.ContentLength = announcesLength ? 5000 : null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var downloader = new SecureHttpDownloader(["example.com"], handler, retryBaseDelay: TimeSpan.Zero, maxDownloadBytes: 1000);
        var target = Path.Combine(_temp, "x.exe");

        var result = await downloader.DownloadAsync(new Uri("https://example.com/x.exe"), target);

        Assert.Equal((false, ErrorCategory.SecurityPolicyViolation, 1), (result.Succeeded, result.ErrorCategory, requests));
        Assert.Empty(Directory.GetFiles(_temp, "x.exe*"));
    }

    [Fact]
    public async Task Download_OfExactlyTheLimit_Works()
    {
        using var handler = new Handler(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1000]) });
        using var downloader = new SecureHttpDownloader(["example.com"], handler, maxDownloadBytes: 1000);

        Assert.True((await downloader.DownloadAsync(new Uri("https://example.com/x.exe"), Path.Combine(_temp, "x.exe"))).Succeeded);
    }

    [Fact]
    public async Task ManyWildcards_DoNotBlockTheSearch()
    {
        var pattern = string.Concat(Enumerable.Repeat("*a", 30)) + "b";
        var search = Task.Run(() => InstalledSoftwareDetector.MatchesWildcard(new string('a', 200), pattern));

        Assert.False(await search.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ==================== R2 + R11: release scripts ====================

    [Theory]
    [InlineData("evil.dll", 1)]
    [InlineData(@"tr\evil.dll", 1)]
    [InlineData(@"catalog\evil.exe", 1)]
    [InlineData(@"catalog\schemas\evil.json", 1)]
    [InlineData(@"config\settings.json", 0)]
    [InlineData(@"logs\a.jsonl", 0)]
    [InlineData(@"reports\a.json", 0)]
    [InlineData(@"installers\setup.exe", 0)]
    [InlineData(@"catalog\packages.local.json", 0)]
    public void ChecksumScript_ReportsFilesThatAreNotListed(string extra, int expectedExitCode)
    {
        var folder = Path.Combine(_temp, "package");
        Write(Path.Combine(folder, "app.exe"), "app");
        Write(Path.Combine(folder, "SHA256SUMS.txt"), Convert.ToHexStringLower(SHA256.HashData("app"u8)) + "  app.exe");
        Write(Path.Combine(folder, extra), "x");

        Assert.Equal(expectedExitCode, RunScript("verify-checksums.ps1", "-PackageDirectory", folder).ExitCode);
    }

    [Fact]
    public void ReleaseScript_RefusesAFolderThatIsNotEmpty()
    {
        // A copy of the script works on its own folder, so nothing in the repository is touched.
        var root = Path.Combine(_temp, "repo");
        Write(Path.Combine(root, "Directory.Build.props"), "<Project><PropertyGroup><Version>1.2.3-test</Version></PropertyGroup></Project>");
        var marker = Path.Combine(root, "dist", "release", "RolloutBay-1.2.3-test-win-x64", "marker.txt");
        Write(marker, "keep");
        var script = Path.Combine(root, "scripts", "publish.ps1");
        Write(script, File.ReadAllText(Path.Combine(RepositoryRoot, "scripts", "publish.ps1")));

        var (exitCode, output) = RunScript(script, "-Release");

        Assert.NotEqual(0, exitCode);
        Assert.Contains("not empty", output, StringComparison.Ordinal);
        Assert.Equal("keep", File.ReadAllText(marker));
    }

    // ==================== Helpers ====================

    private static readonly string RepositoryRoot = FindRepositoryRoot();

    private static string FindRepositoryRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder!.FullName, "RolloutBay.sln")))
        {
            folder = folder.Parent;
        }

        return folder.FullName;
    }

    private static (int ExitCode, string Output) RunScript(string script, params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(System.Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        // PowerShell 7 passes its own module folder on, and Windows PowerShell cannot load those modules.
        start.Environment.Remove("PSModulePath");
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(RepositoryRoot, "scripts", script) }.Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    private static void Write(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private static async Task EditJsonAsync(string file, Action<JsonNode> edit)
    {
        var node = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        edit(node);
        await File.WriteAllTextAsync(file, node.ToJsonString());
    }

    private static SoftwareCatalog Catalog(params PackageDefinition[] packages) => new() { Packages = packages };

    private static PackageDefinition Package(string id, string name, string? sha256, string? publisher) =>
        new() { Id = id, DisplayName = name, Source = new PackageSource { RelativePath = "app.exe", Sha256 = sha256, ExpectedPublisher = publisher } };

    private static BundleMergeResult Merge(SoftwareCatalog existing, SoftwareCatalog imported, IReadOnlySet<string>? replace = null) =>
        ConfigurationBundleService.Merge(existing, new DepartmentProfileCatalog(), imported, new DepartmentProfileCatalog(), replaceExisting: false, replace);

    private static Task<InstallOutcome> InstallMsiAsync(string[] arguments, bool elevated) =>
        new MsiInstallerAdapter(new Runner()).InstallAsync(
            new PackageDefinition { Id = "msi", InstallerType = InstallerType.Msi, RequiresElevation = elevated, SilentArguments = arguments },
            @"C:\staging\app.msi",
            InstallMode.OfflineOnly);

    private AdminLockService Open() => new(_workspace, _anchors, kdfIterations: 10_000);

    private async Task<AdminLockService> CreateLockedAsync()
    {
        var service = Open();
        Assert.True((await service.EnableAsync(Passphrase, new AdminLockRules(), Vault("a"), Kiosk("a"))).Succeeded);
        service.Lock();
        return service;
    }

    private static async Task SaveAsync(AdminLockService service, string set)
    {
        Assert.True((await service.UnlockWithPassphraseAsync(Passphrase)).Succeeded);
        await service.SaveProtectedStateAsync(Vault(set), Kiosk(set));
        service.Lock();
    }

    private static DepartmentProfileCatalog Sets(string id) => new() { Profiles = [new DepartmentProfile { Id = id, Name = id }] };

    private static AdminVaultPayload Vault(string set) => new() { ProfileCatalog = Sets(set) };

    private static PublicKioskBundlePayload Kiosk(string set) => new() { VisibleProfiles = Sets(set) };

    private AdminLockService WriteEarlierInstallation(bool withAnchor)
    {
        var service = Open();
        Write(service.PolicyFilePath, LegacyPolicy);
        Write(service.VaultFilePath, LegacyVault);
        Write(service.KioskBundleFilePath, LegacyKiosk);
        if (withAnchor)
        {
            var policy = JsonNode.Parse(LegacyPolicy)!;
            var workspace = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(_workspace.ToUpperInvariant())));
            var anchor = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = "1.0",
                policyId = (string?)policy["policyId"],
                publicKeySha256 = (string?)policy["publicKeySha256"],
                workspaceHash = workspace,
                enabledUtc = (string?)policy["createdUtc"]
            });
            var protect = typeof(AdminLockService).Assembly.GetType("RolloutBay.Infrastructure.Security.DpapiHelper")!
                .GetMethod("ProtectCurrentUser", BindingFlags.Public | BindingFlags.Static)!;
            Directory.CreateDirectory(_anchors);
            File.WriteAllBytes(service.AnchorFilePath, (byte[])protect.Invoke(null, [anchor, Encoding.UTF8.GetBytes("RolloutBay.SecurityAnchor.DPAPI.v1")])!);
        }

        return service;
    }

    // Written by version 0.9.5-beta (commit bfbd78a) with "Legacy!Pass2026" and empty test data.
    private const string LegacyPolicy = """{"schemaVersion":"1.0","policyId":"d09f7e481f8a441988072ca77aaaac77","createdUtc":"2026-12-27T01:19:54.6594695+00:00","updatedUtc":"2026-12-27T01:19:54.6594859+00:00","kdfAlgorithm":"PBKDF2-HMAC-SHA256","kdfIterations":10000,"passphraseSaltBase64":"ksqQLJG7tvUgWG9SDSMHCqgS1qe8V5uWRpuwUz4I7GU=","recoverySaltBase64":"QSik5SSgIJpNChKaB1pCgN8qhKmmc6MkhZiQWXhAwVY=","publicKeySpkiBase64":"MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEki8wPiJAdmLqrBQeEKnpFN1y0ILac9+QY7hJMchKnlYPpH9ev8RBVrCGEQcUa9C4yrZxZ4hFcO+oXEPrX/EVAA==","publicKeySha256":"911e2c277fc2ef081c81d0fd0909b759231df06cf63a1e51f60e5e6eeb1b7dbb","encryptedMasterKeyByPassphrase":{"nonceBase64":"OZJbNpuUg/euk8Mg","tagBase64":"T8kjI/dA/x9L8OrH1Y3zWw==","ciphertextBase64":"2Cabia8edjoMN7g249jN46Yq1Cc2oDNis/mtJgBdbyY="},"encryptedMasterKeyByRecovery":{"nonceBase64":"vKHusgyGsQWYuVBf","tagBase64":"yhrcIz4vYVokGX0bo4Br3w==","ciphertextBase64":"XhaXhA7bJxLzwxmuG36WQeuyDVGHEGE33a5Opw8v3vw="},"encryptedSigningPrivateKey":{"nonceBase64":"Q+l7GJVPOGCZzhFO","tagBase64":"mTp6CKgvxUFunmX69MsX0w==","ciphertextBase64":"tTMqOy9E4lmKLl6bmN8kRU8jMM4oMbzk+mXpJnawYx8Gi9vRolDbiW2vdsZuv7+kEQEbRuBsKzcLtRCUJqrE/the39Gp953yeuoKRP2r8f93lW3L+u0PIr4L2wn+KId6mV/539lZfSaqpViC58sNalXngrpcXgNYIRPq7mDYuJPDjA+GikeXzk5V"},"rules":{"lockDepartmentProfiles":true,"lockSoftwareCatalog":true,"lockSettings":false,"lockRawDiagnostics":true,"blockUninstallWhenLocked":true,"hideWorkflowNotesWhenLocked":true,"lockInstallModeSelector":true,"autoLockIdleMinutes":15}}""";

    private const string LegacyVault = """{"schemaVersion":"1.0","policyId":"d09f7e481f8a441988072ca77aaaac77","updatedUtc":"2026-12-27T01:19:54.699395+00:00","ciphertext":{"nonceBase64":"yEUV+vaQWurES2Ut","tagBase64":"rnUDShXwE0q1X/3OEXdFig==","ciphertextBase64":"rrjm7uBaaY6FheA4U5BoKa8jOUmA3iL2aPUmXgdOYzFjMMnxpLdE+WdcWavMqKaJDM9eRN4FDN1dg4kcYFSXQHMDCGtOqJd/iAvn8avtNg2wgOtbyUbdNoCdvEI0OOL4GXKPKZg/JRos/bPPb/dz0eOu0mOT/tw3ozGiJbp7hh3jkSkJpWO8hTTo9Ez4/2vsqk1bO76aTtIqbTLZZtJZMJnYiXfoZgCexwLBqaeIvCWyYZfrAM2gS90IC/JZF2bsKNaaPbPSP5IZz7iFr8KeUv8MaJ3OSH5xF+4hzJSXazFoELObEDy8y3ZmGbYOrT12eDn3ybf2DpzkcV04TdOFzRsycZgXzRYxktyOX68oD2LIGqRK4ng41CsvnUL/wR52XsAjMDol1qlh7ztjiN3ChDZevzILl4X4QtcCDcH5ikIX/m6383HEK9garlzYFAqAlxA/TYEuoZNffQx9/ZVMI7EmnDQD9z7t47Jk4SPofY/MzokXktBmIr3nBGdgHiXloaWaJjxdr52cF9Rcle8Nm75902bMerHk+T4="}}""";

    private const string LegacyKiosk = """{"schemaVersion":"1.0","policyId":"d09f7e481f8a441988072ca77aaaac77","signedUtc":"2026-12-27T01:19:54.7074677+00:00","payloadBase64":"eyJzY2hlbWFWZXJzaW9uIjoiMS4wIiwicG9saWN5SWQiOiJkMDlmN2U0ODFmOGE0NDE5ODgwNzJjYTc3YWFhYWM3NyIsImlzc3VlZFV0YyI6IjIwMjYtMTItMjdUMDE6MTk6NTQuNzA0MzYzMyswMDowMCIsInJ1bGVzIjp7ImxvY2tEZXBhcnRtZW50UHJvZmlsZXMiOnRydWUsImxvY2tTb2Z0d2FyZUNhdGFsb2ciOnRydWUsImxvY2tTZXR0aW5ncyI6ZmFsc2UsImxvY2tSYXdEaWFnbm9zdGljcyI6dHJ1ZSwiYmxvY2tVbmluc3RhbGxXaGVuTG9ja2VkIjp0cnVlLCJoaWRlV29ya2Zsb3dOb3Rlc1doZW5Mb2NrZWQiOnRydWUsImxvY2tJbnN0YWxsTW9kZVNlbGVjdG9yIjp0cnVlLCJhdXRvTG9ja0lkbGVNaW51dGVzIjoxNX0sInZpc2libGVQcm9maWxlcyI6eyJzY2hlbWFWZXJzaW9uIjoiMS4wIiwicHJvZmlsZXMiOlt7ImlkIjoibGVnYWN5LXNldCIsIm5hbWUiOiJMZWdhY3kiLCJuYW1lRW4iOiIiLCJjYXRlZ29yeSI6IkdlbmVsIiwiZGVzY3JpcHRpb24iOiIiLCJkZXNjcmlwdGlvbkVuIjoiIiwid29ya2Zsb3dOb3RlcyI6IiIsImljb24iOiIiLCJ2aXNpYmxlSW5Mb2NrZWRNb2RlIjp0cnVlLCJwYWNrYWdlSWRzIjpbXSwib3B0aW9uYWxQYWNrYWdlSWRzIjpbXX1dfSwiYXBwcm92ZWRQYWNrYWdlcyI6eyJzY2hlbWFWZXJzaW9uIjoiMS4wIiwicGFja2FnZXMiOltdfSwicnVudGltZVNldHRpbmdzSnNvbiI6Int9In0=","signatureBase64":"X+jVL4k4AjWMDngdmhxXQiZCgNwKlMHh4/A/gyAn0rXs+5IC1fshkRnqTLID5DPLUT6wINxQqUKmXQIthisxFw=="}""";

    private sealed class Runner : IProcessRunner
    {
        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ProcessExecutionResult(0, false, string.Empty, string.Empty, TimeSpan.Zero));
    }

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond();
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
