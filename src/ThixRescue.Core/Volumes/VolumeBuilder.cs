using ThixRescue.Core.Encryption;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Volumes;

/// <summary>A disk that takes part, with what is known of it. Without a source it counts as missing.</summary>
internal sealed record VolumeDisk(Guid Id, string Name, IBlockSource? Source, IReadOnlyList<Membership> Memberships, PartitionTable Table, Func<bool>? IsGone = null);

/// <summary>
/// Puts everything together that lies on a set of disks: the arrays by their metadata (or one by a given build), arrays on arrays, volume groups over all of them, partitions,
/// and the file systems in them. Reads only what it needs to know that.
/// </summary>
internal sealed class VolumeBuilder
{
    /// <summary>An array on an array on a disk (RAID 50 of Linux md, a controller below it) is as deep as it gets.</summary>
    private const int MaximumLevels = 4;

    /// <summary>Blocks of 256 KiB that are kept of every disk of a pool.</summary>
    private const int KeptBlocks = 64;

    /// <summary>Disks of virtual machines in disks of virtual machines: deeper nobody looks.</summary>
    private const int MaximumNesting = 3;

    private readonly List<OpenedArray> _arrays = [];
    private readonly List<Volume> _volumes = [];
    private readonly List<(Membership Membership, Device Device)> _open = [];
    private readonly List<(string Id, IBlockSource Source)> _physicalVolumes = [];
    private readonly List<VirtualArray> _sources = [];
    private readonly List<PartitionContainer> _containers = [];

    /// <summary>A disk, or an array that was put together.</summary>
    private sealed record Device(string Name, IBlockSource Source, IReadOnlyList<Membership> Memberships, PartitionTable Table, Func<bool>? IsGone, bool IsDisk, bool IsComputed = false, Guid? DiskId = null);

    private readonly bool _isQuick;
    private readonly string _within;
    private readonly int _depth;

    /// <param name="within">The disks of a virtual machine that are put together; empty for real ones.</param>
    private VolumeBuilder(bool isQuick, string within = "", int depth = 0) => (_isQuick, _within, _depth) = (isQuick, within, depth);

    public sealed record Result(IReadOnlyList<OpenedArray> Arrays, IReadOnlyList<Volume> Volumes, IReadOnlyList<VirtualArray> Sources, IReadOnlyList<PartitionContainer> Containers);

    /// <param name="isQuick">Many builds are tried: inside of the array only volume groups are looked for, not the metadata of controllers, which lies in the last 32 MB.</param>
    public static Result Build(IReadOnlyList<VolumeDisk> disks, ArrayBuild? build = null, bool isQuick = false)
    {
        var builder = new VolumeBuilder(isQuick);
        if (build is null)
        {
            foreach (var disk in disks.Where(disk => disk.Source is not null))
            {
                builder.Add(new Device(disk.Name, disk.Source!, ArrayFinder.Outer(disk.Memberships), disk.Table, disk.IsGone, IsDisk: true, DiskId: disk.Id));
            }
        }
        else if (build.Level == RaidLevel.Unraid)
        {
            builder.AddUnraid(disks, build);
        }
        else
        {
            builder.AddBuild(disks, build);
        }

        return builder.Finish();
    }

    /// <summary>What lies in encrypted volumes that were opened with a key. They are put together at once: a file system or volume group may lie on several of them.</summary>
    /// <param name="opened">The readable contents, and the volumes they were.</param>
    public static Result BuildInside(IReadOnlyList<(IBlockSource Source, Volume Outer)> opened)
    {
        var builder = new VolumeBuilder(isQuick: false);
        foreach (var (source, outer) in opened)
        {
            builder.AddInside(source, outer.Location, outer.Name, outer.Partition);
        }

        var result = builder.Finish();
        foreach (var volume in result.Volumes)
        {
            (volume.IsDecrypted, volume.IsFromKey) = (true, true);
        }

        return result;
    }

