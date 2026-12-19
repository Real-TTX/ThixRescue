using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Volumes;

/// <summary>A way the disks may have been put together, and how well it fits.</summary>
public sealed record LayoutCandidate
{
    public required ArrayBuild Build { get; init; }

    /// <summary>How well it fits, 0 … 1.</summary>
    public double Score { get; init; }

    /// <summary>So many of <see cref="Anchors"/> structures that know their own place lie where this build puts them.</summary>
    public int Hits { get; init; }

    public int Anchors { get; init; }

    /// <summary>The file system that was found with it.</summary>
    public ContentKind Kind { get; init; }

    public string Label { get; init; } = "";

    /// <summary>The folders of the file system can be read.</summary>
    public bool IsReadable { get; init; }
}

/// <summary>What is known of the array before the search.</summary>
internal sealed record LayoutHint(RaidLevel Level, int Places, bool IsIncomplete);

/// <summary>
/// Finds how an array without metadata was put together: order, chunk size, rotation, where the data begins. Not by trying all orders: file systems are full of structures
/// that carry their own number or address (<see cref="LandmarkScanner"/>). For a given chunk size and rotation each of them says which place its disk has, so the
/// right values are those for which nearly all agree – and the order comes with them. The best ones are then opened and their folders read.
/// </summary>
internal sealed class LayoutFinder
{
    /// <summary>The beginning of the data, where every file system has most of its structures.</summary>
    private const long FirstRange = 320L << 20;

    private const int MaximumResults = 5;

    /// <summary>With so few anchors several orders may satisfy them: with few disks all that do are looked at.</summary>
    private const int FewAnchors = 400;

    private const int FewPlaces = 6;

    /// <summary>So many builds are opened at most.</summary>
    private const int MaximumChecks = 4000;

    /// <summary>Opening them ends after this time.</summary>
    private static readonly TimeSpan MaximumChecking = TimeSpan.FromSeconds(20);

    /// <summary>In an order: the missing disk, whose contents were computed. -1 stands for a place without a vote.</summary>
    private const int Computed = -2;

    private static readonly int[] Chunks = [.. new[] { 64, 128, 256, 512, 32, 16, 1024, 8, 4, 2048, 4096 }.Select(size => size * 1024)];
    private static readonly int[] Layouts5 = [2, 0, 3, 1, 5, 4];
    private static readonly int[] Layouts6 = [2, 8, 10, 0, 9, 1, 3, 5, 4, 18, 16, 19, 17, 20];
    private static readonly int[] Layouts10 = [0x102, 0x10201, 0x201];

    private readonly IReadOnlyList<VolumeDisk> _disks;
    private readonly LayoutHint _hint;
    private readonly Action<double>? _report;
    private readonly CancellationToken _cancellationToken;
    private readonly long _length;

    /// <summary>A level with its arrangement and size.</summary>
    private sealed record Shape(RaidLevel Level, int Layout, int Places, int Groups);

    /// <param name="Order">By place: the disk, -1 for the missing one.</param>
    /// <param name="IsKnownStart">A partition table or a volume label says where the data begins.</param>
    /// <param name="Matches">The anchors that lie right for this shape: the places they may be at, and the disks they were found on.</param>
    private sealed record Fit(Shape Shape, int Chunk, long DataStart, long Offset, LandmarkMap Map, int[] Order, int Votes, bool IsKnownStart, IReadOnlyList<(int[] Places, int[] Disks)> Matches, int Neutral = 0)
    {
        public double Part => (double)Votes / Math.Max(1, Anchors);

        /// <summary>The anchors that count.</summary>
        public int Anchors => Map.Anchors.Count - Neutral;
    }

    private LayoutFinder(IReadOnlyList<VolumeDisk> disks, LayoutHint hint, Action<double>? report, CancellationToken cancellationToken)
    {
        _disks = disks;
        _hint = hint;
        _report = report;
        _cancellationToken = cancellationToken;
        _length = disks.Min(disk => disk.Source!.Length);
    }

