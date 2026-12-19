using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using MatDesktop;
using ThixRescue.Controls;
using ThixRescue.Core.Business;
using ThixRescue.Core.Models;

namespace ThixRescue.Pages;

/// <summary>
/// One disk: what it is and how it does, its SMART values, the partitions and metadata on it, and the array it belongs to – also chosen by hand. A disk that is not examined yet only has the first two.
/// </summary>
public sealed class DiskPage : UserControl, IRescuePage
{
    private readonly DiskDevice? _device;
    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly InfoBar _message = new();
    private readonly MatFacts _overview = new() { Margin = new Thickness(0, 12, 0, 0) };
    private readonly SmartPanel _smart = new();
    private readonly StackPanel _metadata = new() { Spacing = 14, Margin = new Thickness(0, 12, 0, 0) };
    private readonly ComboBox _array = new() { MinWidth = 300 };
    private readonly NumericUpDown _place = new() { Minimum = 1, Maximum = 128, Increment = 1, FormatString = "0", MinWidth = 160 };
    private readonly MatFormField _placeField;
    private readonly Button _save = PageLayout.Primary("save", T("Speichern", "Save"));
    private readonly Button _open = PageLayout.Button("folder-open", T("Öffnen", "Open"));
    private readonly Button _labels = PageLayout.Button("print", T("Plattenkarte", "Disk labels"));
    private readonly Button _readAgain = PageLayout.Button("refresh", T("SMART neu lesen", "Read SMART again"));
    private readonly Button _direct = PageLayout.Button("key", T("Direkt fragen", "Ask directly"));
    private readonly Button _undo = PageLayout.Button("undo", T("Alte Tabelle zurücksetzen", "Put the old table back"));
    private readonly TabControl _tabs;
    private readonly TabItem _smartTab;
    private readonly TabItem _metadataTab;
    private readonly TabItem _assignTab;
    private List<string?> _choices = [];
    private bool _isAsking;

    /// <summary>The examined disk; empty until it is.</summary>
    private Guid _id;

    public DiskPage(Guid id)
        : this(id, null)
    {
    }

    /// <summary>A connected disk, whether it is examined or not.</summary>
    public DiskPage(DiskDevice device)
        : this(Guid.Empty, device)
    {
    }

    private DiskPage(Guid id, DiskDevice? device)
    {
        (_id, _device) = (id, device);
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_array, T("Gehört zu", "Belongs to"));
        AutomationProperties.SetName(_place, T("Platz", "Slot"));
        _placeField = FormFields.Field(T("Platz", "Slot"), _place, "Place", T("Leer lassen, wenn er nicht bekannt ist.", "Leave empty when it is not known."));
        _array.SelectionChanged += (_, _) => _placeField.IsVisible = Chosen is not (null or KnownDisk.NoArray);
        _save.Click += (_, _) => Save();
        _labels.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowLabels();
        var save = PageLayout.Button("archive", T("Sichern", "Back up"));
        save.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowImages(Entry()?.Device is { IsFile: false } connected ? connected.Id : "");
        _open.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowRescue(_id.ToString("D"));
        _undo.Click += async (_, _) => await UndoAsync();
        _readAgain.Click += async (_, _) => await ReadSmartAsync();
        ToolTip.SetTip(_direct, SmartTexts.DirectHint);
        _direct.Click += async (_, _) => await AskDirectlyAsync();
        var back = PageLayout.Back();
        back.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowDisks();
        _assignTab = PageLayout.Tab(T("Zuordnung", "Assignment"), FormFields.Column(
            FormFields.Field(T("Gehört zu", "Belongs to"), _array, "Array", T("Was du hier wählst, geht vor allem, was ThixRescue findet.", "Your choice here overrides everything ThixRescue finds.")), _placeField));
        _metadataTab = PageLayout.Tab(T("Partitionen und Metadaten", "Partitions and metadata"), _metadata);
        _smartTab = PageLayout.Tab("SMART", _smart, scroll: false);
        _tabs = new TabControl
        {
            Items = { PageLayout.Tab(T("Übersicht", "Overview"), _overview), _smartTab, _metadataTab, _assignTab },
        };
        _tabs.SelectionChanged += (_, _) => ShowActions();
        Content = PageLayout.Form(PageLayout.Header(_title, _subtitle), _message, _tabs, new ActionBar { Children = { _save, _open, save, _labels, _readAgain, _direct, _undo, back } });

