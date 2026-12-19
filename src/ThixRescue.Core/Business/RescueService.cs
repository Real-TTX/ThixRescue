using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Platform;
using ThixRescue.Core.Reading;
using ThixRescue.Core.Search;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Business;

/// <summary>An array or a single disk whose files can be shown.</summary>
public sealed record RescueSource(FoundArray? Array, DiskEntry? Disk)
{
    /// <summary>The letter of the array or the id of the disk.</summary>
    public string Key => Array?.Letter ?? Disk!.Key;
}

/// <summary>An opened array or disk: what it consists of and the volumes on it. Stays open until another one is opened.</summary>
public sealed class OpenedSource
{
    private readonly OpenedDisks? _disks;
    private readonly IReadOnlyList<VirtualArray> _sources;

    internal OpenedSource(RescueSource source, OpenedDisks? disks, VolumeBuilder.Result result)
    {
        Source = source;
        _disks = disks;
        _sources = result.Sources;
        Arrays = result.Arrays;
        Volumes = result.Volumes;
        // an array is searched as a whole, and those of its disks that have lost their table: more of its parts may be there
        Containers = source.Array is null ? result.Containers : [.. result.Containers.Where(container => container.DiskId is null || container.Table.Partitions.Count == 0)];
    }

    public RescueSource Source { get; }

    public IReadOnlyList<OpenedArray> Arrays { get; }

    /// <summary>What was found by the table and the metadata, then the partitions the search has found.</summary>
    public IReadOnlyList<Volume> Volumes { get; private set; }

    /// <summary>The disks and arrays in which partitions can have been lost.</summary>
    internal IReadOnlyList<PartitionContainer> Containers { get; }

    /// <summary>The bytes a thorough search reads.</summary>
    public long SearchSize => Containers.Sum(container => container.Source.Length);

    /// <summary>Disks of the array that are not at hand: their contents are computed from the others.</summary>
    public IReadOnlyList<string> Absent => _disks?.Absent ?? [];

    /// <summary>The disks the files are read from.</summary>
    internal IReadOnlyList<DiskDevice> Devices => _disks?.Devices ?? [];

    /// <summary>Bytes that had to be computed from parity.</summary>
    internal long Computed => _sources.Sum(source => source.Computed);

    /// <summary>Adds the partitions of a search; those an earlier one has found already stay as they are, with the files that are open.</summary>
    internal void AddLost(PartitionContainer container, IReadOnlyList<LostPartition> partitions)
    {
        var added = partitions.Where(partition => !Volumes.Any(volume => volume.IsLost && volume.Container == container && volume.Start == partition.Start && volume.Kind == partition.Kind)).SelectMany(partition =>
            partition.Kind == ContentKind.Apfs ? VolumeBuilder.ContainerVolumes(partition.Source, container.Name, 0, partition.Size, isLost: true, start: partition.Start, lostIn: container) :
            [
                new Volume
                {
                    IsLost = true, IsFromCopy = partition.FromCopy, Start = partition.Start, Container = container, Location = container.Name, Kind = partition.Kind, Label = partition.Label, Size = partition.Size, Devices = [partition.Source],
                },
            ]).ToList();
        Volumes = added.Count == 0 ? Volumes : [.. Volumes.Where(volume => !volume.IsLost), .. Volumes.Where(volume => volume.IsLost).Concat(added).OrderBy(volume => volume.Start)];
    }

    /// <summary>What a deep search has found, as a volume of its own behind the one it was found in; an earlier one of the same place goes.</summary>
    internal Volume ShowFound(DeepSearchPlace place, FoundTree tree)
    {
        var volume = new Volume
        {
            IsFound = true, Label = place.Volume is { } searched ? new[] { searched.Label, searched.Name }.FirstOrDefault(name => name.Length > 0, "") : place.Name, Location = place.Volume?.Location ?? place.Name, Partition = place.Volume?.Partition ?? 0,
            FoundIn = place.Volume, Size = tree.All.Sum(file => file.Size), Opener = () => tree,
        };
        var volumes = Volumes.Where(other => !other.IsFound || other.FoundIn != place.Volume).ToList();
        volumes.Insert(place.Volume is { } before ? volumes.IndexOf(before) + 1 : volumes.Count, volume);
        Volumes = volumes;
        return volume;
    }

