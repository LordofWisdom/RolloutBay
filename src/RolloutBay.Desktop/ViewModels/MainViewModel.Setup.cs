using System.Collections.ObjectModel;
using System.Windows;
using RolloutBay.Application.Appearance;
using RolloutBay.Application.Setup;
using RolloutBay.Desktop.Mvvm;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Diagnostics;

namespace RolloutBay.Desktop.ViewModels;

/// <summary>Pages of the main window. Everything except <see cref="Setup"/> belongs to management.</summary>
public static class AppPage
{
    public const int Setup = 0;
    public const int Sets = 1;
    public const int Software = 2;
    public const int History = 3;
    public const int Settings = 4;
    public const int Updates = 5;
}

/// <summary>The setup screen: choose a set, install it, see the result. All on one page.</summary>
public sealed partial class MainViewModel
{
    public const string AppearanceFile = @"config\appearance.json";

    private readonly Dictionary<string, InstallOutcome> _setupResults = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _setupRunIds = new(StringComparer.OrdinalIgnoreCase);
    private SetupTexts _setupTexts = null!;
    private AppearanceChoice? _savedAppearance;
    private string _appearanceFilePath = string.Empty;
    private DepartmentProfileViewModel? _setupSet;
    private InstallActivity? _setupActivity;
    private bool _isSetupLoaded;
    private bool _isSetupChosen;
    private bool _isApplyingSelection;
    private bool _stopRequested;
    private bool _isStopQuestionOpen;
    private bool _isEditingSetupList;
    private SetupStep _setupStep = SetupStep.Checking;

    /// <summary>Raised by the "Close" button of the last step.</summary>
    public event EventHandler? CloseRequested;

    public ObservableCollection<SetupRowViewModel> SetupRows { get; } = [];

    public RelayCommand OpenManagementCommand { get; private set; } = null!;
    public RelayCommand BackToSetupCommand { get; private set; } = null!;
    public AsyncRelayCommand SetupPrimaryCommand { get; private set; } = null!;
    public RelayCommand MakeOwnSetCommand { get; private set; } = null!;
    public RelayCommand ChangeSetCommand { get; private set; } = null!;
    public RelayCommand AskStopCommand { get; private set; } = null!;
    public RelayCommand KeepInstallingCommand { get; private set; } = null!;
    public RelayCommand ConfirmStopCommand { get; private set; } = null!;
    public RelayCommand CopySetupSupportCommand { get; private set; } = null!;
    public RelayCommand ToggleSetupListEditCommand { get; private set; } = null!;
    public RelayCommand RemoveSetupRowCommand { get; private set; } = null!;
    public RelayCommand OpenAboutCommand { get; private set; } = null!;
    public AsyncRelayCommand RecheckSetupCommand { get; private set; } = null!;
    public RelayCommand OpenHistoryCommand { get; private set; } = null!;

    public SetupStep SetupStep
    {
        get => _setupStep;
        private set => SetProperty(ref _setupStep, value);
    }

    public bool IsManagementOpen => SelectedNavIndex != AppPage.Setup;
    public bool IsSetupOpen => !IsManagementOpen;

    private bool IsSetupResult => SetupStep is SetupStep.Done or SetupStep.RestartNeeded or SetupStep.ApprovalDenied or SetupStep.SomeFailed or SetupStep.Stopped;
    private bool IsSetupPlan => SetupStep is SetupStep.Ready or SetupStep.NothingToInstall or SetupStep.Blocked;

    public string SetupTitle => _setupTexts.Title(SetupStep, SetupFacts());
    public string SetupDetail => ShowMakeOwnSet ? L["Setup.NoSets.Starter"] : SetupStep == SetupStep.Blocked && SetupProblem() is { } problem ? problem : _setupTexts.Detail(SetupStep, SetupFacts());

    public bool ShowSetPicker => SetupStep == SetupStep.ChooseSet;
    public bool ShowSetSearch => ShowSetTiles;