    /// <summary>The builds that fit, the best one first; empty when nothing tells the order.</summary>
    /// <param name="disks">The disks that are there, with their sources.</param>
    public static IReadOnlyList<LayoutCandidate> Find(IReadOnlyList<VolumeDisk> disks, LayoutHint hint, Action<double>? report, CancellationToken cancellationToken)
    {
        if (disks.Count < 2)
        {
            return [];
        }

        // all builds are tried on the same blocks: they are kept once per disk
        var cached = disks.Select(disk => disk with { Source = new CachedSource(new MemberData(disk.Source!, 0, disk.Source!.Length, disk.IsGone), disks.Count <= FewPlaces ? 200 : 60) }).ToList();
        return new LayoutFinder(cached, hint, report, cancellationToken).Find();
    }

    private IReadOnlyList<LayoutCandidate> Find()
    {
        if (_hint.Level == RaidLevel.Raid1)
        {
            return [Check(new ArrayBuild { Level = RaidLevel.Raid1, Disks = [.. _disks.Select(disk => (Guid?)disk.Id)] }, _disks)];
        }

        var sources = _disks.Select(disk => disk.Source!).ToList();
        var bases = Bases();
        var isOpen = _hint.Level is RaidLevel.Unknown or RaidLevel.Pool;
        var scanner = new LandmarkScanner(sources, isOpen || _hint.IsIncomplete && _hint.Level is RaidLevel.Raid5 or RaidLevel.Raid4, isOpen || _hint.IsIncomplete && _hint.Level == RaidLevel.Raid6);
        var total = bases.Sum(start => Math.Min(FirstRange, _length - start)) * 1.15;
        double read = 0;
        void Progress(long bytes) => _report?.Invoke(Math.Min(0.8, (read += bytes) / total * 0.8));
        foreach (var start in bases)
        {
            scanner.Scan(start, Math.Min(start + FirstRange, _length), Progress, _cancellationToken);
        }

        // the copies of superblocks, the MFT, the groups: they lie further behind. How far depends on the number of data disks, so all that are possible are looked at
        var dataDisks = Shapes().Select(shape => DataDisks(shape)).Distinct().ToList();
        foreach (var (near, start, length) in LandmarkMap.PlacesToLook(scanner.Found))
        {
            foreach (var position in dataDisks.Select(count => near + start / count))
            {
                scanner.Scan(position - (2L << 20), Math.Min(position + length + (2L << 20), _length), null, _cancellationToken);
            }
        }

        _report?.Invoke(0.85);
        var maps = LandmarkMap.Find(scanner.Found).ToList();
        if (maps.Exists(map => map.Kind == ContentKind.Ext))
        {
            var descriptors = LandmarkMap.ExtDescriptors(scanner.Found, (disk, offset, count) => Try(sources[disk], offset, count), sources.Count, _cancellationToken);
            maps = [.. maps.Select(map => map.Kind == ContentKind.Ext ? LandmarkMap.WithDescriptors(map, scanner.Found, descriptors) : map)];
        }

        var fits = new List<Fit>();
        foreach (var map in maps.Take(4))
        {
            fits.AddRange(Fits(map, scanner.Found, bases));
        }

        _report?.Invoke(0.88);
        var orders = fits.AsParallel().Select(fit => (Fit: fit, Best: BestOrders(fit))).ToDictionary(item => WithNeutral(item.Fit with { Votes = item.Best.Votes, Order = item.Best.Orders[0] }), item => item.Best.Orders, ReferenceEqualityComparer.Instance as IEqualityComparer<Fit>);
        fits = [.. orders.Keys];
        _report?.Invoke(0.9);
        var best = fits.Count == 0 ? 0 : fits.Max(fit => fit.Part);
        var isUnclear = fits.Count > 0 && fits[0].Map.Anchors.Count < FewAnchors;
        var builds = fits.Where(fit => fit.Part >= Math.Max(0.3, best * (isUnclear ? 0.85 : 0.7))).OrderByDescending(fit => fit.Part).ThenByDescending(fit => fit.IsKnownStart).ThenByDescending(fit => fit.Offset == 0).ThenBy(fit => fit.Shape.Places).ThenBy(fit => fit.DataStart)
            .Take(isUnclear ? 400 : 32).SelectMany(fit => orders[fit].SelectMany(order => Builds(fit with { Order = order })).Select(build => (Build: build, Fit: fit))).DistinctBy(item => Meaning(item.Build, item.Fit.Offset) + (item.Build.Level == RaidLevel.Raid6 ? item.Build.MdLayout : ""))
            .Take(isUnclear ? MaximumChecks : 120).ToList();
        var checkedOnes = Check(builds);
        if (checkedOnes.Count == 0 || !checkedOnes[0].IsReadable)
        {
            checkedOnes = [.. checkedOnes, .. TryAll(scanner.Found, bases)];
        }

        _report?.Invoke(1);
        return [.. checkedOnes.OrderByDescending(candidate => Math.Round(candidate.Score, 3)).DistinctBy(candidate => Key(candidate.Build)).Take(MaximumResults)];
    }

