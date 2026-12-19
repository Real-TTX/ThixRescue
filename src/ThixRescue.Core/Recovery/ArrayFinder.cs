using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery;

/// <summary>
/// Sorts the known disks into their arrays. First what the metadata says, then the relations of the contents (<see cref="RelationFinder"/>) – also to add a
/// disk without metadata to an array that misses one –, then traces of one file system or partition table on several disks, at last what only the sizes
/// suggest. Every array says what it rests on.
/// </summary>
public static class ArrayFinder
{
    /// <summary>An md member may be one event behind the others after a power cut without having missed anything.</summary>
    internal const int EventTolerance = 1;

    public static IReadOnlyList<FoundArray> Find(IReadOnlyList<KnownDisk> disks)
    {
        var arrays = FromMetadata(disks);
        AddByContents(disks, arrays);
        AddByTraces(disks, arrays);
        AddBySize(disks, arrays);
        return arrays;
    }

    // ---- Metadata --------------------------------------------------------------------------------------------------

    private sealed record Part(MetadataKind Kind, string ArrayId, List<(KnownDisk Disk, Membership Membership)> Members)
    {
        public long DataLength { get; } = Members.Max(member => Weight(member.Membership));

        public static long Weight(Membership membership) => membership.DataLength > 0 ? membership.DataLength : membership.AreaLength;
    }

    private static List<FoundArray> FromMetadata(IReadOnlyList<KnownDisk> disks)
    {
        var parts = disks
            .SelectMany(disk => Outer(disk.Memberships).Select(membership => (Disk: disk, Membership: Complete(membership, disks))))
            .GroupBy(member => (member.Membership.Kind, member.Membership.ArrayId))
            .Select(group => new Part(group.Key.Kind, group.Key.ArrayId, [.. group]))
            .ToList();

        // what makes up most of a disk decides where it belongs. The small system partitions of a NAS are mirrored over all its disks, also over those of
        // different volumes: they join nothing.
        var largest = parts.SelectMany(part => part.Members).GroupBy(member => member.Disk.Id).ToDictionary(group => group.Key, group => group.Max(member => Part.Weight(member.Membership)));
        bool IsMajor(KnownDisk disk, Membership membership) => Part.Weight(membership) >= largest[disk.Id] / 10;
        var sets = new DisjointSets<Guid>();
        foreach (var part in parts)
        {
            sets.Join(part.Members.Where(member => IsMajor(member.Disk, member.Membership)).Select(member => member.Disk.Id));
        }

        var arrays = new List<FoundArray>();
        foreach (var ids in sets.Groups())
        {
            var own = parts.Where(part => part.Members.Any(member => ids.Contains(member.Disk.Id) && IsMajor(member.Disk, member.Membership)))
                .OrderBy(part => part.Members[0].Membership.Level == RaidLevel.Pool).ThenByDescending(part => part.DataLength).ThenBy(part => part.ArrayId, StringComparer.Ordinal).ToList();
            var minor = parts.Except(own).Where(part => part.Members.Any(member => ids.Contains(member.Disk.Id)));
            arrays.Add(Describe(ids, own[0], own.Count > 1 || minor.Any() ? [.. own.Concat(minor)] : []));
        }

        return arrays;
    }

    /// <summary>A volume group or file system inside an array is no membership of the disk: the array is.</summary>
    internal static IReadOnlyList<Membership> Outer(IReadOnlyList<Membership> memberships) => [.. memberships.Where(membership =>
        !IsInnerKind(membership.Kind) || !memberships.Any(other => !IsInnerKind(other.Kind)
            && other.AreaStart <= membership.AreaStart && other.AreaStart + other.AreaLength >= membership.AreaStart + membership.AreaLength))];

