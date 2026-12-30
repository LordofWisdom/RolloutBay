using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using RolloutBay.Application.Localization;
using RolloutBay.Application.Updates;
using RolloutBay.Desktop.Mvvm;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Domain.Services;
using RolloutBay.Infrastructure.Detection;
using RolloutBay.Infrastructure.Execution;
using RolloutBay.Infrastructure.Updates;

namespace RolloutBay.Desktop.ViewModels;

/// <summary>What each update is about, its group and its icon.</summary>
public sealed partial class MainViewModel
{
    private static readonly TimeSpan NotesTimeLimit = TimeSpan.FromSeconds(60);

    private readonly VulnerabilityDatabase _vulnerabilities = new(VulnerabilityDatabase.DefaultCacheFile);
    private readonly ConcurrentDictionary<string, ReleaseNotes> _releaseNotes = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _updateDetailsCts;
    private string? _databaseTextKey;
    private bool _areUpdateDetailsMissing;
    private bool _isSelectingUpdates;
    private NumberOption? _updateGrouping;
    private IReadOnlyList<NumberOption>? _updateGroupingOptions;

    public ObservableCollection<UpdateGroupViewModel> UpdateGroups { get; } = [];

    public RelayCommand OpenReleasePageCommand { get; private set; } = null!;

    /// <summary>0: by importance, 1: by kind of app.</summary>
    public IReadOnlyList<NumberOption> UpdateGroupingOptions =>
        _updateGroupingOptions ??= [new(0, L["Updates.GroupBy.Importance"]), new(1, L["Updates.GroupBy.Kind"])];

    public NumberOption? SelectedUpdateGrouping
    {
        get => _updateGrouping ??= UpdateGroupingOptions[0];
        set
        {
            // The list is replaced when the language changes; the box then reports nothing.
            if (value is not null && SetProperty(ref _updateGrouping, value)) RegroupUpdates();
        }
    }

    public bool? AreAllUpdatesSelected
    {
        get => UpdateGroupViewModel.StateOf(UpdateRows);
        set => SelectUpdates(UpdateRows, value == true);
    }

    public string SelectAllUpdatesLabel => _updateTexts.SelectAll(SelectedUpdates().Count, UpdateRows.Count(r => r.CanChoose));

    public bool CanSelectUpdates => !IsUpdatingSoftware && UpdateRows.Any(r => r.CanChoose);

    public string VulnerabilityDatabaseText => _databaseTextKey is not { } key ? string.Empty
        : string.Format(CultureInfo.InvariantCulture, L[key], _vulnerabilities.UpdatedAtUtc?.ToLocalTime().ToString("g", UiCulture));

    public bool HasVulnerabilityDatabaseText => _databaseTextKey is not null;

