using System.Windows.Media;
using RolloutBay.Application.Appearance;

namespace RolloutBay.Desktop.ViewModels;

/// <summary>A <see cref="SetIcon"/> with frozen drawing objects, made once per picture and language.</summary>
public sealed class SetIconViewModel
{
    private static readonly Dictionary<bool, IReadOnlyList<SetIconViewModel>> Cache = [];

    private SetIconViewModel(SetIcon icon, bool isTurkish)
    {
        Key = icon.Key;
        Name = icon.Name(isTurkish);
        Shape = Geometry.Parse(icon.Shape);
        Shape.Freeze();
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(icon.Color));
        brush.Freeze();
        Brush = brush;
    }

    public string Key { get; }
    public string Name { get; }
    public Geometry Shape { get; }
    public Brush Brush { get; }

    public override string ToString() => Name;

    public static IReadOnlyList<SetIconViewModel> All(bool isTurkish)
    {
        if (!Cache.TryGetValue(isTurkish, out var icons))
        {
            icons = SetIcons.All.Select(icon => new SetIconViewModel(icon, isTurkish)).ToList();
            Cache[isTurkish] = icons;
        }

        return icons;
    }

    public static SetIconViewModel For(string? chosenKey, string? name, string? category, bool isTurkish)
    {
        var key = SetIcons.Resolve(chosenKey, name, category).Key;
        return All(isTurkish).First(icon => icon.Key == key);
    }
}
