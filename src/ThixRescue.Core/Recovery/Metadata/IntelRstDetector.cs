using System.Security.Cryptography;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// Intel RST / Matrix Storage (IMSM). The anchor lies in the second to last sector; what does not fit into it lies in the sectors right before it. It holds a
/// table of all disks and one or more volumes over them, the same bytes on every member: which of the disks this one is can only be told by its serial
/// number. Little endian.
/// </summary>
internal static class IntelRstDetector
{
    private const int HeaderSize = 0xD8;
    private const int DiskSize = 48;
    private const int SerialLength = 16;

    /// <summary>From the start of a volume to its first map, and from the start of a map to its list of disks.</summary>
    private const int MapOffset = 112;
    private const int MapDisks = 48;

    private const int MaximumSectors = 2210;

    private const uint AttributeLargeDisks = 0x04000000;

    private const uint DiskSpare = 1;
    private const uint DiskFailed = 4;

    /// <summary>In the list of disks: this one is being rebuilt. The lower 24 bits are the number of the disk.</summary>
    private const uint OrderRebuild = 1 << 24;
    private const uint OrderIndex = 0xFFFFFF;

    private static ReadOnlySpan<byte> Signature => "Intel Raid ISM Cfg Sig. "u8;

    public static IEnumerable<Membership> Detect(MetadataArea area, string serial)
    {
        if (!area.IsDisk)
        {
            return [];
        }

        // some USB docks show a disk with other sectors than the controller saw
        foreach (var sectorSize in new[] { area.SectorSize, 512, 4096 }.Distinct())
        {
            if (Read(area, sectorSize) is { } metadata)
            {
                return Describe(area, metadata, sectorSize, NormalizeSerial(serial));
            }
        }

        return [];
    }

    private static Fields? Read(MetadataArea area, int sectorSize)
    {
        var end = area.Length / sectorSize * sectorSize;
        if (area.Read(end - 2L * sectorSize, sectorSize) is not { } anchor || !anchor.AsSpan().StartsWith(Signature))
        {
            return null;
        }

        var size = new Fields(anchor).UInt32(0x24);
        if (size < HeaderSize + DiskSize || size > MaximumSectors * sectorSize)
        {
            return null;
        }

        var data = anchor;
        var more = ((int)size + sectorSize - 1) / sectorSize - 1;
        if (more > 0)
        {
            if (area.Read(end - (2L + more) * sectorSize, more * sectorSize) is not { } rest)
            {
                return null;
            }

            data = [.. anchor, .. rest];
        }

        var metadata = new Fields(data.AsSpan(0, (int)size).ToArray());
        return Checksums.Sum32(metadata.Bytes) - metadata.UInt32(0x20) == metadata.UInt32(0x20) ? metadata : null;
    }

    private static List<Membership> Describe(MetadataArea area, Fields metadata, int sectorSize, string serial)
    {
        var diskCount = metadata.UInt8(0x38);
        var disks = Enumerable.Range(0, diskCount).Select(index => metadata.At(HeaderSize + index * DiskSize)).Where(disk => disk.Length >= DiskSize).ToList();
        var serials = disks.Select(disk => disk.Text(0, SerialLength)).ToList();
        var own = serial.Length == 0 ? -1 : serials.FindIndex(candidate => NormalizeSerial(candidate).Equals(serial, StringComparison.OrdinalIgnoreCase));
        var memberships = new List<Membership>();
        var offset = HeaderSize + diskCount * DiskSize;
        for (var index = 0; index < metadata.UInt8(0x39); index++)
        {
            var volume = metadata.At(offset);
            var map = volume.At(MapOffset);
            var members = map.UInt8(16);
            if (members == 0 || map.Length < MapDisks + members * 4)
            {
                break;
            }

            var current = volume.UInt8(88) != 0 ? map.At(MapDisks + members * 4) : map; // while it migrates, a second map says how it is now
            memberships.Add(Describe(area, metadata, sectorSize, index, volume, current, serials, own, own < 0 ? 0 : disks[own].UInt32(24)));
            offset += MapOffset + MapDisks + members * 4 + (volume.UInt8(88) != 0 ? MapDisks + current.UInt8(16) * 4 : 0);
        }

        return memberships.Count == 0 && disks is [var only] && (only.UInt32(24) & DiskSpare) != 0 ? [DescribeSpare(area, metadata, serials[0])] : memberships;
    }

