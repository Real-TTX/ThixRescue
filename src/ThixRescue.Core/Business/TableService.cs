using System.Text.Json;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Reading;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Business;

/// <summary>Found partitions that are to stand in the table of their disk again, checked and ready to be written.</summary>
/// <param name="HasImage">There is a finished image of the disk: whatever happens, nothing is lost.</param>
public sealed record TablePlan(DiskEntry Disk, IReadOnlyList<Volume> Partitions, PartitionStyle Style, bool HasImage);

/// <summary>A table that was written, with the sectors from before.</summary>
public sealed record TableBackup
{
    public Guid DiskId { get; init; }

    public string Model { get; init; } = "";

    public string Serial { get; init; } = "";

    public long Size { get; init; }

    public DateTimeOffset Written { get; init; }

    /// <summary>The partitions that were entered.</summary>
    public IReadOnlyList<TableEntry> Entries { get; init; } = [];

    public IReadOnlyList<TableArea> Areas { get; init; } = [];

    public bool IsUndone { get; init; }

    internal string Path { get; init; } = "";
}

/// <summary>
/// Enters found partitions into the table of their disk. This is the only thing ThixRescue ever writes to a disk: after a question, in a process of its own
/// (<see cref="TableWriterHost"/>), with the old sectors in a file first, and with a way back. Never on the member of an array, the disk of the system or an image.
/// </summary>
public static class TableService
{
    private static readonly SemaphoreSlim Writing = new(1, 1);

    /// <summary>Tests: the other end of the pipe instead of a process with administrator rights.</summary>
    internal static Func<Stream>? ConnectForTests { get; set; }

    public static bool IsBusy => Writing.CurrentCount == 0;

    /// <summary>Whether entering makes sense at all: the partition is in no table, and lies on a disk.</summary>
    public static bool CanEnter(Volume volume) => volume is { IsLost: true, IsSizeGuessed: false, Container.DiskId: not null } && TableBuilder.CanEnter(volume.Kind);

    /// <summary>Checks whether the partitions can be entered.</summary>
    /// <exception cref="BusinessException">Why not.</exception>
    public static TablePlan Plan(IReadOnlyList<Volume> partitions)
    {
        AccessPolicy.EnsureReadingAllowed();
        var container = partitions.Count > 0 && partitions.All(CanEnter) && partitions.All(partition => partition.Container == partitions[0].Container) ? partitions[0].Container!
            : throw new BusinessException(T("Nur gefundene Partitionen einer Platte lassen sich eintragen.", "Only found partitions of a disk can be entered."));
        var disk = DiskService.Find(container.DiskId!.Value) is { Known: not null } entry ? entry : throw new BusinessException(T("Diese Platte ist nicht mehr bekannt.", "This disk is no longer known."));
        if (partitions.Any(partition => partition.IsFromCopy))
        {
            throw new BusinessException(T("Der Anfang dieser Partition ist beschädigt, sie wurde über eine Kopie davon gefunden. Ein Eintrag in der Tabelle hilft ihr nicht: bitte die Dateien speichern.",
                "The beginning of this partition is damaged, it was found by a copy of it. An entry in the table does not help: please save the files."));
        }

        if (ArrayService.Of(disk.Known!.Id) is not null || disk.Known.Memberships.Count > 0)
        {
            throw new BusinessException(T("Diese Platte gehört zu einem Verbund. Auf solche Platten schreibt ThixRescue nie.", "This disk belongs to an array. ThixRescue never writes to such disks."));
        }

        if (disk.Device is not { IsFile: false } device)
        {
            throw new BusinessException(T("Das geht nur an der angeschlossenen Platte selbst, nicht an einem Image.", "This only works on the connected disk itself, not on an image."));
        }

        if (device.IsSystem)
        {
            throw new BusinessException(T("Von dieser Platte läuft das Betriebssystem. Ihre Tabelle ändert ThixRescue nicht.", "The operating system runs from this disk. ThixRescue does not change its table."));
        }

        try
        {
            // worked out here as well: what cannot be entered is said before anybody is asked for rights
            TableBuilder.Add(container.Source, EntriesOf(partitions));
        }
        catch (TableException exception)
        {
            throw new BusinessException(ReasonOf(exception.Problem));
        }
        catch (IOException exception)
        {
            throw new BusinessException(RescueService.ReasonOf(exception));
        }

        return new TablePlan(disk, partitions, container.Table.Style, disk.Image is { State: ImageState.Complete });
    }

