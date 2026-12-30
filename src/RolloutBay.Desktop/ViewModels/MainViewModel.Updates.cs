using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using RolloutBay.Application.Updates;
using RolloutBay.Desktop.Mvvm;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Ipc;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Updates;

namespace RolloutBay.Desktop.ViewModels;

/// <summary>The updates page: newer versions of every app on this computer, and what happens while the application is closed.</summary>
public sealed partial class MainViewModel
{
    public const string UpdateInstructionFile = @"config\updates.json";

    private UpdateTexts _updateTexts = null!;
    private UpdateInstruction _updateInstruction = UpdateInstruction.None;
    private NumberOption? _editUpdateWait;
    private AutomaticUpdateReport? _automaticReport;
    private CancellationTokenSource? _updatesCts;
    private UpdateStep _updateStep = UpdateStep.NotChecked;
    private UpdateMode _editUpdateMode;
    private UpdateDayOption? _editUpdateDay;
    private int _editUpdateHour = 12;
    private bool _isUpdatingSoftware;
    private bool _canUpdateAutomatically;
    private bool _ignoredDiffersFromComputer;
    private IReadOnlyList<UpdateRowViewModel> _lastUpdated = [];

    public ObservableCollection<UpdateRowViewModel> UpdateRows { get; } = [];
    public ObservableCollection<UpdateRowViewModel> IgnoredUpdateRows { get; } = [];
    public ObservableCollection<UpdateDayOption> UpdateDayOptions { get; } = [];
    public IReadOnlyList<string> UpdateHourOptions { get; } = Enumerable.Range(0, 24).Select(h => $"{h:00}:00").ToList();

    public RelayCommand OpenUpdatesCommand { get; private set; } = null!;
    public AsyncRelayCommand CheckSoftwareUpdatesCommand { get; private set; } = null!;
    public AsyncRelayCommand InstallUpdatesCommand { get; private set; } = null!;
    public RelayCommand StopUpdatesCommand { get; private set; } = null!;
    public RelayCommand IgnoreUpdateCommand { get; private set; } = null!;
    public AsyncRelayCommand SaveUpdateInstructionCommand { get; private set; } = null!;

    public UpdateStep UpdateStep
    {
        get => _updateStep;
        private set
        {
            if (SetProperty(ref _updateStep, value)) NotifyUpdatesChanged();
        }
    }

    public string UpdatesTitle => _updateTexts.Title(UpdateStep, OpenUpdateCount);
    public string UpdatesDetail => _updateTexts.Detail(UpdateStep);
    public string UpdatesPill => _updateTexts.Pill(OpenUpdateCount);
    public string UpdatesTabLabel => OpenUpdateCount > 0 ? $"{L["Shell.Updates"]} ({OpenUpdateCount})" : L["Shell.Updates"];
    public string InstallUpdatesLabel => _updateTexts.UpdateButton(SelectedUpdates().Count);
    public bool ShowUpdatesPill => OpenUpdateCount > 0 && IsSetupOpen && !IsDeploying && CanUpdateSoftware;
    public bool ShowInstallUpdates => !IsUpdatingSoftware && SelectedUpdates().Count > 0;
    public bool ShowCheckUpdates => !IsUpdatingSoftware && UpdateStep != UpdateStep.Checking;
    public bool HasUpdateRows => UpdateRows.Count > 0;
    public bool HasIgnoredUpdates => IgnoredUpdateRows.Count > 0;
    public bool IsUpdatesWorking => UpdateStep is UpdateStep.Checking or UpdateStep.Updating;
    public bool IsUpdatesGood => UpdateStep is UpdateStep.UpToDate or UpdateStep.AllIgnored;
    public bool IsUpdatesAttention => UpdateStep is UpdateStep.ScanFailed or UpdateStep.SourceNotTrusted or UpdateStep.WinGetMissing;

    /// <summary>On a locked computer the administrator decides about the installed software.</summary>
    public bool CanUpdateSoftware => !IsAdminLockedMode;