    /// <summary>Where the data may begin: at the start of the disks, or of a large partition all of them have (a NAS whose metadata is gone).</summary>
    private List<long> Bases()
    {
        var partitions = _disks.SelectMany(disk => disk.Table.Partitions.Where(partition => partition.Length > disk.Source!.Length / 10 && partition.End <= disk.Source.Length).Select(partition => partition.Start))
            .GroupBy(start => start).Where(group => group.Count() > _disks.Count / 2).Select(group => group.Key);
        return [.. partitions.Append(0).Where(start => start < _length).Distinct().Order().Take(3)];
    }

    /// <summary>The levels and rotations that are possible with these disks.</summary>
    private List<Shape> Shapes()
    {
        var count = _disks.Count;
        var shapes = new List<Shape>();
        void Add(RaidLevel level, IEnumerable<int> layouts, int places, int groups = 1)
        {
            if (ArrayGeometryPlaces(level, places, groups))
            {
                shapes.AddRange(layouts.Select(layout => new Shape(level, layout, places, groups)));
            }
        }

        var isOpen = _hint.Level is RaidLevel.Unknown or RaidLevel.Pool;
        IEnumerable<int> Missing(int tolerance) => _hint.Places > count ? [_hint.Places] : !isOpen && !_hint.IsIncomplete ? [count] : Enumerable.Range(isOpen ? count : count + 1, isOpen ? tolerance + 1 : tolerance);
        if (isOpen || _hint.Level == RaidLevel.Raid0)
        {
            Add(RaidLevel.Raid0, [-1], count);
        }

        if (isOpen || _hint.Level is RaidLevel.Raid5 or RaidLevel.Raid4 or RaidLevel.Raid50)
        {
            foreach (var places in Missing(1))
            {
                Add(RaidLevel.Raid5, Layouts5, places);
                for (var groups = 2; groups <= places / 3; groups++)
                {
                    Add(RaidLevel.Raid50, [0, 1, 2, 3], places, groups);
                }
            }
        }

        if (isOpen || _hint.Level is RaidLevel.Raid6 or RaidLevel.Raid60)
        {
            foreach (var places in Missing(2))
            {
                Add(RaidLevel.Raid6, Layouts6, places);
            }
        }

        if (isOpen || _hint.Level is RaidLevel.Raid10 or RaidLevel.Raid1E)
        {
            foreach (var places in Missing(1))
            {
                Add(RaidLevel.Raid10, Layouts10, places);
            }
        }

        return shapes;
    }

    private static bool ArrayGeometryPlaces(RaidLevel level, int places, int groups) => level switch
    {
        RaidLevel.Raid5 or RaidLevel.Raid10 => places >= 3,
        RaidLevel.Raid6 => places >= 4,
        RaidLevel.Raid50 => places % groups == 0,
        _ => places >= 2,
    };

    private static int DataDisks(Shape shape) => shape.Level switch
    {
        RaidLevel.Raid5 => shape.Places - 1,
        RaidLevel.Raid6 => shape.Places - 2,
        RaidLevel.Raid50 => shape.Places - shape.Groups,
        RaidLevel.Raid10 => Math.Max(1, shape.Places / 2),
        _ => shape.Places,
    };

    // ---- What the anchors say ------------------------------------------------------------------------------------------------------------

