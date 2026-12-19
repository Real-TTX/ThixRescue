using System.Diagnostics;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Platform;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Search;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Business;

public enum SearchKind
{
    /// <summary>Partitions where they usually begin and end: some seconds.</summary>
    Partitions = 0,

    /// <summary>Partitions anywhere: the whole disk is read.</summary>
    AllPartitions = 1,

    DeletedFiles = 2,

    /// <summary>Files by their content, and what is left of old file systems: every sector is read.</summary>
    Deep = 3,
}

/// <summary>What is being searched, and how far it is.</summary>
/// <param name="Found">The files a deep search has found so far.</param>
public sealed record SearchProgress(SearchKind Kind, double Fraction, TimeSpan? Remaining, bool IsStopping, int Found = 0);

/// <param name="Found">Partitions with files.</param>
/// <param name="Members">Parts of arrays in partitions that are in no table: their disks join the arrays.</param>
/// <param name="Unreadable">Bytes that could not be read.</param>
/// <param name="IsStopped">It was ended early; what was found until then is there.</param>
public sealed record PartitionSearchOutcome(int Found, int Members, long Unreadable, bool IsThorough, bool IsStopped);

/// <param name="Found">All deleted files.</param>
/// <param name="Usable">Those of which something is left.</param>
public sealed record DeletedSearchOutcome(int Found, int Usable, int InBin);

/// <summary>Where a deep search can look: in one volume, or in a whole disk or array.</summary>
public sealed class DeepSearchPlace
{
    internal DeepSearchPlace(Volume? volume, PartitionContainer? container) => (Volume, Container) = (volume, container);

    /// <summary>The volume, null for a whole disk or array.</summary>
    public Volume? Volume { get; }

    internal PartitionContainer? Container { get; }

    /// <summary>The name of the disk or array, when it is searched as a whole; may be empty.</summary>
    public string Name => Container?.Name ?? "";

    public long Size => Volume is { Size: > 0 } volume ? volume.Size : Volume?.Devices[0].Length ?? Container!.Source.Length;

    /// <summary>Its file system says what it does not use: only there deleted files can be.</summary>
    public bool KnowsFreeSpace => Volume is { HasFiles: true, Kind: ContentKind.Ntfs or ContentKind.Fat or ContentKind.ExFat or ContentKind.Ext or ContentKind.Apfs };
}

/// <summary>An earlier search of the same place.</summary>
/// <param name="Fraction">How far it came; 1 when it was finished.</param>
/// <param name="Found">The files it had found by their content.</param>
public sealed record EarlierSearch(DateTimeOffset Time, double Fraction, int Found);

/// <param name="Found">All files.</param>
/// <param name="Named">Those with their old name.</param>
/// <param name="Cut">Those whose structure breaks off.</param>
/// <param name="Lost">Those of which only the name is left.</param>
/// <param name="Unreadable">Bytes that could not be read.</param>
/// <param name="IsStopped">It was ended early; what was found until then is there, and it can go on from there.</param>
public sealed record DeepSearchOutcome(int Found, int Named, int Cut, int Lost, long Unreadable, bool IsStopped, Volume? Volume);

/// <summary>Looks for lost partitions and deleted files in the source that is open (<see cref="RescueService.Current"/>). One search at a time; it only reads.</summary>
public static class SearchService
{
    private static readonly object Gate = new();
    private static CancellationTokenSource? _stop;
    private static Task _work = Task.CompletedTask;
    private static long _lastReport;

    /// <summary>A search began or ended (any thread).</summary>
    public static event EventHandler? Changed;

    public static event EventHandler? ProgressChanged;

    public static SearchProgress? Progress { get; private set; }

    public static bool IsBusy => _stop is not null;

    /// <summary>Whether the open source has a place where partitions can have been lost.</summary>
    public static bool CanSearchPartitions(OpenedSource? opened) => opened is { Containers.Count: > 0 };

    /// <summary>Whether deleted files can be found in a volume at all.</summary>
    public static bool CanSearchDeleted(Volume? volume) => volume is { HasFiles: true, IsFound: false, Devices.Count: > 0 } && DeletedFiles.CanFind(volume.Kind);

