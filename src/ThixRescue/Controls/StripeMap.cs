using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using ThixRescue.Core.Models;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Controls;

/// <summary>
/// How an array lays its data over the disks: a column per place, a row per stripe, the number of every piece of data, P and Q. The parity wears a colour of the data
/// palette and its letter; a missing disk is only outlined (its contents are computed from the others).
/// </summary>
internal sealed class StripeMap : StackPanel
{
    private const int FirstParity = 0;
    private const int SecondParity = 1;
    private const int Stripes = 8;

    private readonly Grid _cells = new() { ColumnSpacing = 5, RowSpacing = 5 };
    private readonly WrapPanel _legend = new() { ItemSpacing = 16, LineSpacing = 6 };
    private ArrayBuild? _build;

    public StripeMap()
    {
        Spacing = 10;
        Children.Add(_cells);
        Children.Add(_legend);
        ActualThemeVariantChanged += (_, _) => Draw();
    }

    public void Show(ArrayBuild? build)
    {
        _build = build;
        Draw();
    }

    private void Draw()
    {
        _cells.Children.Clear();
        _cells.ColumnDefinitions.Clear();
        _cells.RowDefinitions.Clear();
        _legend.Children.Clear();
        var rows = _build is null ? [] : StripePicture.Rows(_build, Stripes);
        if (rows.Count == 0)
        {
            _cells.Children.Add(Look.Muted(_build?.Level switch
            {
                RaidLevel.Raid1 => T("Alle Platten tragen dieselben Daten.", "All disks carry the same data."),
                RaidLevel.Linear => T("Die Platten liegen hintereinander: Ist die erste voll, geht es auf der zweiten weiter.", "The disks lie one behind the other: when the first is full, the second goes on."),
                RaidLevel.Unraid => T("Jede Platte hat ihr eigenes Dateisystem. Die Paritätsplatte kann eine fehlende ersetzen.", "Every disk has a file system of its own. The parity disk can stand in for a missing one."),
                _ => T("Diese Werte ergeben keinen Verbund.", "These values do not make an array."),
            }));
            return;
        }

        _cells.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var place = 0; place < _build!.Places; place++)
        {
            _cells.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            var head = Look.Muted(_build.Places > 8 ? $"{place + 1}" : F("Platz {0}", "Slot {0}", place + 1), MatTokens.Type.FsXs, wrap: false);
            head.HorizontalAlignment = HorizontalAlignment.Center;
            Add(head, 0, place);
        }

        for (var row = 0; row < rows.Count; row++)
        {
            _cells.RowDefinitions.Add(new RowDefinition(new GridLength(30)));
            for (var place = 0; place < _build.Places; place++)
            {
                Add(Cell(rows[row][place], _build.Disks[place] is null), row + 1, place);
            }
        }

        AddLegend(rows);
    }

    private void AddLegend(IReadOnlyList<StripeCell[]> rows)
    {
        if (rows.Any(row => row.Any(cell => cell.IsP)))
        {
            _legend.Children.Add(Legend(Swatch(DataColors.Brush(FirstParity)), rows.Any(row => row.Any(cell => cell.IsQ)) ? T("P: erste Parität", "P: first parity") : T("P: Parität", "P: parity")));
        }

        if (rows.Any(row => row.Any(cell => cell.IsQ)))
        {
            _legend.Children.Add(Legend(Swatch(DataColors.Brush(SecondParity)), T("Q: zweite Parität", "Q: second parity")));
        }

        if (_build!.Missing > 0)
        {
            var outline = Swatch(null);
            outline.BorderThickness = new Thickness(1);
            outline.Use(Border.BorderBrushProperty, "Mat.BorderStrong");
            _legend.Children.Add(Legend(outline, T("Fehlt, wird berechnet", "Missing, is computed")));
        }
    }

    private static StackPanel Legend(Control swatch, string text) => Look.Line(7, swatch, Look.Muted(text, MatTokens.Type.FsXs));

    private static Border Swatch(IBrush? brush) => new() { Width = 14, Height = 14, CornerRadius = new CornerRadius(3), Background = brush, VerticalAlignment = VerticalAlignment.Center };

    private static Border Cell(StripeCell value, bool isMissing)
    {
        var isParity = value.IsP || value.IsQ;
        var words = new TextBlock
        {
            Text = value.IsP ? "P" : value.IsQ ? "Q" : value.Data >= 0 ? value.Data.ToString(Culture) : "", FontSize = MatTokens.Type.FsSm, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var cell = new Border { Child = words, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1) };
        if (isParity)
        {
            words.FontWeight = FontWeight.SemiBold;
            cell.Background = DataColors.Soft(value.IsP ? FirstParity : SecondParity);
        }

        if (isMissing)
        {
            cell.Use(Border.BorderBrushProperty, "Mat.BorderStrong");
            words.Use(TextBlock.ForegroundProperty, "Mat.TextMuted");
        }
        else if (!isParity)
        {
            cell.Use(Border.BackgroundProperty, "Mat.Surface3");
        }

        return cell;
    }

    private void Add(Control control, int row, int column)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        _cells.Children.Add(control);
    }
}
