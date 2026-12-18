using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Core.Business;
using ThixRescue.Core.Imaging;

namespace ThixRescue.Controls;

/// <summary>The card of an image that is being made: the pass, the numbers, the map of the disk, "Anhalten". A comparison shows the same without the map.</summary>
internal sealed class ImagingCard : Border
{
    private readonly TextBlock _pass = Look.Muted("");
    private readonly ProgressBar _progress = new() { Maximum = 1, Height = 6 };
    private readonly StatTile _read = new("check", T("Gelesen", "Read"), compact: true);
    private readonly StatTile _bad = new("alert", T("Nicht lesbar", "Unreadable"), compact: true);
    private readonly StatTile _speed = new("activity", T("Tempo", "Speed"), compact: true);
    private readonly StatTile _left = new("clock", T("Noch etwa", "About left"), compact: true);
    private readonly SectorMap _map = new();
    private readonly Button _stop;

    public ImagingCard(ImagingJob job)
    {
        Job = job;
        this.Themed("MatCard");
        Padding = new Thickness(16);
        _progress.Themed("MatProgress");
        AutomationProperties.SetName(_progress, T("Fortschritt", "Progress"));
        _stop = job.IsComparison ? PageLayout.Button("x", T("Abbrechen", "Cancel")) : PageLayout.Button("pause", T("Anhalten", "Pause"));
        _stop.VerticalAlignment = VerticalAlignment.Top;
        _stop.Click += (_, _) =>
        {
            job.Stop();
            Refresh();
        };
        Grid.SetColumn(_stop, 1);
        var title = new StackPanel { Spacing = 2, Children = { Look.Strong($"{job.Image.Model}, {Texts.DiskSize(job.Image.Size)}", MatTokens.Type.FsLg), _pass } };
        var tiles = new TilePanel { MinTileWidth = 160, Children = { _read, _bad, _speed, _left } };
        var content = new StackPanel { Spacing = 14, Children = { new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12, Children = { title, _stop } }, _progress, tiles } };
        if (!job.IsComparison)
        {
            _map.Show(job.Cells);
            content.Children.Add(_map);
            content.Children.Add(Look.Line(16, Legend("Mat.Accent", T("Gelesen", "Read")), Legend("Mat.Danger", T("Nicht lesbar", "Unreadable")), Legend("Mat.Surface3", T("Offen", "To come"))));
        }

        Child = content;
        Refresh();
    }

    public ImagingJob Job { get; }

    public Button StopButton => _stop;

    public void Refresh()
    {
        var progress = Job.Progress;
        _stop.IsEnabled = !Job.IsStopping;
        _pass.Text = Job.IsStopping ? T("Wird angehalten. Eine defekte Stelle kann noch etwas dauern.", "Pausing. A defective spot may still take a moment.") : Texts.ImagingPass(Job);
        _progress.IsIndeterminate = progress is null;
        _progress.Value = progress?.Fraction ?? 0;
        _read.Value = progress is null ? "–" : Texts.DiskSize(progress.Done);
        _read.SetDetail(progress is null ? "" : F("{0} von {1}", "{0} of {1}", progress.Fraction.ToString("P0", Culture), Texts.DiskSize(progress.Total)));
        var sectors = (progress?.Bad ?? 0) / 512;
        _bad.IsVisible = !Job.IsComparison;
        _bad.Value = progress is null ? "–" : Texts.Count((int)Math.Min(int.MaxValue, sectors), T("Sektor", "sector"), T("Sektoren", "sectors"));
        _bad.SetDetail(sectors == 0 ? T("bisher keine", "none so far") : Ui.FormatSize(progress!.Bad));
        _speed.Value = progress?.BytesPerSecond is { } speed ? $"{Texts.DiskSize((long)speed)}/s" : "–";
        _speed.SetDetail(Texts.Bus(DiskService.Connected.FirstOrDefault(device => device.Serial == Job.Image.Serial && device.Size == Job.Image.Size)?.Bus ?? Core.Models.DiskBus.Unknown));
        _left.Value = progress?.Remaining is { } remaining ? Ui.FormatDuration(remaining) : "–";
        _left.SetDetail(Job.IsComparison ? "" : T("ohne defekte Stellen", "without defective spots"));
        _map.InvalidateVisual();
    }

    private static Control Legend(string colour, string text)
    {
        var swatch = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center }.Use(BackgroundProperty, colour);
        return Look.Line(7, swatch, Look.Muted(text, MatTokens.Type.FsXs));
    }
}
