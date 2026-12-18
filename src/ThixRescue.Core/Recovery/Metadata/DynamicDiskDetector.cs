using System.Text;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// Dynamic disks of Windows (LDM). A private header names the disk, its group and where the database of the group lies: on an MBR disk in sector 6, with the
/// database in the last MiB of the disk; on a GPT disk in the last sector of the LDM metadata partition, which is the database. Copies of the header lie in
/// the database as well. The database has a record for every disk of the group. Big endian.
/// </summary>
internal static class DynamicDiskDetector
{
    private const int Sector = MetadataArea.Sector;

    /// <summary>Sectors.</summary>
    private const int DatabaseLength = 2048;
    private const int HeaderInDatabase = 1856;
    private const int HeaderAtStart = 6;

    /// <summary>Where the list of records normally begins in the database (the table of contents says it, too).</summary>
    private const int UsualRecords = 17;

    private const int MaximumRecords = 8192;
    private const int RecordContent = 0x18;
    private const byte TypeDisk = 4;

    private sealed record Database(long Sequence, List<string> Disks);

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        long[] places = [HeaderAtStart * Sector, area.EvenLength - Sector, area.EvenLength - (DatabaseLength - HeaderInDatabase) * Sector];
        foreach (var offset in area.IsDisk ? places : places[1..])
        {
            var header = area.ReadFields(offset, Sector, isBigEndian: true);
            if (header.StartsWith("PRIVHEAD"u8) && header.UInt16(0x0C) == 2 && GuidAt(header, 0xB0) is { } group && GuidAt(header, 0x30) is { } disk)
            {
                return [Describe(area, header, offset, group, disk)];
            }
        }

        return [];
    }

    private static Membership Describe(MetadataArea area, Fields header, long offset, string group, string disk)
    {
        // the header counts from the start of the disk; a partition only sees its own database
        var databaseStart = Units.Bytes(header.UInt64(0x12B)) - area.Start;
        var database = ReadDatabase(area, databaseStart) ?? ReadDatabase(area, offset + Sector - (long)DatabaseLength * Sector) ?? new Database(0, []);
        return new Membership
        {
            Kind = MetadataKind.DynamicDisk,
            ArrayId = group,
            ArrayName = header.Text(0xF0, 31),
            Level = RaidLevel.Pool,
            Places = database.Disks.Count,
            Place = database.Disks.IndexOf(disk),
            Events = database.Sequence,
            Updated = FromFileTime(header.UInt64(0x10)),
            MemberId = disk,
            MemberIds = database.Disks,
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = Units.Bytes(header.UInt64(0x11B)),
            DataLength = Units.Bytes(header.UInt64(0x123)),
            Format = $"LDM {header.UInt16(0x0C)}.{header.UInt16(0x0E)}",
        };
    }

    private static Database? ReadDatabase(MetadataArea area, long start)
    {
        if (start < 0)
        {
            return null;
        }

        var contents = area.ReadFields(start + Sector, Sector, isBigEndian: true);
        var records = contents.StartsWith("TOCBLOCK"u8) && contents.UInt64(0x2E) is > 0 and < DatabaseLength and var first ? (int)first : UsualRecords;
        var header = area.ReadFields(start + records * Sector, Sector, isBigEndian: true);
        var recordSize = header.UInt32(0x08);
        var recordOffset = header.UInt32(0x0C);
        if (!header.StartsWith("VMDB"u8) || recordSize is < 64 or > 1024 || recordOffset is < Sector or > 64 * Sector)
        {
            return null;
        }

        var count = (int)Math.Min(header.UInt32(0x04), MaximumRecords);
        var size = (int)Math.Min(count * recordSize, (DatabaseLength - records) * Sector - recordOffset);
        var list = area.ReadFields(start + records * Sector + recordOffset, size, isBigEndian: true);
        var disks = Enumerable.Range(0, count).Select(index => list.At(index * (int)recordSize)).Where(record => record.Length >= recordSize).Select(DiskIn).OfType<string>();
        return new Database(Units.Counter(header.UInt64(0x75)), [.. disks.Distinct()]);
    }

    /// <summary>The GUID of the disk a record describes; null for records of something else. Fields of variable width have their length in front.</summary>
    private static string? DiskIn(Fields record)
    {
        if (!record.StartsWith("VBLK"u8) || (record.UInt8(0x13) & 0x0F) != TypeDisk || record.UInt16(0x0C) > 1)
        {
            return null;
        }

        var name = RecordContent + 1 + record.UInt8(RecordContent);
        var id = name + 1 + record.UInt8(name);
        return record.UInt8(0x13) >> 4 == 4 ? record.Guid(id, isBigEndian: true).ToString() : ParseGuid(record.Slice(id + 1, record.UInt8(id)));
    }

    private static string? GuidAt(Fields header, int offset) => ParseGuid(header.Slice(offset, 64));

    private static string? ParseGuid(ReadOnlySpan<byte> text)
    {
        var end = text.IndexOf((byte)0);
        return Guid.TryParse(Encoding.ASCII.GetString(end < 0 ? text : text[..end]), out var guid) && guid != Guid.Empty ? guid.ToString() : null;
    }

    private static DateTimeOffset? FromFileTime(ulong time) =>
        time is 0 or > 2_650_467_743_999_999_999 ? null : new DateTimeOffset(DateTime.FromFileTimeUtc((long)time));
}