    /// <summary>
    /// Memberships that say less than another disk knows: a physical volume that lost its volume group is named by the others of the group, and the disks of a
    /// ZFS pool without redundancy, each a vdev of its own, are one striped array.
    /// </summary>
    private static Membership Complete(Membership membership, IReadOnlyList<KnownDisk> disks)
    {
        if (membership is { Kind: MetadataKind.Zfs, Level: RaidLevel.Raid0, Places: 1 })
        {
            return membership with { ArrayId = membership.ArrayId.Split(':')[0], Places = 0, Place = -1 };
        }

        if (membership is not { Kind: MetadataKind.Lvm, Role: MemberRole.Unknown, MemberId.Length: > 0 })
        {
            return membership;
        }

        var group = disks.SelectMany(disk => disk.Memberships).Where(other => other is { Kind: MetadataKind.Lvm, Role: MemberRole.Active } && other.MemberIds.Contains(membership.MemberId)).MaxBy(other => other.Events);
        return group is null ? membership : membership with
        {
            ArrayId = group.ArrayId, ArrayName = group.ArrayName, Level = group.Level, Places = group.Places, Place = group.MemberIds.ToList().IndexOf(membership.MemberId), Role = MemberRole.Active,
        };
    }

    private static bool IsInnerKind(MetadataKind kind) =>
        kind is MetadataKind.Lvm or MetadataKind.Zfs or MetadataKind.Btrfs or MetadataKind.StorageSpaces or MetadataKind.DynamicDisk or MetadataKind.AppleFusion;

    private static FoundArray Describe(IReadOnlyCollection<Guid> ids, Part main, IReadOnlyList<Part> parts)
    {
        var members = new List<ArrayMember>();
        var newest = main.Members.Where(member => member.Membership.Role == MemberRole.Active).Select(member => member.Membership.Events).DefaultIfEmpty().Max();
        foreach (var (disk, membership) in main.Members.DistinctBy(member => member.Disk.Id))
        {
            members.Add(new ArrayMember
            {
                DiskId = disk.Id,
                Place = membership.Place,
                Role = membership.Role,
                Certainty = Certainty.Sure,
                Evidence = EvidenceKind.Metadata,
                IsOutdated = membership.Role == MemberRole.Active && membership.Events > 0 && newest - membership.Events > EventTolerance,
            });
        }

        // disks that only take part in another part (a Synology Hybrid RAID whose larger disks have one more partition)
        members.AddRange(ids.Except(members.Select(member => member.DiskId)).Select(id => new ArrayMember { DiskId = id, Role = MemberRole.Unknown, Certainty = Certainty.Sure, Evidence = EvidenceKind.Metadata }));

        // the newest member tells the truth about the array; a member of a Btrfs that cannot see the profile only says "pool"
        var best = main.Members.Select(member => member.Membership).OrderByDescending(membership => membership.Events).ThenBy(membership => membership.Level is RaidLevel.Pool or RaidLevel.Unknown)
            .ThenByDescending(membership => membership.Places).First();
        return new FoundArray
        {
            Key = $"{main.Kind}:{main.ArrayId}",
            Name = best.ArrayName,
            Kind = main.Kind,
            Level = best.Level,
            Places = best.Places,
            ChunkSize = best.ChunkSize,
            Layout = best.Layout,
            Size = best.ArraySize > 0 ? best.ArraySize : Capacity(best.Level, best.Places, main.Members.Min(member => Part.Weight(member.Membership))),
            Format = best.Format,
            Certainty = Certainty.Sure,
            Evidence = EvidenceKind.Metadata,
            Members = Ordered(members),
            Parts = [.. parts.Select(Summary)],
        };
    }

    private static ArrayPart Summary(Part part)
    {
        var membership = part.Members.Select(member => member.Membership).OrderByDescending(candidate => candidate.Events).First();
        return new ArrayPart(part.Kind, membership.ArrayName, membership.Level, membership.Places, part.Members.Count(member => member.Membership.Role == MemberRole.Active), membership.ChunkSize,
            membership.Layout, membership.ArraySize > 0 ? membership.ArraySize : Capacity(membership.Level, membership.Places, part.DataLength), membership.Format);
    }

    // ---- Contents --------------------------------------------------------------------------------------------------

    private static void AddByContents(IReadOnlyList<KnownDisk> disks, List<FoundArray> arrays)
    {
        var comparable = disks.Where(disk => disk.Fingerprint.Count > 0).Take(RelationFinder.MaximumDisks).ToList();
        foreach (var relation in RelationFinder.Find([.. comparable.Select(disk => (disk.Fingerprint, disk.Size))]))
        {
            var members = relation.Disks.Select(index => comparable[index]).ToList();
            var touched = arrays.Where(array => array.Members.Any(member => members.Any(disk => disk.Id == member.DiskId))).ToList();
            var loose = members.Where(disk => touched.All(array => array.Members.All(member => member.DiskId != disk.Id))).ToList();
            if (loose.Count == 0)
            {
                continue;
            }

            if (touched.Count == 0)
            {
                arrays.Add(FromRelation(relation, members));
            }
            else if (touched.Count == 1 && (touched[0].Missing >= loose.Count || relation.IsMirror))
            {
                arrays[arrays.IndexOf(touched[0])] = Complete(touched[0], loose, relation);
            }
        }
    }

