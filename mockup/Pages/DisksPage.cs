using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Controls;

namespace ThixRescue.Pages;

/// <summary>"Platten" (the start): every disk at the computer or seen before, what lies on it and where it belongs.</summary>
public sealed class DisksPage : UserControl
{
    private readonly ListToolbar _toolbar = new("Modell oder Seriennummer", ["Alle", "Angeschlossen", "Gemerkt", "Ohne Verbund"], ["Nach Verbund", "Nach Zustand", "Nach Größe"]);
    private readonly DataTable _table;
    private readonly TextBlock _count = new();

    public DisksPage()
    {
        _table = new DataTable(
        [
            new TableColumn("Platte", new GridLength(1, GridUnitType.Star), row => Look.DiskName((Disk)row)),
            new TableColumn("Zustand", new GridLength(108), row => Look.State(((Disk)row).Health, ((Disk)row).HealthText)),
            new TableColumn("Größe", new GridLength(52), row => DataTable.Text(((Disk)row).Size), HorizontalAlignment.Right),
            new TableColumn("Anschluss", new GridLength(116), row => DataTable.Text(((Disk)row).Link, muted: true)),
            new TableColumn("Darauf", new GridLength(152), row => DataTable.Text(((Disk)row).Content, muted: true)),
            new TableColumn("Gehört zu", new GridLength(136), row => Belongs((Disk)row)),
        ], "Platten");
        var examine = PageLayout.Primary("search", "Untersuchen");
        var image = PageLayout.Button("archive", "Image anlegen");
        var labels = PageLayout.Button("print", "Plattenkarte");
        examine.Click += (_, _) => Open();
        image.Click += (_, _) => Ui.MainWindowOf(this)?.ShowImages();
        labels.Click += (_, _) => Ui.MainWindowOf(this)?.ShowLabels();
        _table.RowActivated += (_, _) => Open();
        _toolbar.Changed += (_, _) => Load();
        var safe = new CheckBox { Content = "Sicher anschließen", IsChecked = true };
        ToolTip.SetTip(safe, "Windows hängt neu angesteckte Platten nicht ein und schreibt nicht darauf.");
        _toolbar.AddExtra(safe);
        Content = PageLayout.List("Platten",
            "Platten anstecken, auch nacheinander: ThixRescue merkt sich jede und sortiert sie nach ihren Verbünden. Gelesen wird nur, geschrieben nie.",
            _toolbar, new InfoBar(), _table, new ActionBar { Children = { examine, image, labels, PageLayout.Delete("Vergessen") } }, _count);
        Load();
    }

    private void Open()
    {
        if (_table.SelectedItem is Disk { Array.Length: > 0 } disk)
        {
            Ui.MainWindowOf(this)?.ShowArray(disk.Array);
        }
        else if (_table.SelectedItem is Disk)
        {
            Ui.MainWindowOf(this)?.ShowRescue();
        }
    }

    private void Load()
    {
        var shown = SampleData.Disks.Where(disk => _toolbar.Matches(disk.Model, disk.Serial, disk.Type)).Where(disk => _toolbar.FilterIndex switch
        {
            1 => disk.IsConnected,
            2 => !disk.IsConnected,
            3 => disk.Array.Length == 0,
            _ => true,
        });
        shown = _toolbar.SortIndex switch
        {
            1 => shown.OrderByDescending(disk => disk.Health),
            2 => shown.OrderByDescending(disk => int.Parse(disk.Size.Split(' ')[0])),
            _ => shown,
        };
        var list = shown.ToList();
        _table.Items = list.Cast<object>().ToList();
        _count.Text = list.Count == 1 ? "1 Platte" : $"{list.Count} Platten";
    }

    private static Control Belongs(Disk disk) => disk.Array.Length == 0
        ? DataTable.Text("Kein Verbund", muted: true)
        : new StackPanel { Spacing = 2, Children = { DataTable.Badge($"{disk.Array} · Platz {disk.Slot}"), Look.Muted(disk.Certainty, MatTokens.Type.FsXs) } };
}