    internal void Close()
    {
        foreach (var volume in Volumes)
        {
            volume.Close();
        }

        _disks?.Dispose();
    }
}

/// <summary>Disks opened for reading, with what is known of them; dispose closes them.</summary>
internal sealed class OpenedDisks(IReadOnlyList<VolumeDisk> disks, IReadOnlyList<DiskDevice> devices, IReadOnlyList<string> absent) : IDisposable
{
    public IReadOnlyList<VolumeDisk> Disks => disks;

    public IReadOnlyList<DiskDevice> Devices => devices;

    public IReadOnlyList<string> Absent => absent;

    public void Dispose()
    {
        foreach (var disk in disks)
        {
            (disk.Source as IDisposable)?.Dispose();
        }
    }
}

/// <summary>
/// Opens an array or disk and shows its files; a <see cref="CopyJob"/> saves them elsewhere. One source is open at a time. Nothing is ever written to it.
/// </summary>
public static class RescueService
{
    private static readonly object Gate = new();
    private static readonly SemaphoreSlim Opening = new(1, 1);
    private static volatile OpenedSource? _current;
    private static volatile CopyJob? _job;

    /// <summary>Another source was opened, or saving began or ended (any thread).</summary>
    public static event EventHandler? Changed;

    public static event EventHandler<CopyJob>? ProgressChanged;

    public static event EventHandler<CopyOutcome>? Finished;

    public static OpenedSource? Current => _current;

    /// <summary>Files are being saved right now.</summary>
    public static CopyJob? Job => _job;

    public static bool IsBusy => _job is not null;

    /// <summary>What can be opened: the arrays, then the single disks – those with something on them first; on the others partitions can be searched.</summary>
    public static IReadOnlyList<RescueSource> Sources()
    {
        var arrays = ArrayService.List();
        // only the metadata says for certain that a disk has nothing of its own
        var inArrays = arrays.Where(array => array.Evidence == EvidenceKind.Metadata).SelectMany(array => array.Members).Select(member => member.DiskId).ToHashSet();
        bool HasSomething(KnownDisk disk) => disk.Contents.Count > 0 || disk.Table.Partitions.Count > 0;
        return
        [
            .. arrays.Select(array => new RescueSource(array, null)),
            .. DiskService.Entries().Where(entry => entry is { Known: not null, Source: not null } && !inArrays.Contains(entry.Known.Id)).OrderByDescending(entry => HasSomething(entry.Known!)).Select(entry => new RescueSource(null, entry)),
        ];
    }