    /// <summary>The disks of virtual machines alone, as they lie in a pool or volume group.</summary>
    internal static Result BuildMachines(IReadOnlyList<VirtualDisk> disks)
    {
        var builder = new VolumeBuilder(isQuick: false);
        builder.AddDisks(disks);
        return builder.Finish();
    }

    private Result Finish()
    {
        for (var level = 0; level < MaximumLevels && _open.Count > 0; level++)
        {
            AssembleOpen();
        }

        AddVolumeGroups();
        return new Result(_arrays, [.. _volumes.OrderByDescending(volume => volume.HasFiles).ThenByDescending(volume => volume.Problem == OpenProblem.None).ThenByDescending(volume => volume.Size)], _sources, _containers);
    }

    // ---- What lies on a disk or array --------------------------------------------------------------------------------------

    private void Add(Device device)
    {
        var areas = new List<(long Start, long End)>();
        foreach (var membership in device.Memberships)
        {
            areas.Add((membership.AreaStart, membership.AreaStart + membership.AreaLength));
            if (membership.Kind == MetadataKind.Lvm)
            {
                _physicalVolumes.Add((membership.MemberId, new BlockRange(device.Source, membership.AreaStart, membership.AreaLength)));
            }
            else
            {
                _open.Add((membership, device));
            }
        }

        bool IsTaken(long start) => areas.Exists(area => start >= area.Start && start < area.End);
        foreach (var partition in device.Table.Partitions.Where(partition => partition.Start < device.Source.Length && !IsTaken(partition.Start)))
        {
            AddVolume(new BlockRange(device.Source, partition.Start, partition.Length), device.Name, partition.Name, partition.Index, partition.Length, !device.IsDisk, device.IsComputed);
        }

        // a metadata area over the whole disk leaves nothing to lose; else partitions may be missing between the others
        if (!areas.Exists(area => area.Start <= 0 && area.End >= device.Source.Length))
        {
            _containers.Add(new PartitionContainer(device.Name, device.Source, device.Table, [.. areas, .. device.Table.Partitions.Select(partition => (partition.Start, partition.End))], device.DiskId));
        }

        if (device.Table.Partitions.Count == 0 && !IsTaken(0))
        {
            AddVolume(device.Source, device.Name, "", 0, device.Source.Length, !device.IsDisk, device.IsComputed);
        }
    }

    /// <param name="isShownAlways">Also without anything known in it: the content of an array is worth a line that says so.</param>
    private void AddVolume(IBlockSource source, string location, string name, int partition, long size, bool isShownAlways, bool isComputed = false)
    {
        var content = ContentReader.Read(source, 0);
        // LUKS keeps its description twice: the second one may be all that is left
        var closed = _isQuick ? null : VolumeLock.Read(content?.Kind ?? ContentKind.Luks, source);
        if (content is null && closed is null && !isShownAlways || content is { Kind: ContentKind.Swap })
        {
            return;
        }

        var kind = content?.Kind ?? closed?.Kind ?? ContentKind.Unknown;
        if (kind is ContentKind.BitLocker or ContentKind.Luks)
        {
            if (TryOpenWithoutKey(closed) is { } open)
            {
                AddInside(open, location, name, partition);
                return;
            }

            _volumes.Add(new Volume { Name = name, Location = location, Partition = partition, Kind = kind, Size = size, Devices = [source], IsComputed = isComputed, Lock = closed, Problem = closed is null ? OpenProblem.Damaged : OpenProblem.Encrypted });
            return;
        }

        if (kind == ContentKind.Apfs)
        {
            _volumes.AddRange(ContainerVolumes(source, location, partition, size, isComputed));
            return;
        }

        _volumes.Add(new Volume
        {
            Name = name, Location = location, Partition = partition, Kind = kind, Label = content?.Label ?? "", Size = size, Devices = [source], IsComputed = isComputed,
            Problem = FileSystems.FileTrees.CanOpen(kind) ? OpenProblem.None : OpenProblem.NoFiles,
        });
    }

