using System.Windows;
using System.Windows.Controls;

namespace RolloutBay.Desktop.Mvvm;

/// <summary>Tiles of the same width in as many columns as fit; every row is as high as its highest tile.</summary>
public sealed class TilePanel : Panel
{
    public static readonly DependencyProperty MinTileWidthProperty = DependencyProperty.Register(
        nameof(MinTileWidth), typeof(double), typeof(TilePanel), new FrameworkPropertyMetadata(260.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty GapProperty = DependencyProperty.Register(
        nameof(Gap), typeof(double), typeof(TilePanel), new FrameworkPropertyMetadata(10.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double MinTileWidth
    {
        get => (double)GetValue(MinTileWidthProperty);
        set => SetValue(MinTileWidthProperty, value);
    }

    public double Gap
    {
        get => (double)GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? MinTileWidth : availableSize.Width;
        var tile = new Size(TileWidth(width), double.PositiveInfinity);
        foreach (UIElement child in InternalChildren) child.Measure(tile);
        var rows = Rows(width).ToList();
        return new Size(width, rows.Sum(r => r.Height) + (Math.Max(0, rows.Count - 1) * Gap));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (tileWidth, top) = (TileWidth(finalSize.Width), 0.0);
        foreach (var (children, height) in Rows(finalSize.Width))
        {
            for (var i = 0; i < children.Length; i++) children[i].Arrange(new Rect(i * (tileWidth + Gap), top, tileWidth, height));
            top += height + Gap;
        }

        return finalSize;
    }

    private int Columns(double width) => Math.Max(1, (int)((width + Gap) / (MinTileWidth + Gap)));

    private double TileWidth(double width) => Math.Max(0, (width - ((Columns(width) - 1) * Gap)) / Columns(width));

    private IEnumerable<(UIElement[] Children, double Height)> Rows(double width) =>
        InternalChildren.Cast<UIElement>().Chunk(Columns(width)).Select(row => (row, row.Max(c => c.DesiredSize.Height)));
}
