using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class DetectionNameTests
{
    [Theory]
    [InlineData("Zoom Workplace (64-bit)", "Zoom Rooms", "Zoom Workplace", true)]
    [InlineData("Zoom Rooms", "Zoom Workplace (64-bit)", "Zoom Workplace", false)]
    [InlineData("Microsoft Edge", "Microsoft Edge WebView2 Runtime", "Microsoft Edge", true)]
    [InlineData("App 2", "App 10", null, true)]
    public void AppWithTheNameFromTheCatalog_ComesFirst_ThenTheShortest(string candidate, string other, string? name, bool isCloser) =>
        Assert.Equal(isCloser, InstalledSoftwareDetector.IsCloserName(candidate, other, name));

    [Fact]
    public void ChromiumBrowsers_AreRemovedWithTheirOwnSilentSwitch()
    {
        // Measured with Vivaldi and Brave: "/S" is ignored and a question waits in a window that nobody sees.
        var vivaldi = Plan(
            @"""C:\Program Files\Vivaldi\Application\8.3\Installer\setup.exe"" --uninstall --vivaldi-install-dir=""C:\Program Files\Vivaldi"" --system-level")!;
        Assert.Equal(["--uninstall", @"--vivaldi-install-dir=C:\Program Files\Vivaldi", "--system-level", "--force-uninstall"], vivaldi.Arguments);
        Assert.Equal(19, vivaldi.OwnSuccessCode);

        var other = Plan(@"""C:\Program Files\App\setup.exe"" --uninstall")!;
        Assert.Contains("/S", other.Arguments);
        Assert.Null(other.OwnSuccessCode);
    }

    [Theory]
    [InlineData("--msedge")]
    [InlineData("--msedgewebview")]
    public void PartsOfWindows_AreNotForcedOut(string product) =>
        Assert.Null(Plan($@"""C:\Program Files (x86)\Microsoft\Edge\Application\159\Installer\setup.exe"" --uninstall {product} --system-level"));

    [Fact]
    public void Opera_IsRemovedWithoutAQuestion_AndKeepsTheUsersProfile() =>
        Assert.Equal(["--uninstall", "--runimmediately", "--deleteuserprofile=0"], Plan(@"""C:\Program Files\Opera\opera.exe"" /uninstall")!.Arguments);

    [Theory]
    [InlineData(false, @"""C:\ProgramData\Package Cache\{2b89dfb3-dc8b-44bd-a350-9f9fc80e8d7f}\Setup.exe""  /uninstall", "Setup.exe")]
    [InlineData(false, "MsiExec.exe /I{2b89dfb3-dc8b-44bd-a350-9f9fc80e8d7f}", "msiexec.exe")]
    [InlineData(true, null, "msiexec.exe")]
    public void SetupBundle_WithAGuidAsItsKey_IsNotAnMsiPackage(bool isMsi, string? command, string expected)
    {
        // Windows Installer does not know the GUID of a bundle: it reported "not installed" and the app stayed.
        var plan = UninstallCommandBuilder.Build(new InstalledApplicationRecord(
            "Brother iPrint&Scan", "17", null, null, command, isMsi, "{2b89dfb3-dc8b-44bd-a350-9f9fc80e8d7f}", false))!;
        Assert.Equal(expected, Path.GetFileName(plan.FileName), ignoreCase: true);
        if (expected == "Setup.exe") Assert.Equal(["/uninstall", "/quiet", "/norestart"], plan.Arguments);
    }

    [Theory]
    [InlineData(@"""C:\Program Files\totalcmd\tcunin64.exe""", "/7")]
    [InlineData(@"""C:\Program Files (x86)\Adobe\Adobe Creative Cloud\ACC\Creative Cloud Uninstaller.exe""", "-u")]
    public void SomeApps_HaveTheirOwnSilentSwitch(string command, string expected) =>
        Assert.Equal([expected], Plan(command)!.Arguments);

    [Fact]
    public void Office_IsRemovedWithoutAQuestion() =>
        Assert.Equal(
            ["scenario=install", "productstoremove=O365ProPlusRetail.16_tr-tr_x-none", "culture=tr-tr", "DisplayLevel=False"],
            Plan(@"""C:\Program Files\Common Files\Microsoft Shared\ClickToRun\OfficeClickToRun.exe"" scenario=install productstoremove=O365ProPlusRetail.16_tr-tr_x-none culture=tr-tr")!.Arguments);

    [Theory]
    [InlineData("Microsoft 365 Apps for enterprise - en-us", true)]
    [InlineData("Kurumlar için Microsoft 365 Uygulamaları - tr-tr", true)]
    [InlineData("Veeam Backup for Microsoft 365", false)]
    public void Office_IsFoundUnderItsTurkishNameToo(string displayName, bool isFound)
    {
        var office = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase().Single(e => e.WingetId == "Microsoft.Office");
        Assert.Equal(isFound, InstalledSoftwareDetector.MatchesWildcard(displayName, office.DetectionDisplayName!));
    }

    [Theory]
    [InlineData(20, false, InstallStatus.Succeeded)]
    [InlineData(20, true, InstallStatus.Failed)]
    [InlineData(21, false, InstallStatus.Failed)]
    public async Task ChromiumBrowserThatIsGone_IsRemoved_EvenIfAnEmptyFolderStays(int exitCode, bool isStillThere, InstallStatus expected)
    {
        // Measured with Brave: the files and the registration were gone, only a locked folder was left (code 20).
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var setup = Path.Combine(folder.CreateSubdirectory("Installer").FullName, "setup.exe");
            File.WriteAllText(setup, "test");
            var record = new InstalledApplicationRecord("Brave", "1", null, null, $"\"{setup}\" --uninstall", false, null, true);
            var runner = new Runner(exitCode);
            var package = new PackageDefinition { Id = "brave", DisplayName = "Brave", Version = "1", InstallerType = InstallerType.WinGet };
            var outcome = await new SoftwareUninstallService(runner, allowPerUserRecords: true, _ => runner.HasRun && !isStillThere ? null : record)
                .UninstallPackageAsync(package);
            Assert.Equal(expected, outcome.Status);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("Git.Git", "Git*", "Git")]
    [InlineData("Microsoft.Office", "Microsoft 365*", "Microsoft 365*|Kurumlar için Microsoft 365*")]
    [InlineData("Some.App", "Git*", "Git*")]
    [InlineData("Git.Git", "My Git*", "My Git*")]
    public void AppsSavedWithAnOldPattern_UseTheCorrectedOne(string wingetId, string saved, string expected)
    {
        var package = new PackageDefinition
        {
            Id = "app",
            DisplayName = "App",
            Detection = new DetectionRule { Type = DetectionType.RegistryUninstall, Target = saved, MinVersion = "2" },
            Source = new PackageSource { WingetId = wingetId }
        };
        var rule = InstalledSoftwareDetector.CurrentRule(package)!;
        Assert.Equal((expected, "2"), (rule.Target, rule.MinVersion));
    }

    [Fact]
    public void CatalogName_IsNotTurnedIntoAPattern()
    {
        // With a "*" behind "Git", GitHub CLI counts as Git and could be removed instead of it.
        var git = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase().Single(e => e.WingetId == "Git.Git");
        Assert.Equal("Git", WinGetCatalogSearchService.ToPackageDefinition(git).Detection!.Target);
    }

    [Theory]
    [InlineData(@"""C:\ProgramData\Package Cache\{1}\Brother iPrint&Scan Setup.exe"" /uninstall /quiet", true)]
    [InlineData(@"""C:\ProgramData\Package Cache\{1}\Setup.exe"" /uninstall & calc.exe", false)]
    [InlineData(@"""C:\ProgramData\Package Cache\{1}\Brother iPrint&Scan Setup.exe"" /uninstall & calc.exe", false)]
    [InlineData(@"""C:\ProgramData\Package Cache\{1}\a&b|c.exe"" /uninstall", false)]
    [InlineData(@"""C:\ProgramData\Package Cache\..\Other\a&b.exe"" /uninstall", false)]
    [InlineData(@"""C:\ProgramData\Package Cache Other\a&b.exe"" /uninstall", false)]
    [InlineData(@"""C:\Users\Public\Package Cache\a&b.exe"" /uninstall", false)]
    [InlineData(@"C:\ProgramData\Package Cache\{1}\a&b.exe /uninstall", false)]
    public void Ampersand_IsAcceptedOnlyInThePathOfASetupBundle(string command, bool accepted)
    {
        var plan = UninstallCommandBuilder.Build(new InstalledApplicationRecord("App", "1", null, command, null, false, null, false));
        Assert.Equal(accepted, plan is not null);
        if (accepted) Assert.Equal(["/uninstall", "/quiet", "/norestart"], plan!.Arguments);
    }

    [Fact]
    public void SetupBundle_NeverRestartsTheComputer()
    {
        var plan = UninstallCommandBuilder.Build(new InstalledApplicationRecord(
            "Runtime", "8", null, @"""C:\ProgramData\Package Cache\{2b89dfb3-dc8b-44bd-a350-9f9fc80e8d7f}\setup.exe"" /uninstall /quiet", null, false, "{2b89dfb3-dc8b-44bd-a350-9f9fc80e8d7f}", false))!;
        Assert.Equal(["/uninstall", "/quiet", "/norestart"], plan.Arguments);
    }

    [Theory]
    [InlineData("O365ProPlusRetail - tr-tr", 2)]
    [InlineData("VisioProRetail - tr-tr", 1)]
    [InlineData("Office365Backup", 1)]
    public async Task Office_IsRemovedInAllItsLanguages_AndNothingElse(string otherKey, int expectedRuns)
    {
        // A Turkish Windows gets Microsoft 365 in Turkish and in English, as two registrations of one product.
        const string uninstall = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var exe = Path.Combine(folder.FullName, "OfficeClickToRun.exe");
            File.WriteAllText(exe, "test");
            var left = new Queue<InstalledApplicationRecord>(new[] { "O365ProPlusRetail - en-us", otherKey }
                .Select(key => new InstalledApplicationRecord("Microsoft 365", "1", null, null, $"\"{exe}\" culture={key[^5..]}", false, null, false, RegistryKey: uninstall + key)));
            var runner = new Runner(0) { OnRun = () => left.Dequeue() };

            var outcome = await new SoftwareUninstallService(runner, allowPerUserRecords: true, _ => left.TryPeek(out var record) ? record : null)
                .UninstallPackageAsync(new PackageDefinition { Id = "office", DisplayName = "Microsoft 365" }, uninstall + "O365ProPlusRetail - en-us");

            Assert.Equal(InstallStatus.Succeeded, outcome.Status);
            Assert.Equal(expectedRuns, 2 - left.Count);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(3010, 0, InstallStatus.SucceededRebootRequired)]
    [InlineData(0, 5, InstallStatus.Failed)]
    [InlineData(0, null, InstallStatus.Succeeded)]
    public async Task Office_TellsTheResultOfAllItsLanguages(int first, int? second, InstallStatus expected)
    {
        const string uninstall = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\O365ProPlusRetail - ";
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var exe = Path.Combine(folder.FullName, "OfficeClickToRun.exe");
            File.WriteAllText(exe, "test");
            InstalledApplicationRecord Language(string culture) => new("Microsoft 365 - " + culture, "1", null, null, $"\"{exe}\" culture={culture}", false, null, false, RegistryKey: uninstall + culture);
            var runs = 0;
            var lookupsAfterFirst = 0;
            var runner = new SequenceRunner([first, second ?? 0], () => runs++);
            // Without a second code, Windows drops the second language by itself between the two steps.
            InstalledApplicationRecord? Find(PackageDefinition _) => runs switch
            {
                0 => Language("en-us"),
                1 when second is not null || lookupsAfterFirst++ < 2 => Language("tr-tr"),
                2 when second != 0 => Language("tr-tr"),
                _ => null
            };

            var outcome = await new SoftwareUninstallService(runner, allowPerUserRecords: true, Find)
                .UninstallPackageAsync(new PackageDefinition { Id = "office", DisplayName = "Microsoft 365" }, uninstall + "en-us");

            Assert.Equal(expected, outcome.Status);
            if (expected == InstallStatus.Failed) Assert.Contains("en-us", outcome.Message, StringComparison.Ordinal);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("O365ProPlusRetail - tr-tr", true)]
    [InlineData("7-Zip", false)]
    public void TheQuestionKnowsWhichAppsHaveMoreLanguages(string key, bool expected) =>
        Assert.Equal(expected, new InstalledApplicationRecord("App", "1", null, null, null, false, null, false,
            RegistryKey: @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + key).OfficeProduct is not null);

    private sealed class SequenceRunner(int[] exitCodes, Action onRun) : IProcessRunner
    {
        private int _next;

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            onRun();
            return Task.FromResult(new ProcessExecutionResult(exitCodes[_next++], false, "", "", TimeSpan.Zero));
        }
    }

    private sealed class Runner(int exitCode) : IProcessRunner
    {
        public bool HasRun { get; private set; }

        public Action? OnRun { get; init; }

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            HasRun = true;
            OnRun?.Invoke();
            return Task.FromResult(new ProcessExecutionResult(exitCode, false, "", "", TimeSpan.Zero));
        }
    }

    private static UninstallCommandPlan? Plan(string command) =>
        UninstallCommandBuilder.Build(new InstalledApplicationRecord("App", "1", null, null, command, false, null, false));

    [Theory]
    [InlineData("GitHub CLI", "Git", false)]
    [InlineData("GitHub Desktop", "Git", false)]
    [InlineData("Git", "Git", true)]
    [InlineData("Git version 2.51", "Git", true)]
    [InlineData("Notepad++ (64-bit x64)", "Notepad++", true)]
    [InlineData("Python 3.14.1 (64-bit)", "Python 3", true)]
    [InlineData("LibreOffice 26.8.3.1", "LibreOffice", true)]
    [InlineData("My Git", "Git", false)]
    public void NameWithoutAWildcard_OnlyMatchesWholeWords(string installed, string name, bool expected) =>
        Assert.Equal(expected, InstalledSoftwareDetector.StartsWithName(installed, name));
}
