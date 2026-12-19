using System.Diagnostics;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Platform;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Business;

public enum SearchKind
{
    /// <summary>Partitions where they usually begin and end: some seconds.</summary>
    Partitions = 0,

    /// <summary>Partitions anywhere: the whole disk is read.</summary>
    AllPartitions = 1,

    DeletedFiles = 2,
}

/// <summary>What is being searched, and how far it is.</summary>
public sealed record SearchProgress(SearchKind Kind, double Fraction, TimeSpan? Remaining, bool IsStopping);

/// <param name="Found">Partitions with files.</param>
/// <param name="Members">Parts of arrays in partitions that are in no table: their disks join the arrays.</param>
/// <param name="Unreadable">Bytes that could not be read.</param>
/// <param name="IsStopped">It was ended early; what was found until then is there.</param>
public sealed record PartitionSearchOutcome(int Found, int Members, long Unreadable, bool IsThorough, bool IsStopped);

/// <param name="Found">All deleted files.</param>
/// <param name="Usable">Those of which something is left.</param>
public sealed record DeletedSearchOutcome(int Found, int Usable, int InBin);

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
    public static bool CanSearchDeleted(Volume? volume) => volume is { HasFiles: true, Devices.Count: > 0 } && DeletedFiles.CanFind(volume.Kind);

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
