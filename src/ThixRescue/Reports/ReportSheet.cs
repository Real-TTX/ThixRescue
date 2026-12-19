using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Business;
using ThixRescue.Core.Models;

namespace ThixRescue.Reports;

/// <summary>The report of a rescue in words, on paper.</summary>
public static class ReportSheet
{
    public static string Title => T("Bericht zur Datenrettung", "Data recovery report");

    public static PaperPages Create(RescueReport report)
    {
        var pages = new PaperPages();
        var created = Date(report.Created);
        pages.Text(Title, PaperStyle.Title, 2);
        if (report.Title.Length > 0)
        {
            pages.Text(report.Title, PaperStyle.Heading, 2);
        }

        pages.Text(F("Erstellt am {0} mit ThixRescue {1}", "Created on {0} with ThixRescue {1}", created, AppInfo.Version), PaperStyle.Small, 10);
        pages.Text(Summary(report), PaperStyle.Body, 2);
        AddDisks(pages, report);
        AddArrays(pages, report);
        AddImages(pages, report);
        AddRuns(pages, report);
        AddChanges(pages, report);
        if (report.Notes.Length > 0)
        {
            pages.Heading(T("Notizen", "Notes"));
            pages.Text(report.Notes, PaperStyle.Body);
        }

        pages.Foot(report.Title.Length > 0 ? $"{report.Title} · {created}" : created);
        return pages;
    }

    public static void Save(RescueReport report, string path)
    {
        ArrayService.EnsureNoSource(path);
        using var pages = Create(report);
        using var stream = File.Create(path);
        pages.Write(stream, Title);
    }

    private static string Date(DateTimeOffset moment) => moment.ToLocalTime().ToString(IsGerman ? "dd.MM.yyyy, HH:mm" : "MMM d, yyyy, h:mm tt", Culture);

    private static string Summary(RescueReport report)
    {
        var known = string.Join(", ", Texts.Disks(report.Disks.Count), Texts.Arrays(report.Arrays.Count), Texts.Count(report.Images.Count, T("Image", "image"), T("Images", "images")));
        var written = report.Changes.Count == 0 ? T("ThixRescue hat die Platten nur gelesen und auf keine geschrieben.", "ThixRescue has only read the disks and written to none of them.")
            : F("ThixRescue hat die Platten nur gelesen, bis auf {0} an Partitionstabellen, die unten stehen.", "ThixRescue has only read the disks, except for {0} to partition tables, listed below.",
                Texts.Count(report.Changes.Count, T("Änderung", "change"), T("Änderungen", "changes")));
        return $"{known}. {written}";
    }

    // ---- Disks --------------------------------------------------------------------------------------------------------------------------

    private static void AddDisks(PaperPages pages, RescueReport report)
    {
        pages.Heading(T("Platten", "Disks"));
        if (report.Disks.Count == 0)
        {
            pages.Text(T("Noch keine Platte untersucht.", "No disk was examined yet."), PaperStyle.Body);
            return;
        }

        (FoundArray Array, ArrayMember Member)? PlaceOf(KnownDisk disk) =>
            report.Arrays.SelectMany(array => array.Members.Where(member => member.DiskId == disk.Id).Select(member => ((FoundArray, ArrayMember)?)(array, member))).FirstOrDefault();
        var rows = report.Disks.Select(disk => (Disk: disk, Place: PlaceOf(disk))).OrderBy(row => row.Place is null).ThenBy(row => row.Place?.Array.Letter, StringComparer.Ordinal).ThenBy(row => row.Place?.Member.Place);
        pages.Table(
            [
                new(T("Platte", "Disk"), 2.4f), new(T("Seriennummer", "Serial number"), 2, PaperStyle.Mono), new(T("Größe", "Size"), 0.9f), new(T("Verbund", "Array"), 1.1f), new(T("Zustand", "Health"), 2.6f),
            ],
            rows.Select(row => (IReadOnlyList<string>)[row.Disk.Model, row.Disk.Serial, Texts.DiskSize(row.Disk.Size), row.Place is { } place ? Texts.Place(place.Array, place.Member) : "–", Health(row.Disk)]));
    }