    /// <summary>From seven sets on, one card below the other no longer fits on the screen.</summary>
    public bool ShowSetTiles => ShowSetPicker && InstallableSets.Count > 6;
    public bool ShowNoSetMatch => ShowSetPicker && DashboardFilteredProfiles.Count == 0;
    public bool ShowSetupRows => IsDeploying || IsSetupResult || IsSetupPlan;
    public bool ShowSetupOptions => IsSetupPlan || NeedsDriveChoice;
    public bool ShowSetupNotes => IsSetupPlan && SetupNotes.Length > 0;
    public string SetupNotes => _setupSet?.WorkflowNotes ?? string.Empty;
    public bool ShowSetupProgress => SetupStep == SetupStep.Installing;
    public DepartmentProfileViewModel? ChosenSet => _setupSet;
    public bool ShowChosenSetIcon => SetupStep == SetupStep.Ready && _setupSet is not null;
    public bool ShowSetupSymbol => ShowChosenSetIcon || IsSetupWorking || IsSetupGood || IsSetupAttention || IsSetupProblem;
    public bool IsSetupWorking => SetupStep is SetupStep.Checking or SetupStep.Preparing or SetupStep.Installing or SetupStep.Stopping;
    public bool ShowDriveWarning => (IsSetupPlan && (IsSelectedDriveCaution || IsSelectedDriveBlocked)) || NeedsDriveChoice;
    public double SetupProgress => _setupRunIds.Count == 0 ? 0 : 100.0 * FinishedInRun() / _setupRunIds.Count;
    public bool ShowCautionQuestion => (IsSetupPlan || NeedsDriveChoice) && IsSelectedDriveCaution;
    public bool ShowRestartNote => SetupStep is SetupStep.SomeFailed or SetupStep.Stopped or SetupStep.ApprovalDenied
        && _setupResults.Values.Any(o => o.Status == InstallStatus.SucceededRebootRequired);

    /// <summary>Drives the symbol beside the title: good, attention or problem. Never the only signal.</summary>
    public bool IsSetupGood => SetupStep is SetupStep.Done or SetupStep.NothingToInstall;
    public bool IsSetupAttention => SetupStep is SetupStep.RestartNeeded or SetupStep.AwaitingApproval or SetupStep.ApprovalDenied or SetupStep.Stopped or SetupStep.Blocked;
    public bool IsSetupProblem => SetupStep is SetupStep.SomeFailed or SetupStep.Tampered;

    public bool ShowChangeSet => (IsSetupPlan && (InstallableSets.Count > 1 || _setupSet is null)) || IsSetupResult;
    public string ChangeSetLabel => L[IsSetupResult ? "Setup.Action.StartOver" : "Setup.Action.ChangeSet"];
    public bool ShowStop => IsDeploying && !_stopRequested && !IsStopQuestionOpen && SetupStep != SetupStep.AwaitingApproval;
    public bool ShowCopySupport => IsSetupResult && _setupResults.Values.Any(o => !SetupScreen.IsOnThisPc(o));
    public bool ShowEditList => IsSetupPlan && CanModifyPreFlightQueue && SetupRows.Count > 0;
    public string EditListLabel => L[_isEditingSetupList ? "Setup.Action.EditListDone" : "Setup.Action.EditList"];

    public bool IsEditingSetupList
    {
        get => _isEditingSetupList && ShowEditList;
        private set
        {
            if (SetProperty(ref _isEditingSetupList, value)) OnPropertyChanged(nameof(EditListLabel));
        }
    }

    public bool IsStopQuestionOpen
    {
        get => _isStopQuestionOpen;
        private set
        {
            if (SetProperty(ref _isStopQuestionOpen, value)) OnPropertyChanged(nameof(ShowStop));
        }
    }

    public string SetupPrimaryLabel => SetupStep switch
    {
        SetupStep.Ready => _setupTexts.Count("Setup.Action.Install", CountToInstall()),
        SetupStep.NoSets when CanUseStarterSet => L["Setup.Action.UseStarter"],
        SetupStep.NoSets or SetupStep.Tampered => L["Setup.Action.OpenManage"],
        SetupStep.Blocked => L["Setup.Action.Recheck"],
        SetupStep.ApprovalDenied or SetupStep.SomeFailed or SetupStep.Stopped when CanRetry => L["Setup.Action.Retry"],
        SetupStep.NothingToInstall => L["Setup.Action.CloseApp"],
        _ when IsSetupResult => L["Setup.Action.CloseApp"],
        _ => string.Empty
    };

