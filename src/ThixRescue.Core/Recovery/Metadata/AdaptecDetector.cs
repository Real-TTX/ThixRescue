using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// Adaptec HostRAID (mainboards, 1200A and others): a block for this disk in the last sector, and the table of the arrays in the 16 sectors before it. The
/// first line of the table is the array, the lines behind it are its disks. Big endian.
/// </summary>
internal static class AdaptecDetector
{
    private const uint BlockMagic = 0x37FC4D1E;
    private const uint BlockSignature = 0x4450544D; // "DPTM"
    private const uint TableMagic = 0x900765C4;

    private const int TableSectors = 16;
    private const int LineSize = 64;
    private const int MaximumDisks = 32;

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        if (!area.IsDisk)
        {
            return [];
        }

        var block = area.ReadFields(area.EvenLength - MetadataArea.Sector, MetadataArea.Sector, isBigEndian: true);
        if (block.UInt32(0) != BlockMagic || block.UInt32(256) != BlockSignature)
        {
            return [];
        }

        var table = area.ReadFields(area.EvenLength - (TableSectors + 1) * MetadataArea.Sector, TableSectors * MetadataArea.Sector, isBigEndian: true);
        var array = table.At(LineSize);
        var places = array.UInt16(0);
        if (table.UInt32(0) != TableMagic || array.UInt32(4) == 0 || places is 0 or > MaximumDisks)
        {
            return [];
        }

        var own = block.UInt32(64);
        var disks = Enumerable.Range(0, places).Select(index => array.At((index + 1) * LineSize).UInt32(4)).ToList();
        var level = array.UInt8(9) switch
        {
            0 => RaidLevel.Raid0,
            1 => places > 2 ? RaidLevel.Raid10 : RaidLevel.Raid1,
            _ => RaidLevel.Unknown,
        };
        var stripe = array.UInt16(28);
        return [new Membership
        {
            Kind = MetadataKind.Adaptec,
            ArrayId = $"{array.UInt32(4):x8}",
            ArrayName = array.Text(48, 16),
            Level = level,
            Places = places,
            Place = own == 0 ? -1 : disks.IndexOf(own),
            ChunkSize = LinuxRaidLayout.HasChunks(level) && ushort.IsPow2(stripe) && stripe is >= 8 and <= 4096 ? Units.Chunk(stripe) : 0,
            Events = table.UInt32(4),
            MemberId = own == 0 ? "" : $"{own:x8}",
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.Start,
            ArraySize = Units.Bytes(array.UInt32(24)),
            Format = $"Adaptec HostRAID {block.UInt8(63)}",
        }];
    }
}