    /// <summary>Disks whose metadata is gone take the free places of the array their contents fit to.</summary>
    private static FoundArray Complete(FoundArray array, List<KnownDisk> loose, Relation relation)
    {
        var free = Enumerable.Range(0, array.Places).Except(array.Members.Where(member => member.Role == MemberRole.Active).Select(member => member.Place)).ToList();
        var added = loose.Select(disk => new ArrayMember
        {
            DiskId = disk.Id,
            Place = free.Count == 1 && loose.Count == 1 ? free[0] : -1,
            Certainty = Certainty.Likely,
            Evidence = relation.IsMirror ? EvidenceKind.Mirror : EvidenceKind.Parity,
        });
        return array with { Members = Ordered([.. array.Members, .. added]) };
    }

    private static FoundArray FromRelation(Relation relation, List<KnownDisk> members)
    {
        var (level, places) = LevelOf(relation, members);
        var size = members.Min(disk => disk.Size);
        var certainty = relation.IsMirror && relation.Hits < relation.Windows * RelationFinder.NearlyEverywhere ? Certainty.Guess : Certainty.Likely;
        var parity = level == RaidLevel.Unraid ? ParityOf(members) : null;
        return new FoundArray
        {
            Level = level,
            Places = places,
            IsIncomplete = places != members.Count,
            Size = level == RaidLevel.Unraid ? members.Sum(disk => disk.Size) - members.Max(disk => disk.Size) : Capacity(level, places, size),
            Certainty = certainty,
            Evidence = relation.IsMirror ? EvidenceKind.Mirror : EvidenceKind.Parity,
            Hits = relation.Hits,
            Windows = Math.Max(relation.Windows, relation.Hits),
            Members = Ordered([.. members.Select(disk => new ArrayMember
            {
                DiskId = disk.Id,
                Place = disk == parity ? 0 : -1,
                Certainty = certainty,
                Evidence = relation.IsMirror ? EvidenceKind.Mirror : EvidenceKind.Parity,
            })]),
        };
    }

    /// <summary>
    /// The level from how the samples cancel out. RAID 5: nearly always all members. RAID 6: nearly always all but one, and which one wanders. A RAID 6
    /// that misses a disk cancels out where that disk held Q: at one of n + 1 places. Anything less regular misses a disk, too, but may be either level.
    /// </summary>
    private static (RaidLevel Level, int Places) LevelOf(Relation relation, List<KnownDisk> members)
    {
        var count = members.Count;
        if (relation.IsMirror)
        {
            return (RaidLevel.Raid1, count);
        }

        double windows = Math.Max(1, relation.Windows);
        var whole = relation.WholeHits / windows;
        if (whole >= 0.5)
        {
            return (IsUnraid(members) ? RaidLevel.Unraid : RaidLevel.Raid5, count);
        }

        if (count >= 4 && relation.Leavers >= 3 && relation.AllButOneHits >= windows / 2)
        {
            return (RaidLevel.Raid6, count);
        }

        var expected = 1.0 / (count + 1);
        return relation.Windows >= 300 && Math.Abs(whole - expected) < expected / 4 ? (RaidLevel.Raid6, count + 1) : (RaidLevel.Unknown, count + 1);
    }

    /// <summary>
    /// Unraid: every disk has a file system of its own, the parity is the XOR of them. With an odd number of data disks the XOR of their superblocks looks
    /// like one more superblock, so the parity disk may seem to have a file system, too.
    /// </summary>
    private static bool IsUnraid(List<KnownDisk> members)
    {
        var uuids = members.Select(disk => disk.Contents.FirstOrDefault(content => IsOwnFileSystem(content, disk))?.Uuid ?? "").Where(uuid => uuid.Length > 0).ToList();
        return uuids.Count >= members.Count - 1 && uuids.Distinct().Count() == uuids.Count;
    }