    /// <summary>"Schlecht: 148 Sektoren unlesbar, 21.452 Betriebsstunden".</summary>
    private static string Health(KnownDisk disk)
    {
        var health = disk.Health;
        var reasons = new[]
        {
            health.PredictsFailure ? T("sagt den eigenen Ausfall voraus", "predicts its own failure") : "",
            health.ReallocatedSectors > 0 ? F("{0} Sektoren ersetzt", "{0} sectors replaced", Ui.FormatCount(health.ReallocatedSectors.Value)) : "",
            (health.PendingSectors ?? 0) + (health.UncorrectableSectors ?? 0) is > 0 and var waiting ? F("{0} Sektoren unlesbar", "{0} sectors unreadable", Ui.FormatCount(waiting)) : "",
            disk.UnreadableSamples > 0 ? F("beim Untersuchen {0} nicht lesbar", "{0} unreadable when examined", Texts.Count(disk.UnreadableSamples, T("Stelle", "place"), T("Stellen", "places"))) : "",
            health.PowerOnHours is { } hours ? F("{0} Betriebsstunden", "{0} hours in use", Ui.FormatCount(hours)) : "",
        }.Where(reason => reason.Length > 0).ToList();
        return reasons.Count == 0 ? Texts.Health(disk.Verdict) : $"{Texts.Health(disk.Verdict)}: {string.Join(", ", reasons)}";
    }

    // ---- Arrays -------------------------------------------------------------------------------------------------------------------------

    private static void AddArrays(PaperPages pages, RescueReport report)
    {
        if (report.Arrays.Count == 0)
        {
            return;
        }

        pages.Heading(T("Verbünde", "Arrays"));
        foreach (var array in report.Arrays)
        {
            pages.Need(110);
            pages.Text(string.Join(" · ", new[] { Texts.ArrayName(array), Texts.Level(array), Texts.ArrayLine(array) }.Where(part => part.Length > 0)), PaperStyle.Strong, 1);
            var build = report.Builds.TryGetValue(array.Letter, out var known) ? F(" Aufbau: {0}.", " Build: {0}.", Texts.Build(known)) : "";
            pages.Text($"{Texts.State(array).Text}. {Texts.Evidence(array)}.{build}", PaperStyle.Body);
            pages.Table([new(T("Platz", "Slot"), 0.6f), new(T("Platte", "Disk"), 2.4f), new(T("Seriennummer", "Serial number"), 2, PaperStyle.Mono), new(T("Grundlage", "Evidence"), 2.8f)], Members(array, report));
            pages.Space(6);
        }
    }

    private static IEnumerable<IReadOnlyList<string>> Members(FoundArray array, RescueReport report)
    {
        // the metadata tells the places, or the build that was searched
        var order = report.Builds.GetValueOrDefault(array.Letter)?.Disks.ToList();
        var rows = array.Members.Select(member =>
        {
            var place = member.Place >= 0 ? member.Place : order?.IndexOf(member.DiskId) ?? -1;
            var disk = report.Disks.FirstOrDefault(disk => disk.Id == member.DiskId);
            var evidence = string.Join(", ", new[] { Texts.Role(member), Texts.Evidence(member) }.Where(part => part.Length > 0));
            return (Place: place, Row: (IReadOnlyList<string>)[place >= 0 ? $"{place + 1}" : "?", disk?.Model ?? "", disk?.Serial ?? "", evidence]);
        }).ToList();
        if (rows.TrueForAll(row => row.Place >= 0))
        {
            rows.AddRange(Enumerable.Range(0, array.Places).Except(rows.Select(row => row.Place)).ToList().Select(place => (place, (IReadOnlyList<string>)[$"{place + 1}", T("fehlt", "missing"), "", ""])));
        }

        return rows.OrderBy(row => row.Place < 0).ThenBy(row => row.Place).Select(row => row.Row);
    }

    // ---- What was done ------------------------------------------------------------------------------------------------------------------

