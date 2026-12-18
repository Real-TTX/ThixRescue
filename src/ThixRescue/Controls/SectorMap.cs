using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using ThixRescue.Core.Imaging;

namespace ThixRescue.Controls;

/// <summary>The whole disk as small squares, from the first sector to the last: read, unreadable, still to come.</summary>
internal sealed class SectorMap : Control
{
    private const double Cell = 11;
    private const double Gap = 2;
    private const int Rows = 8;

    private Func<int, AreaState[]> _cells = _ => [];

    public SectorMap()
    {
        Height = Rows * (Cell + Gap) - Gap;
        AutomationProperties.SetName(this, T("Karte der Platte", "Map of the disk"));
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>Where the squares come from: asked for as many as fit, every time the map is drawn.</summary>
    public void Show(Func<int, AreaState[]> cells)
    {
        _cells = cells;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var columns = (int)((Bounds.Width + Gap) / (Cell + Gap));
        if (columns <= 0)
        {
            return;
        }

        var (read, bad, open) = (Brush("Mat.Accent"), Brush("Mat.Danger"), Brush("Mat.Surface3"));
        var cells = _cells(columns * Rows);
        for (var index = 0; index < columns * Rows; index++)
        {
            var brush = index >= cells.Length ? open : cells[index] switch { AreaState.Done => read, AreaState.Untried => open, _ => bad };
            context.DrawRectangle(brush, null, new RoundedRect(new Rect(index % columns * (Cell + Gap), index / columns * (Cell + Gap), Cell, Cell), 2));
        }
    }

    private IBrush? Brush(string key) => Application.Current!.TryGetResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;
}
