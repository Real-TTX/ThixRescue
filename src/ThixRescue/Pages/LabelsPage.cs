using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MatDesktop;
using ThixRescue.Controls;
using ThixRescue.Core.Business;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Labels;

namespace ThixRescue.Pages;

/// <summary>"Plattenkarte": the labels as they come out of the printer, for all disks or one array; as a PDF to print or keep.</summary>
public sealed class LabelsPage : UserControl, IRescuePage
{
    private readonly ComboBox _scope = new() { MinWidth = 260, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly WrapPanel _labels = new() { ItemSpacing = 10, LineSpacing = 10, MaxWidth = 770, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly InfoBar _message = new();
    private readonly List<string?> _letters = [];

    public LabelsPage(string? letter = null)
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        AutomationProperties.SetName(_scope, T("Welche Platten", "Which disks"));
        _scope.SelectionChanged += (_, _) => Show();
        // paper stays white in the dark mode, too: this is what comes out of the printer
        var paper = new Border
        {
            Background = Paper.White,
            Padding = new Thickness(20),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = _labels,
        }.Use(Border.BorderBrushProperty, "Mat.Border");
        var open = PageLayout.Primary("print", T("PDF öffnen und drucken", "Open PDF and print"));
        var save = PageLayout.Button("download", T("Als PDF speichern …", "Save as PDF …"));
        var back = PageLayout.Back();
        open.Click += (_, _) => Try(() =>
        {
            Directory.CreateDirectory(AppPaths.TempDirectory);
            var path = Path.Combine(AppPaths.TempDirectory, $"{T("Plattenkarte", "Disk labels")}.pdf");
            LabelSheet.Save(Labels, path);
            Ui.OpenExternal(path);
        });
        save.Click += async (_, _) => await SaveAsync();
        back.Click += (_, _) => (Ui.WindowOf(this) as MainWindow)?.ShowArrays();
        Content = PageLayout.Form(
            PageLayout.Header(new TextBlock { Text = T("Plattenkarte", "Disk labels") },
                new TextBlock { Text = T("Ein Etikett je Platte, zum Aufkleben (A4, 14 Etiketten zu 99,1 × 38,1 mm). Die Seriennummer steht auch auf der Platte selbst.",
                    "One label per disk, to stick on (A4, 14 labels of 99.1 × 38.1 mm). The serial number is also printed on the disk itself.") }),
            _message, new ScrollViewer { Content = new StackPanel { Spacing = 14, Margin = new Thickness(0, 6, 0, 0), Children = { _scope, paper } } }, new ActionBar { Children = { open, save, back } });
        Fill(letter);
    }

    public IReadOnlyList<DiskLabel> Labels { get; private set; } = [];

    public InfoBar Message => _message;

    public void Refresh() => Fill(_scope.SelectedIndex > 0 ? _letters[_scope.SelectedIndex] : null);

    private void Fill(string? letter)
    {
        _letters.Clear();
        _letters.Add(null);
        _letters.AddRange(ArrayService.List().Select(array => array.Letter));
        _scope.ItemsSource = new[] { T("Alle Platten", "All disks") }.Concat(ArrayService.List().Select(array => $"{Texts.ArrayName(array)}, {Texts.Level(array)}")).ToList();
        _scope.SelectedIndex = Math.Max(0, _letters.IndexOf(letter));
        Show();
    }

    private void Show()
    {
        Labels = LabelSheet.For(_scope.SelectedIndex > 0 && _scope.SelectedIndex < _letters.Count ? _letters[_scope.SelectedIndex] : null);
        _labels.Children.Clear();
        _labels.Children.AddRange(Labels.Select(Draw));
    }

    private async Task SaveAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = T("Plattenkarte speichern", "Save the disk labels"), SuggestedFileName = $"{T("Plattenkarte", "Disk labels")}.pdf", DefaultExtension = "pdf", FileTypeChoices = [FilePickerFileTypes.Pdf],
        });
        if (file?.TryGetLocalPath() is { } path)
        {
            Try(() =>
            {
                LabelSheet.Save(Labels, path);
                _message.Show(F("Gespeichert: {0}", "Saved: {0}", path), InfoSeverity.Success);
            });
        }
    }

    private void Try(Action action)
    {
        try
        {
            _message.Hide();
            action();
        }
        catch (Exception exception) when (exception is BusinessException or IOException or UnauthorizedAccessException)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
        }
    }

    private static Border Draw(DiskLabel label)
    {
        var mark = Ink(label.Mark, label.Mark.Length > 3 ? 24 : 32, isStrong: true);
        mark.VerticalAlignment = VerticalAlignment.Center;
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        var serial = Ink(label.Serial, 11);
        serial.FontFamily = MatTheme.MonoFont();
        var words = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { Ink(label.Place, 12, isStrong: true), Ink(label.Disk, 12), serial, Ink(label.Note, 11) } };
        Grid.SetColumn(words, 1);
        return new Border
        {
            Width = 250,
            Height = 86,
            BorderBrush = Paper.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4),
            Child = new Grid { ColumnDefinitions = new ColumnDefinitions("64,*"), ColumnSpacing = 8, Children = { mark, words } },
        };
    }

    private static TextBlock Ink(string text, double size, bool isStrong = false) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = Paper.Ink,
        FontWeight = isStrong ? FontWeight.SemiBold : FontWeight.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis,
        IsVisible = text.Length > 0,
    };
}