    /// <summary>The parity disk of an Unraid array: the one without a file system, else the only largest one; null when nothing tells.</summary>
    private static KnownDisk? ParityOf(List<KnownDisk> members)
    {
        var without = members.Where(disk => !disk.Contents.Any(content => IsOwnFileSystem(content, disk))).ToList();
        if (without.Count == 1)
        {
            return without[0];
        }

        var largest = members.Where(disk => disk.Size == members.Max(other => other.Size)).ToList();
        return largest.Count == 1 ? largest[0] : null;
    }

    private static bool IsOwnFileSystem(ContentInfo content, KnownDisk disk) =>
        content.Kind is ContentKind.Xfs or ContentKind.Btrfs or ContentKind.Ext && content.Size > disk.Size / 2 && content.Start + content.Size <= disk.Size;

    // ---- Traces ----------------------------------------------------------------------------------------------------

    /// <summary>One file system or partition table over several disks: they are one array, even without any redundancy.</summary>
    private static void AddByTraces(IReadOnlyList<KnownDisk> disks, List<FoundArray> arrays)
    {
        var byMetadata = arrays.Where(array => array.Evidence == EvidenceKind.Metadata).SelectMany(array => array.Members).Select(member => member.DiskId).ToHashSet();
        var open = disks.Where(disk => !byMetadata.Contains(disk.Id)).ToList();
        var sets = new DisjointSets<Guid>();
        foreach (var same in open.SelectMany(disk => Marks(disk).Select(mark => (Mark: mark, Disk: disk))).GroupBy(item => item.Mark, item => item.Disk.Id))
        {
            sets.Join(same.Distinct());
        }

        foreach (var ids in sets.Groups().Where(group => group.Count > 1))
        {
            var members = open.Where(disk => ids.Contains(disk.Id)).ToList();
            var existing = arrays.Where(array => array.Members.Any(member => ids.Contains(member.DiskId))).ToList();
            if (existing.Count == 1 && existing[0].Members.Count >= members.Count)
            {
                continue; // the contents have shown it already
            }

            foreach (var array in existing)
            {
                arrays.Remove(array);
                members.AddRange(disks.Where(disk => array.Members.Any(member => member.DiskId == disk.Id) && !members.Contains(disk)));
            }

            var size = members.Min(disk => disk.Size);
            var arePairs = existing.Count >= 2 && existing.All(array => array is { Level: RaidLevel.Raid1, Members.Count: 2 }) && existing.Count * 2 == members.Count;
            var claimed = members.Max(ClaimedSize);
            var stripes = (int)Math.Round((double)claimed / size);
            var level = arePairs ? RaidLevel.Raid10 : existing.Count == 0 && stripes == members.Count ? RaidLevel.Raid0 : RaidLevel.Unknown;
            arrays.Add(new FoundArray
            {
                Level = level,
                Places = level == RaidLevel.Unknown ? 0 : members.Count,
                IsIncomplete = level == RaidLevel.Unknown && stripes > members.Count,
                Size = Math.Max(claimed, Capacity(level, members.Count, size)),
                Certainty = Certainty.Likely,
                Evidence = EvidenceKind.Traces,
                Members = Ordered([.. members.Select(disk => new ArrayMember { DiskId = disk.Id, Certainty = Certainty.Likely, Evidence = EvidenceKind.Traces })]),
            });
        }
    }

    /// <summary>What a disk shares with the others of its array: the UUIDs of the file systems whose blocks it carries, and the GUID of the partition table.</summary>
    private static IEnumerable<string> Marks(KnownDisk disk)
    {
        foreach (var trace in disk.Traces)
        {
            yield return $"{trace.Kind}:{trace.Value}";
        }

        foreach (var content in disk.Contents.Where(content => content.Kind is ContentKind.Xfs or ContentKind.Btrfs && content.Uuid.Length > 0))
        {
            yield return $"{TraceKind.FileSystemUuid}:{content.Uuid}";
        }

        if (disk.Table is { Style: PartitionStyle.Gpt, IsFromBackup: false, DiskGuid.Length: > 0 } table && table.ClaimedSize > disk.Size)
        {
            yield return $"{TraceKind.BackupGpt}:{table.DiskGuid}";
        }
    }

