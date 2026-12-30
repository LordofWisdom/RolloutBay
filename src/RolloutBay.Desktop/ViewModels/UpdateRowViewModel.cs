using System.Windows.Media;
using RolloutBay.Application.Updates;
using RolloutBay.Desktop.Mvvm;
using RolloutBay.Desktop.Services;
using RolloutBay.Domain.Models;

namespace RolloutBay.Desktop.ViewModels;

public enum UpdateRowState
{
    Open,
    Waiting,
    Running,
    Done,
    Problem
}

/// <summary>One installed app with a newer version.</summary>
public sealed class UpdateRowViewModel(AvailableUpdate update, string versions, bool isIgnored, OnlineCatalogRowViewModel? catalogRow) : ObservableObject
{
    private bool _isSelected = !isIgnored && !update.IsOnlyOnRequest;
    private bool _isIgnored = isIgnored;
    private string _versions = versions;
    private string _statusText = string.Empty;
    private ImageSource? _installedIcon;
    private bool _showsImportance;
    private bool _isOpen;

    public AvailableUpdate Update { get; } = update;

    public string Name => Update.Name;

    /// <summary>The icon that Windows shows for the installed app.</summary>
    public ImageSource? InstalledIcon
    {
        get => _installedIcon;
        set
        {
            if (SetProperty(ref _installedIcon, value)) OnPropertyChanged(nameof(HasInstalledIcon));
        }
    }

    public bool HasInstalledIcon => _installedIcon is not null;

    /// <summary>
    /// Gives the icon when Windows has none. The catalog loads the icons of all its apps, so nobody learns which ones are
    /// installed here; an app that is in neither place shows its initials.
    /// </summary>
    public OnlineCatalogRowViewModel? CatalogRow { get; } = catalogRow;

    public string Monogram { get; } = AppIconService.ComputeMonogram(update.Name);

    /// <summary>"24.09 to 26.06" in the language of the screen.</summary>
    public string Versions
    {
        get => _versions;
        set
        {
            if (SetProperty(ref _versions, value)) OnPropertyChanged(nameof(AccessibleName));
        }
    }

    /// <summary>Null until the sources were asked.</summary>
    public UpdateInsight? Insight { get; private set; }

    public string Why { get; private set; } = string.Empty;

    public bool HasWhy => Why.Length > 0;

    public string ImportanceLabel { get; private set; } = string.Empty;

    public string FixedList { get; private set; } = string.Empty;

    public bool HasFixedList => FixedList.Length > 0;

    public string Notes => Insight?.Notes.Text ?? string.Empty;

    public bool HasNotes => Notes.Length > 0;

    public string ReleasePageLabel { get; private set; } = string.Empty;

    public bool HasReleasePage => ReleasePageLabel.Length > 0;

    public bool HasDetails => HasFixedList || HasNotes || HasReleasePage;

    public bool IsCritical => Insight?.Importance is UpdateImportance.ExploitedSecurity or UpdateImportance.CriticalSecurity;

    /// <summary>The kind of app, as the catalog names it; otherwise as the publisher describes it.</summary>
    public string Kind => CatalogRow?.Category ?? UpdateKinds.FromTags(Insight?.Notes.Tags ?? []);

    /// <summary>The group already says it when the list is sorted by importance.</summary>
    public bool ShowsImportance
    {
        get => _showsImportance;
        set => SetProperty(ref _showsImportance, value);
    }

    public bool IsOpen
    {
        get => _isOpen;
        set => SetProperty(ref _isOpen, value);
    }

    public InstallOutcome? Outcome { get; private set; }

    public UpdateRowState State { get; private set; }

    /// <summary>The text of a state without an outcome, so that it can follow the language of the screen.</summary>
    public string? StatusKey { get; set; }

    public string StatusText => _statusText;

    public bool HasStatus => _statusText.Length > 0;

    public bool IsRunning => State == UpdateRowState.Running;

    public bool IsDone => State == UpdateRowState.Done;

    public bool IsProblem => State == UpdateRowState.Problem;

    public bool CanChoose => State is UpdateRowState.Open or UpdateRowState.Problem;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsIgnored
    {
        get => _isIgnored;
        set
        {
            if (SetProperty(ref _isIgnored, value)) IsSelected = !value;
        }
    }

    /// <summary>Read by screen readers as one sentence.</summary>
    public string AccessibleName => HasStatus ? $"{Name}, {Versions}. {StatusText}" : $"{Name}, {Versions}. {Why}";

    public void ShowInsight(UpdateInsight insight, string why, string importanceLabel, string fixedList, string releasePageLabel)
    {
        (Insight, Why, ImportanceLabel, FixedList, ReleasePageLabel) = (insight, why, importanceLabel, fixedList, releasePageLabel);
        OnPropertyChanged(string.Empty);
    }

    public void Show(UpdateRowState state, string statusText, InstallOutcome? outcome = null)
    {
        State = state;
        Outcome = outcome;
        _statusText = statusText;
        OnPropertyChanged(string.Empty);
    }
}

public sealed record UpdateDayOption(DayOfWeek? Day, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// A class and not a record: after a language change, WPF only selects an entry that differs from the old one.
/// Announce the new list while the old entry is still selected, and only then the new entry; otherwise the box stays empty.
/// </summary>
public sealed class NumberOption(int value, string label)
{
    public int Value { get; } = value;
    public string Label { get; } = label;
    public override string ToString() => Label;
}