    private void OpenReleasePage(object? parameter)
    {
        // The address comes from the publisher; only an encrypted web page is opened, never a file or a program.
        if (parameter is not UpdateRowViewModel { Insight.Notes.Url: { } url } || !Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps) return;
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = false };
            start.ArgumentList.Add(address.AbsoluteUri);
            using var process = Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            AppendUiLog("Uyarı", "Güncelleme", "-", ex.Message);
        }
    }

    private void SelectUpdates(IEnumerable<UpdateRowViewModel> rows, bool isSelected)
    {
        _isSelectingUpdates = true;
        foreach (var row in rows.Where(r => r.CanChoose)) row.IsSelected = isSelected;
        _isSelectingUpdates = false;
        NotifyUpdatesChanged();
    }

    private void RegroupUpdates()
    {
        var isByKind = SelectedUpdateGrouping?.Value == 1;
        foreach (var row in UpdateRows) row.ShowsImportance = isByKind && row.Insight is not null;

        UpdateGroups.Clear();
        if (isByKind)
        {
            foreach (var group in UpdateKinds.ByKind(UpdateRows, r => r.Kind, StringComparer.Create(UiCulture, ignoreCase: true)))
            {
                AddUpdateGroup(FilterLabels.Display(group.Key, IsTurkish), string.Empty, isUrgent: false, group);
            }
        }
        else
        {
            foreach (var group in UpdateKinds.ByImportance(UpdateRows, r => r.Insight))
            {
                var isPending = group.Key == UpdateImportance.Unknown && _areUpdateDetailsMissing;
                AddUpdateGroup(isPending ? L["Updates.Group.Pending"] : _updateTexts.Group(group.Key), isPending ? string.Empty : _updateTexts.Advice(group.Key), group.Key is UpdateImportance.ExploitedSecurity or UpdateImportance.CriticalSecurity, group);
            }
        }

        NotifyUpdatesChanged();
    }

    private void AddUpdateGroup(string title, string description, bool isUrgent, IEnumerable<UpdateRowViewModel> rows) =>
        UpdateGroups.Add(new UpdateGroupViewModel(title, description, string.Format(CultureInfo.InvariantCulture, L["Updates.SelectGroup"], title), isUrgent, rows.ToList(), SelectUpdates));

    /// <summary>Called after a scan and when the page is opened. Until then nothing is downloaded for it.</summary>
    private async Task ShowUpdateDetailsAsync()
    {
        if (!_areUpdateDetailsMissing || SelectedNavIndex != AppPage.Updates || UpdateStep == UpdateStep.Checking) return;

        _updateDetailsCts?.Cancel();
        var stop = new CancellationTokenSource();
        _updateDetailsCts = stop;
        var token = stop.Token;
        try
        {
            var rows = UpdateRows.Concat(IgnoredUpdateRows).ToList();
            await Task.WhenAll(
                Task.Run(() => ReadReleaseNotesAsync(rows.Select(r => r.Update).ToList(), token), token),
                Task.Run(() => _vulnerabilities.LoadAsync(token), token)).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            _areUpdateDetailsMissing = false;
            ShowInsights(rows);

            if (SelectedInstallMode == InstallMode.OfflineOnly)
            {
                ShowDatabaseText(_vulnerabilities.UpdatedAtUtc is null ? null : "Updates.Database.Ready");
                return;
            }

            if (!_vulnerabilities.IsFresh) ShowDatabaseText("Updates.Database.Loading");
            var isCurrent = await Task.Run(() => _vulnerabilities.RefreshAsync(token), token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            ShowInsights(rows);
            ShowDatabaseText(isCurrent ? "Updates.Database.Ready" : _vulnerabilities.UpdatedAtUtc is null ? "Updates.Database.Missing" : "Updates.Database.Old");
        }
        catch (OperationCanceledException)
        {
            // A newer scan shows its own details.
        }
    }

    private async Task ReadReleaseNotesAsync(IReadOnlyList<AvailableUpdate> updates, CancellationToken cancellationToken)
    {
        if (WinGetLocator.FindProtectedExecutable() is not { } winget) return;
        var reader = new ReleaseNotesReader(new ProcessJobRunner(), winget);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(NotesTimeLimit);
        try
        {
            await Parallel.ForEachAsync(
                updates.Where(u => !_releaseNotes.ContainsKey(NotesKey(u))),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = limit.Token },
                async (update, token) => _releaseNotes[NotesKey(update)] = await reader.ReadAsync(update, token).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The rest is shown without notes.
        }
    }

    private static string NotesKey(AvailableUpdate update) => $"{update.Id} {update.NewVersion}";

    private void ShowInsights(IReadOnlyList<UpdateRowViewModel> rows)
    {
        foreach (var row in rows)
        {
            var insight = UpdateAssessor.Assess(row.Update, _releaseNotes.GetValueOrDefault(NotesKey(row.Update), ReleaseNotes.None), _vulnerabilities.Find(row.Update.Id));
            ShowInsight(row, insight);
        }

        RegroupUpdates();
    }

    private void ShowInsight(UpdateRowViewModel row, UpdateInsight insight) => row.ShowInsight(
        insight,
        _updateTexts.Why(insight, UiCulture),
        _updateTexts.Group(insight.Importance),
        _updateTexts.FixedList(insight, UiCulture),
        insight.Notes.Url is { } url ? string.Format(CultureInfo.InvariantCulture, L["Updates.What.Open"], new Uri(url).IdnHost) : string.Empty);

    private void ShowDatabaseText(string? key)
    {
        _databaseTextKey = key;
        OnPropertyChanged(nameof(VulnerabilityDatabaseText));
        OnPropertyChanged(nameof(HasVulnerabilityDatabaseText));
    }

    private async Task LoadUpdateIconsAsync()
    {
        var rows = UpdateRows.Concat(IgnoredUpdateRows).ToList();
        var names = rows.Select(r => r.Name).Distinct().ToList();
        var icons = await Task.Run(() => InstalledIconFinder.Find(names).ToDictionary(i => i.Key, i => Services.AppIconService.LoadInstalledIcon(i.Value))).ConfigureAwait(true);
        foreach (var row in rows) row.InstalledIcon = icons.GetValueOrDefault(row.Name);
    }

    private void RefreshUpdateDetailsLanguage()
    {
        var grouping = SelectedUpdateGrouping!.Value;
        _updateGroupingOptions = null;
        OnPropertyChanged(nameof(UpdateGroupingOptions));
        _updateGrouping = UpdateGroupingOptions[grouping];
        OnPropertyChanged(nameof(SelectedUpdateGrouping));
        OnPropertyChanged(nameof(VulnerabilityDatabaseText));
        foreach (var row in UpdateRows.Concat(IgnoredUpdateRows))
        {
            if (row.Insight is { } insight) ShowInsight(row, insight);
        }

        RegroupUpdates();
    }
}
