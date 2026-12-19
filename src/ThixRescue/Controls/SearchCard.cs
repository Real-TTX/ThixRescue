using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Core.Business;

namespace ThixRescue.Controls;

/// <summary>The card of a running search: what is searched, how far it is, "Abbrechen". The files stay in sight below it.</summary>
internal sealed class SearchCard : Border
{
    private readonly TextBlock _title = Look.Strong("");
    private readonly TextBlock _numbers = Look.Muted("", MatTokens.Type.FsXs, wrap: false);
    private readonly ProgressBar _progress = new() { Maximum = 1, Height = 6 };
    private readonly Button _stop = PageLayout.Button("x", T("Abbrechen", "Cancel"));

    public SearchCard()
    {
        this.Themed("MatCard");
        Padding = new Thickness(16, 12);
        _progress.Themed("MatProgress");
        AutomationProperties.SetName(_progress, T("Fortschritt", "Progress"));
        _title.VerticalAlignment = VerticalAlignment.Center;
        _stop.Click += (_, _) => SearchService.Stop();
        Grid.SetColumn(_stop, 1);
        Child = new StackPanel
        {
            Spacing = 8, Children = { new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12, Children = { _title, _stop } }, _progress, _numbers },
        };
        Refresh();
    }

    public Button StopButton => _stop;

    /// <summary>"38 % · noch 2 Std.".</summary>
    public string Numbers => _numbers.Text ?? "";

    public void Refresh()
    {
        if (SearchService.Progress is not { } progress)
        {
            return;
        }

        _title.Text = progress.Kind switch
        {
            SearchKind.Partitions => T("Verlorene Partitionen an den üblichen Stellen suchen", "Searching for lost partitions at the usual places"),
            SearchKind.AllPartitions => T("Die ganze Platte nach verlorenen Partitionen absuchen", "Searching the whole disk for lost partitions"),
            SearchKind.Deep => T("Tiefensuche: jeder Sektor wird gelesen", "Deep search: every sector is read"),
            _ => T("Gelöschte Dateien suchen", "Searching for deleted files"),
        };
        if (_stop.Content is IconLabel label)
        {
            label.Text = progress.Kind == SearchKind.Deep ? T("Anhalten", "Stop") : T("Abbrechen", "Cancel"); // what a deep search has read is kept
        }

        _stop.IsEnabled = !progress.IsStopping;
        _progress.Value = progress.Fraction;
        _numbers.Text = progress.IsStopping ? T("Wird abgebrochen …", "Canceling …")
            : string.Join(" · ", new[] { progress.Fraction.ToString("P0", Culture), progress.Found > 0 ? F("{0} gefunden", "{0} found", Texts.Count(progress.Found, T("Datei", "file"), T("Dateien", "files"))) : "", progress.Remaining is { } left ? F("noch {0}", "{0} left", Ui.FormatDuration(left)) : "" }.Where(part => part.Length > 0));
    }
}