    public bool ShowSetupPrimary => SetupPrimaryLabel.Length > 0;
    public bool ShowMakeOwnSet => SetupStep == SetupStep.NoSets && CanUseStarterSet;

    /// <summary>Only an administrator creates sets on a locked computer.</summary>
    private bool CanUseStarterSet => !IsAdminLockedMode;

    public string InstallSelectedLabel => _setupTexts.Count("Software.InstallSelected", SelectedPackageCount);

    /// <summary>A set without software is unfinished work of the administrator and is not offered.</summary>
    private List<DepartmentProfileViewModel> InstallableSets => AllProfiles.Where(p => p.CanBeChosen).ToList();

    /// <summary>"Try again" uses the same drive; without this the button would be disabled and nobody would know why.</summary>
    private bool NeedsDriveChoice => IsSetupResult && CanRetry && (IsSelectedDriveCaution || IsSelectedDriveBlocked);

    private bool CanRunSetupPrimary() => SetupStep switch
    {
        SetupStep.Ready => CanStartDeployment(),
        _ when IsSetupResult && CanRetry => CanUseTargetDrive(),
        _ => true
    };

    private bool CanRetry => SetupScreen.RetryIds(_setupResults.Values).Count > 0;

    private void InitializeSetup()
    {
        _setupTexts = new SetupTexts(_localization);
        _appearanceFilePath = ResolveDataPath(AppearanceFile);
        _savedAppearance = AppearanceStore.Load(_appearanceFilePath);
        if (_savedAppearance is { } saved)
        {
            _themePreference = saved.Theme;
            SelectedLanguage = saved.Language;
        }

        OpenManagementCommand = new RelayCommand(OpenManagement, () => !IsDeploying);
        BackToSetupCommand = new RelayCommand(() => SelectedNavIndex = AppPage.Setup);
        SetupPrimaryCommand = new AsyncRelayCommand(RunSetupPrimaryAsync, CanRunSetupPrimary, HandleUnexpectedCommandException);
        ChangeSetCommand = new RelayCommand(() => ResetSetup(chooseSingleSet: false), () => !IsDeploying);
        AskStopCommand = new RelayCommand(() => IsStopQuestionOpen = true);
        KeepInstallingCommand = new RelayCommand(() => IsStopQuestionOpen = false);
        ConfirmStopCommand = new RelayCommand(() =>
        {
            IsStopQuestionOpen = false;
            CancelDeployment();
        });
        CopySetupSupportCommand = new RelayCommand(CopySetupSupport);
        ToggleSetupListEditCommand = new RelayCommand(() => IsEditingSetupList = !IsEditingSetupList);
        RemoveSetupRowCommand = new RelayCommand(RemoveSetupRow);
        RecheckSetupCommand = new AsyncRelayCommand(RecheckSetupAsync, () => !IsDeploying, HandleUnexpectedCommandException);
        MakeOwnSetCommand = new RelayCommand(OpenSetEditor);
        OpenHistoryCommand = new RelayCommand(() =>
        {
            SelectedNavIndex = AppPage.History;
            SelectedHistoryTabIndex = 0;
        }, () => !IsDeploying);
        OpenAboutCommand = new RelayCommand(() =>
        {
            SelectedNavIndex = AppPage.Settings;
            SelectedSettingsTabIndex = 3;
        }, () => !IsDeploying);
    }

    /// <summary>Remembers the user's own theme and language at once; both stay usable while the settings are locked.</summary>
    private void SaveAppearance()
    {
        if (!_isSetupLoaded) return;
        var choice = new AppearanceChoice(ThemePreference, SelectedLanguage);
        if (choice == _savedAppearance) return;
        _savedAppearance = choice;
        AppearanceStore.TrySave(_appearanceFilePath, choice);
    }

    private void OpenManagement()
    {
        if (!IsCatalogTabLocked) SelectedNavIndex = AppPage.Software;
        else if (!IsDepartmentsTabLocked) SelectedNavIndex = AppPage.Sets;
        else if (!IsSettingsTabLocked) SelectedNavIndex = AppPage.Settings;
        else OpenUnlockModal(pendingNavIndex: AppPage.Software);
    }

