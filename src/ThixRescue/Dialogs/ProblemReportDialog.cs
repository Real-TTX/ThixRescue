using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using MatDesktop;
using ThixRescue.Controls;
using ThixRescue.Core.Business;
using ThixRescue.Core.Infrastructure;

namespace ThixRescue.Dialogs;

/// <summary>
/// Shown at start when ThixRescue crashed or hung last time (<see cref="ProblemReports"/>): what happened, the whole report
/// to read and copy, the log folder. Several reports: the newest one, the others are named.
/// </summary>
public sealed class ProblemReportDialog : MatWindow
{
    private ProblemReportDialog(IReadOnlyList<ProblemReport> reports)
    {
        var report = reports[^1];
        Title = report.IsHang ? T("ThixRescue hat nicht reagiert", "ThixRescue stopped responding") : T("ThixRescue wurde unerwartet beendet", "ThixRescue quit unexpectedly");
        Width = 640;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        this.Use(BackgroundProperty, "Mat.Surface");

        var heading = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                new MatIcon { Icon = "alert", Size = 22 }.Use(MatIcon.ForegroundProperty, report.IsHang ? "Mat.WarningText" : "Mat.DangerText"),
                new TextBlock { Text = Title, FontSize = MatTokens.Type.FsLg, FontWeight = FontWeight.SemiBold, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center },
            },
        };

        var others = reports.Count - 1;
        var intro = new TextBlock
        {
            Text = F("Am {0:dd.MM.yyyy} um {0:HH:mm} Uhr. Der Bericht unten hilft, die Ursache zu finden – kopiere ihn oder öffne den Protokollordner.",
                       "On {0:d} at {0:t}. The report below helps to find the cause – copy it or open the log folder.", report.Time) +
                   (others == 1 ? T(" Dazu ein weiterer Bericht seit dem letzten Start.", " Plus one more report since the last start.")
                    : others > 1 ? F(" Dazu {0} weitere Berichte seit dem letzten Start.", " Plus {0} more reports since the last start.", others) : ""),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        }.Use(TextBlock.ForegroundProperty, "Mat.TextMuted");

        var details = new TextBox
        {
            Text = report.Text,
            IsReadOnly = true,
            TextWrapping = TextWrapping.NoWrap,
            AcceptsReturn = true,
            FontSize = MatTokens.Type.FsXs,
            Height = 280,
            Margin = new Thickness(0, 0, 0, 18),
        };
        details.Use(TextBox.FontFamilyProperty, "Mat.Mono");
        ScrollViewer.SetHorizontalScrollBarVisibility(details, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        AutomationProperties.SetName(details, T("Bericht", "Report"));

        var copy = new Button { Content = new IconLabel { Icon = "copy", Text = T("Bericht kopieren", "Copy report") }, Theme = Ui.Theme("MatButton.Primary") };
        copy.Click += (_, _) =>
        {
            _ = Ui.CopyTextAsync(this, report.Text);
            ((IconLabel)copy.Content!).Text = T("Kopiert", "Copied");
        };

        var folder = new Button { Content = new IconLabel { Icon = "external", Text = T("Protokollordner öffnen", "Open log folder") } };
        folder.Click += (_, _) => Ui.OpenExternal(AppPaths.LogDirectory);

        var close = new Button { Content = new IconLabel { Icon = "x", Text = T("Schließen", "Close") }, IsCancel = true, IsDefault = true };
        close.Click += (_, _) => Close();

        Content = new StackPanel
        {
            Margin = new Thickness(24, 22),
            Children = { heading, intro, details, new ActionBar { Children = { copy, folder, close } } },
        };
    }

    /// <summary>Shows the reports of the last run, if there are any (start-up); returns the dialog (null: nothing to say).</summary>
    public static ProblemReportDialog? ShowUnseen()
    {
        var reports = ProblemReports.TakeUnseen();
        if (reports.Count == 0)
        {
            return null;
        }

        var dialog = new ProblemReportDialog(reports);
        dialog.Show();
        return dialog;
    }
}
