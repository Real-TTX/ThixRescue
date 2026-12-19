using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using MatDesktop;
using ThixRescue.Controls;
using ThixRescue.Core.Business;
using ThixRescue.Core.Models;

namespace ThixRescue.Pages;

/// <summary>One disk: what it is and how it does, the partitions and metadata on it, and the array it belongs to – also chosen by hand.</summary>
public sealed class DiskPage : UserControl, IRescuePage
{
    private readonly Guid _id;
    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly InfoBar _message = new();
    private readonly MatFacts _overview = new() { Margin = new Thickness(0, 12, 0, 0) };
    private readonly StackPanel _metadata = new() { Spacing = 14, Margin = new Thickness(0, 12, 0, 0) };
    private readonly ComboBox _array = new() { MinWidth = 300 };
    private readonly NumericUpDown _place = new() { Minimum = 1, Maximum = 128, Increment = 1, FormatString = "0", MinWidth = 160 };
    private readonly MatFormField _placeField;
    private readonly Button _save = PageLayout.Primary("save", T("Speichern", "Save"));
    private readonly Button _open = PageLayout.Button("folder-open", T("Öffnen", "Open"));
    private readonly Button _undo = PageLayout.Button("undo", T("Alte Tabelle zurücksetzen", "Put the old table back"));
    private readonly TabControl _tabs;
    private readonly TabItem _metadataTab;
    private readonly TabItem _assignTab;
    private List<string?> _choices = [];

