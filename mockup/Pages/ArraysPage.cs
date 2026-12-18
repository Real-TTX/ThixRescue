using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Controls;

namespace ThixRescue.Pages;

/// <summary>"Verbünde": a card per array with its places – the answer to "which disk belongs where" – and why the app thinks so.</summary>
public sealed class ArraysPage : UserControl
{
    private readonly ListToolbar _toolbar = new("Verbünde suchen", ["Alle", "Vollständig", "Platte fehlt oder veraltet"], ["Nach Buchstabe", "Nach Sicherheit", "Nach Größe"]);
    private readonly ListBox _list = new ListBox().Themed("MatList");
    private readonly TextBlock _count = new();

    public ArraysPage()
    {
        _list.ItemContainerTheme = Ui.Theme("MatCardRow");
        _list.ItemTemplate = new FuncDataTemplate<FoundArray>((array, _) => array is null ? null : Card(array));
        _list.DoubleTapped += (_, _) => Open();
        _toolbar.Changed += (_, _) => Load();
        var files = PageLayout.Primary("folder-open", "Dateien ansehen");
        var layout = PageLayout.Button("layers", "Aufbau");
        var labels = PageLayout.Button("print", "Plattenkarte");
        files.Click += (_, _) => Ui.MainWindowOf(this)?.ShowRescue();
        layout.Click += (_, _) => Open();
        labels.Click += (_, _) => Ui.MainWindowOf(this)?.ShowLabels();
        Content = PageLayout.List("Verbünde", "So gehören die Platten zusammen. Stimmt etwas nicht, lässt sich eine Platte im Aufbau an einen anderen Platz setzen.",
            _toolbar, new InfoBar(), _list, new ActionBar { Children = { files, layout, labels, PageLayout.Button("plus", "Von Hand anlegen") } }, _count);
        Load();
    }

    private void Open()
    {
        if (_list.SelectedItem is FoundArray array)
        {
            Ui.MainWindowOf(this)?.ShowArray(array.Letter);
        }
    }

    private void Load()
    {
        var shown = SampleData.Arrays.Where(array => _toolbar.Matches(array.Name, array.Level, $"Verbund {array.Letter}"))
            .Where(array => _toolbar.FilterIndex switch { 1 => array.Health == Health.Good, 2 => array.Health != Health.Good, _ => true });
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderBy(array => array.Certainty switch { "Sicher" => 0, "Vermutung" => 2, _ => 1 }),
            2 => shown.OrderByDescending(array => int.Parse(array.Usable.Split(' ')[0])),
            _ => shown.OrderBy(array => array.Letter),
        };
        var list = shown.ToList();
        _list.ItemsSource = list;
        _list.SelectedIndex = list.Count > 0 ? 0 : -1;
        _count.Text = list.Count == 1 ? "1 Verbund" : $"{list.Count} Verbünde";
    }

    private static StackPanel Card(FoundArray array)
    {
        var title = Look.Line(10, Look.Strong($"Verbund {array.Letter}", MatTokens.Type.FsLg), DataTable.Badge(array.Level), Look.Muted($"{array.Name} · {array.Usable} nutzbar"));
        foreach (var part in title.Children)
        {
            part.VerticalAlignment = VerticalAlignment.Center;
        }

        var state = Look.State(array.Health, array.State);
        Grid.SetColumn(state, 1);
        return new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(0, 6, 0, 8),
            Children =
            {
                new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { title, state } },
                Places(array),
                Look.Muted($"{array.Certainty}: {array.Evidence}"),
            },
        };
    }

    /// <summary>The places of an array side by side.</summary>
    internal static WrapPanel Places(FoundArray array)
    {
        var places = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        for (var place = 1; place <= array.Places; place++)
        {
            places.Children.Add(Look.Place(array, place, 128));
        }

        return places;
    }
}