    private static Membership Describe(MetadataArea area, Fields metadata, int sectorSize, int index, Fields volume, Fields current, List<string> serials, int own, uint status)
    {
        var map = volume.At(MapOffset);
        var order = Enumerable.Range(0, map.UInt8(16)).Select(slot => (int)(map.UInt32(MapDisks + slot * 4) & OrderIndex)).ToList();
        var place = own < 0 ? -1 : order.IndexOf(own);
        var hasLargeDisks = (metadata.UInt32(0x34) & AttributeLargeDisks) != 0;
        ulong Join(Fields structure, int low, int high) => structure.UInt32(low) | (hasLargeDisks ? (ulong)structure.UInt32(high) << 32 : 0);
        var (level, layout) = Level(map.UInt8(15), order.Count);
        return new Membership
        {
            Kind = MetadataKind.IntelRst,
            ArrayId = IdOf(metadata, index, volume),
            ArrayName = volume.Text(0, SerialLength),
            Level = level,
            Layout = LinuxRaidLayout.Parity(level, layout),
            MdLayout = layout,
            Places = order.Count,
            Place = place,
            Role = RoleOf(status, place < 0 ? 0 : current.UInt32(MapDisks + place * 4)),
            ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.Chunk(map.UInt16(12), sectorSize) : 0,
            Events = metadata.UInt32(0x2C),
            MemberId = own < 0 ? "" : serials[own],
            MemberIds = [.. order.Select(disk => disk < serials.Count ? serials[disk] : "")],
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.ToDisk(Units.Bytes(Join(map, 0, 20), sectorSize)),
            DataLength = Units.Bytes(Join(map, 4, 24), sectorSize),
            ArraySize = Units.Bytes(volume.UInt32(16) | (ulong)volume.UInt32(20) << 32, sectorSize),
            Format = FormatOf(metadata),
        };
    }

    /// <summary>A spare knows no volume, only itself.</summary>
    private static Membership DescribeSpare(MetadataArea area, Fields metadata, string serial) => new()
    {
        Kind = MetadataKind.IntelRst,
        ArrayId = $"spare:{serial.ToLowerInvariant()}",
        Role = MemberRole.Spare,
        Events = metadata.UInt32(0x2C),
        MemberId = serial,
        AreaStart = area.Start,
        AreaLength = area.Length,
        DataStart = area.Start,
        Format = FormatOf(metadata),
    };

    /// <summary>
    /// The metadata has no UUID. mdadm makes one of what stays the same over the life of a volume, and this is the same one, so it can be compared with the
    /// output of <c>mdadm --examine</c>: the signature, the original family number, the index of the volume and its name.
    /// </summary>
    private static string IdOf(Fields metadata, int index, Fields volume)
    {
        var family = metadata.UInt32(0x40) != 0 ? metadata.Slice(0x40, 4) : metadata.Slice(0x28, 4);
        byte[] key = [.. Signature, .. family, (byte)index, 0, 0, 0, .. volume.Slice(0, SerialLength)];
        var hash = SHA1.HashData(key).AsSpan(0, 16).ToArray();
        for (var word = 0; word < hash.Length; word += 4)
        {
            Array.Reverse(hash, word, 4); // printed as four little-endian numbers
        }

        return new Fields(hash).Hex(0, 16, 4);
    }

    private static MemberRole RoleOf(uint status, uint order) => (status & DiskFailed) != 0 ? MemberRole.Failed
        : (status & DiskSpare) != 0 || (order & OrderRebuild) != 0 ? MemberRole.Spare
        : MemberRole.Active;

    /// <summary>RAID 10 is stored as RAID 1 with four members (newer drivers know a level 10).</summary>
    private static (RaidLevel Level, int Layout) Level(byte level, int members) => level switch
    {
        0 => (RaidLevel.Raid0, -1),
        1 when members == 2 => (RaidLevel.Raid1, -1),
        1 or 10 => (RaidLevel.Raid10, LinuxRaidLayout.TwoNearCopies),
        5 => (RaidLevel.Raid5, LinuxRaidLayout.LeftAsymmetric),
        _ => (RaidLevel.Unknown, -1),
    };

    private static string FormatOf(Fields metadata) => $"IMSM {metadata.Text(24, 8)}".TrimEnd();

    /// <summary>How the serial number of a disk gets into the metadata: without blanks, a colon as a semicolon, the last 16 characters.</summary>
    private static string NormalizeSerial(string serial)
    {
        var text = string.Concat(serial.Where(character => character > ' ')).Replace(':', ';');
        return text.Length > SerialLength ? text[^SerialLength..] : text;
    }
}