    /// <summary>The content of an encrypted volume whose key lies open on the disk.</summary>
    internal static IBlockSource? TryOpenWithoutKey(VolumeLock? closed)
    {
        try
        {
            return closed?.OpenWithoutKey();
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }
    }

    /// <summary>The content of an encrypted volume: mostly a file system, which keeps the name of the volume, else a volume group, a part of an array or partitions.</summary>
    private void AddInside(IBlockSource source, string location, string name, int partition)
    {
        var table = PartitionReader.Read(source);
        var memberships = ArrayFinder.Outer(MetadataScanner.Scan(source, [.. table.Partitions.Where(part => part.Start < source.Length).Select(part => (part.Start, Math.Min(part.Length, source.Length - part.Start)))]));
        if (memberships.Count > 0 || table.Partitions.Count > 0 && ContentReader.Read(source, 0) is null)
        {
            Add(new Device(name.Length > 0 ? name : location, source, memberships, table, null, IsDisk: false));
            return;
        }

        var before = _volumes.Count;
        AddVolume(source, location, name, partition, source.Length, isShownAlways: true);
        _containers.Add(new PartitionContainer(name.Length > 0 ? name : location, source, table, [], null));
        for (var index = before; index < _volumes.Count; index++)
        {
            _volumes[index].IsDecrypted = true;
        }
    }

    /// <summary>The volumes that share a container of APFS. Each can become as large as the container.</summary>
    internal static IReadOnlyList<Volume> ContainerVolumes(IBlockSource source, string location, int partition, long size, bool isComputed = false, bool isLost = false, long start = 0, PartitionContainer? lostIn = null)
    {
        try
        {
            var container = new FileSystems.ApfsContainer(source);
            var volumes = FileSystems.ApfsTree.Volumes(container);
            if (volumes.Count > 0)
            {
                return
                [
                    .. volumes.Select(volume => new Volume
                    {
                        Location = location, Partition = partition, Kind = ContentKind.Apfs, Label = volume.Name, Size = size, Devices = [source], IsComputed = isComputed, IsLost = isLost, Start = start, Container = lostIn,
                        Problem = volume.Problem, Detail = volume.Problem == OpenProblem.Encrypted ? "FileVault" : volume.Problem == OpenProblem.Unsupported ? "macOS" : "", Opener = () => FileSystems.ApfsTree.Open(container, volume.Number),
                    }),
                ];
            }
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            // said below
        }

        return [new Volume { Location = location, Partition = partition, Kind = ContentKind.Apfs, Size = size, Devices = [source], IsComputed = isComputed, IsLost = isLost, Start = start, Container = lostIn, Problem = OpenProblem.Damaged }];
    }

    /// <summary>An array that was put together may carry the next one, a partition table or a file system.</summary>
    private void Inspect(string name, IBlockSource source)
    {
        var table = PartitionReader.Read(source);
        List<(long Start, long Length)> partitions = [.. table.Partitions.Where(partition => partition.Start < source.Length).Select(partition => (partition.Start, Math.Min(partition.Length, source.Length - partition.Start)))];
        var memberships = !_isQuick ? MetadataScanner.Scan(source, partitions)
            : [.. partitions.Append((0, source.Length)).SelectMany(area => LvmDetector.Detect(new MetadataArea(source, area.Item1, area.Item2)))];
        Add(new Device(name, source, ArrayFinder.Outer(memberships), table, null, IsDisk: false));
    }

    // ---- Arrays ----------------------------------------------------------------------------------------------------------------

