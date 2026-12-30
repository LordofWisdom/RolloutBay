using RolloutBay.Desktop.Mvvm;

namespace RolloutBay.Desktop.ViewModels;

/// <summary>Updates that belong together, with one checkbox for all of them.</summary>
public sealed class UpdateGroupViewModel(string title, string description, string selectName, bool isUrgent, IReadOnlyList<UpdateRowViewModel> rows, Action<IEnumerable<UpdateRowViewModel>, bool> select) : ObservableObject
{
    public string Title { get; } = $"{title} ({rows.Count})";

    public string Description { get; } = description;

    public bool HasDescription => Description.Length > 0;

    /// <summary>Read by screen readers for the checkbox of the group.</summary>
    public string SelectName { get; } = selectName;

    public bool IsUrgent { get; } = isUrgent;

    public IReadOnlyList<UpdateRowViewModel> Rows { get; } = rows;

    public bool CanChoose => Rows.Any(r => r.CanChoose);

    public bool? IsSelected
    {
        get => StateOf(Rows);
        set => select(Rows, value == true);
    }

    /// <summary>Null when only some of them are selected.</summary>
    public static bool? StateOf(IEnumerable<UpdateRowViewModel> rows)
    {
        var choices = rows.Where(r => r.CanChoose).Select(r => r.IsSelected).Distinct().ToList();
        return choices.Count switch { 0 => false, 1 => choices[0], _ => null };
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}
