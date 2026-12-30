using System.Collections.ObjectModel;
using Xunit;
using RolloutBay.Application.Appearance;
using RolloutBay.Application.Localization;
using RolloutBay.Application.Reporting;
using RolloutBay.Application.Setup;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Sources;

namespace RolloutBay.Infrastructure.Tests;

/// <summary>Which state the setup screen shows, what it says, and what "try again" repeats.</summary>
public sealed class SetupScreenTests : IDisposable
{
    private static readonly SetupSituation Ready = new()
    {
        IsLoaded = true,
        SetCount = 3,
        HasSelection = true,
        ToInstall = 4,
        CanProceed = true
    };

    private readonly string _tempDir = Directory.CreateTempSubdirectory("rb-setup-").FullName;

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);

    // ==================== STATE ====================

    [Fact]
    public void BeforeInstalling_TheScreenFollowsTheUsersProgress()
    {
        Assert.Equal(SetupStep.Checking, SetupScreen.Decide(Ready with { IsLoaded = false }));
        Assert.Equal(SetupStep.NoSets, SetupScreen.Decide(Ready with { SetCount = 0, HasSelection = false }));
        Assert.Equal(SetupStep.ChooseSet, SetupScreen.Decide(Ready with { HasSelection = false }));
        Assert.Equal(SetupStep.Ready, SetupScreen.Decide(Ready));
        Assert.Equal(SetupStep.Blocked, SetupScreen.Decide(Ready with { CanProceed = false }));
        Assert.Equal(SetupStep.NothingToInstall, SetupScreen.Decide(Ready with { ToInstall = 0, CanProceed = false }));
    }

    [Fact]
    public void AHandPickedSelection_WorksWithoutAnySet() =>
        Assert.Equal(SetupStep.Ready, SetupScreen.Decide(Ready with { SetCount = 0 }));

    [Fact]
    public void ChangedProtectionFiles_StopEverything_WhateverElseIsTrue()
    {
        Assert.Equal(SetupStep.Tampered, SetupScreen.Decide(Ready with { IsTampered = true }));
        Assert.Equal(SetupStep.Tampered, SetupScreen.Decide(Ready with { IsTampered = true, IsLoaded = false }));
        Assert.Equal(SetupStep.Tampered, SetupScreen.Decide(Ready with { IsTampered = true, Results = [Outcome("a", InstallStatus.Succeeded)] }));
    }

    [Theory]
    [InlineData(null, SetupStep.Preparing)]
    [InlineData(InstallActivityKind.Preparing, SetupStep.Preparing)]
    [InlineData(InstallActivityKind.AwaitingApproval, SetupStep.AwaitingApproval)]
    [InlineData(InstallActivityKind.Installing, SetupStep.Installing)]
    public void WhileRunning_TheScreenShowsWhatTheEngineDoes(InstallActivityKind? activity, SetupStep expected)
    {
        Assert.Equal(expected, SetupScreen.Decide(Ready with { IsRunning = true, Activity = activity }));
        Assert.Equal(SetupStep.Stopping, SetupScreen.Decide(Ready with { IsRunning = true, Activity = activity, StopRequested = true }));
    }

    [Theory]
    [InlineData(false, SetupStep.Done, InstallStatus.Succeeded, InstallStatus.SkippedAlreadyInstalled)]
    [InlineData(false, SetupStep.RestartNeeded, InstallStatus.Succeeded, InstallStatus.SucceededRebootRequired)]
    [InlineData(false, SetupStep.SomeFailed, InstallStatus.SucceededRebootRequired, InstallStatus.Failed)]
    [InlineData(false, SetupStep.SomeFailed, InstallStatus.Succeeded, InstallStatus.SkippedIncompatible)]
    [InlineData(false, SetupStep.SomeFailed, InstallStatus.Succeeded, InstallStatus.SkippedDependencyFailed)]
    [InlineData(true, SetupStep.Stopped, InstallStatus.Succeeded, InstallStatus.Cancelled)]
    [InlineData(true, SetupStep.Done, InstallStatus.Succeeded, InstallStatus.Succeeded)]
    public void TheResult_NeverLooksBetterThanItIs(bool stopRequested, SetupStep expected, params InstallStatus[] statuses)
    {
        var results = statuses.Select((s, i) => Outcome("p" + i, s)).ToList();

        Assert.Equal(expected, SetupScreen.Decide(Ready with { Results = results, StopRequested = stopRequested }));
    }

    [Fact]
    public void DeclinedApproval_IsNamedAsSuch_UnlessSomethingReallyFailed()
    {
        var denied = Outcome("a", InstallStatus.Cancelled, ErrorCategory.ElevationDenied);

        Assert.Equal(SetupStep.ApprovalDenied, SetupScreen.Decide(Ready with { Results = [denied, Outcome("b", InstallStatus.Succeeded)] }));
        Assert.Equal(SetupStep.SomeFailed, SetupScreen.Decide(Ready with { Results = [denied, Outcome("b", InstallStatus.Failed)] }));
    }

    [Theory]
    [InlineData(InstallStatus.Succeeded, SetupRowState.Installed)]
    [InlineData(InstallStatus.SucceededRebootRequired, SetupRowState.Installed)]
    [InlineData(InstallStatus.SkippedAlreadyInstalled, SetupRowState.AlreadyInstalled)]
    [InlineData(InstallStatus.SkippedDependencyFailed, SetupRowState.WaitsForOther)]
    [InlineData(InstallStatus.SkippedIncompatible, SetupRowState.Incompatible)]
    [InlineData(InstallStatus.Failed, SetupRowState.Failed)]
    [InlineData(InstallStatus.Cancelled, SetupRowState.NotInstalled)]
    public void EachResult_HasItsOwnRowState(InstallStatus status, SetupRowState expected) =>
        Assert.Equal(expected, SetupScreen.RowState(Outcome("a", status)));

    [Fact]
    public void AnInstallCutShort_IsNotShownAsNeverStarted()
    {
        Assert.Equal(SetupRowState.Interrupted, SetupScreen.RowState(Outcome("a", InstallStatus.Cancelled, message: CancelledOutcomes.WhileRunningMessage)));
        Assert.Equal(SetupRowState.Interrupted, SetupScreen.RowState(Outcome("a", InstallStatus.Cancelled, message: CancelledOutcomes.UnknownStateMessage)));
    }

    // ==================== TRY AGAIN ====================

    [Fact]
    public void Retry_RepeatsOnlyWhatIsMissing()
    {
        InstallOutcome[] results =
        [
            Outcome("ok", InstallStatus.Succeeded),
            Outcome("there", InstallStatus.SkippedAlreadyInstalled),
            Outcome("wrong-windows", InstallStatus.SkippedIncompatible),
            Outcome("failed", InstallStatus.Failed),
            Outcome("child", InstallStatus.SkippedDependencyFailed),
            Outcome("stopped", InstallStatus.Cancelled)
        ];

        Assert.Equal(["failed", "child", "stopped"], SetupScreen.RetryIds(results));
    }

    [Fact]
    public void Retry_DoesNotInstallAFinishedPrerequisiteAgain()
    {
        var tool = new PackageDefinition { Id = "tool", DisplayName = "Tool", Prerequisites = ["Runtime", "other"], TimeoutSeconds = 77 };
        var catalog = SetupScreen.WithoutFinishedPrerequisites([tool, new PackageDefinition { Id = "runtime" }], [Outcome("runtime", InstallStatus.Succeeded), Outcome("other", InstallStatus.Failed)]);

        var changed = catalog.Single(p => p.Id == "tool");
        Assert.Equal(["other"], changed.Prerequisites);
        Assert.Equal(77, changed.TimeoutSeconds);
        Assert.Equal(2, catalog.Count);
    }

    [Fact]
    public void ACopiedPackage_KeepsEveryOtherProperty()
    {
        // Fails when a property is added to PackageDefinition and forgotten in the copy.
        var original = new PackageDefinition
        {
            Id = "tool", DisplayName = "Tool", Vendor = "V", Version = "9", Category = "C", Architectures = ["arm64"], MinOsBuild = 5,
            InstallerType = InstallerType.Msi, Scope = InstallScope.PerUser, RequiresElevation = false, Source = new PackageSource { WingetId = "w" },
            SilentArguments = ["/q"], Prerequisites = ["runtime"], TimeoutSeconds = 77, SuccessExitCodes = [3], RebootRequiredExitCodes = [4],
            Detection = new DetectionRule { Target = "t" }, LicenseNote = "note"
        };

        var copy = SetupScreen.WithoutFinishedPrerequisites([original], [Outcome("runtime", InstallStatus.Succeeded)]).Single();

        foreach (var property in typeof(PackageDefinition).GetProperties().Where(p => p.Name != nameof(PackageDefinition.Prerequisites)))
        {
            Assert.Equal(property.GetValue(original), property.GetValue(copy));
        }
    }

    // ==================== TEXTS ====================

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    public void EveryState_HasATitleAndAnExplanation_WithoutLeftOverPlaceholders(string culture)
    {
        var texts = Texts(culture);
        foreach (var step in Enum.GetValues<SetupStep>())
        {
            foreach (var count in new[] { 1, 3 })
            {
                var facts = new SetupTextFacts("Ofis", ToInstall: count, Installed: count, Missing: count, Finished: 1, Total: count, CurrentName: "7-Zip", Fraction: 0.42);
                AssertReadable(texts.Title(step, facts));
                AssertReadable(texts.Detail(step, facts));
            }
        }

        foreach (var state in Enum.GetValues<SetupRowState>())
        {
            AssertReadable(texts.Row(state, 0.42));
        }

        foreach (var category in Enum.GetValues<ErrorCategory>())
        {
            AssertReadable(texts.Advice(Outcome("a", InstallStatus.Failed, category)));
        }
    }

    [Fact]
    public void Texts_UseTheRightNumber()
    {
        var one = new SetupTextFacts("Office", ToInstall: 1);
        var many = one with { ToInstall = 4 };

        Assert.StartsWith("1 app will", Texts("en-US").Detail(SetupStep.Ready, one), StringComparison.Ordinal);
        Assert.StartsWith("4 apps will", Texts("en-US").Detail(SetupStep.Ready, many), StringComparison.Ordinal);
        Assert.StartsWith("4 yazılım", Texts("tr-TR").Detail(SetupStep.Ready, many), StringComparison.Ordinal);
    }

    [Fact]
    public void DownloadProgress_IsShownOnlyWhenItIsKnown()
    {
        var texts = Texts("tr-TR");

        Assert.Contains("%42", texts.Row(SetupRowState.Preparing, 0.42), StringComparison.Ordinal);
        Assert.DoesNotContain("%", texts.Row(SetupRowState.Preparing, null), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    public void EveryCheckThatCanStopASetup_IsExplainedInPlainWords(string culture)
    {
        var texts = Texts(culture);
        string[] checks = ["SourceAvailability", "ElevatedWorker", "TargetDriveSafety", "TargetDriveSpace", "DependencyGraph"];

        foreach (var check in checks)
        {
            var text = texts.Blocked(check, "7-Zip", driveNeedsConsent: false);
            Assert.NotNull(text);
            AssertReadable(text);
        }

        Assert.Contains("7-Zip", texts.Blocked("SourceAvailability", "7-Zip", false), StringComparison.Ordinal);
        Assert.NotEqual(texts.Blocked("TargetDriveSafety", "", true), texts.Blocked("TargetDriveSafety", "", false));
        Assert.Null(texts.Blocked("SomethingNew", "", false));
        Assert.Contains("10 GB", texts.Blocked("TargetDriveSafety", "", true, lowSpaceGb: 10.7), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("abc", "abc", 0)]
    [InlineData("abcd", "bd", 2)]
    [InlineData("bd", "abcd", 2)]
    [InlineData("abc", "cab", 1)]
    [InlineData("ab", "", 2)]
    public void AFilteredList_ChangesOnlyWhereItDiffers(string shown, string wanted, int changes)
    {
        var list = new ObservableCollection<string>(shown.Select(c => c.ToString()));
        var count = 0;
        list.CollectionChanged += (_, _) => count++;

        ListSync.Apply(list, wanted.Select(c => c.ToString()).ToList());

        Assert.Equal(wanted, string.Concat(list));
        Assert.Equal(changes, count);
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    public void AnAppThatNeverStarted_IsNotSaidToHaveFailed(string culture)
    {
        var texts = Texts(culture);
        var other = texts.Advice(Outcome("a", InstallStatus.Failed, ErrorCategory.InstallerError));

        Assert.NotEqual(other, texts.Advice(Outcome("a", InstallStatus.Cancelled)));
        Assert.NotEqual(other, texts.Advice(Outcome("a", InstallStatus.Failed, ErrorCategory.UnexpectedError)));
        Assert.Equal(texts.Advice(Outcome("b", InstallStatus.Failed, ErrorCategory.ElevationDenied)), texts.Advice(Outcome("a", InstallStatus.Cancelled, ErrorCategory.ElevationDenied)));
    }

    [Theory]
    [InlineData("tr-TR", "Uygulama Yükleyicisi")]
    [InlineData("en-US", "App Installer")]
    public async Task WithoutWinGet_ThePersonIsToldWhatIsMissing(string culture, string expected)
    {
        // Seen on a freshly installed Windows 10: the advice was to check the network connection.
        var package = new PackageDefinition { Id = "a", DisplayName = "A", InstallerType = InstallerType.WinGet, Source = new PackageSource { WingetId = "A.A" } };
        var outcome = await new RolloutBay.Infrastructure.Execution.WinGetInstallerAdapter(new RolloutBay.Infrastructure.Execution.ProcessJobRunner(), wingetExecutable: null)
            .InstallAsync(package, string.Empty, InstallMode.OnlineOnly);

        Assert.Contains(expected, Texts(culture).Advice(outcome), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tr-TR", "arka planda sürüyor olabilir")]
    [InlineData("en-US", "may still be working in the background")]
    public void AfterATimeout_ThePersonIsNotToldThatTheInstallerWasClosed(string culture, string expected)
    {
        // The setup program of Microsoft 365 went on for a long time after WinGet had been stopped.
        Assert.Contains(expected, Texts(culture).Advice(Outcome("a", InstallStatus.Failed, ErrorCategory.Timeout)), StringComparison.Ordinal);
    }

    [Fact]
    public void AStoppedSession_DoesNotLookFinishedInTheHistory()
    {
        Assert.False(History(InstallStatus.Succeeded, InstallStatus.SkippedAlreadyInstalled).IsIncomplete);
        Assert.True(History(InstallStatus.Succeeded, InstallStatus.Cancelled).IsIncomplete);
        Assert.True(History(InstallStatus.Failed).IsIncomplete);
        Assert.True(History(InstallStatus.Succeeded, InstallStatus.SkippedIncompatible).IsIncomplete);
    }

    [Theory]
    [InlineData("tr-TR", "Durdurulan")]
    [InlineData("en-US", "Stopped")]
    public void AStoppedSession_CountsTheStoppedAppsInItsReport(string language, string label)
    {
        var stopped = History(InstallStatus.Succeeded, InstallStatus.Cancelled, InstallStatus.Cancelled).Summary;

        Assert.Equal(2, stopped.CancelledCount);
        Assert.Contains($"{label}: **2**", SessionReportBuilder.BuildMarkdown(stopped, language), StringComparison.Ordinal);
        Assert.Contains(label, SessionReportBuilder.BuildHtml(stopped, language), StringComparison.Ordinal);
    }

    [Fact]
    public void LockedComputer_ShowsOnlySessionsOfAppsItMaySee()
    {
        var first = History(InstallStatus.Succeeded);
        var both = History(InstallStatus.Succeeded, InstallStatus.Failed);
        string[] visible = [first.Summary.Outcomes[0].PackageId.ToUpperInvariant()];

        Assert.Equal([first], SessionReportBuilder.OnlyWithApps([both, first], visible));
    }

    [Theory]
    [InlineData("8.0", "9.0", false)]
    [InlineData("9.1", "9.0", true)]
    [InlineData("8.0", null, true)]
    public void AppFoundByName_CountsOnlyInTheRequiredVersion(string found, string? required, bool expected) =>
        Assert.Equal(expected, InstalledSoftwareDetector.IsRequiredVersion(new DetectionRule { Type = DetectionType.RegistryUninstall, Target = "x", MinVersion = required }, found));

    [Theory]
    [InlineData("https://github.com/x/y/releases/download/1/a.exe", null)]
    [InlineData("https://objects.githubusercontent.com/a.exe", null)]
    [InlineData("https://www.7-zip.org/a/7z.exe", "www.7-zip.org")]
    [InlineData("installers/a.exe", null)]
    [InlineData(null, null)]
    public void ASharedDownloadSite_DoesNotLendItsIcon(string? url, string? expected) =>
        Assert.Equal(expected, IconDomains.FromDownloadUrl(url));

    [Fact]
    public void HomepageHost_LosesOnlyItsWwwPrefix() =>
        Assert.Equal("winscp.net", new OnlineCatalogEntry("a", "a", "a", "1", "a", null, "a", HomepageUrl: "https://www.winscp.net/x").EffectiveIconDomain);

    [Fact]
    public void FilterOptions_AreShownInTheInterfaceLanguage()
    {
        Assert.Equal("All", FilterLabels.Display("Tümü", isTurkish: false));
        Assert.Equal("Tümü", FilterLabels.Display("Tümü", isTurkish: true));
        Assert.Equal("Finans", FilterLabels.Display("Finans", isTurkish: false));
        Assert.Equal("Browsers", FilterLabels.Display("Tarayıcılar", isTurkish: false));
        foreach (var name in new[] { "chrome", "pdf", "7z", "word", "zoom", "other" })
        {
            var category = LocalFolderImportService.GuessCategory(name, "", "");
            Assert.NotEqual(category, FilterLabels.Display(category, isTurkish: false));
        }
    }

    private static void AssertReadable(string text)
    {
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.DoesNotContain("{", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Setup.", text, StringComparison.Ordinal);
    }

    private static SetupTexts Texts(string culture)
    {
        var localization = new LocalizationService();
        localization.SetCulture(culture);
        return new SetupTexts(localization);
    }

    // ==================== APPEARANCE CHOICE ====================

    [Fact]
    public void AppearanceChoice_SurvivesARestart()
    {
        var file = Path.Combine(_tempDir, "config", "appearance.json");
        Assert.Null(AppearanceStore.Load(file));

        Assert.True(AppearanceStore.TrySave(file, new AppearanceChoice(ThemePreference.Dark, "en-US")));

        Assert.Equal(new AppearanceChoice(ThemePreference.Dark, "en-US"), AppearanceStore.Load(file));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"theme":7,"language":"en-US"}""")]
    public void DamagedAppearanceFile_IsIgnored(string content)
    {
        var file = Path.Combine(_tempDir, "appearance.json");
        File.WriteAllText(file, content);

        Assert.Null(AppearanceStore.Load(file));
    }

    [Fact]
    public void UnknownLanguage_FallsBackToTurkish()
    {
        var file = Path.Combine(_tempDir, "appearance.json");
        File.WriteAllText(file, """{"theme":"Light","language":"xx"}""");

        Assert.Equal(new AppearanceChoice(ThemePreference.Light, "tr-TR"), AppearanceStore.Load(file));
    }

    [Fact]
    public void HugeAppearanceFile_IsNotRead()
    {
        var file = Path.Combine(_tempDir, "appearance.json");
        File.WriteAllText(file, """{"theme":"Light","language":"tr-TR"}""" + new string(' ', 100_000));

        Assert.Null(AppearanceStore.Load(file));
    }

    private static SessionHistoryItem History(params InstallStatus[] statuses) => new(
        "a.json",
        null,
        new InstallSessionSummary(Guid.NewGuid(), "PC", "U", InstallMode.OnlineOnly, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            statuses.Select((s, i) => Outcome("p" + i, s)).ToList()));

    private static InstallOutcome Outcome(string id, InstallStatus status, ErrorCategory category = ErrorCategory.None, string message = "") =>
        new(id, id, "1", status, InstallMode.OnlineOnly, null, category, message, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
}
