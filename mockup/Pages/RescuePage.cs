using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using ThixRescue.Controls;

namespace ThixRescue.Pages;

/// <summary>"Retten": the partitions of a disk or array (also lost ones), the files with their state, a preview, "Speichern nach …".</summary>
public sealed class RescuePage : UserControl
{
    private readonly ListToolbar _toolbar = new("Dateien suchen", ["Alle Dateien", "Nur gelöschte", "Nur beschädigte"], ["Nach Name", "Nach Größe", "Nach Datum"]);
    private readonly DataTable _table;
    private readonly TextBlock _count = new();
    private readonly Border _picture = Landscape();
    private readonly TextBlock _name = Look.Strong("");
    private readonly TextBlock _facts = Look.Muted("", MatTokens.Type.FsXs);

    public RescuePage()
    {
        _table = new DataTable(
        [
            new TableColumn("Name", new GridLength(1, GridUnitType.Star), row => DataTable.TwoLines(((FoundFile)row).Name, ((FoundFile)row).Changed, ((FoundFile)row).Icon)),
            new TableColumn("Größe", new GridLength(64), row => DataTable.Text(((FoundFile)row).Size), HorizontalAlignment.Right),
            new TableColumn("Zustand", new GridLength(196), row => Look.State(((FoundFile)row).Health, ((FoundFile)row).State)),
        ], "Dateien");
        _table.SelectionChanged += (_, _) => ShowPreview();
        _toolbar.Changed += (_, _) => Load();

        var preview = Look.Card(new StackPanel { Spacing = 8, Children = { _picture, _name, _facts } }, 12);
        preview.VerticalAlignment = VerticalAlignment.Top;
        preview.Margin = new Thickness(14, 26, 0, 0);
        Grid.SetColumn(preview, 1);
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,244"), Children = { _table, preview } };

        var source = new ComboBox
        {
            MinWidth = 320,
            HorizontalAlignment = HorizontalAlignment.Left,
            ItemsSource = new[] { "WD Blue, 2 TB (WCC4M6KD11PE)", "Verbund A, RAID 5, 12 TB", "Verbund B, RAID 6, 32 TB", "Verbund C, RAID 1, 1 TB" },
            SelectedIndex = 0,
        };
        var folder = new MatIcon { Icon = "folder-open", Size = 16, VerticalAlignment = VerticalAlignment.Center }.Use(MatIcon.ForegroundProperty, "Mat.AccentText");
        var top = new StackPanel { Spacing = 12, Children = { source, Partitions(), Look.Line(8, folder, Look.Strong("Daten  ›  Fotos  ›  2019  ›  Norwegen")) } };
        Content = PageLayout.List("Retten", "Dateien ansehen und auf ein anderes Laufwerk kopieren. Auf die untersuchte Platte speichert ThixRescue nie.", _toolbar, new InfoBar(), body,
            new ActionBar { Children = { PageLayout.Primary("save", "Speichern nach …"), PageLayout.Button("search", "Tiefensuche"), PageLayout.Button("list", "Liste exportieren") } }, _count, top);
        Load();
    }

    private void Load()
    {
        var files = SampleData.Files.Where(file => _toolbar.Matches(file.Name))
            .Where(file => _toolbar.FilterIndex switch { 1 => file.State.StartsWith("Gelöscht", StringComparison.Ordinal), 2 => file.Health != Health.Good, _ => true }).Cast<object>().ToList();
        _table.Items = files;
        _count.Text = files.Count == 1 ? "1 Eintrag" : $"{files.Count} Einträge";
        if (files.Contains(SampleData.Files[3]))
        {
            _table.Select([SampleData.Files[3]]);
        }

        ShowPreview();
    }

    private void ShowPreview()
    {
        var file = _table.SelectedItem as FoundFile ?? SampleData.Files[3];
        _picture.IsVisible = file.Icon == "image" && file.Health != Health.Bad;
        _name.Text = file.Name;
        _facts.Text = $"{(file.Size.Length > 0 ? file.Size + "\n" : "")}{file.Changed}\n{file.State}";
    }

    /// <summary>The disk from front to back: what its partition table knows and what the search found beside it.</summary>
    private static Grid Partitions()
    {
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("92,3*,6*"), ColumnSpacing = 6, Height = 56 };
        (string Name, string Detail, bool IsLost)[] parts =
        [
            ("EFI", "100 MB", false), ("Windows", "500 GB, NTFS", false), ("Daten, verloren und wiedergefunden", "1,5 TB, NTFS, 48.210 Dateien", true),
        ];
        for (var index = 0; index < parts.Length; index++)
        {
            var (name, detail, isLost) = parts[index];
            var frame = new Rectangle { RadiusX = 6, RadiusY = 6, StrokeThickness = isLost ? 1.5 : 1 };
            frame.Use(Shape.StrokeProperty, isLost ? "Mat.Accent" : "Mat.Border");
            frame.Use(Shape.FillProperty, isLost ? "Mat.AccentSoft" : "Mat.Surface2");
            var words = new StackPanel { Spacing = 1, Margin = new Thickness(12, 0), VerticalAlignment = VerticalAlignment.Center, Children = { Look.Strong(name, MatTokens.Type.FsSm), Look.Muted(detail, MatTokens.Type.FsXs) } };
            var part = new Panel { Children = { frame, words } };
            Grid.SetColumn(part, index);
            bar.Children.Add(part);
        }

        return bar;
    }

    /// <summary>A drawn photo for the preview (content of the sample disk, not of the window).</summary>
    private static Border Landscape()
    {
        var sky = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.Parse("#5B7FA6"), 0), new GradientStop(Color.Parse("#F2C49B"), 0.7) },
        };
        var canvas = new Canvas
        {
            Width = 220,
            Height = 146,
            Background = sky,
            Children =
            {
                Area("#7C8FA8", new(0, 92), new(38, 48), new(70, 78), new(112, 34), new(160, 84), new(196, 56), new(220, 80), new(220, 110), new(0, 110)),
                Area("#4A6078", new(0, 104), new(52, 70), new(96, 100), new(150, 66), new(220, 104), new(220, 116), new(0, 116)),
                Area("#86A0B4", new(0, 112), new(220, 112), new(220, 146), new(0, 146)),
                Area("#2F4350", new(0, 130), new(60, 120), new(110, 146), new(0, 146)),
            },
        };
        return new Border { CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = new Viewbox { Child = canvas, Stretch = Stretch.Uniform } };
    }

    private static Polygon Area(string colour, params Point[] points) => new() { Points = points, Fill = Brush.Parse(colour) };
}
