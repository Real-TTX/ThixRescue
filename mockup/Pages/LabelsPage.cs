using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using ThixRescue.Controls;

namespace ThixRescue.Pages;

/// <summary>"Plattenkarte": a label for every real disk – array, place, serial number – to print and stick on.</summary>
public sealed class LabelsPage : UserControl
{
    public LabelsPage()
    {
        var labels = new WrapPanel { ItemSpacing = 10, LineSpacing = 10, MaxWidth = 770, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var disk in SampleData.Disks)
        {
            labels.Children.Add(Label(disk));
        }

        // paper stays white in the dark mode, too: this is what comes out of the printer
        var paper = new Border
        {
            Background = Brushes.White,
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = labels,
        }.Use(Border.BorderBrushProperty, "Mat.Border");
        var format = new ComboBox { MinWidth = 240, ItemsSource = new[] { "Etiketten, 14 Stück", "Liste auf A4" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Left };
        var back = PageLayout.Back();
        back.Click += (_, _) => Ui.MainWindowOf(this)?.ShowArrays();
        Content = PageLayout.Form(
            PageLayout.Header(new TextBlock { Text = "Plattenkarte" }, new TextBlock { Text = "Ein Etikett je Platte, zum Aufkleben. Die Seriennummer steht auch auf der Platte selbst." }),
            new InfoBar(),
            new ScrollViewer { Content = new StackPanel { Spacing = 14, Margin = new Thickness(0, 6, 0, 0), Children = { format, paper } } },
            new ActionBar { Children = { PageLayout.Primary("print", "Drucken"), PageLayout.Button("download", "Als PDF speichern"), back } });
    }

    private static Border Label(Disk disk)
    {
        var array = SampleData.Arrays.FirstOrDefault(candidate => candidate.Letter == disk.Array);
        var big = Ink(array is null ? "–" : $"{disk.Array}{disk.Slot}", 32, isStrong: true);
        big.VerticalAlignment = VerticalAlignment.Center;
        big.HorizontalAlignment = HorizontalAlignment.Center;
        var serial = Ink(disk.Serial, 11);
        serial.FontFamily = MatTheme.MonoFont();
        var note = disk.IsStale ? "Veraltet" : disk.Health == Health.Bad ? "Defekt" : disk.Certainty == "Vermutung" ? "Vermutung" : "";
        var words = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { Ink(array is null ? "Einzelne Platte" : $"{array.Level}, Platz {disk.Slot} von {array.Places}", 12, isStrong: true), Ink($"{disk.Model}, {disk.Size}", 12), serial },
        };
        if (note.Length > 0)
        {
            words.Children.Add(Ink(note, 11, isStrong: true));
        }

        Grid.SetColumn(words, 1);
        return new Border
        {
            Width = 250,
            Height = 82,
            BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4),
            Child = new Grid { ColumnDefinitions = new ColumnDefinitions("60,*"), ColumnSpacing = 8, Children = { big, words } },
        };
    }

    private static TextBlock Ink(string text, double size, bool isStrong = false) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = Brushes.Black,
        FontWeight = isStrong ? FontWeight.SemiBold : FontWeight.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
}