    public bool IsUpdatingSoftware
    {
        get => _isUpdatingSoftware;
        private set
        {
            if (!SetProperty(ref _isUpdatingSoftware, value)) return;
            OnPropertyChanged(nameof(IsBusy));
            RefreshCommandStates();
            NotifyUpdatesChanged();
        }
    }

    public (string Title, string Text) BackgroundUpdateNotice => _updateTexts.ContinuesInBackground();

    /// <summary>What to tell somebody who closed the window while the updates were running.</summary>
    public (string Title, string Text) FinishedUpdateNotice => _updateTexts.Finished(
        _lastUpdated.Where(r => r.State == UpdateRowState.Done).Select(r => r.Name).ToList(),
        _lastUpdated.Where(r => r.State != UpdateRowState.Done).Select(r => r.Name).ToList(),
        _lastUpdated.Any(r => r.Outcome is { Status: InstallStatus.SucceededRebootRequired }));

    public bool IsUpdateOff { get => _editUpdateMode == UpdateMode.Off; set => ChooseUpdateMode(value, UpdateMode.Off); }
    public bool IsUpdateNotify { get => _editUpdateMode == UpdateMode.Notify; set => ChooseUpdateMode(value, UpdateMode.Notify); }
    public bool IsUpdateAutomatic { get => _editUpdateMode == UpdateMode.Automatic; set => ChooseUpdateMode(value, UpdateMode.Automatic); }
    public bool ShowUpdateTime => _editUpdateMode != UpdateMode.Off;

    public IReadOnlyList<NumberOption> UpdateWaitOptions { get; private set; } = [];

    public NumberOption? EditUpdateWait
    {
        get => _editUpdateWait;
        set
        {
            if (value is not null && SetProperty(ref _editUpdateWait, value)) OnUpdateInstructionEdited();
        }
    }
    public bool CanUpdateAutomatically => _canUpdateAutomatically;
    public bool ShowNeedsInstallation => !_canUpdateAutomatically;
    public string UpdateScheduleText => _updateTexts.Schedule(_updateInstruction, UiCulture.DateTimeFormat);
    public bool HasUnsavedUpdateInstruction => !IsSame(EditedInstruction(), _updateInstruction);

    public UpdateDayOption? EditUpdateDay
    {
        get => _editUpdateDay;
        set
        {
            if (value is not null && SetProperty(ref _editUpdateDay, value)) OnUpdateInstructionEdited();
        }
    }

    public int EditUpdateHour
    {
        get => _editUpdateHour;
        set
        {
            if (value is >= 0 and <= 23 && SetProperty(ref _editUpdateHour, value)) OnUpdateInstructionEdited();
        }
    }

    public string AutomaticRunText
    {
        get
        {
            if (_updateInstruction.Mode != UpdateMode.Automatic || _automaticReport is not { } report) return string.Empty;
            var time = report.FinishedAtUtc.ToLocalTime().ToString("g", UiCulture);
            var updated = report.Outcomes.Count(o => o.VerificationPassed);
            return report.ScanSucceeded
                ? string.Format(CultureInfo.InvariantCulture, L["Updates.Auto.LastRun"], time, updated, report.Outcomes.Count - updated)
                : string.Format(CultureInfo.InvariantCulture, L["Updates.Auto.LastRunFailed"], time);
        }
    }

    public bool HasAutomaticRun => AutomaticRunText.Length > 0;

    private CultureInfo UiCulture => CultureInfo.GetCultureInfo(IsTurkish ? "tr-TR" : "en-US");

    private int OpenUpdateCount => UpdateRows.Count(r => r.State != UpdateRowState.Done);

    private static string WorkerPath => Path.Combine(AppContext.BaseDirectory, "RolloutBay.Worker.exe");

