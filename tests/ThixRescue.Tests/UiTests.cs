using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using MatDesktop;
using ThixRescue.Controls;
using ThixRescue.Core.Business;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Pages;

[assembly: AvaloniaTestApplication(typeof(ThixRescue.Tests.UiTestApp))]

namespace ThixRescue.Tests;

/// <summary>The real app (App.axaml, themes, pages) rendered headless with Skia: real pixels, no screen needed.</summary>
public static class UiTestApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>
/// The main window driven like a user would (disks examined from the page, the arrays they become, assigning by hand, the labels, the sections and their keys)
/// and screenshots of every page in light and dark (set THIXRESCUE_SCREENSHOTS to a folder to keep them; docs/images has the ones of the README, from the
/// snapshot command).
/// </summary>
public sealed class UiTests
{
    private static readonly string? ShotFolder = Environment.GetEnvironmentVariable("THIXRESCUE_SCREENSHOTS");

    [AvaloniaFact]
    public void Examining_from_the_page_sorts_the_disks_into_their_array()
    {
        using var data = new TestData();
        var members = Arrays.Raid(3, 1, 1);
        for (var index = 0; index < members.Count; index++)
        {
            data.Connect($"SN-{index}", members[index]);
        }

        var window = Open();
        var page = window.DisksPage;
        Assert.Equal("3 Platten angeschlossen", window.StatusLine);
        Assert.Equal(3, page.Table.Items.Count);
        Assert.Contains("Noch nicht untersucht", TextsOf(window));
        Wait(window, page.ExamineAsync());
        Assert.Equal("3 Platten untersucht, 1 Verbund neu gefunden.", page.Message.Text);
        Assert.Equal(3, TextsOf(window).Count(text => text == "A"));
        Save(window, "examined");

        window.ShowArrays();
        Settle(window, waitLonger: true);
        Assert.Contains("RAID 5", TextsOf(window));
        Assert.Contains(TextsOf(window), text => text.StartsWith("Sehr wahrscheinlich: Parität stimmt an", StringComparison.Ordinal));
        window.ArraysPage.DetailsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Settle(window, waitLonger: true);
        Assert.Equal(3, Assert.IsType<ArrayPage>(window.CurrentPage).Table.Items.Count);
        window.Close();
    }

    [AvaloniaFact]
    public void A_disk_is_assigned_by_hand_and_a_wrong_place_shows_at_its_field()
    {
        using var data = new TestData();
        SampleData.Create();
        DiskService.ListForTests = () => SampleData.Connected;
        DiskService.Refresh();
        var window = Open();
        var failing = DiskService.Known.Single(disk => disk.Verdict == DiskHealth.Bad);
        Assert.Null(ArrayService.Of(failing.Id));
        window.ShowDisk(failing.Id);
        var page = Assert.IsType<DiskPage>(window.CurrentPage);
        page.ShowAssignment();
        Settle(window);
        page.ArrayChoice.SelectedIndex = 3; // Automatisch, A, B, C
        page.PlaceBox.Value = 4;
        page.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Settle(window);
        Assert.Equal("Gespeichert.", page.Message.Text);
        var (array, member) = ArrayService.Of(failing.Id)!.Value;
        Assert.Equal(("C", 3, EvidenceKind.Manual), (array.Letter, member.Place, member.Evidence));

        page.ArrayChoice.SelectedIndex = 0;
        page.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Settle(window);
        Assert.Null(ArrayService.Of(failing.Id));
        window.Close();
    }

    [AvaloniaFact]
    public void A_dying_disk_shows_before_it_is_examined_and_its_smart_values_are_read_again()
    {
        using var data = new TestData();
        var values = SmartTests.Health(pending: 148);
        data.ReadSmart = device => device.Serial == "SN-1" ? values : new HealthReport();
        data.Connect("SN-1", Arrays.Content(4 << 20, 1), model: "WDC WD20EZRZ");
        var dock = data.Connect("SN-2", Arrays.Content(4 << 20, 2), bus: DiskBus.Usb);
        var window = Open();
        Assert.DoesNotContain("Schlecht", TextsOf(window));
        SmartService.Start();
        WaitUntil(window, () => TextsOf(window).Contains("Schlecht"));
        Assert.Equal(2, TextsOf(window).Count(text => text == "Noch nicht untersucht")); // nothing was examined for it
        window.DisksPage.Table.Select([window.DisksPage.Table.Items.Single(row => ((DiskEntry)row).Serial == "SN-1")]);
        Settle(window);
        Press(window.DisksPage.DetailsButton);
        Settle(window);

        var page = Assert.IsType<DiskPage>(window.CurrentPage);
        Assert.Equal((false, false), (page.OpenButton.IsVisible, page.ReadAgainButton.IsVisible));
        page.ShowSmart();
        Settle(window);
        Assert.Equal(("Schlecht", "21.400 Std."), (page.Smart.HealthTile.Value, page.Smart.HoursTile.Value));
        Assert.Equal([197, 9], page.Smart.Table.Items.Select(row => ((SmartValue)row).Id)); // what is conspicuous stands first
        Assert.Contains(TextsOf(window), text => text.StartsWith("Diese Sektoren ließen sich zuletzt nicht lesen.", StringComparison.Ordinal));
        Save(window, "smart");

        values = SmartTests.Health(pending: 0);
        Assert.True(page.ReadAgainButton is { IsVisible: true, IsEnabled: true });
        Press(page.ReadAgainButton);
        WaitUntil(window, () => page.Smart.HealthTile.Value == "Gut");

        // examined meanwhile, the same page knows more; a disk that keeps silent now keeps its values
        Wait(window, window.DisksPage.ExamineAsync());
        page.Refresh();
        values = new HealthReport();
        Press(page.ReadAgainButton);
        WaitUntil(window, () => page.Message.Text?.StartsWith("Die Platte hat jetzt nichts gemeldet.", StringComparison.Ordinal) == true);
        Assert.Equal(("Gut", true), (page.Smart.HealthTile.Value, page.OpenButton.IsVisible));

        window.ShowDisk(dock);
        page = (DiskPage)window.CurrentPage!;
        page.ShowSmart();
        Settle(window);
        // the window asked the disks directly by itself, and Windows said no (no test has the process): the page says what helps
        WaitUntil(window, () => SmartService.IsDeclined);
        page.Refresh();
        Settle(window);
        var silent = OperatingSystem.IsLinux() ? "Ohne Administratorrechte verrät diese Platte keine SMART-Werte." : "Über ein USB-Dock meldet Windows keine SMART-Werte.";
        Assert.Contains(TextsOf(window), text => text.StartsWith(silent + " „SMART neu lesen“ fragt die Platte selbst", StringComparison.Ordinal));
        Save(window, "smart-silent");

        // "SMART neu lesen" asks the disk in the dock directly, and it tells its values
        Core.Reading.SmartAccess.ConnectForTests = () => DirectSmartTests.Connect(() => DiskService.Connected, _ => SmartTests.Health(pending: 3));
        Press(page.ReadAgainButton);
        WaitUntil(window, () => page.Smart.HealthTile.Value == "Auffällig");
        Assert.Contains(TextsOf(window), text => text.StartsWith("SMART-Tabelle der Platte, direkt gefragt", StringComparison.Ordinal));

        // the list tells what matters of every disk, the boxes choose many
        window.ShowDisks();
        window.DisksPage.Refresh();
        Settle(window);
        Assert.Contains(TextsOf(window), text => text.Contains("21.400 Std.", StringComparison.Ordinal));
        Assert.Contains(TextsOf(window), text => text.StartsWith("3 Defekte", StringComparison.Ordinal));
        window.DisksPage.Table.CheckAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Settle(window);
        Assert.Equal(2, window.DisksPage.Table.SelectedItems.Count);
        Save(window, "smart-direct");
        window.Close();
    }