    private void AssembleOpen()
    {
        // a pool of ZFS is made of all its parts, each of which is an array of its own
        var groups = _open.GroupBy(item => (item.Membership.Kind, item.Membership.Kind == MetadataKind.Zfs ? item.Membership.ArrayId.Split(':')[0] : item.Membership.ArrayId)).Select(group => group.ToList()).ToList();
        _open.Clear();
        foreach (var members in groups)
        {
            switch (members[0].Membership.Kind)
            {
                case MetadataKind.Btrfs:
                    AddBtrfs(members);
                    break;
                case MetadataKind.Zfs:
                    AddPool(members);
                    break;
                case MetadataKind.StorageSpaces or MetadataKind.DynamicDisk or MetadataKind.AppleFusion:
                    AddUnsupported(members);
                    break;
                default:
                    Assemble(members);
                    break;
            }
        }
    }

    private void Assemble(List<(Membership Membership, Device Device)> members)
    {
        var truth = members.Select(member => member.Membership).Where(membership => membership.Level != RaidLevel.Unknown).MaxBy(membership => membership.Events) ?? members[0].Membership;
        var array = new OpenedArray { Kind = truth.Kind, Name = Within(truth.ArrayName), Level = truth.Level, Places = truth.Places };
        if (members.TrueForAll(member => member.Membership.Place < 0 && member.Membership.Role is MemberRole.Spare or MemberRole.Journal))
        {
            return; // spare disks alone
        }

        if (members.Exists(member => member.Membership.IsReshaping))
        {
            _arrays.Add(array with { Problem = OpenProblem.Reshaping });
            return;
        }

        if (GeometryOf(truth, members) is not { } geometry)
        {
            _arrays.Add(array with { Problem = truth.Places > 0 && truth.Level != RaidLevel.Unknown && ArrayGeometry.IsKnown(truth.Level) ? OpenProblem.UnknownBuild : OpenProblem.Unsupported });
            return;
        }

        // the disks the array itself counts on; when they are too few, the one it lost last helps out, then the one before
        var chosen = new (Membership Membership, Device Device)?[truth.Places];
        var newest = members.Where(member => member.Membership.Role == MemberRole.Active).Select(member => member.Membership.Events).DefaultIfEmpty().Max();
        bool IsCurrent(Membership membership) => membership.Role == MemberRole.Active && (membership.Events == 0 || newest - membership.Events <= ArrayFinder.EventTolerance);
        var candidates = members.Where(member => member.Membership.Place >= 0 && member.Membership.Place < truth.Places).OrderByDescending(member => IsCurrent(member.Membership))
            .ThenByDescending(member => member.Membership.Events).ToList();
        var outdated = new List<int>();
        foreach (var member in candidates)
        {
            var place = member.Membership.Place;
            if (chosen[place] is not null || !IsCurrent(member.Membership) && geometry.IsReadable([.. chosen.Select(choice => choice is not null)]))
            {
                continue;
            }

            chosen[place] = member;
            if (!IsCurrent(member.Membership))
            {
                outdated.Add(place);
            }
        }

        array = array with { Missing = [.. Enumerable.Range(0, truth.Places).Where(place => chosen[place] is null)], Outdated = [.. outdated.Order()] };
        if (!geometry.IsReadable([.. chosen.Select(choice => choice is not null)]))
        {
            _arrays.Add(array with { Problem = OpenProblem.TooManyMissing });
            return;
        }

        _arrays.Add(array);
        var source = new VirtualArray(geometry, [.. chosen.Select(choice => choice is not { } member ? null : new MemberData(member.Device.Source, member.Membership.DataStart, LengthOf(member.Membership, member.Device), member.Device.IsGone))],
            isCached: members[0].Device.IsDisk);
        _sources.Add(source);
        Inspect(array.Name, truth.ArraySize > 0 && truth.ArraySize < source.Length ? new BlockRange(source, 0, truth.ArraySize) : source);
    }

    /// <summary>A name with the machine it is in: the volume groups of all machines that were set up the same way have the same name.</summary>
    private string Within(string name) => _within.Length == 0 ? name : $"{_within}/{name}";

    private static long LengthOf(Membership membership, Device device) => membership.DataLength > 0 ? membership.DataLength : Math.Max(0, device.Source.Length - membership.DataStart);

