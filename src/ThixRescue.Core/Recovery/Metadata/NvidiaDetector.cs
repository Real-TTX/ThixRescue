using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>Nvidia MediaShield (nForce mainboards): 120 bytes in the second to last sector.</summary>
internal static class NvidiaDetector
{
    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        if (!area.IsDisk)
        {
            return [];
        }

        var metadata = area.ReadFields(area.EvenLength - 2 * MetadataArea.Sector, MetadataArea.Sector);
        var words = metadata.UInt32(8);
        if (!metadata.StartsWith("NVIDIA  "u8) || words is < 30 or > 128 || Checksums.Sum32(metadata.Slice(0, (int)words * 4)) != 0)
        {
            return [];
        }

        var place = metadata.UInt8(18);
        var places = metadata.UInt8(74);
        var (level, layout) = metadata.UInt16(76) switch
        {
            0x80 => (RaidLevel.Raid0, -1),
            0x81 => (RaidLevel.Raid1, -1),
            0x85 => (RaidLevel.Raid5, LinuxRaidLayout.LeftAsymmetric),
            0x95 => (RaidLevel.Raid5, LinuxRaidLayout.LeftSymmetric),
            0x8A or 0x8180 => (RaidLevel.Raid10, -1),
            0xFF => (RaidLevel.Linear, -1),
            _ => (RaidLevel.Unknown, -1),
        };
        return [new Membership
        {
            Kind = MetadataKind.Nvidia,
            ArrayId = metadata.Hex(56, 16),
            ArrayName = metadata.Text(28, 16),
            Level = level,
            Layout = LinuxRaidLayout.Parity(level, layout),
            MdLayout = layout,
            Places = places,
            Place = place < places ? place : -1,
            Role = place < places ? MemberRole.Active : MemberRole.Spare, // spares are numbered behind the members
            ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.Chunk(metadata.UInt32(80)) : 0,
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.Start,
            ArraySize = Units.Bytes(metadata.UInt32(20)),
            Format = $"Nvidia {metadata.UInt16(16)}",
        }];
    }
}