    public static void Stop()
    {
        lock (Gate)
        {
            _stop?.Cancel();
            Progress = Progress is { } progress ? progress with { IsStopping = true } : null;
        }

        ProgressChanged?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Looks for partitions that are in no table. They join the volumes of the source, and parts of arrays the metadata of their disk.</summary>
    public static Task<PartitionSearchOutcome> SearchPartitionsAsync(bool isThorough) => RunAsync(isThorough ? SearchKind.AllPartitions : SearchKind.Partitions, (opened, report, cancellationToken) =>
    {
        var total = (double)Math.Max(1, opened.Containers.Sum(container => container.Source.Length));
        double done = 0;
        var (found, members, unreadable, isStopped) = (0, 0, 0L, false);
        foreach (var container in opened.Containers)
        {
            var share = container.Source.Length / total;
            var before = done;
            void Report(double value) => report(before + value * share);
            var result = isThorough ? PartitionFinder.Thorough(container, Report, cancellationToken) : PartitionFinder.Quick(container, Report, cancellationToken);
            opened.AddLost(container, result.Partitions);
            found += result.Partitions.Count;
            unreadable += result.Unreadable;
            if (container.DiskId is { } disk && result.Members.Count > 0)
            {
                var memberships = MetadataScanner.Scan(container.Source, [.. result.Members.Select(member => (member.Start, member.Size))], DiskService.Find(disk)?.Serial ?? "");
                members += DiskService.AddLostMembers(disk, [.. memberships.Where(membership => result.Members.Any(member => member.Start == membership.AreaStart))]);
            }

            done += share;
            if (result.IsStopped)
            {
                isStopped = true;
                break;
            }
        }

        return new PartitionSearchOutcome(found, members, unreadable, isThorough, isStopped);
    });

    /// <summary>Looks for deleted files in a volume. They appear in their old folders; <see cref="Volume.DeletedFiles"/> lists them all.</summary>
    /// <exception cref="OperationCanceledException">The search was stopped.</exception>
    public static Task<DeletedSearchOutcome> SearchDeletedAsync(Volume volume) => RunAsync(SearchKind.DeletedFiles, (_, report, cancellationToken) =>
    {
        var found = DeletedFiles.Find(volume.Kind, volume.Devices[0], volume.Present, report, cancellationToken);
        volume.ShowDeleted(found);
        var files = volume.DeletedFiles ?? [];
        return new DeletedSearchOutcome(files.Count, files.Count(file => file.Condition is not (FileCondition.Overwritten or FileCondition.NameOnly)), files.Count(file => file.Condition == FileCondition.InBin));
    });

    // ---- The deep search ----------------------------------------------------------------------------------------------------------------------

    /// <summary>Where a deep search can look: the volumes, then the whole disk or array – without those whose contents are packed or spread in a way that says nothing (a pool).</summary>
    public static IReadOnlyList<DeepSearchPlace> DeepPlaces(OpenedSource? opened) => opened is null ? []
        : [.. opened.Volumes.Where(volume => !volume.IsFound && volume.Devices.Count == 1).Select(volume => new DeepSearchPlace(volume, null)), .. opened.Containers.Where(container => opened.Source.Array is null || container.DiskId is null).Select(container => new DeepSearchPlace(null, container))];

    /// <summary>An earlier search of this place, when one was saved.</summary>
    public static EarlierSearch? Earlier(OpenedSource opened, DeepSearchPlace place, bool isOnlyFree) => DeepSearchStore.Load(DisksOf(opened), NameOf(place, isOnlyFree)) is not { } saved ? null
        : new EarlierSearch(saved.Finished, saved.State.Length > 0 ? (double)saved.State.Position / saved.State.Length : 0, saved.State.Contents.Count);

    /// <summary>Reads everything and looks for files by their content and for what is left of old file systems. The finds become a volume of their own.</summary>
    /// <param name="isOnlyFree">Leave out what the file system that is there now uses.</param>
    /// <param name="isGoingOn">Go on where an earlier search of this place ended.</param>
    public static Task<DeepSearchOutcome> SearchDeepAsync(DeepSearchPlace place, bool isOnlyFree, bool isGoingOn) => RunAsync(SearchKind.Deep, (opened, _, cancellationToken) =>
    {
        var volume = place.Volume;
        isOnlyFree &= place.KnowsFreeSpace;
        IFileTree? files = null;
        try
        {
            files = volume is { HasFiles: true } ? volume.Present : null;
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            // it is damaged: everything is searched
        }

        var source = new WatchedSource(volume?.Devices[0] ?? place.Container!.Source, () => opened.Devices.Any(RescueService.IsGone));
        var scope = new DeepSearchScope(source, files is null ? ContentKind.Unknown : volume!.Kind, files, isOnlyFree)
        {
            Partitions = [.. place.Container?.Table.Partitions.Select(partition => partition.Start) ?? []],
        };
        var (disks, name) = (DisksOf(opened), NameOf(place, isOnlyFree));
        var earlier = isGoingOn ? DeepSearchStore.Load(disks, name)?.State : null;
        var result = DeepSearch.Run(scope, ReportDeep, cancellationToken, earlier, state => DeepSearchStore.Save(disks, name, state));
        DeepSearchStore.Save(disks, name, result.State);
        var found = result.Files.Count == 0 ? null : opened.ShowFound(place, new FoundTree(result.Files));
        return new DeepSearchOutcome(result.Files.Count, result.Named, result.Files.Count(file => file.Condition == FileCondition.Cut), result.Files.Count(file => file.Condition is FileCondition.Overwritten or FileCondition.NameOnly), result.Unreadable, result.IsStopped, found);
    });

    /// <summary>A disk that was pulled out must not look like one with a terabyte of defects: after some failed reads in a row the system is asked whether it is still there.</summary>
    private sealed class WatchedSource(IBlockSource source, Func<bool> isGone) : IBlockSource
    {
        private const int Suspicious = 8;
        private int _failures;

        public long Length => source.Length;

        public int SectorSize => source.SectorSize;

        public byte[] Read(long offset, int count)
        {
            try
            {
                var data = source.Read(offset, count);
                _failures = 0;
                return data;
            }
            catch (IOException exception) when (exception is not SourceLostException && ++_failures % Suspicious == 0 && isGone())
            {
                throw new SourceLostException("The disk does not answer any more.");
            }
        }
    }

    private static IReadOnlyList<Guid> DisksOf(OpenedSource opened) => opened.Source.Array?.Members.Select(member => member.DiskId).ToList() ?? [opened.Source.Disk!.Known!.Id];

    private static string NameOf(DeepSearchPlace place, bool isOnlyFree) => place.Volume is { } volume ? $"{volume.Location}|{volume.Name}|{volume.Partition}|{volume.Kind}|{volume.Start}|{volume.Devices[0].Length}|{isOnlyFree}" : $"{place.Name}|{place.Size}";

    /// <summary>Ends a search and waits for it (another source is opened, ThixRescue ends).</summary>
    internal static void StopAndWait(TimeSpan patience)
    {
        Stop();
        _work.Wait(patience);
    }

    /// <summary>The snapshots: a search that stands still.</summary>
    internal static void ShowSample(SearchProgress? progress)
    {
        Progress = progress;
        _stop = progress is null ? null : new CancellationTokenSource();
        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static async Task<TOutcome> RunAsync<TOutcome>(SearchKind kind, Func<OpenedSource, Action<double>, CancellationToken, TOutcome> search)
    {
        AccessPolicy.EnsureReadingAllowed();
        var opened = RescueService.Current ?? throw new BusinessException(T("Es ist nichts geöffnet.", "Nothing is open."));
        var stop = new CancellationTokenSource();
        var finished = new TaskCompletionSource();
        lock (Gate)
        {
            if (_stop is not null || RescueService.IsBusy)
            {
                throw new BusinessException(T("Es wird gerade schon gelesen. Warte, bis das fertig ist, oder brich es ab.", "Something is being read already. Wait until that is finished, or cancel it."));
            }

            (_stop, _work, Progress) = (stop, finished.Task, new SearchProgress(kind, 0, null, false));
        }

        Changed?.Invoke(null, EventArgs.Empty);
        try
        {
            var watch = Stopwatch.StartNew();
            DeepWatch.Reset();
            using var awake = KeepAwake.Hold();
            return await Task.Factory.StartNew(() => search(opened, value => Report(value, watch), stop.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (IOException exception)
        {
            throw new BusinessException(RescueService.ReasonOf(exception));
        }
        finally
        {
            lock (Gate)
            {
                (_stop, Progress) = (null, null);
            }

            finished.SetResult();
            stop.Dispose();
            Changed?.Invoke(null, EventArgs.Empty);
        }
    }

    private static readonly Stopwatch DeepWatch = new();
    private static double _deepStart;

    /// <summary>A search that goes on does not begin at zero: the time left is counted from where it began today.</summary>
    private static void ReportDeep(double fraction, int found)
    {
        if (!DeepWatch.IsRunning)
        {
            _deepStart = fraction;
            DeepWatch.Restart();
        }

        var now = Environment.TickCount64;
        if (now - _lastReport < 200)
        {
            return;
        }

        _lastReport = now;
        lock (Gate)
        {
            if (Progress is { } progress)
            {
                var done = fraction - _deepStart;
                Progress = progress with { Fraction = Math.Clamp(fraction, 0, 1), Found = found, Remaining = done > 0.001 && DeepWatch.Elapsed.TotalSeconds > 5 ? DeepWatch.Elapsed * ((1 - fraction) / done) : null };
            }
        }

        ProgressChanged?.Invoke(null, EventArgs.Empty);
    }

    private static void Report(double fraction, Stopwatch watch)
    {
        var now = Environment.TickCount64;
        if (now - _lastReport < 200)
        {
            return;
        }

        _lastReport = now;
        lock (Gate)
        {
            if (Progress is { } progress)
            {
                var left = fraction > 0.01 && watch.Elapsed.TotalSeconds > 5 ? watch.Elapsed * ((1 - fraction) / fraction) : (TimeSpan?)null;
                Progress = progress with { Fraction = Math.Clamp(fraction, 0, 1), Remaining = left };
            }
        }

        ProgressChanged?.Invoke(null, EventArgs.Empty);
    }
}