    /// <summary>Writes the table (after the question for administrator rights). The system then shows the partitions.</summary>
    public static Task<TableBackup> WriteAsync(TablePlan plan)
    {
        var entries = EntriesOf(plan.Partitions);
        return RunAsync(plan.Disk, new TableRequest(plan.Disk.Device!.Id, plan.Disk.Device.Size, plan.Disk.Device.Serial, entries, []), areas => Save(new TableBackup
        {
            DiskId = plan.Disk.Known!.Id, Model = plan.Disk.Model, Serial = plan.Disk.Serial, Size = plan.Disk.Size, Written = AppClock.UtcNow, Entries = entries, Areas = areas,
        }));
    }

    /// <summary>The change of a disk that can still be taken back, the last one; null for none.</summary>
    public static TableBackup? LastChange(Guid diskId) => Backups().Where(backup => backup.DiskId == diskId && !backup.IsUndone).MaxBy(backup => backup.Written);

    /// <summary>Every change ThixRescue has made to a disk, the last one first (for the report).</summary>
    public static IReadOnlyList<TableBackup> Changes() => [.. Backups().OrderByDescending(backup => backup.Written)];

    /// <summary>Puts the sectors back that stood there before.</summary>
    public static async Task UndoAsync(TableBackup backup)
    {
        var disk = DiskService.Find(backup.DiskId) is { Device: { IsFile: false } } entry ? entry
            : throw new BusinessException(F("Bitte zuerst die Platte „{0}“ anschließen.", "Please connect the disk “{0}” first.", $"{backup.Model} {backup.Serial}".Trim()));
        await RunAsync(disk, new TableRequest(disk.Device!.Id, disk.Device.Size, disk.Device.Serial, [], backup.Areas), _ => backup);
        Save(backup with { IsUndone = true });
    }

    internal static string ReasonOf(TableProblem problem) => problem switch
    {
        TableProblem.NoFreeSlot => T("In der Tabelle ist kein Platz mehr frei (eine alte Tabelle fasst nur vier Partitionen).", "There is no free place left in the table (an old table only takes four partitions)."),
        TableProblem.Overlap => T("Dort liegt schon eine andere Partition. Beide zugleich kann die Tabelle nicht nennen.", "Another partition lies there already. The table cannot name both at once."),
        TableProblem.Outside => T("Die Partition liegt nicht ganz auf der Platte oder dort, wo die Tabelle selbst steht.", "The partition does not lie on the disk as a whole, or it lies where the table itself stands."),
        TableProblem.TooFar => T("Die Platte hat eine alte Tabelle, die nur bis 2 TB zählt.", "The disk has an old table that only counts up to 2 TB."),
        TableProblem.InExtended => T("Das war ein logisches Laufwerk in einer erweiterten Partition. Es lässt sich nicht einzeln eintragen: bitte die Dateien speichern.",
            "This was a logical drive in an extended partition. It cannot be entered by itself: please save the files."),
        TableProblem.Occupied => T("Auf der Platte beginnt ein Dateisystem gleich im ersten Sektor. Dort ist kein Platz für eine Tabelle.", "A file system begins in the very first sector of the disk. There is no room for a table."),
        TableProblem.SectorSize => T("Die Tabelle zählt in anderen Sektoren als die Platte jetzt. Bitte an dem Gehäuse oder Anschluss versuchen, an dem sie früher war.",
            "The table counts in other sectors than the disk does now. Please try the enclosure or port it was connected to before."),
        TableProblem.ReadOnly => T("Windows hält die Platte schreibgeschützt, es wurde nichts geändert. Das macht „Sicher anschließen“: Heb den Schutz unter „Platten“ mit „Schreibschutz aufheben“ auf und versuche es noch einmal.",
            "Windows keeps the disk read-only, nothing was changed. That is what “Connect safely” does: remove it under “Disks” with “Remove write protection” and try again."),
        TableProblem.Kind => T("Diese Art von Partition trägt ThixRescue nicht ein.", "ThixRescue does not enter this kind of partition."),
        _ => T("Die Tabelle auf der Platte ist beschädigt. ThixRescue ändert sie nicht.", "The table on the disk is damaged. ThixRescue does not change it."),
    };