    private void OnPageChanged()
    {
        OnPropertyChanged(nameof(IsManagementOpen));
        OnPropertyChanged(nameof(IsSetupOpen));
        OnPropertyChanged(nameof(ShowLockEntry));
        OnPropertyChanged(nameof(ShowUpdatesPill));
        _ = ShowUpdateDetailsAsync();
        if (SelectedNavIndex != AppPage.Setup || !_isSetupLoaded || IsDeploying || _setupResults.Count > 0) return;

        // Sets and packages may have been edited in the meantime.
        ApplyDashboardProfileFilter();
        if (_setupSet is not null)
        {
            var current = AllProfiles.FirstOrDefault(p => string.Equals(p.Id, _setupSet.Id, StringComparison.OrdinalIgnoreCase));
            if (current is null || !current.HasPackages) ResetSetup(chooseSingleSet: true);
            else ChooseSet(current);
        }
        else if (_isSetupChosen && SelectedPackageCount > 0)
        {
            EvaluatePreFlightQuietly();
        }
        else
        {
            ResetSetup(chooseSingleSet: true);
        }
    }

    private void OnSetupDataLoaded()
    {
        _isSetupLoaded = true;
        ResetSetup(chooseSingleSet: true);
    }

    /// <summary>"Everything is installed" is no longer true once one of these apps has been removed.</summary>
    private void ForgetSetupResultOf(IReadOnlyCollection<string> removedIds)
    {
        if (!IsDeploying && removedIds.Any(id => _setupResults.TryGetValue(id, out var result) && SetupScreen.IsOnThisPc(result)))
        {
            ResetSetup(chooseSingleSet: true);
        }
    }

    private void ResetSetup(bool chooseSingleSet)
    {
        // The results of a running deployment must never be thrown away.
        if (IsDeploying) return;

        _setupResults.Clear();
        _setupRunIds.Clear();
        _setupActivity = null;
        _setupSet = null;
        _isSetupChosen = false;
        _stopRequested = false;
        _isEditingSetupList = false;
        SetupRows.Clear();
        DashboardProfileSearchQuery = string.Empty;
        if (chooseSingleSet && !IsSecurityTamperDetected && InstallableSets is [{ IsLocked: false } onlySet])
        {
            ChooseSet(onlySet);
            return;
        }

        RefreshSetup();
    }

    private void ChooseSet(DepartmentProfileViewModel set)
    {
        if (!SelectPackagesForProfile(set)) return;
        _setupResults.Clear();
        _setupSet = set;
        _isSetupChosen = true;
        EvaluatePreFlightQuietly();
    }

    /// <summary>"Install these" on the software page: any hand-picked list.</summary>
    private void ChooseCurrentSelection()
    {
        _setupResults.Clear();
        _setupSet = null;
        _isSetupChosen = SelectedPackageCount > 0;
        EvaluatePreFlightQuietly();
        SelectedNavIndex = AppPage.Setup;
    }

    private void RebuildSetupRows()
    {
        if (IsDeploying) return;
        if (_setupResults.Count > 0)
        {
            RefreshSetup();
            return;
        }

        var rows = new List<SetupRowViewModel>();
        if (_isSetupChosen)
        {
            var planned = PlannedApps();
            var needed = SetupScreen.NeededByOthers(planned.Select(p => p.Model));
            var failedChecks = PreFlightRows.Where(r => !r.Item.Passed && r.Item.PackageId is not null).Select(r => (r.Item.CheckName, r.Item.PackageId)).ToHashSet();
            foreach (var app in planned)
            {
                var state = app.IsDetectedInstalled ? SetupRowState.AlreadyInstalled
                    : failedChecks.Contains(("Compatibility", app.Id)) ? SetupRowState.Incompatible
                    : failedChecks.Contains(("SourceAvailability", app.Id)) ? SetupRowState.Blocked
                    : SetupRowState.Planned;
                var row = SetupRows.FirstOrDefault(r => ReferenceEquals(r.App, app)) ?? new SetupRowViewModel(app);
                row.CanRemove = !needed.Contains(app.Id);
                row.Show(state, _setupTexts.Row(state));
                rows.Add(row);
            }
        }

        ListSync.Apply(SetupRows, rows);

        RefreshSetup();
    }

