using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// Promise FastTrak (PCI cards, mainboards): 2 KiB near the end of the disk. How far from the end depends on the geometry the controller saw; on newer ones
/// it is 63 sectors, and a second array on the same disk follows 14 sectors later.
/// </summary>
internal static class PromiseDetector
{
    private const int BlockSize = 2048;
    private const int ChecksumField = 2044;
    private const int MaximumDisks = 8;

    /// <summary>Sectors before the end.</summary>
    private static readonly int[] Distances = [63, 49, 255, 256, 16, 399, 591, 675, 735, 911, 974, 991, 951, 3087];

    private const uint IntegrityValid = 0x80;

    private const byte FlagSpare = 0x08;
    private const byte FlagDown = 0x40;

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        if (!area.IsDisk)
        {
            yield break;
        }

        foreach (var distance in Distances)
        {
            var metadata = area.ReadFields(area.EvenLength - (long)distance * MetadataArea.Sector, BlockSize);
            if (metadata.StartsWith("Promise Technology, Inc."u8) && (metadata.UInt32(512) & IntegrityValid) != 0
                && Checksums.Sum32(metadata.Slice(0, ChecksumField)) == metadata.UInt32(ChecksumField) && metadata.UInt8(544) is >= 1 and <= MaximumDisks)
            {
                yield return Describe(area, metadata);
            }
        }
    }

    private static Membership Describe(MetadataArea area, Fields metadata)
    {
        var places = metadata.UInt8(544);
        var disks = Enumerable.Range(0, places).Select(index => metadata.Hex(564 + index * 12 + 4, 8)).ToList();
        var own = metadata.Hex(520, 8);
        var place = disks.IndexOf(own);
        var flags = metadata.UInt8(516);
        var (level, layout) = metadata.UInt8(543) switch
        {
            0x00 => (RaidLevel.Raid0, -1),
            0x01 when metadata.UInt8(546) == 1 => (RaidLevel.Raid1, -1),
            0x01 => (RaidLevel.Raid10, -1),
            0x04 => (RaidLevel.Raid5, LinuxRaidLayout.LeftAsymmetric),
            0x08 or 0x10 => (RaidLevel.Linear, -1),
            _ => (RaidLevel.Unknown, -1),
        };

        // the firmware fills the block with bytes that count down: where they still stand, the field is not in use
        bool IsFiller(int offset) => metadata.Slice(offset, 4) is [var first, var second, var third, _] && first == (byte)-offset && second == first - 1 && third == first - 2;
        ulong Number(int offset) => IsFiller(offset) ? 0 : metadata.UInt32(offset);
        return new Membership
        {
            Kind = MetadataKind.Promise,
            ArrayId = metadata.Hex(556, 8),
            ArrayName = IsFiller(660) ? "" : metadata.Text(660, 32),
            Level = level,
            Layout = LinuxRaidLayout.Parity(level, layout),
            MdLayout = layout,
            Places = places,
            Place = (flags & FlagSpare) != 0 ? -1 : place,
            Role = (flags & FlagDown) != 0 ? MemberRole.Failed : (flags & FlagSpare) != 0 ? MemberRole.Spare : MemberRole.Active,
            ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.ShiftedChunk(MetadataArea.Sector, metadata.UInt8(545)) : 0,
            Events = metadata.UInt16(540),
            MemberId = own,
            MemberIds = disks,
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.ToDisk(Units.Bytes(Number(528) | Number(882) << 32)),
            DataLength = Units.Bytes(Number(532) | Number(886) << 32),
            ArraySize = Units.Bytes(metadata.UInt32(548)),
            Format = "Promise FastTrak",
        };
    }
}
