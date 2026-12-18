using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixRescue.Controls;

namespace ThixRescue.Pages;

/// <summary>"Fälle": a job with its disks, results and notes, to close and go on with later.</summary>
public sealed class CasesPage : UserControl
{
    public CasesPage()
    {
        var table = new DataTable(
        [
            new TableColumn("Fall", new GridLength(1, GridUnitType.Star), row => DataTable.TwoLines(((Case)row).Name, ((Case)row).Note, "briefcase")),
            new TableColumn("Platten", new GridLength(70), row => DataTable.Text(((Case)row).Disks.ToString()), HorizontalAlignment.Right),
            new TableColumn("Stand", new GridLength(200), row => Look.State(((Case)row).Health, ((Case)row).State)),
            new TableColumn("Geändert", new GridLength(120), row => DataTable.Text(((Case)row).Changed, muted: true)),
        ], "Fälle") { Items = SampleData.Cases.Cast<object>().ToList() };
        var actions = new ActionBar { Children = { PageLayout.Primary("folder-open", "Öffnen"), PageLayout.Button("plus", "Neuer Fall"), PageLayout.Button("file-text", "Bericht"), PageLayout.Delete() } };
        Content = PageLayout.List("Fälle", "Ein Fall merkt sich Platten, Ergebnisse und Notizen. Du kannst ihn schließen und später weitermachen.",
            new ListToolbar("Fälle suchen", ["Alle", "Offen", "Abgeschlossen"], ["Zuletzt geändert", "Nach Name"]), new InfoBar(), table, actions, new TextBlock { Text = "2 Fälle" });
    }
}

/// <summary>A page the mockup does not build because the app takes it from ThixFlash.</summary>
public sealed class NotBuiltPage : UserControl
{
    public NotBuiltPage(string title) => Content = new StackPanel
    {
        Margin = PageLayout.PageMargin,
        Spacing = 6,
        Children = { new TextBlock { Text = title }.Themed("MatText.PageTitle"), Look.Muted("Diese Seite kommt aus ThixFlash und ist im Mockup nicht gebaut.") },
    };
}