    private static void AddImages(PaperPages pages, RescueReport report)
    {
        if (report.Images.Count == 0)
        {
            return;
        }

        pages.Heading(T("Images", "Images"));
        pages.Table([new(T("Platte", "Disk"), 2.2f), new(T("Datei", "File"), 3.2f), new(T("Stand", "State"), 1.8f), new(T("Begonnen", "Started"), 1.4f)],
            report.Images.Select(image => (IReadOnlyList<string>)[$"{image.Model}\n{image.Serial}", image.Path, Texts.ImageState(image).Text, Date(image.Created)]));
    }

    private static void AddRuns(PaperPages pages, RescueReport report)
    {
        pages.Heading(T("Gerettet", "Rescued"));
        if (report.Runs.Count == 0)
        {
            pages.Text(T("Es wurden noch keine Dateien gespeichert.", "No files were saved yet."), PaperStyle.Body);
            return;
        }

        pages.Table([new(T("Wann", "When"), 1.4f), new(T("Laufwerk", "Volume"), 1.8f), new(T("Nach", "To"), 2.4f), new(T("Ergebnis", "Result"), 3)],
            report.Runs.Select(run => (IReadOnlyList<string>)[Date(run.Finished), run.Kind == ContentKind.Unknown ? run.Volume : $"{run.Volume} ({Texts.Content(run.Kind)})", run.Target, Result(run)]));
    }

    private static string Result(RescueRun run)
    {
        var files = Texts.Count((int)Math.Min(int.MaxValue, run.Saved + run.Damaged + run.Doubtful), T("Datei", "file"), T("Dateien", "files"));
        var parts = new[]
        {
            run.IsImage ? F("Das ganze Laufwerk als Image, {0}", "The whole volume as an image, {0}", Texts.DiskSize(run.Bytes)) : F("{0} gespeichert, {1}", "{0} saved, {1}", files, Texts.DiskSize(run.Bytes)),
            run.AlreadyThere > 0 ? F("{0} waren schon da", "{0} were there already", Ui.FormatCount(run.AlreadyThere)) : "",
            run.Damaged == 0 ? "" : run.IsImage ? T("mit unlesbaren Stellen", "with unreadable places") : F("{0} davon nur teilweise lesbar", "{0} of them only partly readable", Ui.FormatCount(run.Damaged)),
            run.Doubtful > 0 ? F("{0} gelöschte davon zu prüfen", "{0} deleted ones of them to be checked", Ui.FormatCount(run.Doubtful)) : "",
            run.Failed > 0 ? F("{0} nicht lesbar", "{0} unreadable", Ui.FormatCount(run.Failed)) : "",
            run.IsStopped ? T("vorzeitig beendet", "ended early") : "",
        };
        return string.Join(", ", parts.Where(part => part.Length > 0));
    }

    private static void AddChanges(PaperPages pages, RescueReport report)
    {
        if (report.Changes.Count == 0)
        {
            return;
        }

        pages.Heading(T("Änderungen an Platten", "Changes to disks"));
        pages.Text(T("Geändert wurde nur die Partitionstabelle. Die alten Sektoren sind aufgehoben, ThixRescue kann sie zurückschreiben.", "Only the partition table was changed. The old sectors are kept, ThixRescue can write them back."), PaperStyle.Body);
        pages.Table([new(T("Wann", "When"), 1.4f), new(T("Platte", "Disk"), 2.2f), new(T("Eingetragen", "Entered"), 3.2f), new(T("Stand", "State"), 1.6f)],
            report.Changes.Select(change => (IReadOnlyList<string>)
            [
                Date(change.Written), $"{change.Model}\n{change.Serial}",
                string.Join("\n", change.Entries.Select(entry => string.Join(", ", new[] { entry.Name, Texts.Content(entry.Kind), Texts.DiskSize(entry.Length) }.Where(part => part.Length > 0)))),
                change.IsUndone ? T("Rückgängig gemacht", "Undone") : T("Gilt", "In force"),
            ]));
    }
}
