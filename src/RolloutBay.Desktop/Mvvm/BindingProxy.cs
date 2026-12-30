using System.Windows;

namespace RolloutBay.Desktop.Mvvm;

/// <summary>
/// Freezable binding proxy so non-visual-tree elements like DataGridColumn.Header
/// can bind cleanly to MainViewModel localized properties.
/// </summary>
public sealed class BindingProxy : Freezable
{
    public static readonly DependencyProperty DataProperty =
        DependencyProperty.Register(nameof(Data), typeof(object), typeof(BindingProxy), new UIPropertyMetadata(null));

    public object? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    protected override Freezable CreateInstanceCore() => new BindingProxy();
}
