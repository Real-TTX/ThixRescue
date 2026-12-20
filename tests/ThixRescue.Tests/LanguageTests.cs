using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MatDesktop;
using ThixRescue.Core.Business;
using ThixRescue.Core.Models;
using ThixRescue.Pages;

namespace ThixRescue.Tests;

/// <summary>
/// ThixRescue in English (MatDesign docs/LANGUAGES.md, section 6): every page and tab of the main window, opened with the sample disks, shows no German text: no ä, ö, ü or ß and
/// none of the German words of <see cref="GermanWord"/>. The texts read are what a person reads or hears: the text of a text block, the content and header of a control, a
/// watermark, a tooltip, the name for a screen reader, the title, description, label and hint of MatDesktop's rows and fields.
/// The tests run one after the other (TestData: no parallel tests), so switching the language of the process here touches no other test.
/// </summary>
public sealed partial class LanguageTests : IDisposable
{
    /// <summary>Texts that are German on purpose: the name of a language in itself.</summary>
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) { "Deutsch" };

    private readonly TestData _data;

    public LanguageTests()
    {
        // English before the test data, so what the fresh data folder makes is made in the language of the program
        App.ApplyLanguage("en");
        _data = new TestData();
    }

    public void Dispose()
    {
        App.ApplyLanguage("de");
        _data.Dispose();
    }

    [GeneratedRegex(@"[äöüÄÖÜß]|\b(?:und|oder|nicht|kein|keine|keinen|mit|ohne|für|bei|auf|von|vom|zum|zur|der|die|das|den|dem|des|ist|sind|wird|werden|alle|Laufwerk|Laufwerke|Sicherung|Sicherungen|Profil|Verlauf|Schreiben|Stick erstellen|Formatieren|Prüfen|Auswerfen|Eigene|Datei|Dateien|Ordner|Einstellungen|Allgemein|Erweitert|Speichern|Zurück|Abbrechen|Neu|Bearbeiten|Suchen|Strg|Uhr|Anmelden|Trennen|Verbinden|Verbindungen?|Bitte|Images herunterladen|Neueste|Benutzer|Zeitzone|Tastatur|Konto)\b")]
    private static partial Regex GermanWord();

    [AvaloniaFact]
    public void Every_page_and_tab_speak_english()
    {
        Assert.False(MatLanguage.IsGerman);
        SampleData.Create();
        DiskService.ListForTests = () => SampleData.Connected;
        DiskService.Refresh();
        var found = new SortedSet<string>(StringComparer.Ordinal);
        void Look(TopLevel top, string where)
        {
            Settle(top, false);
            foreach (var text in TextsOf(top).Where(text => !Allowed.Contains(text) && GermanWord().IsMatch(text)))
            {
                found.Add($"{where}: {text}");
            }
        }

        var window = new MainWindow { Width = 1180, Height = 1700 }; // tall: rows out of sight are not there and would not be read
        window.ShowFromTray();
        Look(window, "Disks");
        window.ShowArrays();
        Look(window, "Arrays");
        window.ShowLabels();
        Look(window, "Labels");
        foreach (var array in ArrayService.List())
        {
            window.ShowArray(array.Letter);
            LookAtTabs($"Array {array.Letter}");
        }

        // one disk of every kind: metadata, parity, a mirror, traces, a defect
        foreach (var disk in DiskService.Known.Where((_, index) => index is 2 or 4 or 9 or 12 or 13))
        {
            window.ShowDisk(disk.Id);
            LookAtTabs($"Disk {disk.Serial}");
        }

        var fresh = _data.Connect("SN-1", new byte[1 << 20], bus: DiskBus.Usb);
        DiskService.ListForTests = () => [fresh];
        DiskService.Refresh();
        _data.ReadSmart = _ => new HealthReport();
        SmartService.RefreshAsync(fresh).GetAwaiter().GetResult();
        foreach (var bus in new[] { DiskBus.Usb, DiskBus.Sas, DiskBus.Raid, DiskBus.Sata })
        {
            if (SmartTexts.WhyNone(new DiskEntry(fresh with { Bus = bus }, null)) is var reason && (GermanWord().IsMatch(reason) || !reason.Contains("the disk itself", StringComparison.Ordinal)))
            {
                found.Add($"Silent disk: {reason}");
            }
        }

        window.ShowDisk(fresh);
        LookAtTabs("Disk that is not examined");
        window.ShowDisks();
        Look(window, "Disks with one that keeps silent");
        DiskService.ListForTests = () => SampleData.Connected;
        DiskService.Refresh();

        window.ShowArray(SampleFiles.OpenArray, showBuild: true);
        ((ArrayPage)window.CurrentPage!).Build.ShowSuggestions(SampleFiles.Suggestions());
        Look(window, "Build");
        var opened = SampleFiles.Opened();
        RescueService.ShowSample(opened, SampleFiles.Saving(opened));
        window.ShowRescue();
        Look(window, "Rescue");
        RescueService.ShowSample(SampleFiles.OpenedDisk());
        window.ShowRescue();
        Settle(window, false);
        window.RescuePage.Toolbar.FilterIndex = 3;
        foreach (var entry in window.RescuePage.Table.Items)
        {
            window.RescuePage.Table.Select([entry]);
            Look(window, "Deleted files");
        }

        SearchService.ShowSample(SampleFiles.Searching);
        Look(window, "Searching");
        SearchService.ShowSample(null);
        foreach (var text in SearchTexts().Where(text => GermanWord().IsMatch(text)))
        {
            found.Add($"Searches: {text}");
        }

        RescueService.ShowSample(SampleFiles.Encrypted());
        window.ShowRescue();
        Look(window, "Encrypted volume");
        RescueService.ShowSample(null);
        window.ShowReport();
        Look(window, "Report");
        using (var pages = Reports.ReportSheet.Create(ReportService.Create() with
               {
                   Changes = [new TableBackup { Model = "WDC", Written = DateTimeOffset.UnixEpoch, Entries = [new Core.Recovery.TableEntry(0, 4096, ContentKind.Ntfs, "Photos")] }, new TableBackup { IsUndone = true }],
                   Runs = [new RescueRun { IsImage = true, Damaged = 1 }, new RescueRun { Saved = 2, AlreadyThere = 2, Damaged = 2, Doubtful = 2, Failed = 2, IsStopped = true }], Notes = "Note",
               }))
        {
            foreach (var text in pages.Texts.Where(text => GermanWord().IsMatch(text)))
            {
                found.Add($"Report: {text}");
            }
        }

        ImagingService.ShowSample(SampleData.RunningImage());
        window.ShowImages();
        Look(window, "Images");
        ImagingService.ShowSample(null);
        window.ShowImages(SampleData.Connected[^1].Id);
        Look(window, "New image");
        window.ImagesPage.ShowList();

        foreach (var tab in new[] { SettingsPage.GeneralTab, SettingsPage.UpdatesTab })
        {
            window.ShowSettings(tab);
            Look(window, $"Settings, {tab}");
        }

        window.SettingsPage.Tabs.SelectedItem = window.SettingsPage.Tabs.Items.OfType<TabItem>().Last();
        Look(window, "Settings, advanced");
        window.ShowAbout();
        Look(window, "About");
        window.IsExiting = true;
        window.Close();
        Assert.True(found.Count == 0, "German texts in the English program:\n" + string.Join("\n", found));

        void LookAtTabs(string where)
        {
            Settle(window, false);
            foreach (var (tabs, tab) in window.GetVisualDescendants().OfType<TabControl>().SelectMany(tabs => tabs.Items.OfType<TabItem>().Where(tab => tab.IsVisible).Select(tab => (tabs, tab))).ToList())
            {
                tabs.SelectedItem = tab;
                Look(window, $"{where}, {tab.Header}");
            }
        }
    }

    /// <summary>The messages of the searches and of the partition table, which no page shows at rest.</summary>
    private static IEnumerable<string> SearchTexts()
    {
        foreach (var id in Enumerable.Range(1, 255).Concat(Enumerable.Range(SmartId.NvmeWarning, 15)).Concat(Enumerable.Range(SmartId.ScsiTemperature, 12)))
        {
            yield return $"{SmartTexts.Name(id)} {SmartTexts.Meaning(id)} {SmartTexts.Raw(new SmartValue(id, 0b1_1111))}";
        }

        foreach (var entry in new[] { DiskBus.Usb, DiskBus.Raid, DiskBus.Sas, DiskBus.Virtual, DiskBus.Sata }.Select(bus => new DiskEntry(new DiskDevice { Id = "x", Bus = bus }, new KnownDisk())).Append(new DiskEntry(null, new KnownDisk())).Append(new DiskEntry(null, new KnownDisk { Bus = DiskBus.File }))
                     .Append(new DiskEntry(null, new KnownDisk { Health = new HealthReport { PowerOnHours = 1 }.Judge() })).Append(new DiskEntry(null, new KnownDisk { Health = new HealthReport { Source = SmartSource.System } })))
        {
            yield return $"{SmartTexts.WhyNone(entry)} {SmartTexts.Advice(entry)}";
        }

        foreach (var health in new[] { new HealthReport { PowerOnHours = 1, ReallocatedSectors = 0 }, new HealthReport { PowerOnHours = 1, PendingSectors = 3, WearPercent = 4 }, new HealthReport { Values = [new SmartValue(SmartId.NvmeMediaErrors, 2)] } })
        {
            yield return $"{SmartTexts.Brief(health)} {SmartTexts.Details(new SmartReading(health, DateTimeOffset.UnixEpoch, WasAskedDirectly: true))}";
        }

        foreach (var source in Enum.GetValues<SmartSource>())
        {
            yield return SmartTexts.Source(source);
        }

        foreach (var hours in new long[] { 100, 3000, 30_000 })
        {
            yield return $"{SmartTexts.Hours(hours)} {SmartTexts.Years(hours)}";
        }

        var volume = SampleFiles.OpenedDisk().Volumes[0];
        foreach (var outcome in new[] { new PartitionSearchOutcome(0, 0, 0, false, false), new(0, 0, 4096, true, false), new(1, 0, 0, false, true), new(3, 2, 0, true, false) })
        {
            yield return Texts.Found(outcome).Text;
        }

        yield return Texts.Found(new DeletedSearchOutcome(0, 0, 0), volume);
        yield return Texts.Found(new DeletedSearchOutcome(0, 0, 0), new Core.Volumes.Volume { Kind = ContentKind.Ext });
        yield return Texts.Found(new DeletedSearchOutcome(12, 12, 0), volume);
        yield return Texts.Found(new DeletedSearchOutcome(1200, 1100, 2), volume);
        var mounted = new MountedVolume(volume, OperatingSystem.IsWindows() ? @"R:\" : "/Users/anna/mounts/Photos", "Photos");
        yield return Texts.Mounted(mounted);
        yield return Texts.Unlocked([volume]);
        yield return Texts.Unlocked([volume, volume]);
        yield return Texts.KeyHint(new Core.Volumes.Volume { Kind = ContentKind.Luks });
        foreach (var kinds in new Core.Encryption.LockKeyKind[][] { [Core.Encryption.LockKeyKind.RecoveryKey], [Core.Encryption.LockKeyKind.Password, Core.Encryption.LockKeyKind.KeyFile, Core.Encryption.LockKeyKind.Computer] })
        {
            yield return Texts.KeyHint(new Core.Volumes.Volume { Kind = ContentKind.BitLocker, Lock = new CryptTests.Keyless(kinds) });
        }

        foreach (var closed in new[] { OpenProblem.Encrypted, OpenProblem.Damaged })
        {
            yield return Texts.Problem(new Core.Volumes.Volume { Kind = ContentKind.BitLocker, Problem = closed });
            yield return Texts.Problem(new Core.Volumes.Volume { Kind = ContentKind.Apfs, Detail = "FileVault", Problem = closed });
        }

        foreach (var style in Enum.GetValues<PartitionStyle>())
        {
            yield return Texts.Question(new TablePlan(DiskService.Entries()[0], [volume], style, HasImage: false));
        }

        foreach (var problem in Enum.GetValues<Core.Recovery.TableProblem>())
        {
            yield return TableService.ReasonOf(problem);
        }

        foreach (var condition in Enum.GetValues<Core.FileSystems.FileCondition>())
        {
            yield return $"{Texts.Condition(condition)} {Texts.ConditionHint(condition)}";
        }
    }

    [AvaloniaFact]
    public void The_setting_row_offers_the_system_deutsch_and_english_in_english()
    {
        var page = new SettingsPage();
        var row = page.FindControl<MatLanguageRow>("LanguageRow")!;
        Assert.Equal(["Deutsch", "English"], row.Choice.Items.OfType<MatLanguageChoice>().Skip(1).Select(choice => choice.Label));
        Assert.StartsWith("Like the system", row.Choice.Items.OfType<MatLanguageChoice>().First().Label, StringComparison.Ordinal);
    }

    private static void Settle(TopLevel top, bool longer)
    {
        for (var round = 0; round < (longer ? 30 : 8); round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(longer ? 30 : 15);
        }

        Dispatcher.UIThread.RunJobs();
        top.UpdateLayout();
    }

    /// <summary>What a person reads or hears in a window, as it is drawn now.</summary>
    private static IEnumerable<string> TextsOf(TopLevel top)
    {
        var controls = top.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible)
            .Concat(top.GetLogicalDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible))
            .Distinct();
        foreach (var control in controls)
        {
            foreach (var text in TextsOf(control))
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    yield return text.Trim();
                }
            }
        }
    }

    private static IEnumerable<string?> TextsOf(Control control)
    {
        yield return AutomationProperties.GetName(control);
        yield return ToolTip.GetTip(control) as string;
        switch (control)
        {
            case TextBlock block:
                yield return block.Text;
                break;
            case TextBox box:
                yield return box.Watermark;
                break;
            case MatSettingRow row:
                yield return row.Title;
                yield return row.Description;
                break;
            case MatFormField field:
                yield return field.Label;
                yield return field.Hint;
                break;
            case Avalonia.Controls.Primitives.HeaderedContentControl headered:
                yield return headered.Header as string;
                yield return headered.Content as string;
                break;
            case ContentControl content:
                yield return content.Content as string;
                break;
        }
    }
}