    private List<Fit> Fits(LandmarkMap map, IReadOnlyList<Landmark> landmarks, List<long> bases)
    {
        var known = KnownStarts(landmarks).ToHashSet();
        var tries = new List<(Shape Shape, int Chunk, long DataStart, long Offset)>();
        foreach (var shape in Shapes())
        {
            var rows = DataDisks(shape);
            foreach (var chunk in Chunks)
            {
                var starts = new HashSet<(long, long)>(known);
                foreach (var anchor in map.Anchors.Where(anchor => anchor.Targets.Length == 1).OrderBy(anchor => anchor.Targets[0]).Take(2).Append(map.Anchors[0]))
                {
                    var target = anchor.Targets[0];
                    if (shape.Level != RaidLevel.Raid10 || shape.Layout == 0x102)
                    {
                        // the file system begins with the array …
                        starts.Add((anchor.Position - target / (rows * (long)chunk) * chunk - target % chunk, 0));
                    }

                    // … or the data begins with the disk (a controller), and the file system somewhere in the array
                    foreach (var start in bases)
                    {
                        var row = (anchor.Position - start) / chunk;
                        var within = (anchor.Position - start) % chunk;
                        for (var column = 0; column < rows && anchor.Position >= start; column++)
                        {
                            starts.Add((start, (row * rows + column) * chunk + within - target));
                        }
                    }
                }

                tries.AddRange(starts.Where(item => item.Item1 >= 0 && item.Item2 >= 0 && item.Item1 % 512 == 0 && item.Item2 % 512 == 0).Select(item => (shape, chunk, item.Item1, item.Item2)));
            }
        }

        var fits = new List<Fit>();
        Parallel.ForEach(tries, new ParallelOptions { CancellationToken = _cancellationToken }, item =>
        {
            if (TryFit(map, item.Shape, item.Chunk, item.DataStart, item.Offset) is { } fit)
            {
                lock (fits)
                {
                    fits.Add(fit with { IsKnownStart = known.Contains((item.DataStart, item.Offset)) });
                }
            }
        });
        return [.. fits.OrderByDescending(fit => map.Anchors.Count < FewAnchors ? fit.Matches.Count : fit.Votes).ThenByDescending(fit => fit.IsKnownStart).ThenByDescending(fit => fit.Offset == 0).ThenBy(fit => fit.Shape.Places).ThenBy(fit => Array.IndexOf(Chunks, fit.Chunk)).Take(400)];
    }

    /// <summary>Partition tables and volume groups say where the data begins on the disk and where in the array the file system does.</summary>
    private IEnumerable<(long DataStart, long Offset)> KnownStarts(IReadOnlyList<Landmark> landmarks)
    {
        foreach (var header in landmarks.Where(item => item.Kind == LandmarkKind.PartitionTable).DistinctBy(item => item.Position).Take(4))
        {
            var start = header.Position - 512;
            var entries = new Fields(header.Content).At(512);
            for (var index = 0; index < 28; index++)
            {
                if (entries.UInt64(index * 128 + 32) is > 0 and < 1UL << 40 and var first)
                {
                    yield return (start, (long)first * 512);
                }
            }

            yield return (start, 0);
        }

        foreach (var label in landmarks.Where(item => item.Kind == LandmarkKind.VolumeLabel && item.Disk < _disks.Count).DistinctBy(item => item.Position).Take(4))
        {
            var start = label.Position - 512;
            var area = new BlockRange(_disks[label.Disk].Source!, start, _disks[label.Disk].Source!.Length - start);
            var group = LvmDetector.ReadGroup(new MetadataArea(area, 0, area.Length));
            foreach (var volume in (group?.LogicalVolumes ?? []).SelectMany(volume => volume.Segments.Where(segment => segment.Start == 0 && segment.Values.List("stripes").Count == 2)))
            {
                var first = group!.PhysicalVolumes.FirstOrDefault(physical => physical.Name == volume.Values.List("stripes")[0]);
                yield return (start, Units.Plus(Units.Bytes(first?.ExtentStart ?? 2048), Units.Times(Units.Bytes(group.ExtentSize), (long)LvmText.Number(volume.Values.List("stripes")[1]))));
            }

            foreach (var usual in (long[])[2048, 1152, 384, 8192, 5120])
            {
                yield return (start, usual * 512); // the first volume, when the text lies on another disk
            }
        }
    }