    [AvaloniaFact]
    public void The_labels_show_every_disk_or_one_array_and_open_as_a_pdf()
    {
        using var data = new TestData();
        SampleData.Create();
        DiskService.ListForTests = () => SampleData.Connected;
        DiskService.Refresh();
        var window = Open();
        window.ShowLabels();
        Settle(window);
        var page = Assert.IsType<LabelsPage>(window.CurrentPage);
        Assert.Equal(14, page.Labels.Count);
        Assert.Equal(["A1", "A2", "A3", "A4"], page.Labels.Take(4).Select(label => label.Mark));
        Assert.Equal("Veraltet", page.Labels[2].Note);
        Assert.Contains(page.Labels, label => label is { Mark: "–", Note: "Defekt" });
        window.GetLogicalDescendants().OfType<Button>().Single(button => button.Content is IconLabel { Text: "PDF öffnen und drucken" }).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Settle(window);
        Assert.True(File.Exists(Assert.Single(data.Opened)));

        window.ShowLabels("B");
        Settle(window);
        Assert.Equal(["B1", "B2"], Assert.IsType<LabelsPage>(window.CurrentPage).Labels.Select(label => label.Mark));
        window.Close();
    }

    [AvaloniaFact]
    public void An_image_is_begun_in_the_form_paused_in_its_card_and_continued_from_the_list()
    {
        using var data = new TestData();
        var failing = new HealthReport { PendingSectors = 200 }.Judge();
        var disk = data.Connect("SN-9", Arrays.Content(24 << 20, 9), model: "WDC WD20EZRZ", health: failing);
        var window = Open();
        Wait(window, window.DisksPage.ExamineAsync());
        Assert.Contains("Sichere sie als Image", window.DisksPage.Message.Text, StringComparison.Ordinal);

        window.ShowImages(disk.Id);
        Settle(window);
        var page = window.ImagesPage;
        Assert.EndsWith("WDC-WD20EZRZ-SN-9.img", page.Form.PathBox.Text, StringComparison.Ordinal);
        page.Form.PathBox.Text = Path.Combine(data.Folder, "fehlt", "x.img");
        Wait(window, page.Form.StartAsync());
        Assert.Equal("Diesen Ordner gibt es nicht.", FieldError(window, "Path"));

        data.BeforeRead = (_, offset) => Thread.Sleep(offset > 8 << 20 ? 400 : 0);
        page.Form.PathBox.Text = Path.Combine(data.Folder, "x.img");
        Wait(window, page.Form.StartAsync());
        var card = Assert.IsType<ImagingCard>(Assert.Single(page.Cards.Children));
        WaitUntil(window, () => card.Job.Progress is { Done: >= 8 << 20 });
        Assert.StartsWith("Image von WDC WD20EZRZ · ", window.StatusLine, StringComparison.Ordinal);
        Assert.Empty(page.Table.Items);
        Save(window, "imaging");
        card.StopButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitUntil(window, () => page.Table.Items.Count == 1);
        Assert.Empty(page.Cards.Children);
        Assert.Contains("angehalten", page.Message.Text, StringComparison.Ordinal);
        Assert.Contains(TextsOf(window), text => text.StartsWith("Angehalten bei", StringComparison.Ordinal));

        data.BeforeRead = null;
        page.Table.Select([page.Table.Items[0]]);
        Settle(window);
        page.ResumeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitUntil(window, () => page.Message.Text?.Contains("alles gelesen", StringComparison.Ordinal) == true);
        Assert.Contains("Vollständig", TextsOf(window));

        // the disk is now read from its image
        window.ShowDisks();
        Settle(window);
        Assert.Contains(TextsOf(window), text => text.EndsWith(" · Image", StringComparison.Ordinal));
        window.Close();
    }