    public DiskPage(Guid id)
    {
        _id = id;
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_array, T("Gehört zu", "Belongs to"));
        AutomationProperties.SetName(_place, T("Platz", "Slot"));
        _placeField = FormFields.Field(T("Platz", "Slot"), _place, "Place", T("Leer lassen, wenn er nicht bekannt ist.", "Leave empty when it is not known."));
        _array.SelectionChanged += (_, _) => _placeField.IsVisible = Chosen is not (null or KnownDisk.NoArray);
        _save.Click += (_, _) => Save();
        var labels = PageLayout.Button("print", T("Plattenkarte", "Disk labels"));
        labels.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowLabels();
        var save = PageLayout.Button("archive", T("Sichern", "Back up"));
        save.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowImages(DiskService.Find(_id)?.Device is { IsFile: false } device ? device.Id : "");
        _open.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowRescue(_id.ToString("D"));
        _undo.Click += async (_, _) => await UndoAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowDisks();
        _assignTab = PageLayout.Tab(T("Zuordnung", "Assignment"), FormFields.Column(
            FormFields.Field(T("Gehört zu", "Belongs to"), _array, "Array", T("Was du hier wählst, geht vor allem, was ThixRescue findet.", "Your choice here overrides everything ThixRescue finds.")), _placeField));
        _metadataTab = PageLayout.Tab(T("Partitionen und Metadaten", "Partitions and metadata"), _metadata);
        _tabs = new TabControl
        {
            Items = { PageLayout.Tab(T("Übersicht", "Overview"), _overview), _metadataTab, _assignTab },
        };
        _tabs.SelectionChanged += (_, _) => ShowActions();
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, _tabs, new ActionBar { Children = { _save, _open, save, labels, _undo, back } });
        Refresh();
    }

    public MatFacts Overview => _overview;

    public ComboBox ArrayChoice => _array;

    public NumericUpDown PlaceBox => _place;

    public Button SaveButton => _save;

    public Button OpenButton => _open;

    public Button UndoButton => _undo;

    public InfoBar Message => _message;

    private string? Chosen => _array.SelectedIndex >= 0 && _array.SelectedIndex < _choices.Count ? _choices[_array.SelectedIndex] : null;

    public void ShowMetadata() => _tabs.SelectedIndex = 1;

    public void ShowAssignment() => _tabs.SelectedItem = _assignTab;

    public void Refresh()
    {
        if (DiskService.Find(_id) is not { Known: { } disk } entry)
        {
            _message.Show(T("Diese Platte ist nicht mehr bekannt.", "This disk is no longer known."), InfoSeverity.Warning);
            return;
        }

        _title.Text = disk.Model.Length > 0 ? disk.Model : T("Platte ohne Namen", "Disk without a name");
        _subtitle.Text = string.Join(" · ", new[] { disk.Serial, Texts.DiskSize(disk.Size), Texts.Link(entry) }.Where(part => part.Length > 0));
        _overview.Facts = [.. OverviewOf(disk, entry.Image)];
        ShowMetadata(disk);
        ShowAssignment(disk);
        ShowActions();
    }

    private void ShowActions()
    {
        _save.IsVisible = _tabs.SelectedItem == _assignTab;
        _undo.IsVisible = _tabs.SelectedItem == _metadataTab && TableService.LastChange(_id) is not null;
    }

    /// <summary>Takes back what ThixRescue wrote into the partition table of this disk.</summary>
    private async Task UndoAsync()
    {
        if (TableService.LastChange(_id) is not { } backup || !await Dialogs.ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Alte Tabelle zurücksetzen?", "Put the old table back?"),
                F("ThixRescue hat die Partitionstabelle am {0} geändert. Jetzt kommen die Sektoren von vorher zurück, die Dateien bleiben unberührt.", "ThixRescue changed the partition table on {0}. Now the sectors from before come back, the files stay untouched.", Ui.FormatDateTime(backup.Written)),
                T("Zurücksetzen", "Put back"), isDestructive: true, icon: "undo"))
        {
            return;
        }

        try
        {
            await TableService.UndoAsync(backup);
            Refresh();
            _message.Show(T("Die alte Tabelle steht wieder da.", "The old table is back."), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private static IEnumerable<MatFact> OverviewOf(KnownDisk disk, DiskImage? image)
    {
        if (ArrayService.Of(disk.Id) is { } found)
        {
            var role = Texts.Role(found.Member);
            yield return new MatFact(T("Gehört zu", "Belongs to"), string.Join(", ", new[] { Texts.Place(found.Array, found.Member), Texts.Level(found.Array), found.Array.Name, role }.Where(part => part.Length > 0)));
            yield return new MatFact(T("Sicherheit", "Certainty"), $"{Texts.Certainty(found.Member.Certainty)}: {Texts.Evidence(found.Member)}");
        }
        else
        {
            yield return new MatFact(T("Gehört zu", "Belongs to"), T("Kein Verbund gefunden", "No array found"));
        }

        yield return new MatFact(T("Seriennummer", "Serial number"), disk.Serial.Length > 0 ? disk.Serial : T("Meldet die Platte nicht", "Not reported by the disk"), IsMono: disk.Serial.Length > 0);
        yield return new MatFact(T("Größe", "Size"), $"{Texts.DiskSize(disk.Size)} ({F("{0} Bytes", "{0} bytes", Ui.FormatCount(disk.Size))})");
        if (image is not null)
        {
            yield return new MatFact("Image", $"{Texts.ImageState(image).Text}: {image.Path}");
        }

        yield return new MatFact(T("Zustand", "Health"), Texts.Health(disk.Verdict));
        var health = disk.Health;
        if (health.PowerOnHours is { } hours)
        {
            yield return new MatFact(T("Betriebsstunden", "Power-on hours"), Ui.FormatCount(hours));
        }

        if (health.Temperature is { } temperature)
        {
            yield return new MatFact(T("Temperatur", "Temperature"), $"{temperature} °C");
        }

        if (health.ReallocatedSectors is { } moved)
        {
            yield return new MatFact(T("Ersetzte Sektoren", "Reallocated sectors"), Ui.FormatCount(moved));
        }

        if (health.PendingSectors is { } pending)
        {
            yield return new MatFact(T("Wartende Sektoren", "Pending sectors"), Ui.FormatCount(pending));
        }

        if (health.UncorrectableSectors is { } lost)
        {
            yield return new MatFact(T("Nicht lesbare Sektoren", "Uncorrectable sectors"), Ui.FormatCount(lost));
        }

        if (health.WearPercent is { } wear)
        {
            yield return new MatFact(T("Verbrauchte Lebensdauer", "Life used"), $"{wear} %");
        }

        if (disk.UnreadableSamples > 0)
        {
            yield return new MatFact(T("Beim Untersuchen nicht lesbar", "Not readable while examining"), F("{0} Stellen", "{0} places", Ui.FormatCount(disk.UnreadableSamples)));
        }

        yield return new MatFact(T("Untersucht", "Examined"), Ui.FormatDateTime(disk.Examined));
    }

    private void ShowMetadata(KnownDisk disk)
    {
        _metadata.Children.Clear();
        var partitions = new List<MatFact>();
        foreach (var partition in disk.Table.Partitions)
        {
            var content = disk.Contents.FirstOrDefault(found => found.Start == partition.Start);
            var what = content is not null ? $"{Texts.Content(content.Kind)} {content.Label}".Trim()
                : disk.Memberships.FirstOrDefault(membership => membership.AreaStart == partition.Start) is { } member ? Texts.Kind(member.Kind) : "";
            partitions.Add(new MatFact(partition.Name.Length > 0 ? $"{partition.Index}: {partition.Name}" : F("Partition {0}", "Partition {0}", partition.Index),
                string.Join(" · ", new[] { Texts.DiskSize(partition.Length), what }.Where(part => part.Length > 0))));
        }

        foreach (var content in disk.Contents.Where(found => found.Start == 0))
        {
            partitions.Add(new MatFact(T("Ganze Platte", "Whole disk"), $"{Texts.Content(content.Kind)} {content.Label}".Trim()));
        }

        if (partitions.Count == 0)
        {
            partitions.Add(new MatFact(T("Partitionen", "Partitions"), T("Keine gefunden", "None found")));
        }

        if (TableService.LastChange(disk.Id) is { } change)
        {
            partitions.Add(new MatFact(T("Von ThixRescue geändert", "Changed by ThixRescue"), F("{0}, eingetragen: {1}", "{0}, entered: {1}", Ui.FormatDateTime(change.Written), string.Join(", ", change.Entries.Select(entry => $"{Texts.Content(entry.Kind)} {entry.Name}".Trim())))));
        }

        Add(T("Partitionen", "Partitions"), partitions);
        foreach (var membership in disk.Memberships)
        {
            Add($"{Texts.Kind(membership.Kind)} {Texts.Level(membership.Level)}".Trim(), [.. Facts(membership)]);
        }
    }

    private static IEnumerable<MatFact> Facts(Membership membership)
    {
        if (membership.ArrayName.Length > 0)
        {
            yield return new MatFact("Name", membership.ArrayName);
        }

        yield return new MatFact(T("Kennung", "Identifier"), membership.ArrayId, IsMono: true);
        if (membership.Places > 0)
        {
            yield return new MatFact(T("Platz", "Slot"), membership.Place >= 0 ? F("{0} von {1}", "{0} of {1}", membership.Place + 1, membership.Places) : F("keiner, {0} Platten", "none, {0} disks", membership.Places));
        }

        if (membership.ChunkSize > 0)
        {
            yield return new MatFact(T("Stripe-Größe", "Chunk size"), string.Join(", ", new[] { Texts.ChunkSize(membership.ChunkSize), Texts.Layout(membership.Layout) }.Where(part => part.Length > 0)));
        }

        if (membership.Events > 0)
        {
            yield return new MatFact(T("Ereigniszähler", "Event counter"), Ui.FormatCount(membership.Events));
        }

        if (membership.Updated is { } updated)
        {
            yield return new MatFact(T("Zuletzt geändert", "Last changed"), Ui.FormatDateTime(updated));
        }

        if (membership.DataStart > 0)
        {
            yield return new MatFact(T("Daten beginnen bei", "Data begins at"), F("{0} Bytes", "{0} bytes", Ui.FormatCount(membership.DataStart)));
        }

        if (membership.IsLost)
        {
            yield return new MatFact("Partition", T("Steht in keiner Tabelle mehr, wurde aber gefunden", "Is in no table any more, but was found"));
        }

        yield return new MatFact("Format", membership.Format);
    }

    private void Add(string title, IReadOnlyList<MatFact> facts) =>
        _metadata.Children.Add(new StackPanel { Spacing = 4, Children = { new TextBlock { Text = title }.Themed("MatText.SectionTitle"), new MatFacts { Facts = facts } } });

    private void ShowAssignment(KnownDisk disk)
    {
        var letters = ArrayService.List().Select(array => array.Letter).ToList();
        var next = Enumerable.Range('A', 26).Select(letter => ((char)letter).ToString()).FirstOrDefault(letter => !letters.Contains(letter));
        _choices = [null, .. letters, KnownDisk.NoArray];
        var names = new List<string> { T("Automatisch", "Automatic") };
        names.AddRange(ArrayService.List().Select(array => $"{Texts.ArrayName(array)}, {Texts.Level(array)}"));
        names.Add(T("Kein Verbund", "No array"));
        if (next is not null)
        {
            _choices.Add(next);
            names.Add(F("Neuer Verbund {0}", "New array {0}", next));
        }

        _array.ItemsSource = names;
        _array.SelectedIndex = Math.Max(0, _choices.IndexOf(disk.ManualArray));
        _place.Value = disk.ManualPlace + 1;
        _placeField.IsVisible = Chosen is not (null or KnownDisk.NoArray);
    }

    private void Save()
    {
        try
        {
            FormErrors.ShowError(this, null, "");
            DiskService.Assign(_id, Chosen, (int?)_place.Value);
            Refresh();
            _message.Show(T("Gespeichert.", "Saved."), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            PageLayout.ShowError(this, _tabs, _message, exception);
        }
    }
}