    private void InitializeUpdates()
    {
        _updateTexts = new UpdateTexts(_localization);
        OpenUpdatesCommand = new RelayCommand(() => SelectedNavIndex = AppPage.Updates, () => !IsDeploying);
        CheckSoftwareUpdatesCommand = new AsyncRelayCommand(CheckSoftwareUpdatesAsync, () => !IsBusy && CanUpdateSoftware, HandleUnexpectedCommandException);
        InstallUpdatesCommand = new AsyncRelayCommand(InstallUpdatesAsync, () => !IsBusy && CanUpdateSoftware, HandleUnexpectedCommandException);
        StopUpdatesCommand = new RelayCommand(() => _updatesCts?.Cancel());
        OpenReleasePageCommand = new RelayCommand(OpenReleasePage);
        IgnoreUpdateCommand = new RelayCommand(ToggleIgnoredUpdate, _ => !IsUpdatingSoftware);
        SaveUpdateInstructionCommand = new AsyncRelayCommand(SaveUpdateInstructionAsync, () => !IsBusy && CanUpdateSoftware, HandleUnexpectedCommandException);
        RebuildUpdateDays();
    }

    /// <summary>Runs after the window is ready, so that the start does not wait for WinGet.</summary>
    public async Task LoadUpdatesAsync()
    {
        await LoadUpdateInstructionAsync().ConfigureAwait(true);
        var (folder, instruction) = (Path.GetDirectoryName(ResolveDataPath(UpdateInstructionFile))!, _updateInstruction);
        if (!await Task.Run(() => UpdateTasks.RestoreReminderAsync(new ProcessJobRunner(), Environment.ProcessPath!, folder, instruction)).ConfigureAwait(true))
        {
            AppendUiLog("Uyarı", "Güncelleme", "-", "Windows did not accept the scheduled task of the reminder.");
        }

        if (CanUpdateSoftware && SelectedInstallMode != InstallMode.OfflineOnly && !IsBusy) await CheckSoftwareUpdatesCommand.ExecuteAsync().ConfigureAwait(true);
    }

    private async Task LoadUpdateInstructionAsync()
    {
        var file = ResolveDataPath(UpdateInstructionFile);
        var (own, machine, report, canRunAutomatically) = await Task.Run(() => (
            UpdateInstructionStore.Load(file),
            AutomaticUpdateService.LoadInstruction(),
            AutomaticUpdateService.LoadReport(),
            _folders.IsInstalled && File.Exists(WorkerPath) && AutomaticUpdateService.IsProgramProtected(WorkerPath))).ConfigureAwait(true);

        // Another administrator may have changed the instruction of the computer; that one counts.
        _updateInstruction = UpdateInstruction.Effective(own, machine);
        _ignoredDiffersFromComputer = machine.Mode == UpdateMode.Automatic && _updateInstruction.ExcludedIds.Count != machine.ExcludedIds.Count;
        _automaticReport = report;
        _canUpdateAutomatically = canRunAutomatically;
        ShowSavedUpdateInstruction();
    }

    private async Task CheckSoftwareUpdatesAsync()
    {
        UpdateStep = UpdateStep.Checking;
        _updateDetailsCts?.Cancel();
        var result = await Task.Run(() => UpdateScanner.CreateDefault().ScanAsync()).ConfigureAwait(true);
        if (IsUpdatingSoftware) return;

        UpdateRows.Clear();
        IgnoredUpdateRows.Clear();
        foreach (var update in result.Updates)
        {
            var isIgnored = _updateInstruction.Excludes(update.Id);
            var row = new UpdateRowViewModel(
                update,
                DescribeVersions(update),
                isIgnored,
                _allOnlineCatalogRows.FirstOrDefault(r => string.Equals(r.WingetId, update.Id, StringComparison.OrdinalIgnoreCase)));
            row.PropertyChanged += OnUpdateRowChanged;
            (isIgnored ? IgnoredUpdateRows : UpdateRows).Add(row);
        }

        if (!result.Succeeded || result.Unreadable > 0)
        {
            AppendUiLog("Uyarı", "Güncelleme", "-", $"WinGet: {result.Problem} (0x{result.ExitCode ?? 0:X8}), {result.Unreadable} satır okunamadı");
        }

        UpdateStep = result.Problem switch
        {
            UpdateScanProblem.WinGetMissing => UpdateStep.WinGetMissing,
            UpdateScanProblem.UntrustedSource => UpdateStep.SourceNotTrusted,
            UpdateScanProblem.Failed => UpdateStep.ScanFailed,
            _ => StepFromRows()
        };

        _areUpdateDetailsMissing = UpdateRows.Count + IgnoredUpdateRows.Count > 0;
        RegroupUpdates();
        await Task.WhenAll(LoadUpdateIconsAsync(), ShowUpdateDetailsAsync()).ConfigureAwait(true);
    }

