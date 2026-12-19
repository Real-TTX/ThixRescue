using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MatDesktop;
using ThixRescue.Controls;
using ThixRescue.Core.Business;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Labels;
using ThixRescue.Reports;

namespace ThixRescue.Pages;

/// <summary>
/// "Bericht": which disks there were, how they belong together, what was saved – the pages as they come out of the printer, and as a PDF. Title and notes are the person's own.
/// </summary>
public sealed class ReportPage : UserControl, IRescuePage
{
    private const float Scale = 1.6f;
    private const double PageWidth = 560;

    private readonly TextBox _title = FormFields.TextBox(T("z. B. NAS von Familie Berger", "e.g. the NAS of the Bergers"));
    private readonly TextBox _notes = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 150, MaxHeight = 320, VerticalContentAlignment = VerticalAlignment.Top };
    private readonly StackPanel _pages = new() { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly InfoBar _message = new();
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _isFilling;

    public ReportPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        (_title.MaxLength, _notes.MaxLength) = (ReportService.MaximumTitle, ReportService.MaximumNotes);
        AutomationProperties.SetName(_pages, T("Vorschau", "Preview"));
        foreach (var box in new[] { _title, _notes })
        {
            box.TextChanged += (_, _) =>
            {
                if (!_isFilling)
                {
                    _typing.Stop();
                    _typing.Start();
                }
            };
        }

        _typing.Tick += (_, _) => Keep();
        var open = PageLayout.Primary("print", T("PDF öffnen und drucken", "Open PDF and print"));
        var save = PageLayout.Button("download", T("Als PDF speichern …", "Save as PDF …"));
        open.Click += (_, _) => Try(() =>
        {
            Keep();
            Directory.CreateDirectory(AppPaths.TempDirectory);
            var path = Path.Combine(AppPaths.TempDirectory, $"{T("Bericht", "Report")}.pdf");
            SaveTo(path);
            Ui.OpenExternal(path);
        });
        save.Click += async (_, _) => await SaveAsync();
        var fields = new StackPanel
        {
            Margin = new Thickness(0, 2, 24, 0),
            Children =
            {
                FormFields.Field(T("Titel", "Title"), _title, "Title"), FormFields.Field(T("Notizen", "Notes"), _notes, "Notes", T("Stehen am Ende des Berichts.", "They stand at the end of the report.")),
            },
        };
        var preview = new ScrollViewer { Content = _pages, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetColumn(preview, 1);
        Content = PageLayout.Form(
            PageLayout.Header(new TextBlock { Text = T("Bericht", "Report") },
                new TextBlock { Text = T("Welche Platten es waren, wie sie zusammengehören und was gerettet wurde. Zum Aufheben oder Weitergeben.", "Which disks there were, how they belong together, and what was rescued. To keep or to pass on.") }),
            _message, new Grid { ColumnDefinitions = new ColumnDefinitions("300,*"), Children = { fields, preview } }, new ActionBar { Children = { open, save } });
    }

    public TextBox TitleBox => _title;

    public TextBox NotesBox => _notes;

    public InfoBar Message => _message;

    /// <summary>How many pages the preview shows.</summary>
    public int PageCount => _pages.Children.Count;

    public void Refresh()
    {
        var settings = SettingsService.Get();
        _isFilling = true;
        (_title.Text, _notes.Text) = (settings.ReportTitle, settings.ReportNotes);
        _isFilling = false;
        _typing.Stop();
        ShowPages();
    }

    /// <summary>Keeps what was typed, and shows it.</summary>
    public void Keep()
    {
        _typing.Stop();
        ReportService.Remember(_title.Text ?? "", _notes.Text ?? "");
        ShowPages();
    }

    public void SaveTo(string path) => ReportSheet.Save(ReportService.Create(), path);

    private void ShowPages()
    {
        using var pages = ReportSheet.Create(ReportService.Create());
        _pages.Children.Clear();
        for (var page = 0; page < pages.Count; page++)
        {
            // paper stays white in the dark mode, too: this is what comes out of the printer
            var picture = new Image { Source = pages.Picture(page, Scale), Width = PageWidth, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapInterpolationMode(picture, Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);
            AutomationProperties.SetName(picture, F("Seite {0} von {1}", "Page {0} of {1}", page + 1, pages.Count));
            _pages.Children.Add(new Border { Background = Paper.White, BorderThickness = new Thickness(1), Child = picture }.Use(Border.BorderBrushProperty, "Mat.Border"));
        }
    }

    private async Task SaveAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        Keep();
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = T("Bericht speichern", "Save the report"), SuggestedFileName = $"{T("Bericht", "Report")} {AppClock.Today:yyyy-MM-dd}.pdf", DefaultExtension = "pdf", FileTypeChoices = [FilePickerFileTypes.Pdf],
        });
        if (file?.TryGetLocalPath() is { } path)
        {
            Try(() =>
            {
                SaveTo(path);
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
}
