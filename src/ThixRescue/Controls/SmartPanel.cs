using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Core.Business;
using ThixRescue.Core.Models;

namespace ThixRescue.Controls;

/// <summary>What a disk tells of its health: the few values that matter as tiles, below them every SMART value with its marks; what is conspicuous stands first and says what it means.</summary>
public sealed class SmartPanel : Grid
{
    private readonly StatTile _health = new("activity", T("Zustand", "Health"), compact: true);
    private readonly StatTile _hours = new("clock", T("Laufzeit", "Running time"), compact: true);
    private readonly StatTile _temperature = new("sun", T("Temperatur", "Temperature"), compact: true);
    private readonly StatTile _moved = new("replace", T("Ersetzte Sektoren", "Reallocated sectors"), compact: true);
    private readonly StatTile _unreadable = new("alert", T("Unlesbare Sektoren", "Unreadable sectors"), compact: true);
    private readonly StatTile _wear = new("layers", T("Abnutzung", "Wear"), compact: true);
    private readonly TilePanel _tiles;
    private readonly TableColumn _limit = new(T("Grenze", "Limit"), new GridLength(52), row => DataTable.Text(Mark(((SmartValue)row).Threshold), muted: true), HorizontalAlignment.Right);
    private readonly DataTable _table;
    private readonly TextBlock _read = Look.Muted("");

    public SmartPanel()
    {
        _table = new DataTable(
        [
            new TableColumn(T("Nr.", "No."), new GridLength(34), row => DataTable.Text(Number((SmartValue)row), muted: true), HorizontalAlignment.Right),
            new TableColumn(T("Wert", "Value"), new GridLength(1, GridUnitType.Star), row => NameCell((SmartValue)row)),
            new TableColumn(T("Zähler", "Counter"), new GridLength(150), row => DataTable.Text(SmartTexts.Raw((SmartValue)row), strong: true), HorizontalAlignment.Right),
            new TableColumn(T("Note", "Mark"), new GridLength(48), row => DataTable.Text(Mark(((SmartValue)row).Current)), HorizontalAlignment.Right),
            new TableColumn(T("Tiefste", "Worst"), new GridLength(54), row => DataTable.Text(Mark(((SmartValue)row).Worst), muted: true), HorizontalAlignment.Right),
            _limit,
            new TableColumn(T("Urteil", "Verdict"), new GridLength(110), row => Verdict((SmartValue)row)),
        ], T("SMART-Werte", "SMART values"), pageSize: 100) { IsDense = true, KeyOf = row => ((SmartValue)row).Id };
        RowDefinitions = new RowDefinitions("Auto,*");
        Margin = new Thickness(0, 12, 0, 0);
        SetRow(_table, 1);
        _tiles = new TilePanel { MinTileWidth = 130, Spacing = 10, Children = { _health, _hours, _temperature, _moved, _unreadable, _wear } };
        Children.Add(new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 0, 10), Children = { _tiles, _read } });
        Children.Add(_table);
    }

    public DataTable Table => _table;

    public StatTile HealthTile => _health;

    public StatTile HoursTile => _hours;

    public void Show(DiskEntry entry)
    {
        var reading = entry.Smart;
        var health = reading?.Health ?? new HealthReport();
        var (icon, colour) = Look.StateOf(entry.Verdict);
        _tiles.IsVisible = reading is null || !health.IsSilent;
        _health.Value = reading is null ? "…" : Texts.Health(entry.Verdict);
        _health.SetDetail(reading is null ? T("wird gelesen", "reading") : SmartTexts.Advice(entry), icon, colour);
        Fill(_hours, health.PowerOnHours is { } hours ? SmartTexts.Hours(hours) : null, health.PowerOnHours is { } on ? SmartTexts.Years(on) : "");
        Fill(_temperature, health.Temperature is { } degrees ? $"{degrees} °C" : null, health.Temperature >= 55 && health.Source != SmartSource.Nvme ? T("sehr warm", "very warm") : T("beim Lesen", "when it was read"));
        Fill(_moved, health.ReallocatedSectors is { } moved ? Ui.FormatCount(moved) : null, health.ReallocatedSectors > 0 ? T("durch Reserve", "by spare ones") : T("keine", "none"));
        var waiting = health.PendingSectors is null && health.UncorrectableSectors is null ? null : (long?)((health.PendingSectors ?? 0) + (health.UncorrectableSectors ?? 0));
        Fill(_unreadable, waiting is { } bad ? Ui.FormatCount(bad) : null, waiting > 0 ? T("Daten dort fehlen", "data missing there") : T("keine", "none"));
        _moved.IsVisible = health.Source != SmartSource.Nvme; // an NVMe SSD does not count them: its spare stands in the table
        _wear.IsVisible = health.WearPercent is not null;
        Fill(_wear, health.WearPercent is { } wear ? $"{wear} %" : null, T("der Lebensdauer", "of its life"));

        _table.EmptyText = SmartTexts.WhyNone(entry);
        _table.ShowColumn(_limit, health.Values.Any(value => value.Threshold is not null));
        _table.Items = [.. health.Values.OrderByDescending(Weight)];
        _read.Text = reading is null || health.IsSilent ? "" : string.Join(" · ", new[] { SmartTexts.Source(health.Source, reading.WasAskedDirectly), F("Stand: {0}", "As of: {0}", Ui.FormatDateTime(reading.Read)) }.Where(part => part.Length > 0));
        _read.IsVisible = _read.Text.Length > 0;
    }

    /// <summary>A value with a mark above its limit is good, as in ThixShred; one without a mark says nothing.</summary>
    private static Control Verdict(SmartValue value) => value.Verdict is var verdict and not DiskHealth.Unknown ? Look.State(verdict, Texts.Health(verdict))
        : value.IsRated ? Look.State(DiskHealth.Good, Texts.Health(DiskHealth.Good)) : DataTable.Text("–", muted: true);

    private static int Weight(SmartValue value) => value.Verdict switch { DiskHealth.Bad => 2, DiskHealth.Watch => 1, _ => 0 };

    private static Control NameCell(SmartValue value)
    {
        var (name, meaning) = (SmartTexts.Name(value.Id), SmartTexts.Meaning(value.Id));
        Control cell = Weight(value) > 0 && meaning.Length > 0 ? DataTable.TwoLines(name, meaning) : DataTable.Text(name);
        ToolTip.SetTip(cell, meaning.Length > 0 ? meaning : null);
        return cell;
    }

    private static string Number(SmartValue value) => value.Id < 256 ? value.Id.ToString(Culture) : "";

    private static string Mark(int? mark) => mark is { } number ? number.ToString(Culture) : "–";

    private static void Fill(StatTile tile, string? value, string detail)
    {
        tile.Value = value ?? "–";
        tile.SetDetail(value is null ? T("nicht gemeldet", "not reported") : detail);
    }
}