    private async Task InstallUpdatesAsync()
    {
        var chosen = SelectedUpdates();
        if (chosen.Count == 0) return;

        _lastUpdated = chosen;
        _updatesCts?.Dispose();
        _updatesCts = new CancellationTokenSource();
        IsUpdatingSoftware = true;
        UpdateStep = UpdateStep.Updating;
        foreach (var row in chosen) ShowUpdateRow(row, UpdateRowState.Waiting, "Updates.Row.Waiting");

        // The apps of the user are updated with the rights of the user, everything else by the worker, which checks it again.
        var direct = chosen.Where(r => r.Update.IsPerUser).ToList();
        var elevated = chosen.Except(direct).Select(r => r.Update).ToList();
        if (ElevationInfo.HasMoreRightsThanTheUser())
        {
            foreach (var row in direct) ShowUpdateRow(row, UpdateRowState.Problem, "Updates.Row.OpenNormally");
            direct.Clear();
        }

        var token = _updatesCts.Token;
        try
        {
            var updater = new WinGetUpdater(new ProcessJobRunner(), WinGetLocator.FindProtectedExecutable(), onlyForEveryone: false);
            // The worker first: Windows asks at once, so nobody has to wait beside the computer for the question.
            if (elevated.Count > 0) await UpdateWithWorkerAsync(elevated, token).ConfigureAwait(true);

            foreach (var row in direct)
            {
                token.ThrowIfCancellationRequested();
                ShowUpdateRow(row, UpdateRowState.Running, "Updates.Row.Running");
                ShowUpdateOutcome(await Task.Run(() => updater.UpdateAsync(row.Update.Id, row.Name, row.Update.NewVersion, token), token).ConfigureAwait(true));
            }

            await ConfirmUpdatesAsync(chosen, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // The rows that did not get their turn are marked below.
        }
        catch (Exception ex) when (IsUpdateFailure(ex))
        {
            AppendUiLog("Hata", "Güncelleme", "-", ex.Message);
            foreach (var row in chosen.Where(r => r.State is UpdateRowState.Waiting or UpdateRowState.Running)) ShowUpdateRow(row, UpdateRowState.Problem, "Updates.Row.Failed");
        }
        finally
        {
            foreach (var row in chosen.Where(r => r.State is UpdateRowState.Waiting or UpdateRowState.Running)) ShowUpdateRow(row, UpdateRowState.Problem, "Updates.Row.Stopped");
            IsUpdatingSoftware = false;
            UpdateStep = StepFromRows();
        }

        await ScanInstalledSoftwareQuietAsync().ConfigureAwait(true);
    }

    /// <summary>A worker that breaks down must not keep the apps of the user from being updated.</summary>
    private async Task UpdateWithWorkerAsync(List<AvailableUpdate> updates, CancellationToken token)
    {
        try
        {
            var progress = new Progress<InstallOutcome>(ShowUpdateOutcome);
            var activity = new Progress<InstallActivity>(a => ShowUpdateRow(FindUpdateRow(a.PackageId), UpdateRowState.Running, "Updates.Row.Running"));
            var outcomes = await Task.Run(() => new ElevatedWorkerPrivilegeExecutor(WorkerPath)
                .ExecuteElevatedUpdateBatchAsync(updates, progress, activity, token)).ConfigureAwait(true);
            foreach (var outcome in outcomes) ShowUpdateOutcome(outcome);
        }
        catch (Exception ex) when (IsUpdateFailure(ex))
        {
            AppendUiLog("Hata", "Güncelleme", "-", ex.Message);
            foreach (var row in updates.Select(u => FindUpdateRow(u.Id)).Where(r => r is { State: UpdateRowState.Waiting or UpdateRowState.Running }))
            {
                ShowUpdateRow(row, UpdateRowState.Problem, "Updates.Row.Failed");
            }
        }
    }

    private static bool IsUpdateFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or Win32Exception;

    /// <summary>An installer may report success without changing anything, so the list is read once more.</summary>
    private async Task ConfirmUpdatesAsync(List<UpdateRowViewModel> rows, CancellationToken cancellationToken)
    {
        // Late progress messages first: they carry the results of the worker.
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        if (!rows.Any(r => r.Outcome is { Status: InstallStatus.Succeeded })) return;

        var scan = await Task.Run(() => UpdateScanner.CreateDefault().ScanAsync(cancellationToken), cancellationToken).ConfigureAwait(true);
        foreach (var row in rows)
        {
            if (row.Outcome is not { Status: InstallStatus.Succeeded } outcome || AutomaticUpdateService.Confirm(outcome, row.Update, scan) is not { VerificationPassed: false } corrected) continue;
            row.Show(UpdateRowState.Problem, _updateTexts.Outcome(corrected), corrected);
            AppendUiLog("Hata", "Güncelleme", corrected.PackageId, corrected.Message);
        }
    }

    private void ShowUpdateRow(UpdateRowViewModel? row, UpdateRowState state, string key)
    {
        // A progress message may arrive after the result.
        if (row is null || (state == UpdateRowState.Running && row.Outcome is not null)) return;
        row.StatusKey = key;
        row.Show(state, L[key]);
    }

    private void ShowUpdateOutcome(InstallOutcome outcome)
    {
        // The final list repeats what was already reported, because a progress message may arrive late.
        if (FindUpdateRow(outcome.PackageId) is not { Outcome: null } row) return;

        var text = _updateTexts.Outcome(outcome);
        row.IsSelected = false;
        row.Show(outcome.VerificationPassed ? UpdateRowState.Done : UpdateRowState.Problem, text, outcome);
        AppendUiLog(outcome.VerificationPassed ? "Bilgi" : "Hata", "Güncelleme", outcome.PackageId, $"{text} ({outcome.Message})");
    }

    private void ToggleIgnoredUpdate(object? parameter)
    {
        if (parameter is not UpdateRowViewModel row) return;
        row.IsIgnored = !row.IsIgnored;
        var (from, to) = row.IsIgnored ? (UpdateRows, IgnoredUpdateRows) : (IgnoredUpdateRows, UpdateRows);
        from.Remove(row);
        to.Add(row);
        RegroupUpdates();

        var ids = _updateInstruction.ExcludedIds.Where(id => !string.Equals(id, row.Update.Id, StringComparison.OrdinalIgnoreCase));
        var excluded = (row.IsIgnored ? ids.Append(row.Update.Id) : ids).ToList();
        _updateInstruction = _updateInstruction with { ExcludedIds = excluded };
        _ignoredDiffersFromComputer = _updateInstruction.Mode == UpdateMode.Automatic;
        UpdateInstructionStore.TrySave(ResolveDataPath(UpdateInstructionFile), _updateInstruction);
        if (UpdateStep is UpdateStep.Available or UpdateStep.AllIgnored or UpdateStep.UpToDate) UpdateStep = StepFromRows();
        NotifyUpdatesChanged();
        OnUpdateInstructionEdited();
    }

    private async Task SaveUpdateInstructionAsync()
    {
        var wanted = EditedInstruction();
        var isMachineChange = wanted.Mode == UpdateMode.Automatic
            || await Task.Run(() => AutomaticUpdateService.LoadInstruction().Mode == UpdateMode.Automatic).ConfigureAwait(true);
        if (isMachineChange)
        {
            var outcome = await Task.Run(async () => EnvironmentInfo.IsElevated
                ? await new AutomaticUpdateService(new ProcessJobRunner(), WorkerPath, AutomaticUpdateService.DefaultStateFolder).ConfigureAsync(wanted).ConfigureAwait(false)
                : await new ElevatedWorkerPrivilegeExecutor(WorkerPath).ConfigureUpdatesAsync(wanted).ConfigureAwait(false)).ConfigureAwait(true);
            if (outcome is not { VerificationPassed: true })
            {
                AppendUiLog("Hata", "Güncelleme", "-", outcome?.Message ?? "No answer from the worker.");
                ShowToast(L["Updates.Auto.NotSaved"], L[outcome?.ErrorCategory == ErrorCategory.ElevationDenied ? "Updates.Auto.NotSaved.Denied" : "Updates.Auto.NotSaved.Task"], isError: true);
                return;
            }
        }

        var file = ResolveDataPath(UpdateInstructionFile);
        var isSaved = UpdateInstructionStore.TrySave(file, wanted)
            && await Task.Run(() => UpdateTasks.SetReminderAsync(new ProcessJobRunner(), Environment.ProcessPath!, Path.GetDirectoryName(file)!, wanted)).ConfigureAwait(true);
        if (!isSaved)
        {
            if (isMachineChange) await LoadUpdateInstructionAsync().ConfigureAwait(true);
            ShowToast(L["Updates.Auto.NotSaved"], L[isMachineChange ? "Updates.Auto.SavedInPart" : "Updates.Auto.NotSaved.Task"], isError: true);
            return;
        }

        _updateInstruction = wanted;
        _ignoredDiffersFromComputer = false;
        ShowSavedUpdateInstruction();
        ShowToast(L["Updates.Auto.Saved"], UpdateScheduleText);
    }

    private void ShowSavedUpdateInstruction()
    {
        _editUpdateMode = _updateInstruction.Mode;
        _editUpdateHour = _updateInstruction.Hour;
        RebuildUpdateWaits(_updateInstruction.WaitDays);
        _editUpdateDay = UpdateDayOptions.First(o => o.Day == _updateInstruction.Day);
        OnUpdateInstructionEdited();
    }

    private void ChooseUpdateMode(bool chosen, UpdateMode mode)
    {
        if (!chosen || _editUpdateMode == mode) return;
        _editUpdateMode = mode;
        OnUpdateInstructionEdited();
    }

    private UpdateInstruction EditedInstruction() => new(_editUpdateMode, _editUpdateDay?.Day, _editUpdateHour, _updateInstruction.ExcludedIds, _editUpdateWait?.Value ?? _updateInstruction.WaitDays);

    private bool IsSame(UpdateInstruction a, UpdateInstruction b) =>
        !_ignoredDiffersFromComputer && a.Mode == b.Mode && (a.Mode == UpdateMode.Off || (a.Day == b.Day && a.Hour == b.Hour && (a.Mode != UpdateMode.Automatic || a.WaitDays == b.WaitDays)));

    private List<UpdateRowViewModel> SelectedUpdates() => UpdateRows.Where(r => r.IsSelected && r.CanChoose).ToList();

    private UpdateRowViewModel? FindUpdateRow(string? id) => UpdateRows.FirstOrDefault(r => string.Equals(r.Update.Id, id, StringComparison.OrdinalIgnoreCase));

    private UpdateStep StepFromRows() =>
        OpenUpdateCount > 0 ? UpdateStep.Available : IgnoredUpdateRows.Count > 0 ? UpdateStep.AllIgnored : UpdateStep.UpToDate;

    private string DescribeVersions(AvailableUpdate update) =>
        string.Format(CultureInfo.InvariantCulture, L["Updates.Row.Versions"], update.InstalledVersion, update.NewVersion);

    private void OnUpdateRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isSelectingUpdates && e.PropertyName is nameof(UpdateRowViewModel.IsSelected) or "") NotifyUpdatesChanged();
    }

    private void RebuildUpdateDays()
    {
        var day = _editUpdateDay?.Day;
        UpdateDayOptions.Clear();
        UpdateDayOptions.Add(new UpdateDayOption(null, L["Updates.EveryDay"]));
        foreach (var d in Enumerable.Range(1, 7).Select(i => (DayOfWeek)(i % 7)))
        {
            UpdateDayOptions.Add(new UpdateDayOption(d, UiCulture.TextInfo.ToTitleCase(UiCulture.DateTimeFormat.GetDayName(d))));
        }

        _editUpdateDay = UpdateDayOptions.First(o => o.Day == day);
    }

    private void RebuildUpdateWaits(int chosenDays)
    {
        // An instruction written by hand can hold any number of days.
        UpdateWaitOptions = new[] { 0, 3, 7, 14, chosenDays }.Distinct().Order()
            .Select(days => new NumberOption(days, days == 0 ? L["Updates.Auto.Wait.None"] : string.Format(CultureInfo.InvariantCulture, L["Updates.Auto.Wait.Days"], days)))
            .ToList();
        OnPropertyChanged(nameof(UpdateWaitOptions));
        _editUpdateWait = UpdateWaitOptions.First(o => o.Value == chosenDays);
        OnPropertyChanged(nameof(EditUpdateWait));
    }

    private void RefreshUpdatesLanguage()
    {
        RebuildUpdateDays();
        RebuildUpdateWaits(_editUpdateWait?.Value ?? _updateInstruction.WaitDays);
        foreach (var row in UpdateRows.Concat(IgnoredUpdateRows))
        {
            row.Versions = DescribeVersions(row.Update);
            if (row.Outcome is { } outcome) row.Show(row.State, _updateTexts.Outcome(outcome), outcome);
            else if (row.StatusKey is { } key) row.Show(row.State, L[key]);
        }

        RefreshUpdateDetailsLanguage();
    }

    private void OnUpdateInstructionEdited()
    {
        OnPropertyChanged(nameof(IsUpdateOff));
        OnPropertyChanged(nameof(IsUpdateNotify));
        OnPropertyChanged(nameof(IsUpdateAutomatic));
        OnPropertyChanged(nameof(ShowUpdateTime));
        OnPropertyChanged(nameof(EditUpdateDay));
        OnPropertyChanged(nameof(EditUpdateHour));
        OnPropertyChanged(nameof(EditUpdateWait));
        OnPropertyChanged(nameof(CanUpdateAutomatically));
        OnPropertyChanged(nameof(ShowNeedsInstallation));
        OnPropertyChanged(nameof(UpdateScheduleText));
        OnPropertyChanged(nameof(AutomaticRunText));
        OnPropertyChanged(nameof(HasAutomaticRun));
        OnPropertyChanged(nameof(HasUnsavedUpdateInstruction));
    }

    private void NotifyUpdatesChanged()
    {
        OnPropertyChanged(nameof(UpdatesTitle));
        OnPropertyChanged(nameof(UpdatesDetail));
        OnPropertyChanged(nameof(UpdatesPill));
        OnPropertyChanged(nameof(UpdatesTabLabel));
        OnPropertyChanged(nameof(InstallUpdatesLabel));
        OnPropertyChanged(nameof(ShowUpdatesPill));
        OnPropertyChanged(nameof(ShowInstallUpdates));
        OnPropertyChanged(nameof(ShowCheckUpdates));
        OnPropertyChanged(nameof(HasUpdateRows));
        OnPropertyChanged(nameof(HasIgnoredUpdates));
        OnPropertyChanged(nameof(IsUpdatesWorking));
        OnPropertyChanged(nameof(IsUpdatesGood));
        OnPropertyChanged(nameof(IsUpdatesAttention));
        OnPropertyChanged(nameof(CanUpdateSoftware));
        OnPropertyChanged(nameof(AreAllUpdatesSelected));
        OnPropertyChanged(nameof(SelectAllUpdatesLabel));
        OnPropertyChanged(nameof(CanSelectUpdates));
        foreach (var group in UpdateGroups) group.Refresh();
    }
}