    /// <summary>Lets every anchor vote for the place of its disk, and gives each place the disk with the most votes.</summary>
    private Fit? TryFit(LandmarkMap map, Shape shape, int chunk, long dataStart, long offset)
    {
        var usable = _length - dataStart;
        if (usable < chunk || ArrayGeometry.Create(shape.Level, shape.Layout, chunk, shape.Groups, [.. Enumerable.Repeat(usable, shape.Places)]) is not { } geometry || offset >= geometry.Size)
        {
            return null;
        }

        var computed = _disks.Count;
        var useComputed = shape.Places == computed + 1 && shape.Level is RaidLevel.Raid5 or RaidLevel.Raid6;
        var votes = new double[shape.Places, computed + 1];
        var matches = new List<(int[] Places, int[] Disks)>();
        foreach (var anchor in map.Anchors)
        {
            var disks = useComputed ? anchor.Disks : anchor.Disks.Where(disk => disk < computed).ToArray();
            if (disks.Length == 0)
            {
                continue;
            }

            var places = new List<int>(2);
            foreach (var target in anchor.Targets)
            {
                var at = offset + target;
                if (at < 0 || at >= geometry.Size)
                {
                    continue;
                }

                foreach (var (place, position) in geometry.Locate(at).Copies)
                {
                    if (position + dataStart == anchor.Position)
                    {
                        places.Add(place);
                    }
                }
            }

            if (places.Count == 0)
            {
                continue;
            }

            foreach (var place in places)
            {
                foreach (var disk in disks)
                {
                    votes[place, disk] += 1.0 / disks.Length;
                }
            }

            matches.Add(([.. places], disks));
        }

        if (matches.Count == 0)
        {
            return null;
        }

        var order = Assign(votes, shape.Places, useComputed ? computed + 1 : computed);
        var hits = matches.Count(match => match.Places.Any(place => order[place] >= 0 && match.Disks.Contains(order[place])));
        return new Fit(shape, chunk, dataStart, offset, map, [.. order.Select(disk => disk == computed ? Computed : disk)], hits, false, matches);
    }

    /// <summary>
    /// Parity is the sum of the chunks of its row, and the checksums of some structures are linear: the sum of three valid ones is a valid one with a wrong number. What
    /// lies on a parity in this build says nothing against it.
    /// </summary>
    private Fit WithNeutral(Fit fit)
    {
        var (shape, usable) = (fit.Shape, _length - fit.DataStart);
        if (shape.Level is not (RaidLevel.Raid5 or RaidLevel.Raid6 or RaidLevel.Raid50) || ArrayGeometry.Create(shape.Level, shape.Layout, fit.Chunk, shape.Groups, [.. Enumerable.Repeat(usable, shape.Places)]) is not { } geometry)
        {
            return fit;
        }

        var places = fit.Order.ToList();
        var neutral = 0;
        foreach (var anchor in fit.Map.Anchors.Where(anchor => anchor.Position >= fit.DataStart && anchor.Position < _length))
        {
            var isRight = anchor.Targets.Any(target => fit.Offset + target >= 0 && fit.Offset + target < geometry.Size && geometry.Locate(fit.Offset + target).Copies.Any(copy => copy.Offset + fit.DataStart == anchor.Position));
            if (!isRight && anchor.Disks.All(disk => places.IndexOf(disk == _disks.Count ? Computed : disk) is >= 0 and var place && geometry.IsParity(place, anchor.Position - fit.DataStart)))
            {
                neutral++;
            }
        }

        return fit with { Neutral = neutral };
    }

