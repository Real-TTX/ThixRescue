using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// LSI MegaRAID before DDF (software RAID of mainboards, MegaRAID IDE/SATA): the last sector, in two versions. An array is identified by the moment the
/// configuration was written and its number in it.
/// </summary>
internal static class LsiMegaRaidDetector
{
    private const int EntrySize = 16;
    private const int MaximumEntries = 30;
    private const int NewEntrySize = 48;
    private const int MaximumNewEntries = 8;

    private const byte Unconnected = 0xFF;

    /// <summary>A spare, or (then with a size) an array of some other kind.</summary>
    private const byte TypeOther = 8;

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        if (!area.IsDisk)
        {
            return [];
        }

        var metadata = area.ReadFields(area.EvenLength - MetadataArea.Sector, MetadataArea.Sector);
        return metadata.StartsWith("$XIDE$"u8) ? ReadOld(area, metadata)
            : metadata.StartsWith("$_IDE$"u8) && Checksums.Sum8(metadata.Bytes) == 0 ? ReadNew(area, metadata)
            : [];
    }

    private static List<Membership> ReadOld(MetadataArea area, Fields metadata)
    {
        var number = metadata.UInt8(497);
        if (number >= MaximumEntries)
        {
            return [];
        }

        var array = metadata.At(16 + number * EntrySize);
        var place = metadata.UInt8(496);
        var disk = metadata.At(16 + (array.UInt8(6) / EntrySize + place - 1) * EntrySize);
        var level = array.UInt8(0) switch
        {
            1 => RaidLevel.Raid0,
            2 => RaidLevel.Raid1,
            3 => RaidLevel.Raid10,
            _ => RaidLevel.Unknown,
        };
        var isSpare = array.UInt8(0) == TypeOther && array.UInt32(9) == 0;
        return
        [
            Create(area, "LSI MegaRAID 2", metadata.UInt32(498), number, level, array.UInt8(5), isSpare ? -1 : place) with
            {
                Role = isSpare ? MemberRole.Spare : disk.UInt8(0) == Unconnected ? MemberRole.Failed : MemberRole.Active,
                ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.Chunk(array.UInt16(2)) : 0,
                ArraySize = Units.Bytes(array.UInt32(9)),
            },
        ];
    }

    private static List<Membership> ReadNew(MetadataArea area, Fields metadata)
    {
        var memberships = new List<Membership>();
        var device = metadata.UInt8(503);
        var place = (device & 0x01) != 0 ? 1 : 0;
        for (var number = 0; number < MaximumNewEntries; number++)
        {
            var array = metadata.At(16 + number * NewEntrySize);
            var places = array.UInt8(4);
            if (places == 0 || places == 1 && array.UInt8(28) != device)
            {
                continue;
            }

            var level = array.UInt8(2) switch
            {
                0 => RaidLevel.Raid0,
                1 => RaidLevel.Raid1,
                _ => RaidLevel.Unknown,
            };
            memberships.Add(Create(area, "LSI MegaRAID 3", metadata.UInt32(504), number, level, places, places switch
            {
                1 => 0,
                2 => (device & 0x11) != 0 ? 1 : 0,
                _ => place + ((device & 0x10) != 0 ? 2 : 0),
            }) with
            {
                ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.Chunk(array.UInt16(0), 4096) : 0,
                DataStart = area.ToDisk(Units.Bytes(array.UInt32(22))),
                DataLength = Units.Bytes(array.UInt32(16)),
            });
        }

        return memberships;
    }

    private static Membership Create(MetadataArea area, string format, uint time, int number, RaidLevel level, int places, int place) => new()
    {
        Kind = MetadataKind.LsiMegaRaid,
        ArrayId = $"{time:x8}:{number}",
        Level = level,
        Places = places,
        Place = place < places ? place : -1,
        AreaStart = area.Start,
        AreaLength = area.Length,
        DataStart = area.Start,
        Format = format,
    };
}
