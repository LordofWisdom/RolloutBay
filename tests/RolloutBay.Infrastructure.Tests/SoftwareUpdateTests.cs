using System.Globalization;
using System.Xml.Linq;
using RolloutBay.Application.Localization;
using RolloutBay.Application.Updates;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Ipc;
using RolloutBay.Infrastructure.Updates;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class SoftwareUpdateTests
{
    private const string EnglishTable =
        "\r   - \r   \\ \r                    \r" +
        "Name                     Id                         Version    Available Source\r\n" +
        "--------------------------------------------------------------------------------\r\n" +
        "7-Zip 24.09 (x64)        7zip.7zip                  24.09      26.03     winget\r\n" +
        "Visual Studio Code       Microsoft.VisualStudioCode < 1.95.0   1.117.0   winget\r\n" +
        "2 upgrades available.\r\n";

    private const string OnlySevenZip =
        "Name              Id        Version Available Source\n" +
        "---------------------------------------------------\n" +
        "7-Zip 24.09 (x64) 7zip.7zip 24.09   26.03     winget\n";

    private const string TwoApps =
        "Name Id  Version Available Source\n" +
        "---------------------------------\n" +
        "A    A.A 1       2         winget\n" +
        "B    B.B 1       2         winget\n";

    [Fact]
    public void Table_IsReadByColumnPosition()
    {
        var updates = WinGetUpgradeTable.Parse(EnglishTable);

        Assert.Equal(
            [("7zip.7zip", "7-Zip 24.09 (x64)", "24.09", "26.03"), ("Microsoft.VisualStudioCode", "Visual Studio Code", "< 1.95.0", "1.117.0")],
            updates.Select(u => (u.Id, u.Name, u.InstalledVersion, u.NewVersion)));
    }

    [Fact]
    public void Table_DoesNotDependOnTheLanguageOrTheSourceColumn()
    {
        const string turkish =
            "Ad                Kimlik         Sürüm Kullanılabilir\n" +
            "-----------------------------------------------------\n" +
            "Örnek Uygulama    Ornek.Uygulama 1.0   2.0\n" +
            "1 yükseltme mevcut.\n";

        var update = Assert.Single(WinGetUpgradeTable.Parse(turkish));
        Assert.Equal(("Ornek.Uygulama", "Örnek Uygulama", "1.0", "2.0"), (update.Id, update.Name, update.InstalledVersion, update.NewVersion));
    }

    [Fact]
    public void Table_CountsWideCharactersAsTwoCells()
    {
        const string wide =
            "Name     Id          Version Available Source\n" +
            "----------------------------------------------\n" +
            "微信     Tencent.WeC 3.9     4.0       winget\n";

        Assert.Equal("Tencent.WeC", Assert.Single(WinGetUpgradeTable.Parse(wide)).Id);
    }

    [Fact]
    public void Table_IncludesTheSecondListAndIgnoresShortenedOrStrangeIds()
    {
        const string two =
            "Name  Id          Version Available Source\n" +
            "------------------------------------------\n" +
            "App   Vendor.App  1.0     2.0       winget\n" +
            "Cut   Vendor.Lon… 1.0     2.0       winget\n" +
            "Bad   ../evil     1.0     2.0       winget\n" +
            "1 upgrades available.\n\n" +
            "The following packages have an upgrade available, but require explicit targeting for upgrade:\n" +
            "Name    Id            Version Available Source\n" +
            "----------------------------------------------\n" +
            "Discord Discord.Disc  1.0     1.1       winget\n";

        Assert.Equal(["Vendor.App", "Discord.Disc"], WinGetUpgradeTable.Parse(two).Select(u => u.Id));
    }

    [Theory]
    [InlineData("")]
    [InlineData("No installed package found matching input criteria.")]
    [InlineData("-----------\n")]
    public void Table_WithoutRows_IsEmpty(string output) => Assert.Empty(WinGetUpgradeTable.Parse(output));

    [Fact]
    public async Task Scan_AsksOnlyTheCommunitySource_AndMarksPerUserApps()
    {
        var runner = new FakeRunner(EnglishTable) { MachineOutput = OnlySevenZip };

        var result = await new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: false).ScanAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal([false, true], result.Updates.Select(u => u.IsPerUser));
        string[] arguments = ["upgrade", "--source", "winget", "--accept-source-agreements", "--disable-interactivity"];
        Assert.Equal(arguments, runner.Requests[0].Arguments);
        Assert.Equal([.. arguments, "--scope", "machine"], runner.Requests[1].Arguments);
        Assert.All(runner.Requests, r => Assert.True(r.Utf8Output));
    }

    [Fact]
    public async Task Scan_WithAdministratorRights_NeverLooksAtTheAppsOfTheUser()
    {
        var runner = new FakeRunner(EnglishTable);
        await new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: true).ScanAsync(CancellationToken.None);
        Assert.Equal(["--scope", "machine"], Assert.Single(runner.Requests).Arguments.TakeLast(2));
    }

    [Fact]
    public async Task Scan_DoesNotSayUpToDate_WhenNoRowCouldBeRead()
    {
        var result = await new UpdateScanner(new FakeRunner(
            "Name Id  Version Available Source\n---------------------------------\nBroken row that does not fit the table at all\n1 upgrades available.\n"), @"C:\winget.exe", onlyForEveryone: true).ScanAsync(CancellationToken.None);
        Assert.Equal((UpdateScanProblem.Failed, 1), (result.Problem, result.Unreadable));
    }

    [Fact]
    public async Task WinGetOutput_IsReadAsUtf8()
    {
        // The real program writes UTF-8 bytes; without the setting "Ö" becomes two characters and moves the columns.
        var file = Path.Combine(Path.GetTempPath(), $"rb-utf8-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(file, "Örnek Şirketi", new System.Text.UTF8Encoding(false), CancellationToken.None);
        try
        {
            var run = await new RolloutBay.Infrastructure.Execution.ProcessJobRunner(isElevated: false).RunAsync(
                new ProcessExecutionRequest(Path.Combine(System.Environment.SystemDirectory, "findstr.exe"), ["nek", file], Utf8Output: true), CancellationToken.None);
            Assert.Equal("Örnek Şirketi", run.StandardOutput.Trim());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void AppsThatAskForIt_AreNotUpdatedByThemselves()
    {
        const string two =
            "Name  Id          Version Available Source\n" +
            "------------------------------------------\n" +
            "App   Vendor.App  1.0     2.0       winget\n" +
            "1 upgrades available.\n\n" +
            "The following packages have an upgrade available, but require explicit targeting for upgrade:\n" +
            "Name    Id            Version Available Source\n" +
            "----------------------------------------------\n" +
            "Discord Discord.Disc  1.0     1.1       winget\n";
        Assert.Equal([false, true], WinGetUpgradeTable.Parse(two).Select(u => u.IsOnlyOnRequest));
    }

    [Theory]
    [InlineData(@"""C:\Program Files\Git\unins001.exe""", null, false, true)]
    [InlineData(@"""C:\Open\unins001.exe""", null, false, false)]
    [InlineData(@"""C:\Program Files\App\u.exe""", @"""C:\Open\u.exe"" /S", false, false)]
    [InlineData("cmd.exe /c del x", null, false, false)]
    [InlineData("MsiExec.exe /X{1}", null, true, true)]
    [InlineData(null, null, false, true)]
    public void MachineUpdate_NeedsAnUninstallerThatOthersCannotReplace(string? command, string? quiet, bool isMsi, bool allowed) =>
        Assert.Equal(allowed, MachineUpdatePolicy.FindProblem([new MachineAppRecord(isMsi, command, quiet)], file => file.StartsWith(@"C:\Open", StringComparison.Ordinal)) is null);

    [Fact]
    public void MachineUpdate_OfAnUnknownApp_IsRefused() => Assert.NotNull(MachineUpdatePolicy.FindProblem([], _ => false));

    [Fact]
    public void MachineUpdate_FollowsANameThatWinGetShortened()
    {
        var protectedApp = new MachineAppRecord(false, @"C:\Program Files\A\unins.exe", null);
        var openApp = new MachineAppRecord(false, @"C:\Open\unins.exe", null);
        var installed = new[] { ("Visual Tool 2026 Professional", protectedApp), ("Visual Tool 2026 Preview", openApp), ("Other", openApp) };

        Assert.Equal([protectedApp], MachineUpdatePolicy.FindRecords("visual tool 2026 professional ", installed));
        Assert.Equal([protectedApp, openApp], MachineUpdatePolicy.FindRecords("Visual Tool 2026 Pr\u2026", installed));
        Assert.Empty(MachineUpdatePolicy.FindRecords("Visual Tool 2026 Pr", installed));
    }

    [Fact]
    public async Task AdministratorUpdate_ChecksEveryEntryWithTheSameId()
    {
        const string table =
            "Name Id  Version Available\n" +
            "--------------------------\n" +
            "Safe A.A 1       2        \n" +
            "Open A.A 0       2        \n" +
            "2 upgrades available.\n";
        var runner = new FakeRunner(table);
        var scanner = new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: true);
        var updater = new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true);
        string? FindProblem(string name) => name == "Open" ? "open folder" : null;

        var report = await AutomaticUpdateService.RunAsync(new UpdateInstruction(UpdateMode.Automatic, null, 12, []), scanner, updater, FindProblem, null, cancellationToken: CancellationToken.None);
        Assert.Equal(ErrorCategory.SecurityPolicyViolation, Assert.Single(report.Outcomes).ErrorCategory);

        var outcomes = new List<InstallOutcome>();
        await WorkerBatchExecutor.ExecuteUpdateBatchAsync(
            scanner, updater, FindProblem,
            new IpcExecuteBatchRequest(Guid.NewGuid(), InstallMode.OnlineOnly, [WorkerBatchExecutor.ToPackage(new AvailableUpdate("A.A", "Safe", "1", "2"))], new Dictionary<string, string>(), WorkerBatchOperation.Update),
            outcome => { outcomes.Add(outcome); return Task.CompletedTask; }, _ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(ErrorCategory.SecurityPolicyViolation, Assert.Single(outcomes).ErrorCategory);
        Assert.DoesNotContain(runner.Requests, r => r.Arguments.Contains("--id"));
    }

    [Fact]
    public async Task AnUpdateThatChangedNothing_IsNotCalledDone()
    {
        var instruction = new UpdateInstruction(UpdateMode.Automatic, null, 12, []);
        var runner = new FakeRunner(TwoApps) { KeepsOldVersion = true };
        var updater = new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true);

        var report = await AutomaticUpdateService.RunAsync(instruction, new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: true), updater, _ => null, null, cancellationToken: CancellationToken.None);

        Assert.All(report.Outcomes, o => Assert.Equal((InstallStatus.Failed, ErrorCategory.PostVerificationFailed, false), (o.Status, o.ErrorCategory, o.VerificationPassed)));
    }

    [Fact]
    public async Task Reminder_LeavesAppsAloneThatUpdateOnlyOnRequest_AndDoesNotRepeatItself()
    {
        const string perUser =
            "Name Id  Version Available\n" +
            "--------------------------\n" +
            "A    A.A 1       2        \n" +
            "1 upgrades available.\n\n" +
            "The following packages need to be named:\n" +
            "Name Id  Version Available\n" +
            "--------------------------\n" +
            "B    B.B 1       2        \n";
        var runner = new FakeRunner(perUser) { MachineOutput = "", KeepsOldVersion = true };
        var scanner = new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: false);
        var updater = new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: false);
        var folder = Directory.CreateTempSubdirectory("rb-reminder-").FullName;
        try
        {
            var instruction = new UpdateInstruction(UpdateMode.Automatic, null, 9, []);
            var first = await UpdateReminder.RunAsync(instruction, scanner, updater, folder, CancellationToken.None);
            Assert.Equal(["A.A"], first.Installed.Select(o => o.PackageId));
            Assert.Empty(first.Open);

            var second = await UpdateReminder.RunAsync(instruction, scanner, updater, folder, CancellationToken.None);
            Assert.Empty(second.Installed);
            Assert.Single(runner.Requests, r => r.Arguments.Contains("--id"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void InstallScript_LoadsNoModulesOfTheUser()
    {
        // Windows PowerShell looks for modules in the documents of the user first, also with administrator rights.
        var script = File.ReadAllText(Path.Combine(DesktopXamlTests.RepositoryRoot(), "scripts", "install", "Install-RolloutBay.ps1"));
        var body = script[(script.IndexOf("[switch]$Quiet", StringComparison.Ordinal) + "[switch]$Quiet".Length)..].TrimStart(' ', '\r', '\n', ')');
        var firstStatement = body.Split('\n').Select(l => l.Trim()).First(l => l.Length > 0 && !l.StartsWith('#'));
        Assert.Equal("$env:PSModulePath = \"$PSHOME\\Modules\"", firstStatement);
    }

    [Fact]
    public async Task WorkerUpdates_RefuseWhatTheCallerCannotKnow()
    {
        var runner = new FakeRunner(TwoApps);
        var outcomes = new List<InstallOutcome>();
        var request = new IpcExecuteBatchRequest(
            Guid.NewGuid(), InstallMode.OnlineOnly,
            [WorkerBatchExecutor.ToPackage(new AvailableUpdate("A.A", "Trusted name", "1", "2")), WorkerBatchExecutor.ToPackage(new AvailableUpdate("Evil.App", "B", "1", "2"))],
            new Dictionary<string, string>(), WorkerBatchOperation.Update);

        await WorkerBatchExecutor.ExecuteUpdateBatchAsync(
            new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: true), new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true),
            name => name == "A" ? "open folder" : null, request,
            outcome => { outcomes.Add(outcome); return Task.CompletedTask; },
            _ => Task.CompletedTask,
            CancellationToken.None);

        Assert.All(outcomes, o => Assert.Equal(ErrorCategory.SecurityPolicyViolation, o.ErrorCategory));
        Assert.Single(runner.Requests); // only the list, no update
    }

    [Fact]
    public async Task AutomaticRun_DoesNotRepeatAnUpdateThatChangesNothing()
    {
        var runner = new FakeRunner(TwoApps) { KeepsOldVersion = true };
        var updater = new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true);
        var scanner = new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: true);
        var instruction = new UpdateInstruction(UpdateMode.Automatic, null, 12, []);

        var first = await AutomaticUpdateService.RunAsync(instruction, scanner, updater, _ => null, null, cancellationToken: CancellationToken.None);
        var second = await AutomaticUpdateService.RunAsync(instruction, scanner, updater, _ => null, first, cancellationToken: CancellationToken.None);
        var third = await AutomaticUpdateService.RunAsync(instruction, scanner, updater, _ => null, second, cancellationToken: CancellationToken.None);

        Assert.Equal(2, runner.Requests.Count(r => r.Arguments.Contains("--id")));
        Assert.All(first.Outcomes.Concat(second.Outcomes).Concat(third.Outcomes), o => Assert.Equal(ErrorCategory.PostVerificationFailed, o.ErrorCategory));
    }

    [Fact]
    public async Task AutomaticRun_WaitsUntilANewVersionIsOldEnough()
    {
        var runner = new FakeRunner(TwoApps) { KeepsOldVersion = true };
        var updater = new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true);
        var scanner = new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: true);
        var instruction = new UpdateInstruction(UpdateMode.Automatic, null, 12, [], WaitDays: 3);
        var start = new DateTimeOffset(2026, 12, 1, 12, 5, 0, TimeSpan.Zero);
        Task<AutomaticUpdateReport> Run(double days, AutomaticUpdateReport? previous) => AutomaticUpdateService.RunAsync(
            instruction, scanner, updater, _ => null, previous, new FixedClock(start.AddDays(days)));

        var first = await Run(0, null);
        var second = await Run(2, first);
        Assert.Empty(first.Outcomes.Concat(second.Outcomes));
        Assert.DoesNotContain(runner.Requests, r => r.Arguments.Contains("--id"));

        // The task started five minutes earlier than on the first day.
        var third = await Run(3 - (5 / 1440.0), second);
        Assert.Equal(2, third.Outcomes.Count);
    }

    [Fact]
    public async Task AutomaticRun_KeepsTheWaitingTime_WhenAScanFails()
    {
        var known = new Dictionary<string, DateTimeOffset> { ["A.A|2"] = DateTimeOffset.UtcNow };
        var runner = new FakeRunner("", unchecked((int)0x80072EE7));
        var report = await AutomaticUpdateService.RunAsync(
            new UpdateInstruction(UpdateMode.Automatic, null, 12, [], WaitDays: 3), new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: true),
            new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true), _ => null, new AutomaticUpdateReport(DateTimeOffset.UtcNow, true, [], known));

        Assert.Equal(known, report.FirstSeen);
    }

    [Fact]
    public void AppWithFrequentReleases_IsStillUpdated()
    {
        // A browser with a new version every four days and a run every four days: no version ever gets five days old.
        var start = DateTimeOffset.UtcNow.AddDays(-100);
        IReadOnlyDictionary<string, DateTimeOffset>? seen = null;
        var installedOn = new List<int>();
        for (var day = 0; day <= 28; day += 4)
        {
            var update = new AvailableUpdate("A.Browser", "Browser", "1", $"{day + 2}");
            seen = UpdateDelay.Remember([update], seen, start.AddDays(day));
            if (!UpdateDelay.IsDue(update, 5, seen, start.AddDays(day))) continue;
            installedOn.Add(day);
            seen = UpdateDelay.WithoutTried(seen, [new InstallOutcome("a.browser", "Browser", update.NewVersion, InstallStatus.Succeeded, InstallMode.OnlineOnly, 0, ErrorCategory.None, "", true, start, start)]);
        }

        // At the latest after twice the time, counted again from zero after every update.
        Assert.Equal([12, 28], installedOn);
    }

    [Fact]
    public void NewVersion_IsNotInstalledTheFirstTimeAWeeklyRunSeesIt()
    {
        var start = DateTimeOffset.UtcNow.AddDays(-60);
        IReadOnlyDictionary<string, DateTimeOffset>? seen = null;
        var installedOn = new List<int>();
        foreach (var day in new[] { 0, 7, 14 })
        {
            var update = new AvailableUpdate("A.A", "A", "1", day == 0 ? "2" : "3");
            seen = UpdateDelay.Remember([update], seen, start.AddDays(day));
            if (UpdateDelay.IsDue(update, 3, seen, start.AddDays(day), isWeekly: true)) installedOn.Add(day);
        }

        Assert.Equal([14], installedOn);
    }

    [Fact]
    public void FailedUpdate_DoesNotShortenTheWaitOfTheNextVersion()
    {
        var start = DateTimeOffset.UtcNow.AddDays(-60);
        var update = new AvailableUpdate("A.A", "A", "1", "2");
        var seen = UpdateDelay.Remember([update], null, start);
        seen = UpdateDelay.WithoutTried(UpdateDelay.Remember([update], seen, start.AddDays(20)),
            [new InstallOutcome("A.A", "A", "2", InstallStatus.Failed, InstallMode.OnlineOnly, 1, ErrorCategory.InstallerError, "", false, start, start)]);

        Assert.True(UpdateDelay.IsDue(update, 3, UpdateDelay.Remember([update], seen, start.AddDays(21)), start.AddDays(21)));
        var newer = update with { NewVersion = "3" };
        Assert.False(UpdateDelay.IsDue(newer, 3, UpdateDelay.Remember([newer], seen, start.AddDays(21)), start.AddDays(21)));
    }

    [Fact]
    public async Task ExcludedApp_StartsItsWaitWhenItIsNoLongerExcluded()
    {
        var runner = new FakeRunner(TwoApps);
        var report = await AutomaticUpdateService.RunAsync(
            new UpdateInstruction(UpdateMode.Automatic, null, 12, ["A.A"], WaitDays: 3), new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: true),
            new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true), _ => null, null, cancellationToken: CancellationToken.None);

        Assert.DoesNotContain(report.FirstSeen!.Keys, k => k.StartsWith("A.A", StringComparison.Ordinal));
        Assert.NotEmpty(report.FirstSeen);
    }

    [Fact]
    public void WaitingTime_StartsAgainForANewerVersion_AndIgnoresAWrongClock()
    {
        var now = DateTimeOffset.UtcNow;
        var update = new AvailableUpdate("A.A", "A", "1", "2");
        var seen = UpdateDelay.Remember([update], null, now.AddDays(-10));

        Assert.True(UpdateDelay.IsDue(update, 7, UpdateDelay.Remember([update], seen, now), now));
        var newer = update with { NewVersion = "3" };
        Assert.False(UpdateDelay.IsDue(newer, 7, UpdateDelay.Remember([newer], seen, now), now));
        Assert.True(UpdateDelay.IsDue(newer, 0, UpdateDelay.Remember([newer], seen, now), now));
        var future = UpdateDelay.Remember([update], UpdateDelay.Remember([update], null, now.AddYears(5)), now);
        Assert.True(UpdateDelay.IsDue(update, 7, future, now.AddDays(7)));
        Assert.False(new UpdateInstruction(UpdateMode.Automatic, null, 12, [], WaitDays: 31).IsValid);
    }

    [Fact]
    public async Task AutomaticRun_RemembersTheVainUpdate_WhenALaterScanFails()
    {
        var instruction = new UpdateInstruction(UpdateMode.Automatic, null, 12, []);
        async Task<AutomaticUpdateReport> Run(FakeRunner runner, AutomaticUpdateReport? previous) => await AutomaticUpdateService.RunAsync(
            instruction, new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: true), new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true),
            _ => null, previous, cancellationToken: CancellationToken.None);

        var working = new FakeRunner(TwoApps) { KeepsOldVersion = true };
        var offline = await Run(new FakeRunner("", unchecked((int)0x80072EE7)), await Run(working, null));
        await Run(working, offline);

        Assert.False(offline.ScanSucceeded);
        Assert.Equal(2, working.Requests.Count(r => r.Arguments.Contains("--id")));
    }

    /// <summary>WinGet lists an app until every installed copy is new, so another old copy does not make the update a failure.</summary>
    [Theory]
    [InlineData("1", false, false)]
    [InlineData("1.5", false, true)]
    [InlineData("1", true, true)]
    public void AnotherOldCopyOfTheApp_DoesNotMakeTheUpdateAFailure(string stillInstalled, bool isPerUser, bool isUpdated)
    {
        var now = DateTimeOffset.UtcNow;
        var outcome = new InstallOutcome("A.A", "A", "2", InstallStatus.Succeeded, InstallMode.OnlineOnly, null, ErrorCategory.None, "", true, now, now);

        var confirmed = AutomaticUpdateService.Confirm(
            outcome, new AvailableUpdate("A.A", "A", "1", "2"), new UpdateScanResult([new AvailableUpdate("A.A", "A", stillInstalled, "2", isPerUser)]));

        Assert.Equal(isUpdated, confirmed.VerificationPassed);
        // The other copy gets its turn in the next run.
        Assert.Equal(!isUpdated, AutomaticUpdateService.WasTriedInVain(new AutomaticUpdateReport(now, true, [confirmed]), new AvailableUpdate("A.A", "A", stillInstalled, "2")));
    }

    /// <summary>Removing RolloutBay deletes the reminder but keeps the settings of the user; a new installation must bring it back.</summary>
    [Theory]
    [InlineData(UpdateMode.Notify, false, true)]
    [InlineData(UpdateMode.Notify, true, false)]
    [InlineData(UpdateMode.Off, false, false)]
    public async Task MissingReminder_IsCreatedAgain(UpdateMode mode, bool exists, bool isCreated)
    {
        var runner = new FakeRunner("");
        if (!exists) runner.ExitCodes["/Query"] = 1;

        await UpdateTasks.RestoreReminderAsync(runner, @"C:\a.exe", Path.GetTempPath(), new UpdateInstruction(mode, null, 9, []));

        Assert.Equal(isCreated, runner.Requests.Any(r => r.Arguments.Contains("/Create")));
    }

    [Fact]
    public void VainUpdate_DoesNotBlameTheInstaller()
    {
        var localization = new LocalizationService();
        localization.SetCulture("en-US");
        var now = DateTimeOffset.UtcNow;

        var text = new UpdateTexts(localization).Outcome(
            new InstallOutcome("A", "A", "2", InstallStatus.Failed, InstallMode.OnlineOnly, null, ErrorCategory.PostVerificationFailed, "", false, now, now));

        Assert.Equal("The installer finished, but the old version is still there. Update it from within the app.", text);
    }

    [Fact]
    public void Instruction_OfTheComputerDecides_AndIgnoredAppsStayIgnored()
    {
        var own = new UpdateInstruction(UpdateMode.Automatic, null, 9, ["A.B"]);
        Assert.Equal(UpdateMode.Notify, UpdateInstruction.Effective(own, UpdateInstruction.None).Mode);

        var both = UpdateInstruction.Effective(own, new UpdateInstruction(UpdateMode.Automatic, null, 12, ["C.D"]));
        Assert.Equal((UpdateMode.Automatic, 12), (both.Mode, both.Hour));
        Assert.Equal(["C.D", "A.B"], both.ExcludedIds);
    }

    [Theory]
    [InlineData(unchecked((int)0x8A150014), true)] // nothing found: everything is up to date
    [InlineData(unchecked((int)0x8A15002B), true)]
    [InlineData(unchecked((int)0x8A150107), false)]
    [InlineData(unchecked((int)0x80072EE7), false)]
    public async Task Scan_TellsAnErrorFromNothingFound(int exitCode, bool succeeded)
    {
        var scanner = new UpdateScanner(new FakeRunner("", exitCode), @"C:\winget.exe", onlyForEveryone: true);
        Assert.Equal(succeeded, (await scanner.ScanAsync(CancellationToken.None)).Succeeded);
    }

    [Fact]
    public async Task Scan_WithoutWinGet_SaysSo()
    {
        var result = await new UpdateScanner(new FakeRunner(""), null, onlyForEveryone: true).ScanAsync(CancellationToken.None);
        Assert.Equal(UpdateScanProblem.WinGetMissing, result.Problem);
    }

    [Fact]
    public async Task AnotherSourceBehindTheSameName_IsNeitherAskedNorInstalledFrom()
    {
        var runner = new FakeRunner(EnglishTable) { Source = SecurityInsightTests.OfficialSource.Replace("cdn.winget.microsoft.com", "winget.example.org", StringComparison.Ordinal) };
        Assert.Equal(UpdateScanProblem.UntrustedSource, (await new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: false).ScanAsync()).Problem);
        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, (await new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true).UpdateAsync("7zip.7zip", "7-Zip", "1")).ErrorCategory);
        var adapter = InstallerAdapterFactory.CreateDefault(runner, wingetExecutable: @"C:\winget.exe").Resolve(InstallerType.WinGet);
        PackageDefinition Package(string id) => new() { Id = "x", DisplayName = "X", Version = "1", InstallerType = InstallerType.WinGet, Source = new PackageSource { WingetId = id } };
        Assert.Equal(ErrorCategory.IntegrityVerificationFailed, (await adapter.InstallAsync(Package("7zip.7zip"), "", InstallMode.OnlineOnly)).ErrorCategory);
        Assert.Empty(runner.Requests);

        // Apps from the Microsoft Store do not come from that source.
        await adapter.InstallAsync(Package("9NBLGGH4NNS1"), "", InstallMode.OnlineOnly);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task Upgrade_TargetsExactlyOneIdFromTheCommunitySource()
    {
        var runner = new FakeRunner("");
        var outcome = await new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true).UpdateAsync("7zip.7zip", "7-Zip", "26.03", CancellationToken.None);

        Assert.Equal(InstallStatus.Succeeded, outcome.Status);
        var request = Assert.Single(runner.Requests);
        Assert.Equal(
            ["upgrade", "--id", "7zip.7zip", "--exact", "--silent", "--source", "winget", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity", "--scope", "machine"],
            request.Arguments);
        Assert.True(request.TimeoutSeconds >= 1800);
    }

    [Theory]
    [InlineData("--all")]
    [InlineData("a b")]
    [InlineData("x\" --override \"y")]
    [InlineData("")]
    public async Task Upgrade_RefusesAnythingThatIsNotAnId(string id)
    {
        var runner = new FakeRunner("");
        var outcome = await new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true).UpdateAsync(id, "x", "1", CancellationToken.None);

        Assert.Equal(ErrorCategory.SecurityPolicyViolation, outcome.ErrorCategory);
        Assert.Empty(runner.Requests);
    }

    [Theory]
    [InlineData(0x8A150109, InstallStatus.SucceededRebootRequired, ErrorCategory.None)]
    [InlineData(0x8A15010B, InstallStatus.SucceededRebootRequired, ErrorCategory.None)]
    [InlineData(0x8A150101, InstallStatus.Failed, ErrorCategory.AppInUse)]
    [InlineData(0x8A150103, InstallStatus.Failed, ErrorCategory.AppInUse)]
    [InlineData(0x8A150111, InstallStatus.Failed, ErrorCategory.AppInUse)]
    [InlineData(0x8A150107, InstallStatus.Failed, ErrorCategory.NetworkInterrupted)]
    [InlineData(0x8A15002B, InstallStatus.SkippedAlreadyInstalled, ErrorCategory.None)]
    [InlineData(0x8A150011, InstallStatus.Failed, ErrorCategory.IntegrityVerificationFailed)]
    [InlineData(0x8A150014, InstallStatus.Failed, ErrorCategory.SourceNotFound)]
    [InlineData(1u, InstallStatus.Failed, ErrorCategory.InstallerError)]
    public async Task Upgrade_ExplainsTheExitCode(uint exitCode, InstallStatus status, ErrorCategory category)
    {
        var runner = new FakeRunner("", unchecked((int)exitCode));
        var outcome = await new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true).UpdateAsync("A.B", "A", "1", CancellationToken.None);
        Assert.Equal((status, category), (outcome.Status, outcome.ErrorCategory));
    }

    [Theory]
    [InlineData(24, "A.B", false)]
    [InlineData(-1, "A.B", false)]
    [InlineData(12, "A B", false)]
    [InlineData(12, "A.B", true)]
    public void Instruction_IsCheckedBeforeUse(int hour, string excluded, bool valid) =>
        Assert.Equal(valid, new UpdateInstruction(UpdateMode.Automatic, DayOfWeek.Monday, hour, [excluded]).IsValid);

    [Fact]
    public void Instruction_SurvivesAFile_AndADamagedFileMeansOff()
    {
        var file = Path.Combine(Path.GetTempPath(), "rb-update-" + Guid.NewGuid().ToString("N"), "updates.json");
        try
        {
            var instruction = new UpdateInstruction(UpdateMode.Notify, null, 9, ["A.B"]);
            Assert.True(UpdateInstructionStore.TrySave(file, instruction));
            var loaded = UpdateInstructionStore.Load(file);
            Assert.Equal((UpdateMode.Notify, null, 9), (loaded.Mode, loaded.Day, loaded.Hour));
            Assert.Equal(["A.B"], loaded.ExcludedIds);

            File.WriteAllText(file, """{"mode":"Automatic","hour":99}""");
            Assert.Equal(UpdateMode.Off, UpdateInstructionStore.Load(file).Mode);
            File.WriteAllText(file, "{");
            Assert.Equal(UpdateMode.Off, UpdateInstructionStore.Load(file).Mode);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    [Fact]
    public void ReminderTask_RunsWithoutAdministratorRights()
    {
        var xml = XDocument.Parse(UpdateTasks.CreateReminderXml(@"C:\Araçlar & co\RolloutBay.Desktop.exe", "S-1-5-21-1", new UpdateInstruction(UpdateMode.Notify, null, 9, [])));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("LeastPrivilege", xml.Descendants(ns + "RunLevel").Single().Value);
        Assert.Equal("S-1-5-21-1", xml.Descendants(ns + "Principal").Single().Element(ns + "UserId")!.Value);
        Assert.Equal(@"""C:\Araçlar & co\RolloutBay.Desktop.exe""", xml.Descendants(ns + "Command").Single().Value);
        Assert.Equal("--check-updates", xml.Descendants(ns + "Arguments").Single().Value);
        Assert.Single(xml.Descendants(ns + "ScheduleByDay"));
        Assert.Contains("T09:00:00", xml.Descendants(ns + "StartBoundary").Single().Value, StringComparison.Ordinal);
        Assert.Contains("T09:30:00", UpdateTasks.CreateReminderXml(@"C:\a.exe", "S-1-5-21-1", new UpdateInstruction(UpdateMode.Automatic, null, 9, [])), StringComparison.Ordinal);
    }

    [Fact]
    public void AutomaticTask_RunsTheWorkerAsSystemOnTheChosenDay()
    {
        var xml = XDocument.Parse(UpdateTasks.CreateAutomaticXml(@"C:\Program Files\RolloutBay\RolloutBay.Worker.exe", new UpdateInstruction(UpdateMode.Automatic, DayOfWeek.Friday, 18, [])));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("S-1-5-18", xml.Descendants(ns + "Principal").Single().Element(ns + "UserId")!.Value);
        Assert.Equal("--scheduled-update", xml.Descendants(ns + "Arguments").Single().Value);
        Assert.Single(xml.Descendants(ns + "Friday"));
        Assert.Equal("true", xml.Descendants(ns + "StartWhenAvailable").Single().Value);
        Assert.Equal("true", xml.Descendants(ns + "RunOnlyIfNetworkAvailable").Single().Value);
        Assert.Equal("IgnoreNew", xml.Descendants(ns + "MultipleInstancesPolicy").Single().Value);
    }

    [Fact]
    public async Task AutomaticUpdates_AreRefusedWhenOthersCouldReplaceTheProgram()
    {
        var folder = Directory.CreateTempSubdirectory("rb-open-").FullName;
        try
        {
            var worker = Path.Combine(folder, "RolloutBay.Worker.exe");
            await File.WriteAllTextAsync(worker, "x", CancellationToken.None);
            var runner = new FakeRunner("");
            var service = new AutomaticUpdateService(runner, worker, Path.Combine(folder, "state"));

            var outcome = await service.ConfigureAsync(new UpdateInstruction(UpdateMode.Automatic, null, 12, []), CancellationToken.None);

            Assert.Equal(ErrorCategory.SecurityPolicyViolation, outcome.ErrorCategory);
            Assert.Empty(runner.Requests);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task AutomaticRun_LeavesExcludedAppsAlone_AndGoesOnAfterAFailure()
    {
        const string table =
            "Name Id  Version Available Source\n" +
            "---------------------------------\n" +
            "A    A.A 1       2         winget\n" +
            "B    B.B 1       2         winget\n" +
            "C    C.C 1       2         winget\n";
        var runner = new FakeRunner(table);
        runner.ExitCodes["A.A"] = 1;

        var report = await AutomaticUpdateService.RunAsync(
            new UpdateInstruction(UpdateMode.Automatic, null, 12, ["b.b"]), new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: true),
            new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true), _ => null, null, cancellationToken: CancellationToken.None);

        Assert.Equal([("A.A", InstallStatus.Failed), ("C.C", InstallStatus.Succeeded)], report.Outcomes.Select(o => (o.PackageId, o.Status)));
    }

    [Theory]
    [InlineData(UpdateMode.Off)]
    [InlineData(UpdateMode.Notify)]
    public async Task AutomaticRun_DoesNothingWithoutThatInstruction(UpdateMode mode)
    {
        var runner = new FakeRunner(EnglishTable);
        var report = await AutomaticUpdateService.RunAsync(
            new UpdateInstruction(mode, null, 12, []), new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: true),
            new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true), _ => null, null, cancellationToken: CancellationToken.None);

        Assert.Empty(report.Outcomes);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task WorkerUpdates_ReportEveryApp_AndGoOnAfterAFailure()
    {
        var runner = new FakeRunner(TwoApps);
        runner.ExitCodes["A.A"] = 1;
        var started = new List<string>();
        var outcomes = new List<InstallOutcome>();
        var request = new IpcExecuteBatchRequest(
            Guid.NewGuid(), InstallMode.OnlineOnly,
            [WorkerBatchExecutor.ToPackage(new AvailableUpdate("A.A", "A", "1", "2")), WorkerBatchExecutor.ToPackage(new AvailableUpdate("B.B", "B", "1", "2"))],
            new Dictionary<string, string>(), WorkerBatchOperation.Update);

        await WorkerBatchExecutor.ExecuteUpdateBatchAsync(
            new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: true), new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: true), _ => null, request,
            outcome => { outcomes.Add(outcome); return Task.CompletedTask; },
            id => { started.Add(id); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.Equal(["A.A", "B.B"], started);
        Assert.Equal([InstallStatus.Failed, InstallStatus.Succeeded], outcomes.Select(o => o.Status));
    }

    [Fact]
    public async Task WorkerUpdates_WhenStopped_SayWhichAppWasInterrupted()
    {
        using var stop = new CancellationTokenSource();
        var outcomes = new List<InstallOutcome>();
        var request = new IpcExecuteBatchRequest(
            Guid.NewGuid(), InstallMode.OnlineOnly, [WorkerBatchExecutor.ToPackage(new AvailableUpdate("A.A", "A", "1", "2"))],
            new Dictionary<string, string>(), WorkerBatchOperation.Update);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkerBatchExecutor.ExecuteUpdateBatchAsync(
            new UpdateScanner(new FakeRunner(TwoApps), @"C:\winget.exe", onlyForEveryone: true),
            new WinGetUpdater(new FakeRunner("") { BeforeRun = stop.Cancel }, @"C:\winget.exe", onlyForEveryone: true), _ => null, request,
            outcome => { outcomes.Add(outcome); return Task.CompletedTask; },
            _ => Task.CompletedTask,
            stop.Token));

        Assert.Equal(InstallStatus.Cancelled, Assert.Single(outcomes).Status);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    public void Texts_ExistForEveryStepAndOutcome(string culture)
    {
        var localization = new LocalizationService();
        localization.SetCulture(culture);
        var texts = new UpdateTexts(localization);
        var now = DateTimeOffset.UtcNow;
        var all = Enum.GetValues<UpdateStep>().SelectMany(step => new[] { texts.Title(step, 1), texts.Title(step, 3), texts.Detail(step) })
            .Concat(from status in Enum.GetValues<InstallStatus>()
                    from category in Enum.GetValues<ErrorCategory>()
                    select texts.Outcome(new InstallOutcome("A", "A", "1", status, InstallMode.OnlineOnly, null, category, "", false, now, now)))
            .Concat(Enum.GetValues<UpdateMode>().Select(mode => texts.Schedule(new UpdateInstruction(mode, null, 9, []), CultureInfo.GetCultureInfo(culture).DateTimeFormat)))
            .Concat([texts.Pill(1), texts.Pill(2), texts.UpdateButton(1), texts.UpdateButton(2)]);

        Assert.All(all, text => Assert.False(text.Length == 0 || text.StartsWith("Updates.", StringComparison.Ordinal), text));
    }

    [Fact]
    public void Notification_IsShownOnlyWhenThereIsSomethingToTell()
    {
        var localization = new LocalizationService();
        localization.SetCulture("en-US");
        var texts = new UpdateTexts(localization);
        var updates = "ABCDE".Select(n => new AvailableUpdate(n + ".X", n.ToString(), "1", "2")).ToList();

        Assert.Null(texts.Notification([], []));
        Assert.Equal("5 apps have a newer version", texts.Notification([], updates)!.Value.Title);
        Assert.Contains("A, B, C and 2 more", texts.Notification([], updates)!.Value.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en-US", null, "Current: installs every day at 12:00 by itself.")]
    [InlineData("en-US", DayOfWeek.Monday, "Current: installs on Monday at 12:00 by itself.")]
    [InlineData("tr-TR", null, "Şu an: her gün 12:00 kendiliğinden kurulur.")]
    public void Schedule_ReadsLikeASentence(string culture, DayOfWeek? day, string expected)
    {
        var localization = new LocalizationService();
        localization.SetCulture(culture);

        var text = new UpdateTexts(localization).Schedule(
            new UpdateInstruction(UpdateMode.Automatic, day, 12, []), CultureInfo.GetCultureInfo(culture).DateTimeFormat);

        Assert.Equal(expected, text);
    }

    [Fact]
    public async Task Reminder_InstallsOnlyAppsOfTheUser_AndOnlyWhenToldTo()
    {
        var runner = new FakeRunner(EnglishTable) { MachineOutput = OnlySevenZip };
        var scanner = new UpdateScanner(runner, @"C:\winget.exe", onlyForEveryone: false);
        var updater = new WinGetUpdater(runner, @"C:\winget.exe", onlyForEveryone: false);

        var told = await UpdateReminder.RunAsync(new UpdateInstruction(UpdateMode.Notify, null, 9, ["7zip.7zip"]), scanner, updater, null, CancellationToken.None);
        Assert.Empty(told.Installed);
        Assert.Equal(["Microsoft.VisualStudioCode"], told.Open.Select(u => u.Id));

        var installed = await UpdateReminder.RunAsync(new UpdateInstruction(UpdateMode.Automatic, null, 9, []), scanner, updater, null, CancellationToken.None);
        Assert.Equal(["Microsoft.VisualStudioCode"], installed.Installed.Select(o => o.PackageId));
        Assert.Equal(["7zip.7zip"], installed.Open.Select(u => u.Id));

        // A version that is held back must not be advertised at the same time.
        var waiting = await UpdateReminder.RunAsync(new UpdateInstruction(UpdateMode.Automatic, null, 9, [], WaitDays: 3), scanner, updater, null, CancellationToken.None);
        Assert.Empty(waiting.Open);
    }

    [Fact]
    public void WinGetComponents_AreTheNewestOnesOfTheSameArchitecture()
    {
        var root = Directory.CreateTempSubdirectory("rb-apps-").FullName;
        try
        {
            var winget = Directory.CreateDirectory(Path.Combine(root, "Microsoft.DesktopAppInstaller_1.30.0.0_x64__8wekyb3d8bbwe")).FullName;
            File.WriteAllText(Path.Combine(winget, "AppxManifest.xml"),
                """<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"><Dependencies><PackageDependency Name="Microsoft.VCLibs" MinVersion="1.0" /><PackageDependency Name="..\evil" /></Dependencies></Package>""");
            foreach (var name in new[] { "Microsoft.VCLibs_9.0.0.0_x64__8wekyb3d8bbwe", "Microsoft.VCLibs_14.0.0.0_x64__8wekyb3d8bbwe", "Microsoft.VCLibs_15.0.0.0_x86__8wekyb3d8bbwe" })
            {
                Directory.CreateDirectory(Path.Combine(root, name));
            }

            Assert.Equal(
                [Path.Combine(root, "Microsoft.VCLibs_14.0.0.0_x64__8wekyb3d8bbwe")],
                WinGetLocator.FindComponentDirectories(Path.Combine(winget, "winget.exe")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeRunner(string output, int exitCode = 0) : IProcessRunner
    {
        public List<ProcessExecutionRequest> Requests { get; } = [];

        public Dictionary<string, int> ExitCodes { get; } = [];

        /// <summary>What "winget source export" answers; not listed in <see cref="Requests"/>.</summary>
        public string Source { get; init; } = SecurityInsightTests.OfficialSource;

        public Action? BeforeRun { get; init; }

        public string? MachineOutput { get; init; }

        /// <summary>An installer that reports success but changes nothing.</summary>
        public bool KeepsOldVersion { get; init; }

        private readonly HashSet<string> _updated = [];

        public Task<ProcessExecutionResult> RunAsync(ProcessExecutionRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Arguments is ["source", "export", ..])
            {
                return Task.FromResult(new ProcessExecutionResult(0, false, Source, string.Empty, TimeSpan.Zero));
            }

            BeforeRun?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            var code = request.Arguments.Select(a => ExitCodes.GetValueOrDefault(a, exitCode)).FirstOrDefault(c => c != exitCode, exitCode);
            var id = request.Arguments.SkipWhile(a => a != "--id").Skip(1).FirstOrDefault();
            if (id is not null && code == 0 && !KeepsOldVersion) _updated.Add(id);
            var table = request.Arguments.Contains("machine") ? MachineOutput ?? output : output;
            var shown = string.Join('\n', table.Split('\n').Where(line => !_updated.Any(u => line.Contains($" {u} ", StringComparison.Ordinal))));
            return Task.FromResult(new ProcessExecutionResult(code, false, shown, string.Empty, TimeSpan.Zero));
        }
    }
}