    [AvaloniaFact]
    public void An_array_without_metadata_is_searched_opened_and_its_files_are_saved()
    {
        using var data = new TestData();
        var array = FixtureArray.Load("large-btrfs");
        for (var index = 0; index < array.Disks.Count; index++)
        {
            var image = ((SparseImage)array.Disks[index].Source!).Copy();
            image.Write(0, new byte[65536]); // the metadata of the array is gone
            data.Connect($"SN-{index}", image, model: "WDC WD40EFRX");
        }

        var window = Open();
        Wait(window, window.DisksPage.ExamineAsync());
        foreach (var disk in DiskService.Known)
        {
            DiskService.Assign(disk.Id, "A", null);
        }

        window.ShowArray("A");
        Settle(window);
        var page = Assert.IsType<ArrayPage>(window.CurrentPage);
        Press(page.FilesButton);
        Settle(window);
        Assert.Contains("braucht ThixRescue den Aufbau", page.Build.Message.Text, StringComparison.Ordinal);
        Assert.IsType<ArrayPage>(window.CurrentPage);

        Press(page.Build.SearchButton);
        WaitUntil(window, () => !page.Build.IsSearching);
        var found = string.Join("\n", page.Build.Suggestions.Items.Cast<Core.Volumes.LayoutCandidate>().Select(candidate => $"{candidate.Score:P2} {candidate.Hits}/{candidate.Anchors} {candidate.IsReadable} {candidate.Build.Level} {candidate.Build.ChunkSize} {candidate.Build.MdLayout} {candidate.Build.DataStart} {string.Join(",", candidate.Build.Disks)}"));
        Assert.True(page.Build.Message.Text!.StartsWith("Aufbau gefunden", StringComparison.Ordinal), found);
        Assert.Equal((2, 4, 0), (page.Build.LevelChoice.SelectedIndex, page.Build.ChunkChoice.SelectedIndex, page.Build.LayoutChoice.SelectedIndex)); // RAID 5, 64 KB, left symmetric
        Assert.Equal(["SN-0", "SN-1", "SN-2"], page.Build.OrderChoices.Select(choice => ((string)choice.SelectedItem!)[..4]));
        Assert.Contains("Ordner lesbar", page.Build.ResultText, StringComparison.Ordinal);
        Save(window, "build-found");

        // a value changed by hand: the suggestion is no longer chosen
        page.Build.ChunkChoice.SelectedIndex = 5;
        Settle(window);
        Assert.Null(page.Build.Suggestions.SelectedItem);
        page.Build.Suggestions.SelectedIndex = 0;
        Settle(window);

        Press(page.FilesButton);
        WaitUntil(window, () => window.RescuePage.Table.Items.Count > 0);
        var rescue = Assert.IsType<RescuePage>(window.CurrentPage);
        Assert.StartsWith("Verbund A · RAID 5", rescue.SourceName, StringComparison.Ordinal);
        Assert.Contains(rescue.Tree.Lines, line => line.Volume is not null && line.Path.Count == 0); // the volumes stand in the tree below their array
        Wait(window, rescue.EnterAsync(["Ordner mit Leerzeichen", "Übung"]));
        Assert.Equal(["volume_1", "Ordner mit Leerzeichen", "Übung"], rescue.PathNames);
        Assert.Equal(["tief"], rescue.Table.Items.Select(entry => ((Core.FileSystems.FileEntry)entry).Name));
        Assert.Equal("Übung", rescue.Tree.Selected?.Name); // the tree went down with it
        Save(window, "rescue");

        // up, back and forward, as in a file manager
        Press(rescue.UpButton);
        WaitUntil(window, () => rescue.PathNames.Count == 2);
        Press(rescue.BackButton);
        WaitUntil(window, () => rescue.PathNames.Count == 3);
        Assert.Equal("1 Eintrag", rescue.CountText);

        var target = Path.Combine(data.Folder, "Gerettet");
        Directory.CreateDirectory(target);
        rescue.Table.Select([rescue.Table.Items[0]]);
        Settle(window);
        Assert.Contains("Auswahl speichern nach …", TextsOf(window));
        rescue.SaveTo(target);
        WaitUntil(window, () => rescue.Message.Text?.StartsWith("41 Dateien gespeichert", StringComparison.Ordinal) == true);
        Assert.Equal("Grüße", File.ReadAllText(Path.Combine(target, "tief", "tiefer", "Größe.txt")).Trim());

        rescue.SaveTo(Path.Combine(target, "gibt es nicht"));
        Assert.Equal("Diesen Ordner gibt es nicht.", rescue.Message.Text);

        // the places are on the card now
        window.ShowArrays();
        Settle(window);
        Assert.Contains("Platz 2", TextsOf(window));
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_formatted_card_gives_its_files_back_on_the_page()
    {
        using var data = new TestData();
        var device = data.Connect("KARTE2", (SparseImage)FixtureArray.Load("win-formatted-fat32").Disks[0].Source!);
        await ExaminationService.RunAsync([device]);
        var window = Open();
        window.ShowDisk(DiskService.Known.Single().Id);
        Settle(window);
        Press(((DiskPage)window.CurrentPage!).OpenButton);
        var page = window.RescuePage;
        WaitUntil(window, () => page.Table.Items.Count > 0);
        Assert.True(page.DeepButton is { IsVisible: true, IsEnabled: true });

        // the question: this volume first, then the whole disk, which has no free space of its own
        var dialog = Dialogs.DeepSearchDialog.Create(RescueService.Current!, page.CurrentVolume);
        dialog.Show();
        Settle(dialog);
        Assert.Equal((0, 2, true, false), (dialog.PlaceChoice.SelectedIndex, dialog.PlaceChoice.ItemCount, dialog.FreeChoice.IsVisible, dialog.GoOnChoice.IsVisible));
        Assert.True(dialog.Choice.IsOnlyFree);
        Assert.Contains("freiem Platz", dialog.TimeText, StringComparison.Ordinal);
        Save(dialog, "deep-search");
        var choice = dialog.Choice;
        dialog.PlaceChoice.SelectedIndex = 1;
        Settle(dialog);
        Assert.Equal((false, false), (dialog.FreeChoice.IsVisible, dialog.Choice.IsOnlyFree));
        dialog.Close();

        Wait(window, page.SearchDeepAsync(choice));
        Assert.Equal("378 Dateien mit altem Namen gefunden.", page.Message.Text);
        Assert.Equal((true, 2, 0), (page.CurrentVolume!.IsFound, page.VolumeList.Count, page.Toolbar.FilterIndex));
        Assert.Equal("Tiefensuche „NEU“", Texts.VolumeName(page.CurrentVolume));
        Assert.StartsWith("378 Dateien · ", Texts.VolumeLine(page.CurrentVolume), StringComparison.Ordinal);
        Assert.Equal((false, false), (page.DeletedButton.IsVisible, page.EnterButton.IsVisible));
        Assert.Contains("Zustand", page.Table.Headers);
        Wait(window, page.EnterAsync(["Mit alten Namen"]));
        Assert.Contains(page.Table.Items, entry => ((Core.FileSystems.FileEntry)entry).IsFolder);
        page.Toolbar.FilterIndex = 3;
        Settle(window);
        Assert.Equal(378, page.Table.Items.Count);
        page.Table.Select([page.Table.Items.First(entry => ((Core.FileSystems.FileEntry)entry).Name == "IMG_0007.JPG")]);
        Settle(window);
        Save(window, "rescue-deep");

        // asked again, it offers the result of before
        dialog = Dialogs.DeepSearchDialog.Create(RescueService.Current!, page.CurrentVolume);
        dialog.Show();
        WaitUntil(dialog, () => dialog.GoOnChoice.IsVisible);
        Assert.Equal((0, true), (dialog.PlaceChoice.SelectedIndex, dialog.Choice.IsGoingOn));
        Assert.StartsWith("Ergebnis der früheren Suche", dialog.GoOnChoice.Content as string, StringComparison.Ordinal);
        dialog.Close();
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_lost_partition_and_deleted_files_come_back_on_the_page()
    {
        using var data = new TestData();
        var array = FixtureArray.Load("win-exfat");
        var image = ((SparseImage)array.Disks[0].Source!).Copy();
        var device = data.Connect("KARTE1", image);
        TableTests.UseWriter(() => data.Disks[0], image);
        await ExaminationService.RunAsync([device]);
        var window = Open();
        window.ShowDisk(DiskService.Known.Single().Id);
        Settle(window);
        Press(((DiskPage)window.CurrentPage!).OpenButton);
        var page = window.RescuePage;
        WaitUntil(window, () => page.Table.Items.Count > 0);
        Assert.Equal((false, true, true), (page.EnterButton.IsVisible, page.DeletedButton.IsVisible, page.SearchButton.IsEnabled));
        Assert.DoesNotContain("Zustand", page.Table.Headers);

        // deleted files: listed from the whole card, saved into their old folders
        Wait(window, page.SearchDeletedAsync());
        Assert.StartsWith("8 gelöschte Dateien gefunden", page.Message.Text, StringComparison.Ordinal);
        Assert.Equal((3, 8), (page.Toolbar.FilterIndex, page.Table.Items.Count));
        Assert.Contains("Zustand", page.Table.Headers);
        Assert.Contains("Alle gelöschten speichern nach …", TextsOf(window));
        Save(window, "rescue-deleted");
        var target = Path.Combine(data.Folder, "Gerettet");
        Directory.CreateDirectory(target);
        page.SaveTo(target);
        WaitUntil(window, () => page.Message.Text?.StartsWith("8 Dateien gespeichert", StringComparison.Ordinal) == true);
        foreach (var file in array.Files.Where(file => file.Volume == "deleted"))
        {
            Assert.Equal(file.Sha256, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(target, "karte - gelöschte Dateien", file.Name)))));
        }