    /// <summary>In the order in which the engine installs them, including prerequisites that it adds by itself.</summary>
    private List<PackageItemViewModel> PlannedApps()
    {
        var selected = AllPackages.Where(p => p.IsSelected).ToList();
        try
        {
            var byId = AllPackages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
            return DependencyResolver.ResolveExecutionOrder(AllPackages.Select(p => p.Model), selected.Select(p => p.Id)).Select(p => byId[p.Id]).ToList();
        }
        catch (Exception ex) when (ex is CircularDependencyException or MissingDependencyException or ArgumentException)
        {
            // The check reports the reason; the list still shows what was chosen.
            return selected;
        }
    }

    private void RefreshSetup()
    {
        var toInstall = CountToInstall();
        var onlyUnsuitable = toInstall == 0 && SetupRows.Any(r => r.State == SetupRowState.Incompatible);
        SetupStep = SetupScreen.Decide(new SetupSituation
        {
            IsLoaded = _isSetupLoaded,
            IsTampered = IsSecurityTamperDetected,
            SetCount = InstallableSets.Count,
            HasSelection = _isSetupChosen,
            ToInstall = onlyUnsuitable ? 1 : toInstall,
            CanProceed = PreFlightCanProceed && !onlyUnsuitable,
            IsRunning = IsDeploying,
            StopRequested = _stopRequested,
            Activity = _setupActivity?.Kind,
            Results = _setupResults.Count > 0 ? _setupResults.Values : null
        });

        foreach (var name in SetupPropertyNames) OnPropertyChanged(name);
        SetupPrimaryCommand.RaiseCanExecuteChanged();
        ChangeSetCommand.RaiseCanExecuteChanged();
        OpenManagementCommand.RaiseCanExecuteChanged();
        OpenAboutCommand.RaiseCanExecuteChanged();
        OpenHistoryCommand.RaiseCanExecuteChanged();
        RecheckSetupCommand.RaiseCanExecuteChanged();
    }

    private static readonly string[] SetupPropertyNames =
    [
        nameof(SetupTitle), nameof(SetupDetail), nameof(ShowSetPicker), nameof(ShowSetSearch), nameof(ShowSetTiles), nameof(ShowNoSetMatch), nameof(ShowSetupRows),
        nameof(ShowSetupOptions), nameof(ShowSetupNotes), nameof(SetupNotes), nameof(ShowSetupProgress), nameof(ChosenSet), nameof(ShowChosenSetIcon), nameof(IsSetupWorking), nameof(ShowSetupSymbol), nameof(ShowDriveWarning), nameof(SetupProgress),
        nameof(ShowCautionQuestion), nameof(DriveQuestion), nameof(ShowRestartNote), nameof(IsSetupGood), nameof(IsSetupAttention), nameof(IsSetupProblem), nameof(ShowChangeSet),
        nameof(ChangeSetLabel), nameof(ShowStop), nameof(ShowCopySupport), nameof(ShowEditList), nameof(EditListLabel),
        nameof(IsEditingSetupList), nameof(SetupPrimaryLabel), nameof(ShowSetupPrimary), nameof(ShowMakeOwnSet)
    ];

    private void RefreshSetupLanguage()
    {
        foreach (var row in SetupRows)
        {
            row.Show(row.State, _setupTexts.Row(row.State, row.State == SetupRowState.Preparing ? _setupActivity?.Fraction : null));
            if (row.Outcome is { } outcome) ShowOutcome(row, outcome);
        }
    }

    private int CountToInstall() => SetupRows.Count(r => r.State is SetupRowState.Planned or SetupRowState.Blocked);

    private int FinishedInRun() => _setupRunIds.Count(_setupResults.ContainsKey);

    private SetupTextFacts SetupFacts()
    {
        var present = _setupResults.Values.Count(SetupScreen.IsOnThisPc);
        return new SetupTextFacts(
            _setupSet?.DisplayName ?? L["Setup.CustomSelection"],
            ToInstall: CountToInstall(),
            Installed: SetupStep == SetupStep.RestartNeeded ? _setupResults.Values.Count(o => SetupScreen.RowState(o) == SetupRowState.Installed) : present,
            Missing: _setupResults.Count - present,
            Finished: FinishedInRun(),
            Total: _setupRunIds.Count,
            CurrentName: FindSetupRow(_setupActivity?.PackageId)?.App.DisplayName ?? string.Empty,
            Fraction: _setupActivity?.Fraction);
    }

