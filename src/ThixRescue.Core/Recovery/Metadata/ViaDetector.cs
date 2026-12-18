using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// VIA mainboards (VT8237 and others): 51 bytes in the last sector. Signature and checksum are only three bytes, so the disk must also be in its own list. That
/// list, the same on all disks, stands for the array.
/// </summary>
internal static class ViaDetector
{
    private const ushort Signature = 0xAA55;
    private const int MaximumDisks = 8;

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        if (!area.IsDisk)
        {
            return [];
        }

        var metadata = area.ReadFields(area.EvenLength - MetadataArea.Sector, MetadataArea.Sector);
        if (metadata.UInt16(0) != Signature || metadata.UInt8(2) > 2 || Checksums.Sum8(metadata.Slice(0, 50)) != metadata.UInt8(50))
        {
            return [];
        }

        var own = metadata.UInt32(14);
        var disks = Enumerable.Range(0, MaximumDisks).Select(index => metadata.UInt32(18 + index * 4)).TakeWhile(id => id != 0).ToList();
        var place = disks.IndexOf(own);
        var type = metadata.UInt8(3) & 0x7E; // without the mark of the boot disk
        var level = type switch
        {
            0x04 => RaidLevel.Raid0,
            0x0C => RaidLevel.Raid1,
            0x4C => RaidLevel.Raid10,
            0x2C => RaidLevel.Raid5,
            0x44 => RaidLevel.Linear,
            _ => RaidLevel.Unknown,
        };
        if (own == 0 || place < 0 || level == RaidLevel.Unknown)
        {
            return [];
        }

        return [new Membership
        {
            Kind = MetadataKind.Via,
            ArrayId = string.Join('-', disks.Select(id => $"{id:x8}")),
            Level = level,
            Places = disks.Count,
            Place = place,
            ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.ShiftedChunk(8 * MetadataArea.Sector, metadata.UInt8(5) >> 4) : 0,
            MemberId = $"{own:x8}",
            MemberIds = [.. disks.Select(id => $"{id:x8}")],
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.Start,
            DataLength = Units.Bytes(metadata.UInt64(6)),
            Format = $"VIA {metadata.UInt8(2)}",
        }];
    }
}