    private static ArrayGeometry? GeometryOf(Membership truth, List<(Membership Membership, Device Device)> members)
    {
        if (truth.Places is < 1 or > ArrayGeometry.MaximumPlaces)
        {
            return null;
        }

        var known = members.Where(member => member.Membership.Place >= 0 && member.Membership.Place < truth.Places).GroupBy(member => member.Membership.Place)
            .ToDictionary(group => group.Key, group => LengthOf(group.First().Membership, group.First().Device));
        if (known.Count == 0)
        {
            return null;
        }

        var usual = known.Values.Min();
        var groups = truth.Level is RaidLevel.Raid50 or RaidLevel.Raid60 && truth.MemberIds.Count > 0 ? truth.Places / truth.MemberIds.Count : 1;
        return ArrayGeometry.Create(truth.Level, truth.MdLayout, truth.ChunkSize, groups, [.. Enumerable.Range(0, truth.Places).Select(place => known.GetValueOrDefault(place, usual))]);
    }

    private void AddBtrfs(List<(Membership Membership, Device Device)> members)
    {
        var first = members.MaxBy(member => member.Membership.Events);
        _volumes.Add(new Volume
        {
            Location = Within(first.Membership.ArrayName), Label = first.Membership.ArrayName, Kind = ContentKind.Btrfs, Size = first.Membership.ArraySize > 0 ? first.Membership.ArraySize : members.Sum(member => member.Membership.DataLength),
            Devices = [.. members.Select(member => new BlockRange(member.Device.Source, member.Membership.AreaStart, member.Membership.AreaLength))],
        });
        var missing = Enumerable.Range(0, first.Membership.Places).Except(members.Select(member => member.Membership.Place)).ToList();
        _arrays.Add(new OpenedArray { Kind = MetadataKind.Btrfs, Name = Within(first.Membership.ArrayName), Level = first.Membership.Level, Places = first.Membership.Places, Missing = missing });
    }

    private void AddUnsupported(List<(Membership Membership, Device Device)> members)
    {
        var truth = members.MaxBy(member => member.Membership.Events).Membership;
        _arrays.Add(new OpenedArray { Kind = truth.Kind, Name = Within(truth.ArrayName), Level = truth.Level, Places = truth.Places, Problem = OpenProblem.Unsupported });
        _volumes.Add(new Volume { Name = truth.ArrayName, Location = _within, Size = truth.ArraySize, Problem = OpenProblem.Unsupported, Detail = truth.Kind switch { MetadataKind.StorageSpaces => "Storage Spaces", MetadataKind.AppleFusion => "Fusion Drive", _ => "LDM" } });
    }

