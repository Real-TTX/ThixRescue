using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;

namespace ThixRescue.Controls;

/// <summary>
/// How an array lays its data over the disks: a column per place, a row per stripe, the number of every data block, P and Q. The parity wears a colour of
/// the data palette and its letter; a missing disk is only outlined (its blocks are computed from the others).
/// </summary>
internal sealed class StripeMap : Grid
{
    public const int FirstParity = 0;
    public const int SecondParity = 1;

    private const int Stripes = 8;

    private readonly int _places;
    private readonly int _parity;
    private readonly int _missing;
    private bool _isLeftSymmetric = true;

    public StripeMap(int places, int parity, int missing)
    {
        (_places, _parity, _missing) = (places, parity, missing);
        ColumnSpacing = 5;
        RowSpacing = 5;
        ActualThemeVariantChanged += (_, _) => Build();
        Build();
    }

    /// <summary>Left symmetric (the usual of Linux), else right asymmetric: the parity wanders the other way, the data starts at the first place.</summary>
    public bool IsLeftSymmetric
    {
        get => _isLeftSymmetric;
        set
        {
            _isLeftSymmetric = value;
            Build();
        }
    }

    public static Border Swatch(IBrush? brush) => new() { Width = 14, Height = 14, CornerRadius = new CornerRadius(3), Background = brush, VerticalAlignment = VerticalAlignment.Center };

    private void Build()
    {
        Children.Clear();
        ColumnDefinitions.Clear();
        RowDefinitions.Clear();
        RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var place = 0; place < _places; place++)
        {
            ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            var head = Look.Muted($"Platz {place + 1}", MatTokens.Type.FsXs);
            head.HorizontalAlignment = HorizontalAlignment.Center;
            Add(head, 0, place);
        }

        for (var stripe = 0; stripe < Stripes; stripe++)
        {
            RowDefinitions.Add(new RowDefinition(new GridLength(30)));
            for (var place = 0; place < _places; place++)
            {
                Add(Cell(BlockAt(stripe, place), place == _missing), stripe + 1, place);
            }
        }
    }

    private string BlockAt(int stripe, int place)
    {
        var data = _places - _parity;
        if (_parity == 0)
        {
            return (stripe * data + place).ToString();
        }

        var p = _isLeftSymmetric ? _places - 1 - stripe % _places : stripe % _places;
        var q = _parity == 2 ? (p + 1) % _places : p;
        if (place == p)
        {
            return "P";
        }

        if (place == q)
        {
            return "Q";
        }

        var block = _isLeftSymmetric
            ? (place - q - 1 + _places) % _places
            : Enumerable.Range(0, place).Count(before => before != p && before != q);
        return (stripe * data + block).ToString();
    }

    private static Border Cell(string text, bool isMissing)
    {
        var words = new TextBlock { Text = text, FontSize = MatTokens.Type.FsSm, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var cell = new Border { Child = words, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1) };
        var isParity = text is "P" or "Q";
        if (isParity)
        {
            words.FontWeight = FontWeight.SemiBold;
            cell.Background = DataColors.Soft(text == "P" ? FirstParity : SecondParity);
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
        SetRow(control, row);
        SetColumn(control, column);
        Children.Add(control);
    }
}
