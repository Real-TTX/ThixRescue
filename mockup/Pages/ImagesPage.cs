using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Controls;

namespace ThixRescue.Pages;

/// <summary>"Sichern": the running image of a failing disk with the map of its sectors, and the images made so far.</summary>
public sealed class ImagesPage : UserControl
{
    public ImagesPage()
    {
        var table = new DataTable(
        [
            new TableColumn("Platte", new GridLength(1, GridUnitType.Star), row => DataTable.TwoLines(((ImageFile)row).Disk, ((ImageFile)row).File, "archive")),
            new TableColumn("Größe", new GridLength(60), row => DataTable.Text(((ImageFile)row).Size), HorizontalAlignment.Right),
            new TableColumn("Stand", new GridLength(210), row => Look.State(((ImageFile)row).Health, ((ImageFile)row).State)),
            new TableColumn("Angelegt", new GridLength(100), row => DataTable.Text(((ImageFile)row).Date, muted: true)),
        ], "Images") { Items = SampleData.Images.Cast<object>().ToList() };
        var actions = new ActionBar { Children = { PageLayout.Primary("plus", "Neues Image"), PageLayout.Button("play", "Fortsetzen"), PageLayout.Button("check-circle", "Prüfen"), PageLayout.Delete() } };
        Content = PageLayout.List("Sichern", "Eine Platte, die Fehler zeigt, zuerst als Image sichern. Mit dem Image geht danach alles genauso wie mit der Platte.",
            null, new InfoBar(), table, actions, null, Job());
    }

    private static Border Job()
    {
        var title = new StackPanel
        {
            Spacing = 2,
            Children = { Look.Strong("WD Blue, 2 TB", MatTokens.Type.FsLg), Look.Muted(@"nach R:\Rettung\wd-blue-11pe.img · Durchgang 1 von 3: erst die guten Bereiche") },
        };
        var buttons = Look.Line(8, PageLayout.Button("pause", "Anhalten"), PageLayout.Button("x", "Abbrechen"));
        buttons.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(buttons, 1);
        var tiles = new TilePanel
        {
            MinTileWidth = 160,
            Children =
            {
                Tile("check", "Gelesen", "1,24 TB", "62 % von 2 TB"), Tile("alert", "Nicht lesbar", "148 Sektoren", "74 KB, später noch einmal"), Tile("activity", "Tempo", "96 MB/s", "USB-Dock"),
                Tile("clock", "Noch etwa", "2 Std. 12 Min.", "nur dieser Durchgang"),
            },
        };
        var legend = Look.Line(16, Look.LegendItem(Swatch("Mat.Accent"), "Gelesen"), Look.LegendItem(Swatch("Mat.Danger"), "Nicht lesbar"), Look.LegendItem(Swatch("Mat.Surface3"), "Offen"));
        return Look.Card(new StackPanel
        {
            Spacing = 14,
            Children =
            {
                new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { title, buttons } },
                new ProgressBar { Maximum = 1, Value = 0.62, Height = 6 }.Themed("MatProgress"),
                tiles,
                new SectorMap(0.62, 8, 118, 121, 342, 344, 346, 377, 512, 546, 548),
                legend,
            },
        });
    }

    private static StatTile Tile(string icon, string label, string value, string detail) => new(icon, label, compact: true) { Value = value, Detail = detail };

    private static Border Swatch(string key) =>
        new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center }.Use(Border.BackgroundProperty, key);
}