    // ---- Writing ---------------------------------------------------------------------------------------------------------------------------

    /// <param name="save">Keeps the old sectors before anything is written.</param>
    private static async Task<TableBackup> RunAsync(DiskEntry disk, TableRequest request, Func<IReadOnlyList<TableArea>, TableBackup> save)
    {
        AccessPolicy.EnsureReadingAllowed();
        if (RescueService.IsBusy || SearchService.IsBusy || ImagingService.IsBusy || ExaminationService.IsBusy)
        {
            throw new BusinessException(T("Bitte zuerst warten, bis alle Platten in Ruhe sind.", "Please wait until all disks are at rest."));
        }

        await Writing.WaitAsync();
        try
        {
            await using var pipe = ConnectForTests?.Invoke() ?? await DiskAccess.StartHelperAsync(TableWriterHost.Argument,
                T("ThixRescue möchte die Partitionstabelle einer Platte ändern.", "ThixRescue wants to change the partition table of a disk."),
                T("Ohne Administratorrechte kann die Tabelle nicht geschrieben werden. Es wurde nichts geändert.", "Without administrator rights the table cannot be written. Nothing was changed."), CancellationToken.None);
            TableBackup? backup = null;
            var answer = await Task.Run(() => TableWriterHost.Ask(pipe, request, areas => backup = save(areas)));
            if (!answer.IsDone)
            {
                Log.Warning($"The table of {request.Disk} was not written: {answer.Problem?.ToString() ?? answer.Error}");
                throw new BusinessException(answer.Problem is { } problem ? ReasonOf(problem)
                    : answer.IsUnchanged ? F("Die Tabelle wurde nicht geschrieben, auf der Platte ist alles wie vorher ({0}).", "The table was not written, everything on the disk is as before ({0}).", answer.Error)
                    : F("Die Tabelle wurde nur zum Teil geschrieben ({0}). Die alten Sektoren liegen in „{1}“.", "The table was only written in part ({0}). The old sectors are in “{1}”.", answer.Error, backup?.Path ?? ""));
            }

            Log.Info($"The table of {request.Disk} was written ({request.Entries.Count} partitions entered, {request.Restore.Count} areas put back).");
            return backup!;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or ObjectDisposedException)
        {
            throw new BusinessException(F("Die Verbindung zum Schreiben ist abgebrochen ({0}). Bitte die Platte neu untersuchen.", "The connection for writing broke off ({0}). Please examine the disk again.", exception.Message));
        }
        finally
        {
            Writing.Release();
            await DiskService.ReadTableAsync(disk.Known!.Id);
        }
    }

    private static IReadOnlyList<TableEntry> EntriesOf(IReadOnlyList<Volume> partitions) => [.. partitions.OrderBy(partition => partition.Start).Select(partition => new TableEntry(
        partition.Start, partition.Size, partition.Kind, partition.Label, partition.Kind == ContentKind.Fat && partition.Devices[0].Read(82, 5).AsSpan().SequenceEqual("FAT32"u8)))];

    // ---- The files with the old sectors ----------------------------------------------------------------------------------------------------

    internal static string Folder => Path.Combine(AppPaths.DataDirectory, "tables");

    private static List<TableBackup> Backups()
    {
        var backups = new List<TableBackup>();
        foreach (var file in Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*.json") : [])
        {
            try
            {
                if (JsonSerializer.Deserialize<TableBackup>(File.ReadAllText(file), RescueStore.Json) is { } backup)
                {
                    backups.Add(backup with { Path = file });
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warning($"{file} cannot be read: {exception.Message}");
            }
        }

        return backups;
    }

    /// <summary>Written through to the drive, else the table is not touched.</summary>
    private static TableBackup Save(TableBackup backup)
    {
        var path = backup.Path;
        if (path.Length == 0)
        {
            Directory.CreateDirectory(Folder);
            path = Path.Combine(Folder, $"{backup.Written:yyyyMMdd-HHmmss}-{backup.DiskId:N}.json");
        }

        using (var file = new FileStream(path + ".new", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, backup, RescueStore.Json);
            file.Flush(flushToDisk: true);
        }

        File.Move(path + ".new", path, overwrite: true);
        return backup with { Path = path };
    }
}