    // ---- Sizes -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// A partition table or file system that is larger than its disk: the disk is the first of an array. When exactly as many disks of the same size without
    /// anything on them are left as fit, they are taken as the rest – a guess.
    /// </summary>
    private static void AddBySize(IReadOnlyList<KnownDisk> disks, List<FoundArray> arrays)
    {
        var placed = arrays.SelectMany(array => array.Members).Select(member => member.DiskId).ToHashSet();
        foreach (var first in disks.Where(disk => !placed.Contains(disk.Id) && ClaimedSize(disk) > disk.Size + disk.Size / 50).ToList())
        {
            var claimed = ClaimedSize(first);
            var stripes = (int)Math.Round((double)claimed / first.Size);
            var rest = disks.Where(disk => disk.Id != first.Id && !placed.Contains(disk.Id) && Math.Abs(disk.Size - first.Size) <= first.Size / 100 && IsUnlabelled(disk)).ToList();
            var fits = rest.Count == stripes - 1;
            List<KnownDisk> members = fits ? [first, .. rest] : [first];
            arrays.Add(new FoundArray
            {
                Level = fits ? RaidLevel.Raid0 : RaidLevel.Unknown,
                Places = fits ? members.Count : 0,
                IsIncomplete = !fits,
                Size = claimed,
                Certainty = Certainty.Guess,
                Evidence = EvidenceKind.Size,
                Members = [.. members.Select((disk, index) => new ArrayMember { DiskId = disk.Id, Place = index == 0 ? 0 : -1, Certainty = Certainty.Guess, Evidence = EvidenceKind.Size })],
            });
            placed.UnionWith(members.Select(disk => disk.Id));
        }
    }

    private static bool IsUnlabelled(KnownDisk disk) => disk.Table.Style == PartitionStyle.None && disk.Contents.Count == 0 && disk.Memberships.Count == 0
                                                        && Enumerable.Range(0, disk.Fingerprint.Count).Any(sample => !disk.Fingerprint.IsBlank(sample));

    /// <summary>The size of the (virtual) disk whose beginning or end lies on this one.</summary>
    private static long ClaimedSize(KnownDisk disk) => new[]
    {
        disk.Table.ClaimedSize,
        disk.Contents.Where(content => content.Start == 0).Select(content => content.Size).DefaultIfEmpty().Max(),
        disk.Traces.Select(trace => trace.ClaimedSize).DefaultIfEmpty().Max(),
    }.Max();

    private static long Capacity(RaidLevel level, int places, long member) => level switch
    {
        RaidLevel.Raid1 => member,
        RaidLevel.Raid0 or RaidLevel.Linear => member * places,
        RaidLevel.Raid4 or RaidLevel.Raid5 or RaidLevel.RaidZ1 => member * Math.Max(1, places - 1),
        RaidLevel.Raid6 or RaidLevel.RaidZ2 => member * Math.Max(1, places - 2),
        RaidLevel.RaidZ3 => member * Math.Max(1, places - 3),
        RaidLevel.Raid10 or RaidLevel.Raid1E => member * places / 2,
        _ => 0,
    };

    private static List<ArrayMember> Ordered(IEnumerable<ArrayMember> members) =>
        [.. members.OrderBy(member => member.Role is MemberRole.Active or MemberRole.Failed ? 0 : 1).ThenBy(member => member.Place < 0 ? int.MaxValue : member.Place).ThenBy(member => member.IsOutdated)];
}

/// <summary>Union-find: what is joined belongs together.</summary>
internal sealed class DisjointSets<T> where T : notnull
{
    private readonly Dictionary<T, T> _parents = [];

    public void Join(IEnumerable<T> items)
    {
        var first = default(T);
        var isFirst = true;
        foreach (var item in items)
        {
            var root = Root(item);
            if (isFirst)
            {
                first = root;
                isFirst = false;
            }
            else
            {
                _parents[root] = Root(first!);
            }
        }
    }

    public IReadOnlyList<HashSet<T>> Groups() => [.. _parents.Keys.ToList().GroupBy(Root).Select(group => group.ToHashSet())];

    private T Root(T item)
    {
        _parents.TryAdd(item, item);
        while (!_parents[item].Equals(item))
        {
            item = _parents[item] = _parents[_parents[item]];
        }

        return item;
    }
}
