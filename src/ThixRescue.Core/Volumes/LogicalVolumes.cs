using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Volumes;

/// <summary>Parts of other sources one behind the other; a part without a source cannot be read.</summary>
internal sealed class JoinedSource : IBlockSource
{
    private readonly List<(long Start, long Length, IBlockSource? Source)> _parts = [];

    public long Length { get; private set; }

    public int SectorSize => 512;

    public void Add(long length, IBlockSource? source)
    {
        _parts.Add((Length, length, source));
        Length += length;
    }

    public byte[] Read(long offset, int count)
    {
        if (offset < 0 || offset >= Length || count <= 0)
        {
            return [];
        }

        var wanted = (int)Math.Min(count, Length - offset);
        var index = FindPart(offset);
        if (_parts[index] is { Source: { } only } single && offset + wanted <= single.Start + single.Length)
        {
            return Whole(only.Read(offset - single.Start, wanted), wanted);
        }

        var result = new byte[wanted];
        for (var done = 0; done < wanted; index++)
        {
            var (start, length, source) = _parts[index];
            var within = offset + done - start;
            var size = (int)Math.Min(length - within, wanted - done);
            Whole(source?.Read(within, size) ?? throw new IOException("This part lies on a disk that is missing."), size).CopyTo(result, done);
            done += size;
        }

        return result;
    }

    private static byte[] Whole(byte[] data, int wanted) => data.Length == wanted ? data : throw new IOException("This part lies behind the end of its disk.");

    private int FindPart(long offset)
    {
        var (low, high) = (0, _parts.Count - 1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            (low, high) = _parts[middle].Start <= offset ? (middle, high) : (low, middle - 1);
        }

        return low;
    }
}

/// <summary>A volume of a volume group; <see cref="Source"/> is null when its kind is not known (<see cref="Type"/>) or nothing of it is there.</summary>
internal sealed record LogicalVolume(string Name, long Size, string Type, IBlockSource? Source);

/// <summary>
/// The logical volumes of an LVM group: their segments on the physical volumes – linear, striped, mirrored, as RAID 4, 5, 6 or 10 of LVM itself, or thin. Volumes over
/// a missing disk are readable as far as they do not lie on it.
/// </summary>
internal sealed class LogicalVolumes
{
    private const int MaximumDepth = 8;
    private const int Sector = 512;

    private readonly LvmVolumeGroup _group;
    private readonly IReadOnlyDictionary<string, IBlockSource> _physical;
    private readonly Dictionary<string, IBlockSource?> _opened = [];
    private readonly Dictionary<string, ThinPool?> _pools = [];
    private readonly long _extent;

    /// <param name="physical">The physical volumes that are there, by their id: the whole area with its label.</param>
    private LogicalVolumes(LvmVolumeGroup group, IReadOnlyDictionary<string, IBlockSource> physical) =>
        (_group, _physical, _extent) = (group, physical, Units.Bytes(group.ExtentSize));

    public static IReadOnlyList<LogicalVolume> Open(LvmVolumeGroup group, IReadOnlyDictionary<string, IBlockSource> physical)
    {
        var volumes = new LogicalVolumes(group, physical);
        return volumes._extent <= 0 ? [] : [.. group.LogicalVolumes
            .Where(volume => volume.IsVisible && volume.Segments.Count > 0 && volume.Segments[0].Type is not ("thin-pool" or "cache-pool"))
            .Select(volume => new LogicalVolume(volume.Name, volume.Segments.Sum(segment => volumes.Bytes(segment.Count)), volume.Segments[0].Type, volumes.OpenVolume(volume.Name, 0)))];
    }

    private long Bytes(ulong extents) => Units.Times(_extent, Units.Counter(extents));

    private IBlockSource? OpenVolume(string name, int depth)
    {
        if (_opened.TryGetValue(name, out var known))
        {
            return known;
        }

        _opened[name] = null; // a volume that contains itself ends here
        if (depth > MaximumDepth || _group.LogicalVolumes.FirstOrDefault(volume => volume.Name == name) is not { Segments.Count: > 0 } found)
        {
            return null;
        }

        var joined = new JoinedSource();
        var isAnyThere = false;
        foreach (var segment in found.Segments.OrderBy(segment => segment.Start))
        {
            var length = Bytes(segment.Count);
            if (length <= 0 || Bytes(segment.Start) != joined.Length)
            {
                return null; // a gap or an overlap: the text is damaged
            }

            var source = OpenSegment(segment, length, depth);
            isAnyThere |= source is not null;
            joined.Add(length, source);
        }

        return _opened[name] = isAnyThere ? joined : null;
    }

