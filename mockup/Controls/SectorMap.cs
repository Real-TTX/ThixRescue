using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ThixRescue.Controls;

/// <summary>The whole disk as small squares, from the first sector to the last: read, unreadable, still to come.</summary>
internal sealed class SectorMap : Control
{
    private const double Cell = 11;
    private const double Gap = 2;

    private readonly double _done;
    private readonly int _rows;
    private readonly int[] _bad;

    /// <summary><paramref name="badPerMille"/>: where the unreadable sectors lie, in thousandths of the disk.</summary>
    public SectorMap(double done, int rows, params int[] badPerMille)
    {
        (_done, _rows, _bad) = (done, rows, badPerMille);
        Height = rows * (Cell + Gap) - Gap;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var columns = (int)((Bounds.Width + Gap) / (Cell + Gap));
        var count = columns * _rows;
        var read = Brush("Mat.Accent");
        var bad = Brush("Mat.Danger");
        var open = Brush("Mat.Surface3");
        var badCells = _bad.Select(at => at * count / 1000).ToHashSet();
        for (var index = 0; index < count; index++)
        {
            var brush = badCells.Contains(index) ? bad : index < count * _done ? read : open;
            context.DrawRectangle(brush, null, new RoundedRect(new Rect(index % columns * (Cell + Gap), index / columns * (Cell + Gap), Cell, Cell), 2));
        }
    }

    private IBrush Brush(string key) => Application.Current!.TryGetResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : Brushes.Transparent;
}