    /// <summary>
    /// The orders that satisfy the most anchors. A chunk whose neighbours are empty looks the same on the disk with the parity, so few anchors leave several – the files
    /// decide between them.
    /// </summary>
    private (int Votes, List<int[]> Orders) BestOrders(Fit fit)
    {
        var (votes, orders) = (fit.Votes, new List<int[]> { fit.Order });
        if (fit.Map.Anchors.Count >= FewAnchors || fit.Shape.Places > FewPlaces)
        {
            return (votes, orders);
        }

        List<int> items = [.. Enumerable.Range(0, _disks.Count), .. Enumerable.Repeat(Computed, fit.Shape.Places - _disks.Count)];
        foreach (var order in Ways(items, fit.Shape.Places))
        {
            var count = fit.Matches.Count(match => match.Places.Any(place => match.Disks.Contains(order[place] == Computed ? _disks.Count : order[place])));
            if (count > votes)
            {
                (votes, orders) = (count, []);
            }

            if (count == votes)
            {
                orders.Add(order);
            }
        }

        return (votes, orders);
    }

    /// <summary>The disk of every place, by the most votes first; -1 where nothing voted.</summary>
    private static int[] Assign(double[,] votes, int places, int disks)
    {
        var order = Enumerable.Repeat(-1, places).ToArray();
        var used = new bool[disks];
        for (var round = 0; round < places; round++)
        {
            var (best, bestPlace, bestDisk) = (0.0, -1, -1);
            for (var place = 0; place < places; place++)
            {
                for (var disk = 0; disk < disks && order[place] < 0; disk++)
                {
                    if (!used[disk] && votes[place, disk] > best)
                    {
                        (best, bestPlace, bestDisk) = (votes[place, disk], place, disk);
                    }
                }
            }

            if (bestPlace < 0)
            {
                break;
            }

            order[bestPlace] = bestDisk;
            used[bestDisk] = true;
        }

        return order;
    }

    /// <summary>The builds of a fit: places and disks without a vote are combined in all ways that are few enough.</summary>
    private IEnumerable<ArrayBuild> Builds(Fit fit)
    {
        var free = Enumerable.Range(0, fit.Order.Length).Where(place => fit.Order[place] == -1).ToList();
        var rest = Enumerable.Range(0, _disks.Count).Except(fit.Order).ToList();
        rest.AddRange(Enumerable.Repeat(-1, Math.Max(0, free.Count - rest.Count)));
        foreach (var way in Ways(rest, free.Count).Take(24))
        {
            var order = (int[])fit.Order.Clone();
            for (var index = 0; index < free.Count; index++)
            {
                order[free[index]] = way[index];
            }

            yield return new ArrayBuild
            {
                Level = fit.Shape.Level, MdLayout = fit.Shape.Layout, ChunkSize = fit.Chunk, Groups = fit.Shape.Groups, DataStart = fit.DataStart, Disks = [.. order.Select(disk => disk < 0 ? (Guid?)null : _disks[disk].Id)],
            };
        }
    }

    private static IEnumerable<int[]> Ways(List<int> items, int count)
    {
        if (count == 0)
        {
            yield return [];
            yield break;
        }

        foreach (var first in items.Distinct().ToList())
        {
            var others = items.ToList();
            others.Remove(first);
            foreach (var way in Ways(others, count - 1))
            {
                yield return [first, .. way];
            }
        }
    }

    private static string Key(ArrayBuild build) => $"{build.Level};{build.MdLayout};{build.ChunkSize};{build.Groups};{build.DataStart};{string.Join(',', build.Disks)}";

    // ---- What the files say ----------------------------------------------------------------------------------------------------------------