    /// <summary>A pool of ZFS: one volume with all its datasets, and the disks of virtual machines in it.</summary>
    private void AddPool(List<(Membership Membership, Device Device)> members)
    {
        var active = members.Where(member => member.Membership.Role is not MemberRole.Spare && member.Membership.Places > 0).ToList();
        if (active.Count == 0)
        {
            return; // spare disks and caches alone
        }

        var before = _arrays.Count;
        foreach (var part in active.GroupBy(member => member.Membership.ArrayId).Select(group => group.ToList()))
        {
            var truth = part.MaxBy(member => member.Membership.Events).Membership;
            var newest = truth.Events;
            var missing = Enumerable.Range(0, truth.Places).Except(part.Select(member => member.Membership.Place)).ToList();
            var spare = truth.Level switch { RaidLevel.RaidZ1 => 1, RaidLevel.RaidZ2 => 2, RaidLevel.RaidZ3 => 3, RaidLevel.Raid1 => truth.Places - 1, _ => 0 };
            // an outdated disk is computed like a missing one, as long as the others are enough; it is never mistaken for a current one, because every block has a checksum
            List<int> outdated = [.. part.Where(member => member.Membership.Place >= 0 && member.Membership.Events < newest).Select(member => member.Membership.Place).Order()];
            var isComputed = missing.Count + outdated.Count <= spare;
            _arrays.Add(new OpenedArray
            {
                Kind = MetadataKind.Zfs, Name = Within(truth.ArrayName), Level = truth.Level, Places = truth.Places, Missing = isComputed ? [.. missing.Concat(outdated).Order()] : missing, Outdated = isComputed ? [] : outdated,
                Problem = missing.Count > spare ? OpenProblem.TooManyMissing : OpenProblem.None,
            });
        }

        var name = active[0].Membership.ArrayName;
        IReadOnlyList<IBlockSource> sources = [.. active.Select(member => new CachedSource(new MemberData(member.Device.Source, member.Membership.AreaStart, member.Membership.AreaLength, member.Device.IsGone), KeptBlocks))];
        var size = active.Select(member => member.Membership).DistinctBy(membership => membership.ArrayId).Sum(membership => membership.ArraySize);
        FileSystems.ZfsPool? pool = null;
        IReadOnlyList<VirtualDisk> disks;
        try
        {
            pool = FileSystems.ZfsPool.Open(sources);
            var tree = FileSystems.ZfsTree.Open(pool);
            AddMissingParts(pool, before);
            disks = [.. tree.Disks.Select(disk => new VirtualDisk(Within(disk.Name), disk.Source.Length) { Source = disk.Source })];
            _volumes.Add(new Volume { Location = Within(name), Label = name, Kind = ContentKind.Zfs, Size = size, Opener = () => FileSystems.ZfsTree.Open(pool), Disks = disks }.WithFiles(tree));
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            if (pool is not null)
            {
                AddMissingParts(pool, before);
            }

            _volumes.Add(new Volume { Name = name, Location = _within, Kind = ContentKind.Zfs, Size = size, Problem = _arrays.Skip(before).Any(array => array.Problem == OpenProblem.TooManyMissing) ? OpenProblem.TooManyMissing : OpenProblem.Damaged, Detail = exception.Message });
            return;
        }

        AddDisks(disks);
    }

    /// <summary>Parts of a pool of which no disk is here at all. Files lie on them – unless it is only the log, which nothing but a crash needs.</summary>
    /// <param name="before">Where the arrays of this pool begin.</param>
    private void AddMissingParts(FileSystems.ZfsPool pool, int before)
    {
        var array = new OpenedArray { Kind = MetadataKind.Zfs, Name = Within(pool.Name), Level = RaidLevel.Pool, Places = pool.Places };
        if (pool.Missing.Count > 0 && _arrays.Skip(before).All(part => part.Problem == OpenProblem.None))
        {
            _arrays.Add(array with { Missing = pool.Missing, Problem = OpenProblem.TooManyMissing });
        }

        if (pool.MissingLogs.Count > 0)
        {
            _arrays.Add(array with { Missing = pool.MissingLogs, IsLog = true });
        }
    }

    // ---- A given build ------------------------------------------------------------------------------------------------------------

    private void AddBuild(IReadOnlyList<VolumeDisk> disks, ArrayBuild build)
    {
        var members = build.Disks.Select(id => id is null ? null : disks.FirstOrDefault(disk => disk.Id == id && disk.Source is not null)).ToList();
        var array = new OpenedArray { Level = build.Level, Places = build.Places, Missing = [.. Enumerable.Range(0, build.Places).Where(place => members[place] is null)] };
        if (Assemble(build, members) is not { } source)
        {
            _arrays.Add(array with { Problem = members.TrueForAll(member => member is null) ? OpenProblem.TooManyMissing : OpenProblem.UnknownBuild });
            return;
        }

        if (!source.Geometry.IsReadable([.. members.Select(member => member is not null)]))
        {
            _arrays.Add(array with { Problem = OpenProblem.TooManyMissing });
            return;
        }

        _arrays.Add(array);
        _sources.Add(source);
        Inspect("", source);
    }