    private string? SetupProblem()
    {
        var problem = PreFlightRows.FirstOrDefault(r => r.IsFailed)?.Item;
        if (problem is null) return SetupRows.Any(r => r.State == SetupRowState.Incompatible) ? L["Setup.Advice.IncompatibleEnvironment"] : null;
        return _setupTexts.Blocked(problem.CheckName, FindSetupRow(problem.PackageId)?.App.DisplayName ?? problem.PackageId ?? string.Empty, IsSelectedDriveCaution,
            SelectedTargetDrive?.Assessment is { IsOnlyLowOnSpace: true } drive ? drive.FreeGb : null) ?? problem.Message;
    }

    private SetupRowViewModel? FindSetupRow(string? packageId) =>
        packageId is null ? null : SetupRows.FirstOrDefault(r => string.Equals(r.App.Id, packageId, StringComparison.OrdinalIgnoreCase));

    private async Task RunSetupPrimaryAsync()
    {
        switch (SetupStep)
        {
            case SetupStep.Ready:
                await StartDeploymentAsync().ConfigureAwait(true);
                break;
            case SetupStep.ApprovalDenied or SetupStep.SomeFailed or SetupStep.Stopped when CanRetry:
                await RetryMissingAsync().ConfigureAwait(true);
                break;
            case SetupStep.Blocked:
                await RecheckSetupAsync().ConfigureAwait(true);
                break;
            case SetupStep.NoSets when CanUseStarterSet:
                await ApplyDepartmentTemplateAsync("office", showInSetup: true).ConfigureAwait(true);
                break;
            case SetupStep.NoSets:
                OpenSetEditor();
                break;
            case SetupStep.Tampered:
                OpenUnlockModal(pendingNavIndex: AppPage.Software);
                break;
            case SetupStep.NothingToInstall or SetupStep.Done or SetupStep.RestartNeeded or SetupStep.SomeFailed or SetupStep.Stopped or SetupStep.ApprovalDenied:
                CloseRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private void OpenSetEditor()
    {
        if (IsDepartmentsTabLocked) OpenUnlockModal(pendingNavIndex: AppPage.Sets);
        else SelectedNavIndex = HasCatalogPackages ? AppPage.Sets : AppPage.Software;
    }

    private async Task RecheckSetupAsync()
    {
        await ScanInstalledSoftwareQuietAsync().ConfigureAwait(true);
        await ScanLocalSourcesAsync().ConfigureAwait(true);
        await RefreshDrivesAsync().ConfigureAwait(true);
        EvaluatePreFlightQuietly();
    }

    private async Task RetryMissingAsync()
    {
        if (!CanUseTargetDrive()) return;
        var known = AllPackages.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = SetupScreen.RetryIds(_setupResults.Values).Where(known.Contains).ToList();
        if (ids.Count == 0)
        {
            ResetSetup(chooseSingleSet: true);
            return;
        }

        await RunDeploymentAsync(ids, SetupScreen.WithoutFinishedPrerequisites(AllPackages.Select(p => p.Model), _setupResults.Values)).ConfigureAwait(true);
    }

    // ==================== WHILE INSTALLING ====================

    private void BeginSetupRun(List<string> packageIds, IReadOnlyList<PackageDefinition> catalog)
    {
        _setupActivity = null;
        _stopRequested = false;
        _isEditingSetupList = false;
        IsStopQuestionOpen = false;
        _setupRunIds.Clear();
        foreach (var package in DependencyResolver.ResolveExecutionOrder(catalog, packageIds))
        {
            _setupResults.Remove(package.Id);
            var row = FindSetupRow(package.Id);
            if (row is null && AllPackages.FirstOrDefault(p => string.Equals(p.Id, package.Id, StringComparison.OrdinalIgnoreCase)) is { } app)
            {
                row = new SetupRowViewModel(app);
                SetupRows.Add(row);
            }

            // Already installed apps are part of the run and its report, but not of the count the user watches.
            if (row is null || row.State == SetupRowState.AlreadyInstalled) continue;
            _setupRunIds.Add(package.Id);
            row.Show(SetupRowState.Queued, _setupTexts.Row(SetupRowState.Queued));
        }
    }

    private void OnSetupActivity(InstallActivity activity)
    {
        _setupActivity = activity;
        foreach (var row in SetupRows.Where(r => r.State is SetupRowState.Preparing or SetupRowState.Installing))
        {
            row.Show(SetupRowState.Queued, _setupTexts.Row(SetupRowState.Queued));
        }

        if (FindSetupRow(activity.PackageId) is { State: SetupRowState.Queued } current)
        {
            var state = activity.Kind == InstallActivityKind.Installing ? SetupRowState.Installing : SetupRowState.Preparing;
            current.Show(state, _setupTexts.Row(state, activity.Fraction));
        }

        RefreshSetup();
    }

    private void OnSetupOutcome(InstallOutcome outcome)
    {
        _setupResults[outcome.PackageId] = outcome;
        if (FindSetupRow(outcome.PackageId) is { } row) ShowOutcome(row, outcome);
        RefreshSetup();
    }

    private void ShowOutcome(SetupRowViewModel row, InstallOutcome outcome)
    {
        var state = SetupScreen.RowState(outcome);
        var missing = !SetupScreen.IsOnThisPc(outcome);
        var technical = LocalizeOutcomeMessage(outcome) + (outcome.ExitCode is { } code ? $" ({ColExitCode}: {code})" : string.Empty);
        row.Show(state, _setupTexts.Row(state), outcome, missing ? _setupTexts.Advice(outcome) : string.Empty, missing ? SecretRedactor.Redact(technical) : string.Empty);
    }

    /// <summary>A package without a result must never disappear behind the good results of the others.</summary>
    private void EndSetupRun(string? failure)
    {
        foreach (var id in _setupRunIds.Where(id => !_setupResults.ContainsKey(id)).ToList())
        {
            var now = DateTimeOffset.UtcNow;
            var app = FindSetupRow(id)?.App;
            OnSetupOutcome(new InstallOutcome(
                id, app?.DisplayName ?? id, app?.Version ?? string.Empty, InstallStatus.Failed, SelectedInstallMode, null,
                ErrorCategory.UnexpectedError, failure ?? "The session ended without reporting a result.", false, now, now));
        }

        _setupActivity = null;
        IsStopQuestionOpen = false;
        RefreshSetup();
    }

    private void RemoveSetupRow(object? parameter)
    {
        if (!CanModifyPreFlightQueue || IsBusy || parameter is not SetupRowViewModel row) return;
        row.App.IsSelected = false;
        if (SelectedPackageCount == 0) ResetSetup(chooseSingleSet: false);
    }

    /// <summary>Only this run's problems, always masked; available to employees while the raw records are locked.</summary>
    private void CopySetupSupport()
    {
        var items = _setupResults.Values
            .Where(o => !SetupScreen.IsOnThisPc(o))
            .Select(o => new DiagnosticLogItem(
                o.FinishedAtUtc.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                o.Status.ToString(),
                o.ErrorCategory.ToString(),
                o.PackageId,
                $"{o.PackageName} {o.Version}: {o.Message}" + (o.ExitCode is { } code ? $" (exit {code})" : string.Empty)))
            .ToList();
        var report = DiagnosticSanitizer.BuildGitHubIssueReport(
            EnvironmentInfo,
            AppVersionNumber,
            SelectedInstallModeOption.Label,
            items,
            string.Empty,
            new DiagnosticSanitizationContext(EnvironmentInfo.MachineName, System.Environment.UserName, System.Environment.UserDomainName, []),
            maskSensitiveData: true,
            issueTrackerRepoUrl: string.Empty);
        try
        {
            Clipboard.SetText(report.MarkdownBody);
            ShowToast(L["Setup.Action.CopySupport"], L["Setup.SupportCopied"]);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
        {
            ShowToast(IsTurkish ? "Kopyalanamadı" : "Copy Failed", ex.Message, isError: true);
        }
    }
}
