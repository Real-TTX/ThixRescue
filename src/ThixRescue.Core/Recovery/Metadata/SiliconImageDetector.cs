using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// Silicon Image controllers ("Medley"; mainboards, PCI cards and external cases): the last sector, laid out like the identification data of an ATA disk. The
/// array is identified by the moment it was created.
/// </summary>
internal static class SiliconImageDetector
{
    private const ushort VendorId = 0x1095;

    private const byte TypeMirroredStripes = 2;
    private const byte TypeSpare = 3;

    private const byte StatusDropped = 3;
    private const byte StatusRemoved = 4;

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        if (!area.IsDisk)
        {
            return [];
        }

        var metadata = area.ReadFields(area.EvenLength - MetadataArea.Sector, MetadataArea.Sector);
        if (metadata.UInt16(262) != VendorId || metadata.UInt16(266) != 2 || Checksums.Sum16(metadata.Slice(0, 320)) != 0)
        {
            return [];
        }

        var type = metadata.UInt8(279);
        var stripes = CountAt(metadata, 280);
        var mirrors = CountAt(metadata, 282);
        var (level, layout) = type switch
        {
            0 => (RaidLevel.Raid0, -1),
            1 => (RaidLevel.Raid1, -1),
            TypeMirroredStripes when stripes > 1 && mirrors > 1 => (RaidLevel.Raid10, -1),
            4 => (RaidLevel.Linear, -1),
            0x10 => (RaidLevel.Raid5, LinuxRaidLayout.LeftSymmetric),
            _ => (RaidLevel.Unknown, -1),
        };
        var places = type == TypeSpare ? 0 : stripes * mirrors;
        var place = level == RaidLevel.Raid10 ? metadata.UInt8(283) * mirrors + metadata.UInt8(281) : metadata.UInt8(278);
        return [new Membership
        {
            Kind = MetadataKind.SiliconImage,
            ArrayId = metadata.Hex(268, 6),
            ArrayName = metadata.Text(302, 16),
            Level = level,
            Layout = LinuxRaidLayout.Parity(level, layout),
            MdLayout = layout,
            Places = places,
            Place = place < places ? place : -1,
            Role = type == TypeSpare ? MemberRole.Spare : metadata.UInt8(296) is StatusDropped or StatusRemoved ? MemberRole.Failed : MemberRole.Active,
            ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.Chunk(metadata.UInt16(274)) : 0,
            Events = metadata.UInt32(292),
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.Start,
            ArraySize = Units.Bytes(metadata.UInt64(108)),
            Format = $"Silicon Image {metadata.UInt16(266)}.{metadata.UInt16(264)}",
        }];
    }

    /// <summary>The number of disks in a direction; FF: the array has none in it.</summary>
    private static int CountAt(Fields metadata, int offset) => metadata.UInt8(offset) is not 0xFF and var count ? count : 1;
}