        // "everything" is what is there, without the deleted ones
        page.Toolbar.FilterIndex = 0;
        Settle(window);
        page.SaveTo(target);
        WaitUntil(window, () => page.Message.Text?.StartsWith("3 Dateien gespeichert", StringComparison.Ordinal) == true);
        Assert.Equal(["WPSettings.dat", "bleibt auch.bin", "bleibt.txt"], Directory.GetFiles(Path.Combine(target, "karte"), "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // the partition: found, shown, entered into the table, taken out again
        Wait(window, page.SearchPartitionsAsync(isThorough: false));
        Assert.StartsWith("1 verlorene Partition gefunden", page.Message.Text, StringComparison.Ordinal);
        Assert.Equal((true, "verloren", true), (page.CurrentVolume!.IsLost, page.CurrentVolume.Label, page.EnterButton.IsVisible));
        Assert.Contains(page.Table.Items, entry => ((Core.FileSystems.FileEntry)entry).Name == "verloren.txt");
        Save(window, "rescue-lost");
        var plan = TableService.Plan([page.CurrentVolume]);
        Assert.Contains("„verloren“", Texts.Question(plan), StringComparison.Ordinal);
        Assert.Contains("noch kein Image", Texts.Question(plan), StringComparison.Ordinal);
        Wait(window, page.WriteAsync(plan));
        Assert.StartsWith("Die Partition steht wieder in der Tabelle", page.Message.Text, StringComparison.Ordinal);
        Assert.Equal(2, page.VolumeList.Count);
        Assert.False(page.EnterButton.IsVisible);

        window.ShowDisk(DiskService.Known.Single().Id);
        var disk = (DiskPage)window.CurrentPage!;
        Assert.False(disk.UndoButton.IsVisible);
        disk.ShowMetadata();
        Settle(window);
        Assert.True(disk.UndoButton.IsVisible);
        Assert.Contains("Von ThixRescue geändert", TextsOf(window));
        window.Close();
    }

    [AvaloniaFact]
    public async Task An_encrypted_disk_is_unlocked_mounted_and_saved_as_an_image_on_the_page()
    {
        using var data = new TestData();
        var array = FixtureArray.Load("bl-xts128");
        var other = FixtureArray.Load("many-files");
        await ExaminationService.RunAsync([data.Connect("BITLOCKER", array.Disks[0].Source!), data.Connect("ANDERE", other.Disks[0].Source!)]);
        MountService.SupportedForTests = true;
        Core.Infrastructure.ProcessRunner.ForTests = (_, _) => new Core.Infrastructure.ProcessResult(0, "", "");
        try
        {
            var window = Open();
            window.ShowRescue();
            var page = window.RescuePage;
            Wait(window, page.OpenAsync(RescueService.Sources().Single(source => source.Disk!.Serial == "BITLOCKER").Key));
            var card = page.Unlocking!;
            Assert.Equal((false, true, false, true), (page.MountButton.IsVisible, page.ImageButton.IsVisible, page.Message.IsVisible, card.FileButton.IsVisible));
            Assert.Contains(TextsOf(window), text => text.Contains(array.Reports["recoveryId"].Trim('{', '}'), StringComparison.OrdinalIgnoreCase));
            Assert.Contains("Verschlüsselt mit BitLocker (AES-XTS 128)", TextsOf(window));

            // wrong, and then right
            card.KeyBox.Text = "falsch";
            Press(card.OpenButton);
            WaitUntil(window, () => card.Problem is not null);
            Assert.Equal("Dieser Schlüssel passt nicht.", card.Problem);
            Save(window, "rescue-encrypted");
            card.KeyBox.Text = array.Reports["recovery"];
            Press(card.OpenButton);
            WaitUntil(window, () => page.Table.Items.Count > 0);
            Assert.Null(page.Unlocking);
            Assert.StartsWith("Der Schlüssel passt.", page.Message.Text, StringComparison.Ordinal);
            Assert.Contains(TextsOf(window), text => text.Contains("Entschlüsselt · NTFS", StringComparison.Ordinal)); // the line below the files
            Assert.Equal((true, true), (page.MountButton.IsVisible, page.ImageButton.IsVisible));

            // a drive of the system: the other disk is only opened when it is taken away
            Wait(window, page.MountAsync());
            Assert.StartsWith("Eingehängt als", page.Message.Text, StringComparison.Ordinal);
            var mounted = Assert.Single(MountService.Mounted);
            Assert.Equal($"{Texts.MountPath(mounted)} trennen", ((IconLabel)page.MountButton.Content!).Text);
            Save(window, "rescue-mounted");
            Wait(window, page.OpenAsync(RescueService.Sources().Single(source => source.Disk!.Serial == "ANDERE").Key));
            Assert.Contains("noch im System eingehängt", page.Message.Text, StringComparison.Ordinal);
            Assert.Equal("BITLOCKER", RescueService.Current!.Source.Disk!.Serial);
            Press(page.MountButton);
            WaitUntil(window, () => MountService.Mounted.Count == 0 && page.MountButton.IsEnabled);
            Assert.Equal("Als Laufwerk einhängen", ((IconLabel)page.MountButton.Content!).Text);

            // the volume as an image: without its encryption, and it opens again like a disk
            var target = Directory.CreateDirectory(Path.Combine(data.Folder, "Images")).FullName;
            page.SaveTo(target, isImage: true);
            WaitUntil(window, () => page.Message.Text?.StartsWith("Das Image ist gespeichert", StringComparison.Ordinal) == true);
            var image = Assert.Single(Directory.GetFiles(target, "*.img", SearchOption.AllDirectories));
            Assert.Equal(page.CurrentVolume!.Devices[0].Length, new FileInfo(image).Length);
            var run = Assert.Single(RescueService.Runs());
            Assert.Equal((true, 1L, new FileInfo(image).Length, ContentKind.Ntfs), (run.IsImage, run.Saved, run.Bytes, run.Kind));
            using (var stream = File.OpenRead(image))
            {
                var first = new byte[512];
                stream.ReadExactly(first);
                Assert.Equal("NTFS    ", System.Text.Encoding.ASCII.GetString(first, 3, 8));
            }

            window.Close();
        }
        finally
        {
            MountService.SupportedForTests = null;
        }
    }

    [AvaloniaFact]
    public async Task The_disks_of_machines_in_a_pool_without_its_log_are_saved_on_the_page()
    {
        using var data = new TestData();
        var array = FixtureArray.Load("zfs-everything");
        await ExaminationService.RunAsync([.. array.Disks.Select((disk, index) => data.Connect($"POOL{index}", disk.Source!))]);
        var window = Open();
        window.ShowRescue();
        var page = window.RescuePage;
        Wait(window, page.OpenAsync(RescueService.Sources()[0].Key));
        Wait(window, page.ChooseVolumeAsync(RescueService.Current!.Volumes.Single(volume => volume.Kind == ContentKind.Zfs)));
        WaitUntil(window, () => page.Table.Items.Count > 0);
        Assert.Equal((false, true, "VM-Festplatte speichern …"), (page.ImageButton.IsVisible, page.DisksButton.IsVisible, ((IconLabel)page.DisksButton.Content!).Text));
        Save(window, "rescue-machines");
        var target = Directory.CreateDirectory(Path.Combine(data.Folder, "Images")).FullName;
        page.SaveTo(target, isImage: true, isDisk: true);
        WaitUntil(window, () => page.Message.Text?.StartsWith("Das Image ist gespeichert", StringComparison.Ordinal) == true);
        Assert.Equal("vm.img", Path.GetFileName(Assert.Single(Directory.GetFiles(target))));

        // a volume that fills its disk has the button for the volume only
        Wait(window, page.ChooseVolumeAsync(RescueService.Current!.Volumes.Single(volume => volume.Name == "vm")));
        Assert.Equal((true, false), (page.ImageButton.IsVisible, page.DisksButton.IsVisible));
        window.Close();
    }

    [AvaloniaFact]
    public void The_report_tells_the_disks_the_arrays_and_what_was_saved_and_becomes_a_pdf()
    {
        using var data = new TestData();
        SampleData.Create();
        DiskService.ListForTests = () => SampleData.Connected;
        DiskService.Refresh();
        var window = Open();
        window.ShowReport();
        Settle(window);
        var page = Assert.IsType<ReportPage>(window.CurrentPage);
        Assert.True(page.PageCount > 1, $"{page.PageCount} pages");
        page.TitleBox.Text = "NAS von Familie Berger, Auftrag 17";
        page.NotesBox.Text = "Platte 3 klackert.\n漢字 and 😀 have their own fonts.\n" + string.Join(" ", Enumerable.Repeat("Ein langer Satz, der umbrochen werden muss.", 40));
        page.Keep();
        Settle(window);
        Save(window, "report");

        // everything a person wants to know stands in it, also what is missing
        using var pages = Reports.ReportSheet.Create(ReportService.Create());
        foreach (var disk in DiskService.Known)
        {
            Assert.Contains(disk.Serial, pages.Texts);
        }

        // whatever font this system has: a serial number of twenty characters stays in one piece, and so does a date
        var known = DiskService.Known[0];
        using (var long20 = Reports.ReportSheet.Create(ReportService.Create() with { Disks = [known with { Serial = "WD-WMC7K1AB23CDEF456" }] }))
        {
            Assert.Contains("WD-WMC7K1AB23CDEF456", long20.CellLines);
        }

        Assert.Contains("NAS von Familie Berger, Auftrag 17", pages.Texts);
        Assert.Contains(pages.Texts, text => text.StartsWith("Platte 3 klackert.", StringComparison.Ordinal));
        Assert.DoesNotContain("fehlt", pages.Texts);
        var report = ReportService.Create();
        using (var without = Reports.ReportSheet.Create(report with { Arrays = [report.Arrays[0] with { Members = [.. report.Arrays[0].Members.Where(member => member.Place != 1)] }] }))
        {
            Assert.Contains("fehlt", without.Texts);
        }

        Assert.Contains("A · Platz 3", pages.Texts);
        Assert.Contains("Veraltet, Metadaten auf der Platte", pages.Texts);
        Assert.Contains("12.408 Dateien gespeichert, 612 GB", pages.Texts);
        Assert.Contains(pages.Texts, text => text.StartsWith("48.210 Dateien gespeichert, 3,9 TB, 1.204 waren schon da, 17 davon nur teilweise lesbar, 2 nicht lesbar", StringComparison.Ordinal));
        Assert.Contains(pages.Texts, text => text.EndsWith("ThixRescue hat die Platten nur gelesen und auf keine geschrieben.", StringComparison.Ordinal));
        for (var number = 0; ShotFolder is not null && number < pages.Count; number++)
        {
            pages.Picture(number, 1.5f).Save(Path.Combine(ShotFolder, $"report-page-{number + 1}.png"));
        }

        window.GetLogicalDescendants().OfType<Button>().Single(button => button.Content is IconLabel { Text: "PDF öffnen und drucken" }).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Settle(window);
        var file = Assert.Single(data.Opened);
        Assert.StartsWith("%PDF", File.ReadAllText(file), StringComparison.Ordinal);
        Assert.False(page.Message.IsVisible);

        // what was written stays for the next time
        Assert.Equal("NAS von Familie Berger, Auftrag 17", SettingsService.Get().ReportTitle);
        window.ShowDisks();
        window.ShowReport();
        Assert.StartsWith("Platte 3 klackert.", page.NotesBox.Text, StringComparison.Ordinal);
        window.Close();
    }

    private static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public void Connecting_safely_is_a_switch_that_says_what_it_did()
    {
        using var data = new TestData();
        if (OperatingSystem.IsMacOS())
        {
            return; // there the switch belongs to the disk arbitration of the real system
        }

        var window = Open();
        var page = window.DisksPage;
        Assert.False(page.SafeCheck.IsChecked);
        page.SafeCheck.IsChecked = true;
        Settle(window);
        Assert.Equal(new SafeAttachService.State(3, false), data.SafeAttach);
        Assert.Contains("nicht eingehängt", page.Message.Text, StringComparison.Ordinal);

        SafeAttachService.ApplyForTests = _ => false; // the question of Windows declined
        page.SafeCheck.IsChecked = false;
        Settle(window);
        Assert.True(page.SafeCheck.IsChecked);
        window.Close();
    }

    [AvaloniaFact]
    public async Task A_disk_Windows_holds_back_shows_a_lock_and_is_released_only_when_asked()
    {
        using var data = new TestData();
        var held = data.Connect("SN-1", new byte[1 << 20]);
        data.Disks[0] = held = held with { IsHeldBack = true };
        var free = data.Connect("SN-2", new byte[1 << 20]);
        await ExaminationService.RunAsync([free]);
        data.Disconnect(free);
        DiskService.Refresh();
        var window = Open();
        var page = window.DisksPage;
        Assert.Contains("Platte 1", TextsOf(window));
        Assert.Contains("Steckplatz 1", TextsOf(window));
        Assert.Contains("Nicht angeschlossen", TextsOf(window)); // the heading of the disks that are away
        Assert.True(page.GuardButton is { IsVisible: true, IsEnabled: false });
        Save(window, "disks-held-back");

        // a click on the heading folds them
        var away = page.Table.Items.OfType<TableGroup>().Single(group => group.Title == "Nicht angeschlossen");
        page.Table.Select([away]);
        Settle(window);
        Assert.True(SettingsService.Get().HidesRemembered);
        Assert.DoesNotContain(page.Table.Items, row => row is DiskEntry { IsConnected: false });

        page.Table.Select([page.Table.Items.OfType<DiskEntry>().Single()]);
        Settle(window);
        Assert.True(page.GuardButton.IsEnabled);
        if (!OperatingSystem.IsLinux()) // with a wider font the button shows only its symbol
        {
            Assert.Contains("Schreibschutz aufheben …", TextsOf(window));
        }

        Wait(window, page.SetGuardAsync([held], isHeldBack: false));
        Assert.Equal([(held.Id, false)], data.Guarded);
        Assert.StartsWith("Schreibschutz von 1 Platte aufgehoben", page.Message.Text, StringComparison.Ordinal);
        if (!OperatingSystem.IsLinux())
        {
            Assert.Contains("Schreibschutz setzen", TextsOf(window));
        }

        Assert.Contains("Platte 1 · Steckplatz 1 · Testplatte · SN-1", Texts.ReleaseQuestion([held]), StringComparison.Ordinal);

        // not while disks are read: a dock that is reset loses every disk in it
        using var hold = new ManualResetEventSlim();
        data.BeforeRead = (_, _) => hold.Wait(TimeSpan.FromSeconds(20));
        var running = ExaminationService.RunAsync([DiskService.Connected[0]]);
        WaitUntil(window, () => ExaminationService.IsBusy);
        await Assert.ThrowsAsync<BusinessException>(() => GuardService.SetAsync([DiskService.Connected[0]], isHeldBack: true));
        hold.Set();
        await running;
        Assert.Single(data.Guarded);
        window.Close();
    }

    [AvaloniaFact]
    public void Every_page_renders_in_light_and_dark_and_the_keys_switch_the_sections()
    {
        using var data = new TestData();
        SampleData.Create();
        DiskService.ListForTests = () => SampleData.Connected;
        DiskService.Refresh();
        foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
        {
            Application.Current!.RequestedThemeVariant = theme;
            var window = Open();
            Assert.IsType<DisksPage>(window.CurrentPage);
            Assert.Equal("8 Platten angeschlossen, 6 gemerkt", window.StatusLine);
            foreach (var (key, page, name) in new (PhysicalKey Key, Type Page, string Name)[]
                     {
                         (PhysicalKey.Digit2, typeof(ArraysPage), "arrays"), (PhysicalKey.Digit3, typeof(RescuePage), "rescue"), (PhysicalKey.Digit4, typeof(ImagesPage), "images"), (PhysicalKey.Digit5, typeof(ReportPage), "report"), (PhysicalKey.Comma, typeof(SettingsPage), "settings"), (PhysicalKey.Digit1, typeof(DisksPage), "disks"),
                     })
            {
                window.KeyPressQwerty(key, CommandModifier);
                Settle(window, waitLonger: true);
                Assert.IsType(page, window.CurrentPage);
                Save(window, $"{name}-{theme}");
            }

            Assert.Equal(14, window.DisksPage.Table.Items.OfType<DiskEntry>().Count());
            Assert.Equal(["Angeschlossen", "Nicht angeschlossen"], window.DisksPage.Table.Items.OfType<TableGroup>().Select(group => group.Title));
            Assert.Equal(4, window.ArraysPage.List.ItemCount);
            window.KeyPressQwerty(PhysicalKey.B, CommandModifier);
            Settle(window);
            Assert.True(window.IsSidebarCollapsed);
            window.KeyPressQwerty(PhysicalKey.B, CommandModifier);
            window.Close();
        }

        Application.Current!.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Default;
    }

    [AvaloniaFact]
    public void The_snapshot_draws_every_window_in_light_and_dark_at_its_natural_size()
    {
        using var data = new TestData();
        var folder = Path.Combine(data.Folder, "snapshot");
        var report = Snapshot.Render(folder);

        // Every picture is written – only the setup assistant is left out where it does not exist (macOS).
        Assert.Equal(Snapshot.FileNames.Order(), report.Written.Concat(report.Skipped.Select(skipped => skipped.File)).Order());
        Assert.All(report.Skipped, skipped => Assert.StartsWith("setup-", skipped.File));
        if (OperatingSystem.IsWindows())
        {
            Assert.Empty(report.Skipped);
        }

        foreach (var name in report.Written)
        {
            Assert.True(new FileInfo(Path.Combine(folder, name)).Length > 0, name);
        }

        // 1x, the size the windows have on screen
        Assert.Equal((1180, 820), PictureSize(folder, "main-disks-dark.png"));
        Assert.Contains("main-arrays-light.png", report.Written);
        Assert.Contains("main-images-light.png", report.Written);
        Assert.Contains("main-rescue-light.png", report.Written);
        Assert.Contains("main-array-build-dark.png", report.Written);
        Assert.Equal((64, 64), PictureSize(folder, "tray-icon-windows.png"));

        // Clock, version and computer name run and read as before.
        Assert.Null(AppClock.Pinned);
        Assert.NotEqual(Snapshot.Version, AppInfo.Version);
    }

    [AvaloniaFact]
    public void The_word_mark_reads_ThixRescue_in_the_title_bar_on_About_and_in_the_setup()
    {
        // "Thix" and the name in the accent: one word mark everywhere (no name of another app left over from a template)
        using var data = new TestData();
        var window = Open();
        Assert.Equal(["ThixRescue"], WordMarks(window));
        window.ShowAbout();
        Settle(window);
        Assert.Equal(["ThixRescue", "ThixRescue"], WordMarks(window));
        window.Close();

        if (OperatingSystem.IsWindows())
        {
            var setup = Setup.ThixRescueSetup.Create(false, false, AppInfo.Version, @"C:\Users\Anna\AppData\Local\Programs\ThixRescue", _ => Task.CompletedTask);
            setup.Show();
            Settle(setup);
            Assert.Equal(["ThixRescue"], WordMarks(setup));
            setup.Close();
        }
    }

    [AvaloniaFact]
    public void The_version_reads_the_same_everywhere()
    {
        using var data = new TestData();
        var expected = MatVersion.Format(AppInfo.Version, AppInfo.Channel);
        Assert.Matches(@"^Version \S+ · (release|nightly|local)$", expected);

        // SETUP-07: at the foot of the menu (it opens About), in About and in the footer of the setup.
        var window = Open();
        Assert.Equal(expected, window.Sidebar.VersionText);
        window.VersionButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Settle(window);
        Assert.Equal(expected, Assert.IsType<AboutPage>(window.CurrentPage).VersionText.Text);
        window.Close();

        if (OperatingSystem.IsWindows())
        {
            foreach (var (uninstall, update) in new[] { (false, false), (false, true), (true, false) })
            {
                var setup = Setup.ThixRescueSetup.Create(uninstall, update, AppInfo.Version, @"C:\Users\Anna\AppData\Local\Programs\ThixRescue", _ => Task.CompletedTask);
                Assert.Equal(expected, setup.VersionText.Text);
            }
        }
    }

    [AvaloniaFact]
    public void Anwendung_ins_Tray_minimieren_turned_off_takes_the_tray_icon_away_and_closing_ends_ThixRescue()
    {
        using var data = new TestData();
        var icon = new Avalonia.Controls.TrayIcon();
        Avalonia.Controls.TrayIcon.SetIcons(Application.Current!, [icon]);
        var window = Open();
        var exits = 0;
        window.ExitRequested += (_, _) => exits++;
        try
        {
            // off by default (an ordinary program): no icon, the X ends ThixRescue instead of hiding into a tray that is not there
            Assert.False(SettingsService.Get().MinimizeToTray);
            TrayBehavior.ApplyTrayIcon();
            Assert.False(icon.IsVisible);
            window.Close();
            Settle(window);
            Assert.Equal(1, exits);
            Assert.True(window.IsVisible);

            // turned on in Einstellungen › Allgemein: the icon is there, the X only hides
            window.ShowSettings();
            Settle(window);
            var page = window.SettingsPage;
            Assert.False(page.TraySwitch.IsChecked);
            Assert.Contains("Schließen beendet ThixRescue", page.TrayRow.Description);
            page.TraySwitch.IsChecked = true;
            Settle(window);
            Assert.True(SettingsService.Get().MinimizeToTray);
            TrayBehavior.ApplyTrayIcon();
            Assert.True(icon.IsVisible);
            window.CloseToTrayOrExit();
            Settle(window);
            Assert.False(window.IsVisible);
            Assert.Equal(1, exits);

            // off again: the icon goes, the X ends ThixRescue
            window.ShowFromTray();
            Settle(window);
            page.TraySwitch.IsChecked = false;
            Settle(window);
            Assert.False(SettingsService.Get().MinimizeToTray);
            TrayBehavior.ApplyTrayIcon();
            Assert.False(icon.IsVisible);
            window.Close();
            Settle(window);
            Assert.Equal(2, exits);
            Assert.True(window.IsVisible);
        }
        finally
        {
            Avalonia.Controls.TrayIcon.SetIcons(Application.Current!, []);
            icon.Dispose();
            window.IsExiting = true;
            window.Close();
        }
    }

    [AvaloniaFact]
    public void The_tray_menu_has_the_order_of_every_tray()
    {
        using var data = new TestData();
        using var tray = new Tray.TrayIcon(App.Instance);
        var roles = tray.Menu.Build().Select(entry => entry.Role).ToList();

        // TRAY-01: name and version, the state, Open, ThixRescue's own items, Settings and the log folder, Quit last; no Uninstall.
        Assert.Equal(
            [MatTrayRole.Title, MatTrayRole.State, MatTrayRole.Separator, MatTrayRole.Open, MatTrayRole.Separator],
            roles.Take(5));
        Assert.Equal([MatTrayRole.Settings, MatTrayRole.LogFolder, MatTrayRole.Separator, MatTrayRole.Quit], roles.TakeLast(4));
        var entries = tray.Menu.Build();
        Assert.Equal($"ThixRescue {AppInfo.Version}", entries[0].Text);
        Assert.Equal("ThixRescue öffnen", entries[3].Text);
        Assert.Equal(["Platten", "Verbünde", "Retten", "Sichern"], entries.Where(entry => entry.Role == MatTrayRole.Own).Select(entry => entry.Text));
        Assert.Equal(MatState.Running, Tray.TrayIcon.State);
        Assert.Equal("Beenden", entries[^1].Text);

        // An update waiting adds "Update installieren …" before the separator above Quit.
        tray.SetUpdateAvailable(true);
        Assert.Equal(MatTrayRole.InstallUpdate, tray.Menu.Build()[^3].Role);
    }

    [Fact]
    public void No_window_writes_a_colour_of_its_own()
    {
        // DESK-02: every colour of the chrome comes from MatDesktop's theme; the one value ThixRescue gives is its accent (App.Accent).
        var source = Path.Combine(Repository.Root, "src", "ThixRescue");
        var files = Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories)
            .Where(file => file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".axaml", StringComparison.Ordinal))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}MatDesktop{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        files = files.Where(file => Path.GetFileName(file) != "Paper.cs"); // the labels are paper: white with black ink in the dark mode, too
        var literal = new System.Text.RegularExpressions.Regex(@"#[0-9A-Fa-f]{6}\b|#[0-9A-Fa-f]{8}\b|\bColor\.(Parse|FromRgb|FromArgb)|\bColors\.\w+|\bBrushes\.\w+");
        var findings = files
            .SelectMany(file => File.ReadAllLines(file).Select((line, index) => (file, line, index)))
            .Where(item => literal.IsMatch(item.line) && !item.line.Contains("public const string Accent", StringComparison.Ordinal))
            .Select(item => $"{Path.GetRelativePath(source, item.file)}:{item.index + 1}: {item.line.Trim()}")
            .ToList();
        Assert.Empty(findings);
    }

    [Fact]
    public void The_copy_of_MatDesktop_is_unchanged()
    {
        // MatDesktop is copied from MatDesign (node tools/matdesktop-copy.js src/ThixRescue there) and never edited here: every
        // file matches the hash its manifest names.
        var folder = Path.Combine(Repository.Root, "src", "ThixRescue", "MatDesktop");
        var lines = File.ReadAllLines(Path.Combine(folder, "matdesktop.version"));
        Assert.StartsWith("MatDesktop ", lines[0]);
        foreach (var line in lines.Skip(1).Where(line => line.Length > 0))
        {
            var (hash, file) = (line[..64], line[66..]);
            var text = File.ReadAllText(Path.Combine(folder, file)).Replace("\r\n", "\n", StringComparison.Ordinal);
            var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
            Assert.True(hash == actual, $"MatDesktop/{file} was changed: copy it again from MatDesign instead of editing it");
        }
    }

    [AvaloniaFact]
    public void The_window_starts_where_it_was_and_centred_in_its_default_size_when_that_is_off_the_screens()
    {
        using var data = new TestData();
        var probe = new MainWindow();
        var screen = probe.ScreenAreas().Single(area => area.IsPrimary);
        probe.Close();

        // on the screen: where it was, and a move, a resize and maximising are remembered
        SettingsService.Remember(settings => settings with { WindowX = screen.X + 30, WindowY = screen.Y + 20, WindowWidth = 900, WindowHeight = 600 });
        var window = new MainWindow();
        window.ShowFromTray();
        Settle(window);
        Assert.Equal(new PixelPoint(screen.X + 30, screen.Y + 20), window.Position);
        Assert.Equal((900d, 600d), (window.Width, window.Height));

        window.Position = new PixelPoint(screen.X + 50, screen.Y + 40);
        window.Width = 1000;
        Settle(window);
        window.CapturePlacement();
        window.WindowState = WindowState.Maximized;
        Settle(window);
        window.CapturePlacement();
        var saved = SettingsService.Get();
        Assert.Equal((screen.X + 50, screen.Y + 40, 1000d, 600d, "Maximized"), (saved.WindowX, saved.WindowY, saved.WindowWidth, saved.WindowHeight, saved.WindowMode));
        window.Close();

        // on a screen that is gone: maximised again, its normal bounds the default size centred on the primary screen
        SettingsService.Remember(settings => settings with { WindowX = screen.Right + 4000, WindowY = screen.Y, WindowWidth = 2400, WindowHeight = 1500 });
        var again = new MainWindow();
        var defaults = new AppSettings();
        var height = Math.Min(defaults.WindowHeight, screen.Height / screen.Scaling);
        Assert.Equal(WindowState.Maximized, again.WindowState);
        Assert.Equal((defaults.WindowWidth, height), (again.Width, again.Height));
        Assert.True(MatWindowPlacement.IsVisible(again.Position.X, again.Position.Y, again.Width, again.Height, [screen]));

        // normal and off the screens: centred in the default size
        SettingsService.Remember(settings => settings with { WindowMode = "Normal" });
        var normal = new MainWindow();
        Assert.Equal(WindowState.Normal, normal.WindowState);
        Assert.Equal((defaults.WindowWidth, height), (normal.Width, normal.Height));
        Assert.Equal(screen.X + ((screen.Width - (int)Math.Round(defaults.WindowWidth * screen.Scaling)) / 2), normal.Position.X);
        again.Close();
        normal.Close();
    }

    /// <summary>The texts of the word marks of a window: text blocks whose first run is "Thix".</summary>
    private static List<string> WordMarks(Window window) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<TextBlock>()
            .Where(text => text.Inlines?.OfType<Avalonia.Controls.Documents.Run>().FirstOrDefault()?.Text == "Thix")
            .Select(text => string.Concat(text.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text)))
            .ToList();

    /// <summary>Every text a person reads in the window.</summary>
    private static List<string> TextsOf(Window window) => [.. Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<TextBlock>().Where(IsShown).Select(text => text.Text ?? "")];

    private static string? FieldError(Control root, string field) =>
        Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(root).OfType<MatFormField>()
            .First(candidate => FormErrors.GetField(candidate) == field).Error;

    private static (int Width, int Height) PictureSize(string folder, string name)
    {
        using var codec = SkiaSharp.SKCodec.Create(Path.Combine(folder, name));
        return (codec.Info.Width, codec.Info.Height);
    }

    private static RawInputModifiers CommandModifier => OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    private static MainWindow Open(double width = 1180, double height = 820)
    {
        SettingsService.Remember(settings => settings with { WindowWidth = width, WindowHeight = height });
        var window = new MainWindow { Width = width, Height = height };
        window.ShowFromTray();
        window.Width = width;
        window.Height = height;
        Settle(window);
        return window;
    }

    /// <summary>Waits for a task of the UI thread while the dispatcher runs (its continuations come back here), at most a minute.</summary>
    private static void Wait(Window window, Task task)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromMinutes(1))
        {
            Settle(window);
        }

        task.GetAwaiter().GetResult();
        Settle(window);
    }

    /// <summary>Runs the dispatcher until the condition holds (background work), at most half a minute.</summary>
    private static void WaitUntil(Window window, Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(30))
        {
            Settle(window);
        }
    }

    private static void Settle(Window window, bool waitLonger = false)
    {
        for (var round = 0; round < (waitLonger ? 30 : 8); round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(waitLonger ? 30 : 15);
        }

        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    /// <summary>The control and every logical parent are visible (IsEffectivelyVisible lags behind for a control that was never laid out).</summary>
    private static bool IsShown(Control control) =>
        control.IsVisible && control.GetLogicalAncestors().OfType<Control>().All(parent => parent.IsVisible);

    private static void Save(Window window, string name)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (ShotFolder is null)
        {
            return;
        }

        Directory.CreateDirectory(ShotFolder);
        frame.Save(Path.Combine(ShotFolder, $"{name}.png"));
    }
}
