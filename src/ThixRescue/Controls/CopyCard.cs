using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Core.Business;

namespace ThixRescue.Controls;

/// <summary>The card of the files that are being saved: where to, the file it is at, how far it is, "Abbrechen". Flat, because the files stay in sight below it.</summary>
internal sealed class CopyCard : Border
{
    private readonly TextBlock _file = Look.Muted("", wrap: false);
    private readonly TextBlock _numbers = Look.Muted("", MatTokens.Type.FsXs, wrap: false);
    private readonly ProgressBar _progress = new() { Maximum = 1, Height = 6 };
    private readonly Button _stop = PageLayout.Button("x", T("Abbrechen", "Cancel"));

    public CopyCard(CopyJob job)
    {
        Job = job;
        this.Themed("MatCard");
        Padding = new Thickness(16, 12);
        _progress.Themed("MatProgress");
        AutomationProperties.SetName(_progress, T("Fortschritt", "Progress"));
        _stop.VerticalAlignment = VerticalAlignment.Top;
        _stop.Click += (_, _) =>
        {
            job.Stop();
            Refresh();
        };
        Grid.SetColumn(_stop, 1);
        var title = new StackPanel { Spacing = 2, Children = { Look.Strong(F("Speichern nach {0}", "Saving to {0}", job.Target)), _file } };
        Child = new StackPanel
        {
            Spacing = 8, Children = { new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12, Children = { title, _stop } }, _progress, _numbers },
        };
        Refresh();
    }

    public CopyJob Job { get; }

    public Button StopButton => _stop;

    /// <summary>"16.204 von 48.210 Dateien · 1,3 TB von 3,9 TB · 148 MB/s · noch 5 Std.".</summary>
    public string Numbers => _numbers.Text ?? "";

    public void Refresh()
    {
        var progress = Job.Progress;
        var isCounting = progress is null or { IsCounting: true };
        _stop.IsEnabled = !Job.IsStopping;
        _file.Text = Job.IsStopping ? T("Wird abgebrochen …", "Canceling …") : isCounting ? T("Dateien werden gezählt …", "Counting the files …") : progress!.CurrentFile;
        _progress.IsIndeterminate = isCounting;
        _progress.Value = progress?.Fraction ?? 0;
        _numbers.Text = progress is null ? ""
            : isCounting ? F("{0} Dateien, {1} gefunden", "{0} files, {1} found", Ui.FormatCount(progress.TotalFiles), Texts.DiskSize(progress.TotalBytes))
            : string.Join(" · ", new[]
            {
                F("{0} von {1} Dateien", "{0} of {1} files", Ui.FormatCount(progress.Files), Ui.FormatCount(progress.TotalFiles)), F("{0} von {1}", "{0} of {1}", Texts.DiskSize(progress.Bytes), Texts.DiskSize(progress.TotalBytes)),
                progress.BytesPerSecond is { } speed ? $"{Texts.DiskSize((long)speed)}/s" : "", progress.Remaining is { } left ? F("noch {0}", "{0} left", Ui.FormatDuration(left)) : "",
            }.Where(part => part.Length > 0));
    }
}