    private IBlockSource? OpenSegment(LvmSegment segment, long length, int depth)
    {
        var values = segment.Values;
        switch (segment.Type)
        {
            case "striped" or "linear":
                var parts = Pairs(values.List("stripes")).Select(stripe => Area(stripe.Name, stripe.Extent, depth)).ToList();
                if (parts.Count <= 1)
                {
                    return parts.Count == 0 ? null : Part(parts[0], length);
                }

                return Striped(RaidLevel.Raid0, -1, values, parts, length / parts.Count);
            case "mirror":
                return Striped(RaidLevel.Raid1, -1, values, [.. Pairs(values.List("mirrors")).Select(mirror => Area(mirror.Name, mirror.Extent, depth))], length);
            case "thin":
                return OpenPool(values.Text("thin_pool"), depth)?.OpenDevice(values.Number("device_id"), length, values.Text("external_origin") is { Length: > 0 } origin ? OpenVolume(origin, depth + 1) : null);
            case "cache" or "writecache":
                return OpenVolume(values.Text("origin"), depth + 1);
            case "vdo" or "error" or "snapshot":
                return null;
            case "zero":
                return new EmptySource(length);
        }

        if (LevelOf(segment.Type) is not var (level, layout))
        {
            return null;
        }

        // "five_rmeta_0", "five_rimage_0", …: bitmap and data of every member
        var members = values.List("raids").Where((_, index) => index % 2 == 1).Select(image => OpenVolume(image, depth + 1)).ToList();
        var data = level switch { RaidLevel.Raid1 => 1, RaidLevel.Raid10 => Math.Max(1, members.Count / 2), RaidLevel.Raid0 => members.Count, RaidLevel.Raid6 => members.Count - 2, _ => members.Count - 1 };
        return data <= 0 ? null : Striped(level, layout, values, members, length / data);
    }

    private static (RaidLevel Level, int Layout)? LevelOf(string type) => type switch
    {
        "raid0" or "raid0_meta" => (RaidLevel.Raid0, -1),
        "raid1" => (RaidLevel.Raid1, -1),
        "raid4" => (RaidLevel.Raid4, 4),
        "raid5" or "raid5_ls" => (RaidLevel.Raid5, 2),
        "raid5_la" => (RaidLevel.Raid5, 0),
        "raid5_ra" => (RaidLevel.Raid5, 1),
        "raid5_rs" => (RaidLevel.Raid5, 3),
        "raid5_n" => (RaidLevel.Raid5, 5),
        "raid6" or "raid6_zr" => (RaidLevel.Raid6, 8),
        "raid6_nr" => (RaidLevel.Raid6, 9),
        "raid6_nc" => (RaidLevel.Raid6, 10),
        "raid6_la_6" => (RaidLevel.Raid6, 16),
        "raid6_ra_6" => (RaidLevel.Raid6, 17),
        "raid6_ls_6" => (RaidLevel.Raid6, 18),
        "raid6_rs_6" => (RaidLevel.Raid6, 19),
        "raid6_n_6" => (RaidLevel.Raid6, 5),
        "raid10" or "raid10_near" => (RaidLevel.Raid10, 0x102),
        _ => null,
    };

    private static IBlockSource? Striped(RaidLevel level, int layout, LvmSection values, List<IBlockSource?> members, long memberLength)
    {
        var chunk = (int)Math.Min(values.Number("stripe_size"), ArrayGeometry.MaximumChunk / Sector) * Sector;
        return members.Count == 0 || members.TrueForAll(member => member is null) || ArrayGeometry.Create(level, layout, chunk, 1, [.. members.Select(_ => memberLength)]) is not { } geometry ? null
            : new VirtualArray(geometry, [.. members.Select(member => member is null ? null : new MemberData(member, 0, memberLength))], isCached: false);
    }

    private static IEnumerable<(string Name, ulong Extent)> Pairs(IReadOnlyList<string> list)
    {
        for (var index = 0; index + 1 < list.Count; index += 2)
        {
            yield return (list[index], LvmText.Number(list[index + 1]));
        }
    }

    /// <summary>What begins at an extent of a physical volume – or of another logical one: both may stand there.</summary>
    private IBlockSource? Area(string name, ulong extent, int depth)
    {
        if (_group.PhysicalVolumes.FirstOrDefault(volume => volume.Name == name) is { } physical)
        {
            return _physical.TryGetValue(physical.Id, out var source) && Units.Plus(Units.Bytes(physical.ExtentStart), Bytes(extent)) is var start && start < source.Length
                ? new BlockRange(source, start, source.Length - start) : null;
        }

        return OpenVolume(name, depth + 1) is { } volume && Bytes(extent) < volume.Length ? new BlockRange(volume, Bytes(extent), volume.Length) : null;
    }

    private static IBlockSource? Part(IBlockSource? source, long length) => source is null ? null : new BlockRange(source, 0, length);

    private ThinPool? OpenPool(string name, int depth)
    {
        if (_pools.TryGetValue(name, out var known))
        {
            return known;
        }

        var segment = _group.LogicalVolumes.FirstOrDefault(volume => volume.Name == name)?.Segments.FirstOrDefault(candidate => candidate.Type == "thin-pool");
        return _pools[name] = segment is not null && OpenVolume(segment.Values.Text("metadata"), depth + 1) is { } metadata && OpenVolume(segment.Values.Text("pool"), depth + 1) is { } data
            ? ThinPool.Open(metadata, data) : null;
    }
}

/// <summary>Nothing but zeros.</summary>
internal sealed class EmptySource(long length) : IBlockSource
{
    public long Length => length;

    public int SectorSize => 512;

    public byte[] Read(long offset, int count) => offset < 0 || offset >= length || count <= 0 ? [] : new byte[Math.Min(count, length - offset)];
}