    /// <summary>Opens a source (after the question for administrator rights, when one is needed). The one that was open before is closed.</summary>
    public static async Task<OpenedSource> OpenAsync(RescueSource source)
    {
        AccessPolicy.EnsureReadingAllowed();
        await Opening.WaitAsync();
        try
        {
            if (IsBusy)
            {
                return _current is { } open && open.Source.Key == source.Key ? open
                    : throw new BusinessException(T("Es werden gerade Dateien gespeichert. Warte, bis das fertig ist, oder brich es ab.", "Files are being saved right now. Wait until that is finished, or cancel it."));
            }

            if (SearchService.IsBusy || TableService.IsBusy)
            {
                throw new BusinessException(T("Es wird gerade noch gesucht. Warte, bis das fertig ist, oder brich es ab.", "A search is still running. Wait until it is finished, or cancel it."));
            }

            // metadata is put together anew, with all its parts; a saved build or one of the contents is used as it is
            ArrayBuild? build = null;
            if (source.Array is { } array && (array.Key.Length == 0 || LayoutService.IsSaved(array)))
            {
                build = LayoutService.BuildOf(array) ?? throw new BusinessException(T("Reihenfolge und Stripe-Größe sind noch nicht bekannt. Suche zuerst den Aufbau des Verbunds.",
                    "The order and the chunk size are not known yet. First search for the build of the array."), "Build");
            }

            var disks = await OpenDisksAsync(source.Array is { } whole ? DisksOf(whole) : [source.Disk!.Known!.Id], CancellationToken.None);
            try
            {
                if (disks.Disks.All(disk => disk.Source is null))
                {
                    throw new BusinessException(T("Keine der Platten ist angeschlossen oder als Image da.", "None of the disks is connected or there as an image."));
                }

                var opened = new OpenedSource(source, disks, await Task.Run(() => VolumeBuilder.Build(disks.Disks, build)));
                CloseCurrent();
                _current = opened;
                Changed?.Invoke(null, EventArgs.Empty);
                return opened;
            }
            catch (Exception exception)
            {
                disks.Dispose();
                throw exception is IOException ? new BusinessException(ReasonOf(exception)) : exception;
            }
        }
        finally
        {
            Opening.Release();
        }
    }

    /// <summary>The disks of an array. A pool of ZFS is made of all its parts, each of which is an array of its own here: it only opens with all of them.</summary>
    private static IEnumerable<Guid> DisksOf(FoundArray array)
    {
        var ids = array.Members.Select(member => member.DiskId);
        if (array.Kind != MetadataKind.Zfs)
        {
            return ids;
        }

        var pool = array.Key.Split(':').ElementAtOrDefault(1);
        return ids.Concat(ArrayService.List().Where(other => other.Kind == MetadataKind.Zfs && other.Key.Split(':').ElementAtOrDefault(1) == pool).SelectMany(other => other.Members).Select(member => member.DiskId)).Distinct();
    }

    /// <summary>The content of a folder; without one that of the root.</summary>
    public static async Task<IReadOnlyList<FileEntry>> ListAsync(Volume volume, FileEntry? folder = null)
    {
        try
        {
            return await Task.Run(() => volume.Files.List(folder ?? volume.Files.Root));
        }
        catch (IOException exception)
        {
            throw new BusinessException(ReasonOf(exception));
        }
    }

    /// <summary>A whole small file (a preview); empty when it is larger than allowed or cannot be read.</summary>
    public static Task<byte[]> ReadAsync(Volume volume, FileEntry file, int maximum) => Task.Run(() =>
    {
        if (file.Size <= 0 || file.Size > maximum)
        {
            return [];
        }

        try
        {
            using var content = volume.Files.Open(file);
            var data = new byte[file.Size];
            content.ReadExactly(data);
            return data;
        }
        catch (IOException)
        {
            return [];
        }
    });

