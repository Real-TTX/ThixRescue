using System.Buffers.Binary;
using System.Security.Cryptography;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// ZFS: four labels of 256 KiB, two at the start and two at the end of the member (its size rounded down to 256 KiB). 16 KiB into a label lies the
/// configuration: the pool, and the top-level vdev of this disk with all its members. The last 128 KiB are a ring of uberblocks, which tells when the pool
/// was last written. The "array" is the top-level vdev; a pool may consist of several.
/// </summary>
internal static class ZfsDetector
{
    private const int LabelSize = 256 * 1024;
    private const int ConfigurationOffset = 16 * 1024;
    private const int ConfigurationSize = 112 * 1024;
    private const int RingOffset = 128 * 1024;
    private const int RingSize = 128 * 1024;
    private const int SmallestUberblock = 1024;

    private const ulong UberblockMagic = 0x00BAB10C;

    /// <summary>The first two labels and the space for a boot loader.</summary>
    private const long DataOffset = 4 * 1024 * 1024;

    private const ulong StateSpare = 3;
    private const ulong StateCache = 4;

    private sealed record Label(XdrList Configuration, long Offset, bool IsIntact)
    {
        public ulong Transaction { get; } = Configuration.Number("txg");
    }

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        return ReadLabel(area) is { } label ? [Describe(area, label, area.Length / LabelSize * LabelSize)] : [];
    }

    /// <summary>What the best label of a member says: the pool, and the part of it the member is in. Null without one.</summary>
    public static XdrList? ReadConfiguration(IBlockSource member) => ReadLabel(new MetadataArea(member, 0, member.Length))?.Configuration;

    /// <summary>
    /// The member of a pool whose configuration stands at this place of a disk, when no partition table tells where it begins. The checksum is taken with the place within the member, so it
    /// says which of the first two labels this is.
    /// </summary>
    public static (long Start, long Length)? FindMember(IBlockSource disk, long position)
    {
        var area = new MetadataArea(disk, 0, disk.Length);
        if (!XdrList.CanParse(area.Read(position, MetadataArea.Sector)) || area.Read(position, ConfigurationSize) is not { } data)
        {
            return null;
        }

        foreach (var label in new[] { 0L, LabelSize })
        {
            var start = position - ConfigurationOffset - label;
            if (start >= 0 && IsChecksumRight((byte[])data.Clone(), label + ConfigurationOffset) && XdrList.Parse(data) is { } configuration && configuration.Number("guid") != 0)
            {
                return (start, LengthOf(configuration, disk.Length - start));
            }
        }

        return null;
    }

    /// <summary>How long the member is, so that the labels at its end are found, too: the part of the pool says how much of every disk it uses.</summary>
    private static long LengthOf(XdrList configuration, long room)
    {
        var top = configuration.List("vdev_tree");
        var used = Units.Counter(top?.Number("asize") ?? 0);
        used = top?.Text("type") == "raidz" ? used / Math.Max(1, top.Lists("children").Count) : used;
        var length = Units.Plus(Units.Plus(used, LabelSize - 1) / LabelSize * LabelSize, DataOffset + 2 * LabelSize);
        return used > 0 && length > 0 && length <= room ? length : room;
    }

    private static Label? ReadLabel(MetadataArea area)
    {
        var size = area.Length / LabelSize * LabelSize;
        return new[] { 0L, LabelSize, size - 2 * LabelSize, size - LabelSize }.Select(offset => ReadLabel(area, offset)).OfType<Label>()
            .OrderByDescending(candidate => candidate.IsIntact).ThenByDescending(candidate => candidate.Transaction).FirstOrDefault();
    }

    private static Label? ReadLabel(MetadataArea area, long offset)
    {
        // a look at the first bytes spares nearly every disk the rest
        if (!XdrList.CanParse(area.Read(offset + ConfigurationOffset, MetadataArea.Sector)) || area.Read(offset + ConfigurationOffset, ConfigurationSize) is not { } data
            || XdrList.Parse(data) is not { } configuration || configuration.Number("guid") == 0)
        {
            return null;
        }

        return new Label(configuration, offset, IsChecksumRight(data, offset + ConfigurationOffset));
    }

    /// <summary>
    /// The parts of a label end with a magic number and a SHA-256, taken with the position of the part in place of the checksum. Both are stored in the byte order of the computer.
    /// The checksum is taken out of the data.
    /// </summary>
    public static bool IsChecksumRight(byte[] data, long position)
    {
        var sum = data.AsSpan(data.Length - 32);
        var stored = sum.ToArray();
        var isBigEndian = data[^40] == 0x02; // the magic number 0x0210DA7AB10C7A11 before it
        sum.Clear();
        if (isBigEndian)
        {
            BinaryPrimitives.WriteInt64BigEndian(sum, position);
        }
        else
        {
            BinaryPrimitives.WriteInt64LittleEndian(sum, position);
        }

        var hash = SHA256.HashData(data);
        for (var word = 0; word < hash.Length && !isBigEndian; word += 8)
        {
            Array.Reverse(hash, word, 8);
        }

        return hash.AsSpan().SequenceEqual(stored);
    }

    private static Membership Describe(MetadataArea area, Label label, long size)
    {
        var configuration = label.Configuration;
        var guid = configuration.Number("guid");
        var membership = new Membership
        {
            Kind = MetadataKind.Zfs,
            ArrayId = "",
            Events = Units.Counter(label.Transaction),
            MemberId = Units.Invariant(guid),
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.ToDisk(DataOffset),
            DataLength = Math.Max(0, size - DataOffset - 2 * LabelSize),
            Format = configuration.Number("version") is > 0 and var version ? $"ZFS v{Units.Invariant(version)}" : "ZFS",
        };

        if (configuration.Number("pool_guid") is not 0 and var pool && configuration.List("vdev_tree") is { } top)
        {
            return DescribeMember(membership, configuration, top, pool) with { Updated = LastWritten(area, label.Offset) };
        }

        // a spare and a cache device only know themselves
        return membership with
        {
            ArrayId = $"single:{Units.Invariant(guid)}",
            Role = configuration.Number("state") switch { StateSpare => MemberRole.Spare, StateCache => MemberRole.Journal, _ => MemberRole.Unknown },
        };
    }

    private static Membership DescribeMember(Membership membership, XdrList configuration, XdrList top, ulong pool)
    {
        var guid = configuration.Number("guid");
        var children = top.Lists("children");
        var places = Math.Max(1, children.Count);
        var place = children.Count == 0 ? 0 : IndexOf(children, guid);
        var own = children.Count == 0 ? top : Find(children, guid, 0);
        var parity = (int)Math.Min(3, top.Number("nparity"));
        var level = top.Text("type") switch
        {
            "raidz" => parity switch { 2 => RaidLevel.RaidZ2, 3 => RaidLevel.RaidZ3, _ => RaidLevel.RaidZ1 },
            "mirror" => RaidLevel.Raid1,
            "disk" or "file" when configuration.Number("vdev_children") > 1 => RaidLevel.Raid0,
            _ => RaidLevel.Unknown,
        };
        var allocatable = Units.Counter(top.Number("asize"));
        return membership with
        {
            ArrayId = $"{Units.Invariant(pool)}:{Units.Invariant(configuration.Number("top_guid"))}",
            ArrayName = configuration.Text("name"),
            Level = level,
            Places = places,
            Place = place,
            Role = RoleOf(top, own),
            MemberIds = [.. children.Count == 0 ? [Units.Invariant(guid)] : children.Select(child => Units.Invariant(child.Number("guid")))],
            ArraySize = level is RaidLevel.RaidZ1 or RaidLevel.RaidZ2 or RaidLevel.RaidZ3 ? Units.Times(allocatable / places, places - Math.Max(1, parity)) : allocatable,
        };
    }

    /// <summary>The place in the vdev. A member that is being replaced lies one level deeper, together with the new disk.</summary>
    private static int IndexOf(IReadOnlyList<XdrList> children, ulong guid)
    {
        for (var index = 0; index < children.Count; index++)
        {
            if (Find([children[index]], guid, 0) is not null)
            {
                return index;
            }
        }

        return -1;
    }

    private static XdrList? Find(IReadOnlyList<XdrList> vdevs, ulong guid, int depth)
    {
        foreach (var vdev in vdevs)
        {
            if (vdev.Number("guid") == guid)
            {
                return vdev;
            }

            if (depth < 4 && Find(vdev.Lists("children"), guid, depth + 1) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static MemberRole RoleOf(XdrList top, XdrList? own)
    {
        if (own is null)
        {
            return MemberRole.Unknown;
        }

        return own.Number("faulted") != 0 || own.Number("removed") != 0 ? MemberRole.Failed
            : top.Number("is_log") != 0 ? MemberRole.Journal
            : MemberRole.Active;
    }

    /// <summary>The time in the newest uberblock of the ring.</summary>
    private static DateTimeOffset? LastWritten(MetadataArea area, long labelOffset)
    {
        if (area.Read(labelOffset + RingOffset, RingSize) is not { } ring)
        {
            return null;
        }

        var (newest, time) = (0UL, 0UL);
        for (var offset = 0; offset < RingSize; offset += SmallestUberblock)
        {
            var isBigEndian = ring[offset + 7] == (UberblockMagic & 0xFF);
            var uberblock = new Fields(ring, isBigEndian, offset);
            if (uberblock.UInt64(0) == UberblockMagic && uberblock.UInt64(16) >= newest)
            {
                (newest, time) = (uberblock.UInt64(16), uberblock.UInt64(32));
            }
        }

        return Units.FromUnixSeconds(time);
    }
}
