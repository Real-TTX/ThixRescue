using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// HighPoint controllers. The older HPT37x write one sector at the start of the disk (sector 9), before the data; HPT45x and RocketRAID write it 11 sectors
/// before the end. Neither has a checksum that is documented, so the numbers must make sense.
/// </summary>
internal static class HighpointDetector
{
    private const uint MagicGood = 0x5A7816F0;
    private const uint MagicNewer = 0x5A7816F3;
    private const uint MagicBroken = 0x5A7816FD;

    private const int OldSector = 9;
    private const int NewDistance = 11;
    private const int MaximumDisks = 32;

    private const uint OrderStripes = 1;
    private const uint OrderMirrors = 2;
    private const uint OrderGood = 4;

    public static IEnumerable<Membership> Detect(MetadataArea area) => !area.IsDisk ? [] : new[] { ReadOld(area), ReadNew(area) }.OfType<Membership>();

    // ---- HPT37x ------------------------------------------------------------------------------------------------------

    private static Membership? ReadOld(MetadataArea area)
    {
        var metadata = area.ReadFields(OldSector * MetadataArea.Sector, MetadataArea.Sector);
        var magic = metadata.UInt32(32);
        var width = metadata.UInt8(48);
        if (magic is not (MagicGood or MagicBroken) || metadata.UInt32(36) == 0 || width is 0 or > MaximumDisks)
        {
            return null; // without an id: the disk was once a member, now it is none
        }

        var level = OldLevel(metadata.UInt8(50), metadata.UInt32(44));
        var number = metadata.UInt8(51);
        var (places, place) = level switch
        {
            RaidLevel.Raid1 => (2, Math.Min(number, (byte)1)),
            RaidLevel.Raid10 => (2 * width, (metadata.UInt32(44) & OrderStripes) != 0 ? number : number + width),
            _ => (width, (int)number),
        };
        return new Membership
        {
            Kind = MetadataKind.Highpoint,
            ArrayId = $"{metadata.UInt32(level == RaidLevel.Raid10 && metadata.UInt32(40) != 0 ? 40 : 36):x8}", // both halves of a RAID 10 share the second id
            ArrayName = metadata.Text(473, 15),
            Level = level,
            Places = places,
            Place = place < places ? place : -1,
            Role = magic == MagicGood ? MemberRole.Active : MemberRole.Failed,
            ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.ShiftedChunk(MetadataArea.Sector, metadata.UInt8(49)) : 0,
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.ToDisk((OldSector + 1) * MetadataArea.Sector),
            ArraySize = Units.Bytes(metadata.UInt32(52)),
            Format = "HighPoint HPT37x",
        };
    }

    private static RaidLevel OldLevel(byte type, uint order) => type switch
    {
        0 when (order & (OrderStripes | OrderGood)) == (OrderStripes | OrderGood) => RaidLevel.Raid1,
        0 when (order & (OrderStripes | OrderMirrors)) != 0 => RaidLevel.Raid10,
        0 => RaidLevel.Raid0,
        1 => RaidLevel.Raid1,
        2 or 7 => RaidLevel.Raid10,
        3 or 6 => RaidLevel.Linear,
        5 => RaidLevel.Raid5,
        _ => RaidLevel.Unknown,
    };

    // ---- HPT45x ------------------------------------------------------------------------------------------------------

    private static Membership? ReadNew(MetadataArea area)
    {
        var metadata = area.ReadFields(area.EvenLength - NewDistance * MetadataArea.Sector, MetadataArea.Sector);
        var magic = metadata.UInt32(0);
        var levels = metadata.UInt8(11);
        var width = metadata.UInt8(17);
        if (magic is not (MagicNewer or MagicBroken) || levels is 0 or > 2 || width is 0 or > MaximumDisks)
        {
            return null;
        }

        var (level, places, place) = (metadata.UInt8(16), (int)width, (int)metadata.UInt8(18)) switch
        {
            (0x05, var count, var number) when levels == 2 && metadata.UInt8(32) == 0x06 => (RaidLevel.Raid10, count * 2, number * 2 + metadata.UInt8(34)),
            (0x05, var count, var number) => (RaidLevel.Raid0, count, number),
            (0x06, var count, var number) => (RaidLevel.Raid1, count, number),
            (0x08, var count, var number) => (RaidLevel.Raid5, count, number),
            (0x03 or 0x04, var count, var number) => (RaidLevel.Linear, count, number),
            (_, var count, var number) => (RaidLevel.Unknown, count, number),
        };
        return new Membership
        {
            Kind = MetadataKind.Highpoint,
            ArrayId = $"{metadata.UInt32(4):x8}",
            ArrayName = metadata.Text(44, 16),
            Level = level,
            Places = places,
            Place = place < places ? place : -1,
            Role = magic == MagicNewer ? MemberRole.Active : MemberRole.Failed,
            ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.ShiftedChunk(MetadataArea.Sector, metadata.UInt8(19)) : 0,
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.Start,
            ArraySize = Units.Bytes(metadata.UInt32(12) | (ulong)metadata.UInt32(148) << 32),
            Format = "HighPoint HPT45x",
        };
    }
}