        // a page of its own for every disk that is looked at: it listens only while it is on the screen
        AttachedToVisualTree += (_, _) =>
        {
            SmartService.Changed += OnChanged;
            DiskService.Changed += OnChanged;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            SmartService.Changed -= OnChanged;
            DiskService.Changed -= OnChanged;
        };
        Refresh();
    }

    public MatFacts Overview => _overview;

    public SmartPanel Smart => _smart;

    public Button ReadAgainButton => _readAgain;

    public Button DirectButton => _direct;

    public ComboBox ArrayChoice => _array;

    public NumericUpDown PlaceBox => _place;

    public Button SaveButton => _save;

    public Button OpenButton => _open;

    public Button UndoButton => _undo;

    public InfoBar Message => _message;

    private string? Chosen => _array.SelectedIndex >= 0 && _array.SelectedIndex < _choices.Count ? _choices[_array.SelectedIndex] : null;

    public void ShowSmart() => _tabs.SelectedItem = _smartTab;

    public void ShowMetadata() => _tabs.SelectedItem = _metadataTab;

    public void ShowAssignment() => _tabs.SelectedItem = _assignTab;

    public void Refresh()
    {
        if (Entry() is not { } entry)
        {
            _message.Show(_device is null ? T("Diese Platte ist nicht mehr bekannt.", "This disk is no longer known.") : T("Diese Platte ist nicht mehr angeschlossen.", "This disk is no longer connected."), InfoSeverity.Warning);
            return;
        }

        _title.Text = entry.Model.Length > 0 ? entry.Model : T("Platte ohne Namen", "Disk without a name");
        _subtitle.Text = string.Join(" · ", new[] { entry.Serial, Texts.DiskSize(entry.Size), Texts.Link(entry) }.Where(part => part.Length > 0));
        _metadataTab.IsVisible = _assignTab.IsVisible = _open.IsVisible = _labels.IsVisible = entry.Known is not null;
        if (entry.Known is { } disk)
        {
            ShowMetadata(disk);
            ShowAssignment(disk);
        }

        ShowHealth();
    }

    private DiskEntry? Entry()
    {
        var entries = DiskService.Entries();
        var entry = entries.FirstOrDefault(entry => entry.Known is { } known && known.Id == _id)
                    ?? (_device is null ? null : entries.FirstOrDefault(entry => entry.Device is { } device && device.Id == _device.Id && device.Serial == _device.Serial && device.Size == _device.Size));
        _id = entry?.Known?.Id ?? _id;
        return entry;
    }

    private void OnChanged(object? sender, EventArgs e) => Ui.Post(ShowHealth);

    /// <summary>What changes while the page is open; a choice the person has not saved yet stays.</summary>
    private void ShowHealth()
    {
        if (Entry() is { } entry)
        {
            _overview.Facts = [.. OverviewOf(entry)];
            _smart.Show(entry);
        }

        ShowActions();
    }

    /// <summary>Asks the disk again and says so when it keeps silent (the values of before stay).</summary>
    private async Task ReadSmartAsync()
    {
        if (Entry() is not { Device: { } device })
        {
            return;
        }

        _message.Hide();
        var reading = SmartService.RefreshAsync(device);
        ShowActions();
        var told = await reading;
        ShowHealth();
        if (told.IsSilent && Entry() is { Smart: { Health.IsSilent: false } before })
        {
            _message.Show(F("Die Platte hat jetzt nichts gemeldet. Hier stehen weiter die Werte von vorher (Stand: {0}).", "The disk did not report anything now. These are still the values from before (as of: {0}).", Ui.FormatDateTime(before.Read)), InfoSeverity.Info);
        }
    }

    private async Task AskDirectlyAsync()
    {
        _isAsking = true;
        _message.Hide();
        ShowActions();
        try
        {
            var outcome = await SmartService.AskDirectlyAsync();
            _message.Show(SmartTexts.Asked(outcome), outcome.Told > 0 ? InfoSeverity.Success : InfoSeverity.Info);
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _isAsking = false;
            ShowHealth();
        }
    }

    private void ShowActions()
    {
        _save.IsVisible = _tabs.SelectedItem == _assignTab;
        _readAgain.IsVisible = _tabs.SelectedItem == _smartTab && Entry() is { Device.IsFile: false };
        _readAgain.IsEnabled = _readAgain.IsVisible && Entry()?.Device is { } device && !SmartService.IsReading(device);
        _direct.IsVisible = _tabs.SelectedItem == _smartTab && Entry()?.Device is { } asked && SmartService.CanAskDirectly(asked);
        _direct.IsEnabled = !_isAsking;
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

    private static IEnumerable<MatFact> OverviewOf(DiskEntry entry)
    {
        var disk = entry.Known;
        if (disk is null)
        {
            yield return new MatFact(T("Gehört zu", "Belongs to"), T("Noch nicht untersucht", "Not examined yet"));
        }
        else if (ArrayService.Of(disk.Id) is { } found)
        {
            var role = Texts.Role(found.Member);
            yield return new MatFact(T("Gehört zu", "Belongs to"), string.Join(", ", new[] { Texts.Place(found.Array, found.Member), Texts.Level(found.Array), found.Array.Name, role }.Where(part => part.Length > 0)));
            yield return new MatFact(T("Sicherheit", "Certainty"), $"{Texts.Certainty(found.Member.Certainty)}: {Texts.Evidence(found.Member)}");
        }
        else
        {
            yield return new MatFact(T("Gehört zu", "Belongs to"), T("Kein Verbund gefunden", "No array found"));
        }

        yield return new MatFact(T("Seriennummer", "Serial number"), entry.Serial.Length > 0 ? entry.Serial : T("Meldet die Platte nicht", "Not reported by the disk"), IsMono: entry.Serial.Length > 0);
        yield return new MatFact(T("Größe", "Size"), $"{Texts.DiskSize(entry.Size)} ({F("{0} Bytes", "{0} bytes", Ui.FormatCount(entry.Size))})");
        if (entry.Image is { } image)
        {
            yield return new MatFact("Image", $"{Texts.ImageState(image).Text}: {image.Path}");
        }

        yield return new MatFact(T("Zustand", "Health"), Texts.Health(entry.Verdict));
        var health = entry.Smart?.Health ?? new HealthReport();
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

        if (disk is null)
        {
            yield break;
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
