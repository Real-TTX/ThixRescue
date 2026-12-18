using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// JMicron controllers (on mainboards and in many external cases with two disks): 128 bytes in the last sector. The array has no id of its own; the list of
/// the ids of its disks stands for it.
/// </summary>
internal static class JMicronDetector
{
    private const int MaximumDisks = 8;

    /// <summary>The lower four bits of a disk id count the arrays on the disk.</summary>
    private const uint DiskMask = 0xFFFFFFF0;

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        if (!area.IsDisk)
        {
            return [];
        }

        var metadata = area.ReadFields(area.EvenLength - MetadataArea.Sector, MetadataArea.Sector);
        var disks = Enumerable.Range(0, MaximumDisks).Select(index => metadata.UInt32(64 + index * 4) & DiskMask).TakeWhile(id => id != 0).ToList();
        if (!metadata.StartsWith("JM"u8) || Checksums.Sum16(metadata.Slice(0, 128)) is not (0 or 1) || disks.Count == 0)
        {
            return [];
        }

        var own = metadata.UInt32(16) & DiskMask;
        var isSpare = (metadata.UInt32(56) & DiskMask) == own || (metadata.UInt32(60) & DiskMask) == own;
        var place = disks.IndexOf(own);
        var (level, layout) = metadata.UInt8(48) switch
        {
            0 => (RaidLevel.Raid0, -1),
            1 => (RaidLevel.Raid1, -1),
            2 => (RaidLevel.Raid10, -1),
            3 => (RaidLevel.Linear, -1),
            5 => (RaidLevel.Raid5, LinuxRaidLayout.LeftAsymmetric),
            _ => (RaidLevel.Unknown, -1),
        };
        return [new Membership
        {
            Kind = MetadataKind.JMicron,
            ArrayId = string.Join('-', disks.Select(id => $"{id:x8}")),
            ArrayName = metadata.Text(32, 16),
            Level = level,
            Layout = LinuxRaidLayout.Parity(level, layout),
            MdLayout = layout,
            Places = disks.Count,
            Place = place,
            Role = place >= 0 ? MemberRole.Active : isSpare ? MemberRole.Spare : MemberRole.Unknown,
            ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.ShiftedChunk(1024, metadata.UInt8(49)) : 0,
            MemberId = $"{own:x8}",
            MemberIds = [.. disks.Select(id => $"{id:x8}")],
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.ToDisk(Units.Bytes(metadata.UInt32(20), 16 * MetadataArea.Sector)),
            DataLength = Units.Bytes((ulong)metadata.UInt32(24) << 16 | metadata.UInt16(28)),
            Format = $"JMicron {metadata.UInt8(3)}.{metadata.UInt8(2)}",
        }];
    }
}
