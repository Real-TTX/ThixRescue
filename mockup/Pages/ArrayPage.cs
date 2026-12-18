using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Controls;

namespace ThixRescue.Pages;

/// <summary>The build of one array: the best guesses with their score, every value to change by hand, and a picture of how the data lies on the disks.</summary>
public sealed class ArrayPage : UserControl
{
    private const string None = "Keine";
    private const string LeftSymmetric = "Links-symmetrisch";
    private const string RightAsymmetric = "Rechts-asymmetrisch";

    private static readonly string[] Levels = ["RAID 0", "RAID 1", "RAID 5", "RAID 6", "RAID 10", "JBOD"];
    private static readonly string[] StripeSizes = [None, "16 KB", "32 KB", "64 KB", "128 KB", "256 KB", "512 KB"];
    private static readonly string[] Rotations = [None, LeftSymmetric, "Links-asymmetrisch", "Rechts-symmetrisch", RightAsymmetric];

    private readonly FoundArray _array;
    private readonly int _parity;
    private readonly ComboBox _stripe = Choice(StripeSizes);
    private readonly ComboBox _rotation = Choice(Rotations);
    private readonly StripeMap _map;

    private sealed record Guess(int Score, string Stripe, string Rotation, string Why);

    public ArrayPage(string letter)
    {
        _array = SampleData.Arrays.First(candidate => candidate.Letter == letter);
        _parity = _array.Level switch { "RAID 6" => 2, "RAID 5" => 1, _ => 0 };
        var missing = Enumerable.Range(1, _array.Places).FirstOrDefault(place => _array.At(place) is null) - 1;
        _map = new StripeMap(_array.Places, _parity, missing);

        var left = new StackPanel { Spacing = 14, Children = { Suggestions(), Values() } };
        var picture = Picture(missing >= 0);
        Grid.SetColumn(picture, 1);
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("330,*"), ColumnSpacing = 14, Children = { left, picture } };
        var build = new StackPanel { Spacing = 14, Margin = new Thickness(0, 12, 0, 0), Children = { ArraysPage.Places(_array), columns } };
        var tabs = new TabControl { Items = { PageLayout.Tab("Aufbau", build), PageLayout.Tab("Belege", Evidence()) } };

        var files = PageLayout.Primary("folder-open", "Dateien ansehen");
        var back = PageLayout.Back();
        files.Click += (_, _) => Ui.MainWindowOf(this)?.ShowRescue();
        back.Click += (_, _) => Ui.MainWindowOf(this)?.ShowArrays();
        var header = PageLayout.Header(new TextBlock { Text = $"Verbund {_array.Letter}" }, new TextBlock { Text = $"{_array.State} · {_array.Certainty}: {_array.Evidence}" }, DataTable.Badge(_array.Level));
        Content = PageLayout.Form(header, new InfoBar(), tabs, new ActionBar { Children = { files, PageLayout.Button("archive", "Als Image speichern"), back } });
    }

    private Border Suggestions()
    {
        var stripe = _array.Layout.Contains("KB") ? _array.Layout.Split(',')[0] : None;
        Guess[] guesses = _parity == 0
            ? [new(97, stripe, None, "Dateisystem NTFS gefunden")]
            :
            [
                new(98, stripe, LeftSymmetric, "Dateisystem ext4, Ordner lesbar"),
                new(41, "256 KB", RightAsymmetric, "Superblock gefunden, Ordner nicht lesbar"),
                new(12, "512 KB", LeftSymmetric, "Kein Dateisystem gefunden"),
            ];
        var list = new ListBox { ItemsSource = guesses, ItemContainerTheme = Ui.Theme("MatChoiceRow") }.Themed("MatList");
        list.ItemTemplate = new FuncDataTemplate<Guess>((guess, _) => guess is null ? null : Row(guess));
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is Guess guess)
            {
                _stripe.SelectedItem = guess.Stripe;
                _rotation.SelectedItem = guess.Rotation;
            }
        };
        _rotation.SelectionChanged += (_, _) => _map.IsLeftSymmetric = _rotation.SelectedItem is not RightAsymmetric;
        list.SelectedIndex = 0;
        return Look.Card(new StackPanel { Spacing = 8, Children = { Look.Strong("Vorschläge"), Look.Muted("So gut passen Dateisystem und Ordner."), list } });
    }

    private Border Values()
    {
        var level = Choice(Levels);
        level.SelectedItem = _array.Level;
        var stripe = FormFields.Field("Stripe-Größe", _stripe, "Stripe");
        Grid.SetColumn(stripe, 1);
        var first = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10, Children = { FormFields.Field("RAID-Level", level, "Level"), stripe } };
        return Look.Card(new StackPanel { Spacing = 10, Children = { Look.Strong("Von Hand ändern"), new StackPanel { Children = { first, FormFields.Field("Rotation der Parität", _rotation, "Rotation") } } } });
    }

    private Border Picture(bool hasMissing)
    {
        var legend = Look.Line(16);
        if (_parity >= 1)
        {
            legend.Children.Add(Look.LegendItem(StripeMap.Swatch(DataColors.Brush(StripeMap.FirstParity)), "P: erste Parität"));
        }

        if (_parity == 2)
        {
            legend.Children.Add(Look.LegendItem(StripeMap.Swatch(DataColors.Brush(StripeMap.SecondParity)), "Q: zweite Parität"));
        }

        if (hasMissing)
        {
            var outline = StripeMap.Swatch(null);
            outline.BorderThickness = new Thickness(1);
            outline.Use(Border.BorderBrushProperty, "Mat.BorderStrong");
            legend.Children.Add(Look.LegendItem(outline, "Fehlt, wird berechnet"));
        }

        var card = Look.Card(new StackPanel
        {
            Spacing = 10,
            Children = { Look.Strong("So liegen die Daten"), Look.Muted("Jede Spalte ist eine Platte, jede Zeile ein Stripe. Die Zahlen sind die Reihenfolge der Daten."), _map, legend },
        });
        card.VerticalAlignment = VerticalAlignment.Top;
        return card;
    }

    private MatFacts Evidence() => new()
    {
        Margin = new Thickness(0, 12, 0, 0),
        Facts =
        [
            new MatFact("Sicherheit", _array.Certainty),
            new MatFact("Beleg", _array.Evidence),
            new MatFact("Aufbau", $"{_array.Level}, {_array.Layout}"),
            new MatFact("Platten", $"{Enumerable.Range(1, _array.Places).Count(place => _array.At(place) is not null)} von {_array.Places} gefunden"),
            new MatFact("Nutzbar", _array.Usable),
        ],
    };

    private static ComboBox Choice(string[] items) => new() { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = items };

    private static Grid Row(Guess guess)
    {
        var name = guess.Rotation == None ? guess.Stripe : $"{guess.Stripe}, {guess.Rotation.ToLowerInvariant()}";
        var words = new StackPanel { Margin = new Thickness(0, 7), Children = { Look.Strong(name, MatTokens.Type.FsSm), Look.Muted(guess.Why, MatTokens.Type.FsXs) } };
        var score = Look.Strong($"{guess.Score} %");
        Grid.SetColumn(score, 1);
        return new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10, Children = { words, score } };
    }
}