    /// <summary>Saves files and folders to another drive; without any the whole volume (what is there, without the deleted files), in a folder of its own.</summary>
    /// <param name="isDeleted">The entries come from the list of the deleted files: they get their old folders; without any all of which something is left.</param>
    public static CopyJob Save(Volume volume, IReadOnlyList<FileEntry> entries, string target, bool isDeleted = false)
    {
        AccessPolicy.EnsureReadingAllowed();
        var opened = _current is { } current && current.Volumes.Contains(volume) ? current : throw new BusinessException(T("Dieses Laufwerk ist nicht mehr geöffnet.", "This volume is no longer open."));
        var folder = ValidateTarget(opened, target);
        CopyJob job;
        lock (Gate)
        {
            if (_job is not null || SearchService.IsBusy)
            {
                throw new BusinessException(T("Es wird gerade schon gelesen. Warte, bis das fertig ist, oder brich es ab.", "Something is being read already. Wait until that is finished, or cancel it."));
            }

            // everything of a search means everything of which something is left
            _job = job = new CopyJob(volume, entries, folder, opened, isDeleted || volume.IsFound && entries.Count == 0);
        }

        Changed?.Invoke(null, EventArgs.Empty);
        job.Work = Task.Factory.StartNew(() => Run(job), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return job;
    }

    /// <summary>Stops saving and closes what is open (ThixRescue ends).</summary>
    public static void Close(TimeSpan patience)
    {
        SearchService.StopAndWait(patience);
        if (_job is { } job)
        {
            job.Stop();
            job.Work.Wait(patience);
        }

        CloseCurrent();
        _job = null;
    }

    /// <summary>The snapshots and tests: a source that is open without any disk, and a job that stands still.</summary>
    internal static void ShowSample(OpenedSource? source, CopyJob? job = null)
    {
        (_current, _job) = (source, job);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Opens disks by their ids, from their image when there is one; a disk that is away has no source.</summary>
    internal static async Task<OpenedDisks> OpenDisksAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var entries = DiskService.Entries();
        var disks = new List<VolumeDisk>();
        var devices = new List<DiskDevice>();
        var absent = new List<string>();
        try
        {
            foreach (var id in ids.Distinct())
            {
                if (entries.FirstOrDefault(entry => entry.Known?.Id == id) is not { Known: { } known } entry)
                {
                    continue;
                }

                IOpenDisk? open = null;
                var device = entry.Source;
                if (device is not null)
                {
                    try
                    {
                        open = await DiskAccess.OpenAsync(device, cancellationToken);
                        devices.Add(device);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        Log.Warning($"{device.Id} could not be opened: {exception.Message}");
                    }
                }

                if (open is null)
                {
                    absent.Add($"{known.Model} {known.Serial}".Trim());
                }

                disks.Add(new VolumeDisk(id, known.Model, open, known.Memberships, known.Table, device is null ? null : () => IsGone(device)));
            }

            return new OpenedDisks(disks, devices, absent);
        }
        catch
        {
            new OpenedDisks(disks, devices, absent).Dispose();
            throw;
        }
    }

    internal static string ReasonOf(Exception exception) => exception is SourceLostException or ReaderLostException
        ? T("Eine Platte antwortet nicht mehr. Bitte prüfen, ob sie noch angeschlossen ist, und die Quelle neu öffnen.", "A disk does not answer any more. Please check whether it is still connected, and open the source again.")
        : F("Das lässt sich nicht lesen: {0}", "This cannot be read: {0}", exception.Message);

    internal static bool IsGone(DiskDevice device)
    {
        if (device.IsFile)
        {
            return !File.Exists(device.Id);
        }

        DiskService.Refresh();
        return DiskService.Connected.All(connected => connected.Id != device.Id || connected.Size != device.Size);
    }

    private static string ValidateTarget(OpenedSource opened, string target)
    {
        var path = target.Trim();
        if (path.Length == 0 || !Path.IsPathFullyQualified(path) || !Directory.Exists(path))
        {
            throw new BusinessException(T("Diesen Ordner gibt es nicht.", "This folder does not exist."), "Target");
        }

        path = Path.GetFullPath(path);
        if (opened.Devices.Any(device => !device.IsFile && device.Volumes.Any(volume => volume.MountPoint.Length > 0 && ArrayService.IsBelow(path, volume.MountPoint))))
        {
            throw new BusinessException(T("Dieser Ordner liegt auf der Platte, von der gerettet wird. Bitte ein anderes Laufwerk wählen.", "This folder is on the disk that is being rescued. Please choose another drive."), "Target");
        }

        ArrayService.EnsureNoSource(path);
        return path;
    }

    private static void Run(CopyJob job)
    {
        CopyOutcome outcome;
        using (KeepAwake.Hold())
        {
            outcome = job.Run(() => ProgressChanged?.Invoke(null, job));
        }

        _job = null;
        Changed?.Invoke(null, EventArgs.Empty);
        Finished?.Invoke(null, outcome);
    }

    private static void CloseCurrent()
    {
        _current?.Close();
        _current = null;
    }
}