    /// <summary>Opens the builds, several at once, the likeliest first; after a while the rest is left out.</summary>
    private IReadOnlyList<LayoutCandidate> Check(IReadOnlyList<(ArrayBuild Build, Fit Fit)> builds)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var candidates = new List<(LayoutCandidate Candidate, string Meaning, bool IsKnownStart)>();
        var done = 0;
        Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(builds, System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering), new ParallelOptions { CancellationToken = _cancellationToken, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) }, item =>
        {
            if (watch.Elapsed > MaximumChecking)
            {
                return;
            }

            var (build, fit) = item;
            var found = Check(build, _disks);
            found = found with
            {
                Score = 0.55 * fit.Part + 0.45 * found.Score, Hits = fit.Votes, Anchors = fit.Anchors, Kind = found.Kind == ContentKind.Unknown ? fit.Map.Kind : found.Kind, Label = found.Label.Length > 0 ? found.Label : fit.Map.Label,
            };
            lock (candidates)
            {
                candidates.Add((found, Meaning(build, fit.Offset), fit.IsKnownStart));
                _report?.Invoke(0.9 + 0.1 * ++done / builds.Count);
            }
        });

        // several builds may show the same files: the data beginning some rows later, a RAID 6 without its Q. The plainest stands for all of them
        return [.. candidates.OrderByDescending(item => Math.Round(item.Candidate.Score, 3)).ThenByDescending(item => item.IsKnownStart).ThenBy(item => item.Candidate.Build.Places).ThenBy(item => item.Candidate.Build.DataStart)
            .DistinctBy(item => item.Meaning).Select(item => item.Candidate)];
    }

    /// <summary>Where a file system at this place of the array lies on the disks: the same for builds that show the same files.</summary>
    private string Meaning(ArrayBuild build, long offset)
    {
        if (ArrayGeometry.Create(build.Level, build.MdLayout, build.ChunkSize, build.Groups, [.. Enumerable.Repeat(_length - build.DataStart, build.Places)]) is not { } geometry)
        {
            return Key(build);
        }

        var places = new System.Text.StringBuilder();
        for (var index = 0L; index < 96; index++)
        {
            var address = offset + index * 65536 + index * index * 1_048_576;
            if (address < geometry.Size)
            {
                var (place, position) = geometry.Locate(address).Copies[0];
                places.Append(build.Disks[place]?.ToString() ?? "-").Append(position + build.DataStart).Append(';');
            }
        }

        return places.ToString();
    }

    /// <summary>Opens what a build gives and looks how much of it makes sense: folders that can be read, files that begin and end as their kind does, the parity.</summary>
    public static LayoutCandidate Check(ArrayBuild build, IReadOnlyList<VolumeDisk> disks)
    {
        var result = VolumeBuilder.Build(disks, build, isQuick: true);
        var best = new LayoutCandidate { Build = build };
        foreach (var volume in result.Volumes.Where(volume => volume.HasFiles).Take(4))
        {
            var score = FileCheck.Score(volume);
            if (score > best.Score || best.Kind == ContentKind.Unknown)
            {
                best = best with { Score = score, Kind = volume.Kind, Label = volume.Label, IsReadable = score >= 0.5 };
            }

            volume.Close();
        }

        return best.Score > 0 && ParityCheck.Score(build, disks) is { } parity ? best with { Score = best.Score * (0.4 + 0.6 * parity) } : best;
    }

    // ---- Trying -------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Nothing tells its place (exFAT, FAT, HFS+, or too few structures): with few disks every order is tried. Where the data begins must be known from a partition
    /// table, or it begins with the disks.
    /// </summary>
    private List<LayoutCandidate> TryAll(IReadOnlyList<Landmark> landmarks, List<long> bases)
    {
        const int maximumDisks = 5;
        if (_disks.Count > maximumDisks)
        {
            return [];
        }

        var starts = landmarks.Where(item => item.Kind is LandmarkKind.PartitionTable or LandmarkKind.VolumeLabel).Select(item => item.Position - 512).Concat(bases).Distinct().Where(start => start >= 0).Take(4).ToList();
        var first = starts.SelectMany(start => Enumerable.Range(0, _disks.Count).Where(disk => IsStart(_disks[disk].Source!, start)).Select(disk => (Start: start, Disk: disk))).ToList();
        var found = new List<LayoutCandidate>();
        foreach (var (start, disk) in first)
        {
            var others = Enumerable.Range(0, _disks.Count).Where(other => other != disk).ToList();
            foreach (var shape in Shapes().Where(shape => shape.Places - _disks.Count <= 1))
            {
                var rest = others.Concat(Enumerable.Repeat(-1, shape.Places - _disks.Count)).ToList();
                foreach (var chunk in Chunks)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    if (ArrayGeometry.Create(shape.Level, shape.Layout, chunk, shape.Groups, [.. Enumerable.Repeat(_length - start, shape.Places)]) is not { } geometry)
                    {
                        continue;
                    }

                    var firstPlace = geometry.Locate(0).Copies[0].Place;
                    foreach (var way in Ways(rest, rest.Count))
                    {
                        List<int> order = [.. way];
                        order.Insert(firstPlace, disk);
                        var build = new ArrayBuild
                        {
                            Level = shape.Level, MdLayout = shape.Layout, ChunkSize = chunk, Groups = shape.Groups, DataStart = start, Disks = [.. order.Select(index => index < 0 ? (Guid?)null : _disks[index].Id)],
                        };
                        var candidate = Check(build, _disks);
                        if (candidate.IsReadable)
                        {
                            found.Add(candidate with { Score = candidate.Score * 0.9 });
                        }
                    }
                }
            }
        }

        return found;
    }

    private static bool IsStart(IBlockSource disk, long start) => PartitionReader.Read(new BlockRange(disk, start, disk.Length - start)).Partitions.Count > 0 || ContentReader.Read(new BlockRange(disk, start, disk.Length - start), 0) is not null;

    private static byte[] Try(IBlockSource source, long offset, int count)
    {
        try
        {
            return source.Read(offset, count);
        }
        catch (SourceLostException)
        {
            throw;
        }
        catch (IOException)
        {
            return [];
        }
    }
}

