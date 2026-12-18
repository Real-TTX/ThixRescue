using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Core.Business;

namespace ThixRescue.Controls;

/// <summary>The card of a running examination: which disks, how far, "Abbrechen". Hidden while nothing runs.</summary>
internal sealed class ExaminationPanel : Border
{
    private readonly TextBlock _title = Look.Strong("");
    private readonly ProgressBar _progress = new() { Maximum = 1, Height = 6, Margin = new Thickness(0, 10, 0, 0) };
    private readonly Button _cancel = PageLayout.Button("x", T("Abbrechen", "Cancel"));

    public ExaminationPanel()
    {
        this.Themed("MatCard");
        Padding = new Thickness(MatTokens.Size.Space4, MatTokens.Size.Space3);
        _progress.Themed("MatProgress");
        AutomationProperties.SetName(_progress, T("Fortschritt", "Progress"));
        _cancel.Click += (_, _) =>
        {
            _cancel.IsEnabled = false;
            ExaminationService.Cancel();
        };
        Grid.SetColumn(_cancel, 1);
        _cancel.VerticalAlignment = VerticalAlignment.Center;
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _title, _progress } };
        Child = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16, Children = { words, _cancel } };
        Refresh();
    }

    public static string Describe(ExaminationProgress progress) => progress.Total == 1
        ? F("Untersuche {0}", "Examining {0}", progress.CurrentDisk.Length > 0 ? progress.CurrentDisk : T("eine Platte", "a disk"))
        : F("Untersuche {0} Platten, {1} fertig", "Examining {0} disks, {1} done", progress.Total, progress.Finished);

    public void Refresh()
    {
        IsVisible = ExaminationService.IsBusy;
        if (ExaminationService.LastProgress is { } progress)
        {
            _title.Text = Describe(progress);
            _progress.Value = progress.Fraction;
        }
        else
        {
            _cancel.IsEnabled = true;
        }
    }
}
