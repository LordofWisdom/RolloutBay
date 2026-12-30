using RolloutBay.Domain.Models;

namespace RolloutBay.Application.Setup;

/// <summary>What the set editor shows, in a form that can be compared with what was loaded.</summary>
public sealed record SetDraft(string Name, string Description, string Category, string Notes, bool VisibleInLockedMode, string Icon, IReadOnlyCollection<string> PackageIds)
{
    /// <param name="turkish">The language of the interface: the editor shows the same name as the list beside it.</param>
    public static SetDraft Of(DepartmentProfile set, bool turkish)
    {
        ArgumentNullException.ThrowIfNull(set);
        return new SetDraft(Shown(set.Name, set.NameEn, turkish), Shown(set.Description, set.DescriptionEn, turkish), set.Category, set.WorkflowNotes, set.VisibleInLockedMode, set.Icon, set.PackageIds);
    }

    /// <summary>Surrounding spaces and the order of the apps are not edits; neither is saved.</summary>
    public bool IsSameAs(SetDraft other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Same(Name, other.Name)
            && Same(Description, other.Description)
            && Same(Category, other.Category)
            && Same(Notes, other.Notes)
            && VisibleInLockedMode == other.VisibleInLockedMode
            && string.Equals(Icon, other.Icon, StringComparison.OrdinalIgnoreCase)
            && PackageIds.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(other.PackageIds);
    }

    /// <summary>
    /// Changes only what was edited. The editor shows one language, so the other language keeps its text unless the
    /// shown text was changed; then both get the new text, because the old translation would describe another set.
    /// </summary>
    public DepartmentProfile ApplyTo(DepartmentProfile original, bool turkish)
    {
        ArgumentNullException.ThrowIfNull(original);
        var shown = Of(original, turkish);
        var sameName = Same(Name, shown.Name);
        var sameDescription = Same(Description, shown.Description);
        return original with
        {
            Name = sameName ? original.Name : Name.Trim(),
            NameEn = sameName ? original.NameEn : Name.Trim(),
            Description = sameDescription ? original.Description : Description.Trim(),
            DescriptionEn = sameDescription ? original.DescriptionEn : Description.Trim(),
            Category = string.IsNullOrWhiteSpace(Category) ? "Genel" : Category.Trim(),
            WorkflowNotes = Notes.Trim(),
            VisibleInLockedMode = VisibleInLockedMode,
            Icon = Icon,
            PackageIds = PackageIds.ToList()
        };
    }

    private static string Shown(string text, string english, bool turkish) => turkish || string.IsNullOrWhiteSpace(english) ? text : english;

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal);
}