/// <summary>A disk whose blocks are kept, shared by everything that reads it.</summary>
internal sealed class CachedSource(MemberData disk, int keptBlocks) : IBlockSource
{
    private readonly MemberReader _reader = new(disk, isCached: true, keptBlocks);

    public long Length => disk.Length;

    public int SectorSize => disk.Source.SectorSize;

    public byte[] Read(long offset, int count)
    {
        if (offset < 0 || offset >= Length || count <= 0)
        {
            return [];
        }

        var data = new byte[Math.Min(count, Length - offset)];
        if (data.Length >= 1 << 20)
        {
            return disk.Source.Read(disk.Start + offset, data.Length); // scanning: nothing of it is asked for again
        }

        return _reader.TryRead(offset, data) ? data : _reader.IsLost ? throw new SourceLostException("The disk does not answer any more.") : throw new IOException("This part of the disk cannot be read.");
    }
}

/// <summary>Says how much of a file system makes sense, without knowing what should be in it.</summary>
internal static class FileCheck
{
    private const int MaximumFolders = 40;
    private const int MaximumFiles = 60;
    /// <summary>0: nothing can be read; 1: folders and files are as they should be.</summary>
    public static double Score(Volume volume)
    {
        IFileTree tree;
        IReadOnlyList<FileEntry> root;
        try
        {
            tree = volume.Files;
            root = tree.List(tree.Root);
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return 0;
        }

        var (goodFolders, badFolders, goodFiles, badFiles) = (1, 0, 0, 0);
        var open = new Queue<FileEntry>(root.Where(entry => entry.IsFolder));
        var files = new List<FileEntry>(root.Where(entry => entry.Kind == FileKind.File));
        while (open.Count > 0 && goodFolders + badFolders < MaximumFolders)
        {
            try
            {
                foreach (var entry in tree.List(open.Dequeue()))
                {
                    if (entry.IsFolder)
                    {
                        open.Enqueue(entry);
                    }
                    else if (entry.Kind == FileKind.File)
                    {
                        files.Add(entry);
                    }
                }

                goodFolders++;
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                badFolders++;
            }
        }

        foreach (var file in files.Where(file => file.Size > 0).OrderByDescending(file => FileTest.IsStrong(file.Name)).ThenByDescending(file => file.Size is > 100_000 and < FileTest.MaximumRead).Take(MaximumFiles))
        {
            switch (FileTest.Check(tree, file, volume.Kind == ContentKind.Btrfs))
            {
                case true:
                    goodFiles++;
                    break;
                case false:
                    badFiles++;
                    break;
            }
        }

        var folders = (double)goodFolders / (goodFolders + badFolders);
        return goodFiles + badFiles == 0 ? 0.5 + 0.4 * folders : 0.3 + 0.3 * folders + 0.4 * goodFiles / (goodFiles + badFiles);
    }
}