    /// <summary>The array of a build; null when its values do not make one.</summary>
    public static VirtualArray? Assemble(ArrayBuild build, IReadOnlyList<VolumeDisk?> members)
    {
        var present = members.Where(member => member?.Source is not null).Select(member => member!.Source!.Length - build.DataStart).ToList();
        if (present.Count == 0 || build.DataStart < 0)
        {
            return null;
        }

        var usual = build.DataLength > 0 ? build.DataLength : present.Min();
        var isUneven = build.Level is RaidLevel.Raid0 or RaidLevel.Linear && build.DataLength == 0;
        long[] lengths = [.. members.Select(member => isUneven && member?.Source is { } source ? source.Length - build.DataStart : usual)];
        return ArrayGeometry.Create(build.Level, build.MdLayout, build.ChunkSize, build.Groups, lengths) is not { } geometry ? null
            : new VirtualArray(geometry, [.. members.Select((member, place) => member?.Source is null ? null : new MemberData(member.Source, build.DataStart, lengths[place], member.IsGone))], isCached: members.All(member => member?.Source is not CachedSource));
    }

    /// <summary>Unraid: every disk has files of its own; the first place is the parity, and one missing disk is the XOR of all others.</summary>
    private void AddUnraid(IReadOnlyList<VolumeDisk> disks, ArrayBuild build)
    {
        var members = build.Disks.Select(id => id is null ? null : disks.FirstOrDefault(disk => disk.Id == id && disk.Source is not null)).ToList();
        var missing = Enumerable.Range(0, members.Count).Where(place => members[place] is null).ToList();
        _arrays.Add(new OpenedArray { Level = RaidLevel.Unraid, Places = members.Count, Missing = missing });
        foreach (var disk in members.OfType<VolumeDisk>())
        {
            Add(new Device(disk.Name, disk.Source!, [], disk.Table, disk.IsGone, IsDisk: true));
        }

        if (missing is [> 0])
        {
            var computed = new ComputedDisk([.. members.OfType<VolumeDisk>().Select(disk => disk.Source!)]);
            Add(new Device("", computed, [], PartitionReader.Read(computed), null, IsDisk: true, IsComputed: true));
        }
    }

    // ---- Volume groups --------------------------------------------------------------------------------------------------------------

    private void AddVolumeGroups()
    {
        var groups = _physicalVolumes.Select(volume => LvmDetector.ReadGroup(new MetadataArea(volume.Source, 0, volume.Source.Length))).OfType<LvmVolumeGroup>()
            .GroupBy(group => group.Id).Select(versions => versions.MaxBy(group => group.Sequence)!);
        var disks = new List<VirtualDisk>();
        foreach (var group in groups)
        {
            var present = new Dictionary<string, IBlockSource>();
            foreach (var (id, source) in _physicalVolumes)
            {
                present.TryAdd(id, source);
            }

            _arrays.Add(new OpenedArray
            {
                Kind = MetadataKind.Lvm, Name = Within(group.Name), Level = RaidLevel.Pool, Places = group.PhysicalVolumes.Count,
                Missing = [.. Enumerable.Range(0, group.PhysicalVolumes.Count).Where(place => !present.ContainsKey(group.PhysicalVolumes[place].Id))],
            });
            foreach (var volume in LogicalVolumes.Open(group, present))
            {
                var path = Within($"{group.Name}/{volume.Name}");
                if (volume.Source is not null)
                {
                    disks.Add(new VirtualDisk(path, volume.Source.Length) { Source = volume.Source });
                    continue;
                }

                var isKnown = volume.Type is "striped" or "linear" or "thin" or "mirror" or "cache" or "writecache" || volume.Type.StartsWith("raid", StringComparison.Ordinal);
                _volumes.Add(new Volume { Name = volume.Name, Location = Within(group.Name), Size = volume.Size, Problem = isKnown ? OpenProblem.TooManyMissing : OpenProblem.Unsupported, Detail = isKnown ? "" : volume.Type });
            }
        }

        AddDisks(disks);
    }

