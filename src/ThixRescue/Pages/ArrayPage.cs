using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Controls;
using ThixRescue.Core.Business;
using ThixRescue.Core.Models;

namespace ThixRescue.Pages;

/// <summary>One array: its places, every disk with what its place rests on, how it is put together (found, searched or set by hand), and its other parts.</summary>
public sealed class ArrayPage : UserControl, IRescuePage
{
    private readonly string _letter;
    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly InfoBar _message = new();
    private readonly ContentControl _places = new() { Margin = new Thickness(0, 12, 0, 14) };
    private readonly DataTable _table;
    private readonly MatFacts _facts = new();
    private readonly BuildPanel _build = new();
    private readonly TabControl _tabs;
    private readonly TabItem _buildTab;
    private readonly MatFacts _parts = new() { Margin = new Thickness(0, 12, 0, 0) };
    private readonly TabItem _partsTab;
    private readonly Button _files = PageLayout.Primary("folder-open", T("Dateien ansehen", "Show files"));
    private readonly Button _disk = PageLayout.Button("hard-drive", T("Platte öffnen", "Open disk"));

    public ArrayPage(string letter)
    {
        _letter = letter;
        this.Use(BackgroundProperty, "Mat.Surface");
        _table = new DataTable(
        [
            new TableColumn(T("Platz", "Slot"), new GridLength(64), row => DataTable.Text(((Row)row).Member.Place >= 0 ? $"{((Row)row).Member.Place + 1}" : "–", strong: true)),
            new TableColumn(T("Platte", "Disk"), new GridLength(1, GridUnitType.Star), row => Look.DiskName(((Row)row).Entry?.Model ?? "", ((Row)row).Entry?.Serial ?? "", ((Row)row).Entry?.IsConnected == true)),
            new TableColumn(T("Zustand", "Health"), new GridLength(120), row => ((Row)row).Entry?.Known is { } known ? Look.State(known.Verdict, Texts.Health(known.Verdict)) : DataTable.Text("–")),
            new TableColumn(T("Im Verbund", "In the array"), new GridLength(120), row => Texts.Role(((Row)row).Member) is { Length: > 0 } role ? Look.State(DiskHealth.Watch, role) : DataTable.Text(T("Aktiv", "Active"))),
            new TableColumn(T("Beleg", "Evidence"), new GridLength(240), row => new StackPanel { Spacing = 2, Children = { Look.Strong(Texts.Certainty(((Row)row).Member.Certainty)), Look.Muted(Texts.Evidence(((Row)row).Member), MatTokens.Type.FsXs, wrap: false) } }),
        ], T("Platten", "Disks"));
        _table.SelectionChanged += (_, _) => _disk.IsEnabled = _table.SelectedItem is Row { Entry: not null };
        _table.RowActivated += (_, _) => OpenDisk();
        _files.Click += (_, _) => OpenFiles();
        _disk.Click += (_, _) => OpenDisk();
        _disk.IsEnabled = false;
        var labels = PageLayout.Button("print", T("Plattenkarte", "Disk labels"));
        labels.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowLabels(_letter);
        var back = PageLayout.Back();
        back.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowArrays();

        Grid.SetRow(_table, 1);
        var disks = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Children = { _places, _table } };
        _partsTab = PageLayout.Tab(T("Teile", "Parts"), _parts);
        _build.Extra.Content = Look.Card(_facts);
        _buildTab = PageLayout.Tab(T("Aufbau", "Build"), _build);
        _tabs = new TabControl { Items = { PageLayout.Tab(T("Platten", "Disks"), disks, scroll: false), _buildTab, _partsTab } };
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, _tabs, new ActionBar { Children = { _files, _disk, labels, back } });
        DiskService.Changed += (_, _) => Ui.Post(Refresh);
        Refresh();
    }

    private sealed record Row(ArrayMember Member, DiskEntry? Entry);

    public DataTable Table => _table;

    public MatFacts Facts => _facts;

    internal BuildPanel Build => _build;

    public Button FilesButton => _files;

    public InfoBar Message => _message;

    public void ShowBuild() => _tabs.SelectedItem = _buildTab;

    public void Refresh()
    {
        if (ArrayService.Find(_letter) is not { } array)
        {
            _message.Show(T("Diesen Verbund gibt es nicht mehr.", "This array no longer exists."), InfoSeverity.Warning);
            return;
        }

        _message.Hide();
        _title.Text = $"{Texts.ArrayName(array)}, {Texts.Level(array)}";
        _subtitle.Text = string.Join(" · ", new[] { Texts.ArrayLine(array), Texts.State(array).Text, Texts.Evidence(array) }.Where(part => part.Length > 0));
        _places.Content = Look.Places(array);
        var entries = DiskService.Entries();
        _table.Items = [.. array.Members.Select(member => new Row(member, entries.FirstOrDefault(entry => entry.Known?.Id == member.DiskId)))];
        _facts.Facts = [.. FactsOf(array)];
        _build.Show(array);
        _partsTab.IsVisible = array.Parts.Count > 1;
        _parts.Facts = [.. array.Parts.Select(part => new MatFact(part.Name.Length > 0 ? part.Name : Texts.Kind(part.Kind), string.Join(" · ", new[]
        {
            Texts.Level(part.Level), part.Size > 0 ? Texts.DiskSize(part.Size) : "", part.Places > 0 ? F("{0} von {1} Platten", "{0} of {1} disks", part.Found, part.Places) : Texts.Disks(part.Found), part.Format,
        }.Where(text => text.Length > 0))))];
    }

    private static IEnumerable<MatFact> FactsOf(FoundArray array)
    {
        yield return new MatFact(T("Art", "Level"), Texts.Level(array));
        yield return new MatFact(T("Platten", "Disks"), array.Places > 0 ? F("{0} von {1} gefunden", "{0} of {1} found", array.Active, array.Places) : F("{0} gefunden, Gesamtzahl unbekannt", "{0} found, total unknown", array.Active));
        if (array.Size > 0)
        {
            yield return new MatFact(T("Nutzbar", "Usable"), Texts.DiskSize(array.Size));
        }

        if (array.ChunkSize > 0)
        {
            yield return new MatFact(T("Stripe-Größe", "Chunk size"), Texts.ChunkSize(array.ChunkSize));
        }

        if (Texts.Layout(array.Layout) is { Length: > 0 } layout)
        {
            yield return new MatFact(T("Rotation der Parität", "Parity rotation"), layout);
        }

        if (array.Format.Length > 0)
        {
            yield return new MatFact("Format", array.Format);
        }

        yield return new MatFact(T("Sicherheit", "Certainty"), Texts.Evidence(array));
        if (LayoutService.NeedsSearch(array))
        {
            yield return new MatFact(T("Noch offen", "Still open"), T("Reihenfolge, Stripe-Größe und Rotation: Die Suche links findet sie.", "Order, chunk size and rotation: the search on the left finds them."));
        }
    }

    /// <summary>Shows the files; what was chosen on the tab "Aufbau" is taken over first. Without a known build the search comes first.</summary>
    private void OpenFiles()
    {
        if (ArrayService.Find(_letter) is not { } array)
        {
            return;
        }

        if (_build.Suggestions.SelectedItem is not null && _build.HasChanges)
        {
            if (!_build.TryTakeOver())
            {
                ShowBuild();
                return;
            }
        }
        else if (LayoutService.NeedsSearch(array))
        {
            ShowBuild();
            _build.Message.Show(T("Bevor du die Dateien siehst, braucht ThixRescue den Aufbau. Starte die Suche.", "Before you see the files, ThixRescue needs the build. Start the search."), InfoSeverity.Info);
            return;
        }

        (Ui.WindowOf(this) as MainWindow)?.ShowRescue(_letter);
    }

    private void OpenDisk()
    {
        if (_table.SelectedItem is Row row)
        {
            (Ui.WindowOf(this) as MainWindow)?.ShowDisk(row.Member.DiskId);
        }
    }
}
