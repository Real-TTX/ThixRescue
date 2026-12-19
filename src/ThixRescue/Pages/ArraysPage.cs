using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Controls;
using ThixRescue.Core.Business;
using ThixRescue.Core.Models;

namespace ThixRescue.Pages;

/// <summary>"Verbünde": a card per array with its places – the answer to "which disk belongs where" – and why ThixRescue thinks so.</summary>
public sealed class ArraysPage : UserControl, IRescuePage
{
    private readonly ListToolbar _toolbar = new(T("Verbünde suchen", "Search arrays"),
        [T("Alle", "All"), T("Vollständig", "Complete"), T("Platte fehlt oder veraltet", "Disk missing or outdated")],
        [T("Nach Buchstabe", "By letter"), T("Nach Sicherheit", "By certainty"), T("Nach Größe", "By size")]);

    private readonly ListBox _list = new ListBox().Themed("MatList");
    private readonly TextBlock _empty = Look.Muted(T("Noch kein Verbund gefunden. Untersuche zuerst die Platten, die dazugehören könnten.", "No array found yet. First examine the disks that could belong to one."));
    private readonly TextBlock _count = new();
    private readonly Button _details = PageLayout.Primary("layers", T("Details", "Details"));
    private readonly Button _files = PageLayout.Button("folder-open", T("Dateien ansehen", "Show files"));
    private readonly Button _labels = PageLayout.Button("print", T("Plattenkarte", "Disk labels"));

    public ArraysPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_list, T("Verbünde", "Arrays"));
        _list.ItemContainerTheme = Ui.Theme("MatCardRow");
        _list.ItemTemplate = new FuncDataTemplate<FoundArray>((array, _) => array is null ? null : Card(array));
        _list.DoubleTapped += (_, _) => Open();
        _list.SelectionChanged += (_, _) => _details.IsEnabled = _files.IsEnabled = _list.SelectedItem is not null;
        _toolbar.Changed += (_, _) => Refresh();
        _details.Click += (_, _) => Open();
        _files.Click += (_, _) =>
        {
            if (_list.SelectedItem is FoundArray array && Ui.WindowOf(this) is MainWindow window)
            {
                if (LayoutService.NeedsSearch(array))
                {
                    window.ShowArray(array.Letter, showBuild: true);
                }
                else
                {
                    window.ShowRescue(array.Letter);
                }
            }
        };
        _labels.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowLabels();
        _empty.HorizontalAlignment = HorizontalAlignment.Left;
        _empty.VerticalAlignment = VerticalAlignment.Top;
        Content = PageLayout.List(T("Verbünde", "Arrays"),
            T("So gehören die Platten zusammen. Stimmt etwas nicht, ordnest du eine Platte in ihren Details von Hand zu.", "This is how the disks belong together. If something is wrong, assign a disk by hand in its details."),
            _toolbar, new InfoBar(), new Panel { Children = { _list, _empty } }, new ActionBar { Children = { _details, _files, _labels } }, _count);
        DiskService.Changed += (_, _) => Ui.Post(Refresh);
        Refresh();
    }

    public ListBox List => _list;

    public ListToolbar Toolbar => _toolbar;

    public Button DetailsButton => _details;

    public void Refresh()
    {
        var selected = (_list.SelectedItem as FoundArray)?.Letter;
        var arrays = ArrayService.List();
        var shown = arrays.Where(array => _toolbar.Matches(array.Name, Texts.Level(array), Texts.ArrayName(array), Texts.Kind(array.Kind)))
            .Where(array => _toolbar.FilterIndex switch { 1 => Texts.State(array).Severity == DiskHealth.Good, 2 => Texts.State(array).Severity is DiskHealth.Watch or DiskHealth.Bad, _ => true });
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderByDescending(array => array.Certainty),
            2 => shown.OrderByDescending(array => array.Size),
            _ => shown,
        };
        var list = shown.ToList();
        _list.ItemsSource = list;
        _list.SelectedItem = list.FirstOrDefault(array => array.Letter == selected) ?? list.FirstOrDefault();
        _count.Text = Texts.Arrays(list.Count);
        _empty.IsVisible = arrays.Count == 0;
        _details.IsEnabled = _files.IsEnabled = _list.SelectedItem is not null;
        _labels.IsEnabled = DiskService.Known.Count > 0;
    }

    private void Open()
    {
        if (_list.SelectedItem is FoundArray array)
        {
            (Ui.WindowOf(this) as MainWindow)?.ShowArray(array.Letter);
        }
    }

    private static StackPanel Card(FoundArray array)
    {
        var title = Look.Line(10, Look.Strong(Texts.ArrayName(array), MatTokens.Type.FsLg), DataTable.Badge(Texts.Level(array)), Look.Muted(Texts.ArrayLine(array)));
        foreach (var part in title.Children)
        {
            part.VerticalAlignment = VerticalAlignment.Center;
        }

        var (severity, text) = Texts.State(array);
        var state = Look.State(severity, text);
        Grid.SetColumn(state, 1);
        return new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(0, 6, 0, 8),
            Children = { new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { title, state } }, Look.Places(array), Look.Muted(Texts.Evidence(array)) },
        };
    }
}