    // ---- Disks of virtual machines ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Logical volumes and the disks in a pool. Most hold a file system or have partitions of their own. One of a virtual machine may carry a volume group, a pool or a part of an array just like
    /// a real disk; it is put together with the other disks of the same machine only.
    /// </summary>
    private void AddDisks(IReadOnlyList<VirtualDisk> disks)
    {
        var members = new List<MachineDisk>();
        foreach (var disk in disks)
        {
            var table = PartitionReader.Read(disk.Source!);
            if (!_isQuick && _depth < MaximumNesting && MembershipsOf(disk.Source!, table) is { Count: > 0 } memberships)
            {
                members.Add(new MachineDisk(disk, table, memberships));
            }
            else
            {
                AddDisk(disk, table);
            }
        }

        foreach (var group in MachineDisks.Group(members))
        {
            var inner = new VolumeBuilder(_isQuick, MachineDisks.NameOf(group), _depth + 1);
            foreach (var member in group)
            {
                inner.Add(new Device(member.Disk.Path, member.Disk.Source!, member.Memberships, member.Table, null, IsDisk: false));
            }

            // its containers stay out: nobody looks for lost partitions in every machine of a pool
            var result = inner.Finish();
            _arrays.AddRange(result.Arrays);
            _sources.AddRange(result.Sources);
            foreach (var volume in result.Volumes)
            {
                volume.Disks = volume.Disks.Count > 0 ? volume.Disks : [.. group.Select(member => member.Disk)];
                _volumes.Add(volume);
            }
        }
    }

    /// <summary>What a disk of a virtual machine is a part of. Where a file system begins, that one counts: what it was formatted over is often still there.</summary>
    private static IReadOnlyList<Membership> MembershipsOf(IBlockSource source, PartitionTable table)
    {
        var partitions = table.Partitions.Where(partition => partition.Start < source.Length).Select(partition => (partition.Start, Math.Min(partition.Length, source.Length - partition.Start)));
        return [.. ArrayFinder.Outer(MetadataScanner.ScanVirtual(source, [.. partitions])).Where(membership => membership is not ({ Kind: MetadataKind.Zfs or MetadataKind.Lvm } or { Level: RaidLevel.Raid1, Kind: MetadataKind.LinuxRaid })
            || ContentReader.Read(new BlockRange(source, membership.AreaStart, membership.AreaLength), 0) is null)];
    }

    /// <summary>A logical volume, or the disk of a virtual machine with ordinary partitions.</summary>
    private void AddDisk(VirtualDisk disk, PartitionTable table)
    {
        var source = disk.Source!;
        if (table.Partitions.Count == 0 || ContentReader.Read(source, 0) is not null)
        {
            AddVolume(source, disk.Path[..Math.Max(0, disk.Path.LastIndexOf('/'))], disk.Name, 0, source.Length, isShownAlways: true);
            return;
        }

        var before = _volumes.Count;
        foreach (var partition in table.Partitions.Where(partition => partition.Start < source.Length))
        {
            AddVolume(new BlockRange(source, partition.Start, partition.Length), disk.Path, partition.Name, partition.Index, partition.Length, isShownAlways: true);
        }

        foreach (var volume in _volumes.Skip(before))
        {
            volume.Disks = [disk];
        }
    }
}

/// <summary>A missing disk of an Unraid array: the XOR of all others, shorter ones count as empty behind their end.</summary>
internal sealed class ComputedDisk(IReadOnlyList<IBlockSource> others) : IBlockSource
{
    public long Length { get; } = others.Max(source => source.Length);

    public int SectorSize => 512;

    public byte[] Read(long offset, int count)
    {
        if (offset < 0 || offset >= Length || count <= 0)
        {
            return [];
        }

        var result = new byte[Math.Min(count, Length - offset)];
        var parts = new byte[others.Count][];
        Parallel.For(0, others.Count, index => parts[index] = others[index].Read(offset, result.Length));
        foreach (var part in parts)
        {
            ParityMath.Xor(result.AsSpan(0, part.Length), part);
        }

        return result;
    }
}
