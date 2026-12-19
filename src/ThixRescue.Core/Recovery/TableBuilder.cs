using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery;

/// <summary>A partition that is to stand in the table (bytes).</summary>
/// <param name="IsLargeFat">FAT32, not one of its older brothers: MBR has a type of its own for each.</param>
public sealed record TableEntry(long Start, long Length, ContentKind Kind, string Name, bool IsLargeFat = false)
{
    internal long End => Start + Length;
}

/// <summary>Sectors of a partition table: what stood there, and what stands there then.</summary>
public sealed record TableArea(long Offset, byte[] Before, byte[] After);

/// <summary>Why a partition cannot be entered.</summary>
public enum TableProblem
{
    /// <summary>The table there is damaged or of a kind that is not touched.</summary>
    Damaged = 0,

    /// <summary>All places for partitions are taken (MBR has four).</summary>
    NoFreeSlot = 1,

    /// <summary>Another partition lies there.</summary>
    Overlap = 2,

    /// <summary>It does not lie on the disk, or not between the parts of the table.</summary>
    Outside = 3,

    /// <summary>MBR only counts up to 2 TB.</summary>
    TooFar = 4,

    /// <summary>A logical drive of an extended partition: its chain of tables would have to be made anew.</summary>
    InExtended = 5,

    /// <summary>A file system begins at the first sector: the disk never had a table.</summary>
    Occupied = 6,

    /// <summary>The table counts in other sectors than the disk shows now (another dock).</summary>
    SectorSize = 7,

    /// <summary>The kind of the partition has no type for a table.</summary>
    Kind = 8,

    /// <summary>The system does not let anybody write to the disk (Windows after "Sicher anschließen": offline and read-only).</summary>
    ReadOnly = 9,
}

public sealed class TableException(TableProblem problem) : Exception($"The partition cannot be entered: {problem}.")
{
    public TableProblem Problem => problem;
}

/// <summary>
/// Works out the sectors of a partition table with further partitions in it – GPT with both its copies, or MBR. Only reads; writing them is the job of a program of its own
/// (<see cref="Reading.TableWriterHost"/>), which works them out itself.
/// </summary>
public static class TableBuilder
{
    /// <summary>Nothing beyond this distance from the beginning and the end of a disk is ever part of a change.</summary>
    internal const int MaximumDistance = 64 * 1024;

    private const int EntryCount = 128;
    private const int EntrySize = 128;
    private const int HeaderSize = 92;
    private const int SlotsAt = 446;
    private const int SlotSize = 16;
    private const byte Protective = 0xEE;
    private const long LargestSector = uint.MaxValue;

    private static readonly Guid BasicData = new("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
    private static readonly Guid LinuxData = new("0fc63daf-8483-4772-8e79-3d69d8477de4");
    private static readonly Guid AppleApfs = new("7c3457ef-0000-11aa-aa11-00306543ecac");
    private static readonly Guid AppleHfs = new("48465300-0000-11aa-aa11-00306543ecac");

    /// <summary>The kinds that can be entered.</summary>
    public static bool CanEnter(ContentKind kind) => kind is ContentKind.Ntfs or ContentKind.Fat or ContentKind.ExFat or ContentKind.ReFs or ContentKind.Ext or ContentKind.Xfs or ContentKind.Btrfs or ContentKind.HfsPlus or ContentKind.Apfs or ContentKind.BitLocker;

    /// <summary>The changes that enter the partitions; the table there stays with everything in it. Without one a new table is made.</summary>
    /// <exception cref="TableException">They do not fit.</exception>
    /// <exception cref="IOException">The sectors of the table cannot be read.</exception>
    public static IReadOnlyList<TableArea> Add(IBlockSource disk, IReadOnlyList<TableEntry> entries)
    {
        Check(disk, entries);
        var table = PartitionReader.Read(disk);
        if (table.Style != PartitionStyle.None && table.SectorSize != disk.SectorSize && !(table.Style == PartitionStyle.Mbr && disk.SectorSize == 512))
        {
            throw new TableException(TableProblem.SectorSize);
        }

        if (table.Partitions.Any(partition => entries.Any(entry => entry.Start < partition.End && entry.End > partition.Start)))
        {
            throw new TableException(TableProblem.Overlap);
        }

        return Reduce(table.Style switch
        {
            PartitionStyle.Gpt => AddToGpt(disk, table, entries),
            PartitionStyle.Mbr => AddToMbr(disk, entries, isNew: false),
            _ => Create(disk, entries),
        });
    }

    /// <summary>A change is only allowed to touch the places where tables stand.</summary>
    internal static bool IsTableArea(long offset, long length, long diskLength) =>
        offset >= 0 && length > 0 && offset + length <= diskLength && (offset + length <= MaximumDistance || offset >= diskLength - MaximumDistance);

    private static void Check(IBlockSource disk, IReadOnlyList<TableEntry> entries)
    {
        if (entries.Count == 0 || entries.Any(entry => !CanEnter(entry.Kind)))
        {
            throw new TableException(TableProblem.Kind);
        }

        if (entries.Any(entry => entry.Start < disk.SectorSize || entry.Length < disk.SectorSize || entry.Start % disk.SectorSize != 0 || entry.Length % disk.SectorSize != 0 || entry.End > disk.Length))
        {
            throw new TableException(TableProblem.Outside);
        }

        var ordered = entries.OrderBy(entry => entry.Start).ToList();
        if (ordered.Zip(ordered.Skip(1)).Any(pair => pair.First.End > pair.Second.Start))
        {
            throw new TableException(TableProblem.Overlap);
        }
    }

    /// <summary>
    /// A disk without a table gets a GPT, which takes any number of partitions – but the simple table, when the first sector still has the boot code that goes with it, and on sticks and
    /// memory cards, whose devices often know no other.
    /// </summary>
    private static List<TableArea> Create(IBlockSource disk, IReadOnlyList<TableEntry> entries)
    {
        if (ContentReader.Read(disk, 0) is not null)
        {
            throw new TableException(TableProblem.Occupied);
        }

        var fitsMbr = entries.Count <= 4 && disk.SectorSize == 512 && disk.Length / disk.SectorSize <= LargestSector + 1;
        var (first, last) = Usable(disk);
        var fitsGpt = entries.Count <= EntryCount && entries.All(entry => entry.Start / disk.SectorSize >= first && entry.End / disk.SectorSize - 1 <= last);
        var sector = Read(disk, 0, disk.SectorSize);
        var isSimple = sector.AsSpan(0, 440).ContainsAnyExcept((byte)0) && sector[SlotsAt + 4] != Protective || entries.All(entry => entry.Kind is ContentKind.Fat or ContentKind.ExFat);
        return fitsMbr && (isSimple || !fitsGpt) ? AddToMbr(disk, entries, isNew: true)
            : fitsGpt ? WriteGpt(disk, NewHeader(disk), new byte[EntryCount * EntrySize], entries) : throw new TableException(TableProblem.Outside);
    }

    // ---- MBR -------------------------------------------------------------------------------------------------------------------------------

    private static List<TableArea> AddToMbr(IBlockSource disk, IReadOnlyList<TableEntry> entries, bool isNew)
    {
        var before = Read(disk, 0, disk.SectorSize);
        var after = isNew ? new byte[before.Length] : (byte[])before.Clone();
        if (isNew)
        {
            // the boot code stays, whatever it is worth; a disk needs a number Windows knows it by
            before.AsSpan(0, SlotsAt).CopyTo(after);
            if (BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan(440)) == 0)
            {
                RandomNumberGenerator.Fill(after.AsSpan(440, 4));
            }

            (after[510], after[511]) = (0x55, 0xAA);
        }

        foreach (var entry in entries.OrderBy(entry => entry.Start))
        {
            var (start, length) = (entry.Start / 512, entry.Length / 512);
            if (start > LargestSector || length > LargestSector)
            {
                throw new TableException(TableProblem.TooFar);
            }

            var free = -1;
            for (var slot = 3; slot >= 0; slot--)
            {
                var place = after.AsSpan(SlotsAt + slot * SlotSize, SlotSize);
                long from = BinaryPrimitives.ReadUInt32LittleEndian(place[8..]), count = BinaryPrimitives.ReadUInt32LittleEndian(place[12..]);
                if (place[4] == 0)
                {
                    free = slot;
                }
                else if (start < from + count && start + length > from)
                {
                    throw new TableException(place[4] is 0x05 or 0x0F or 0x85 ? TableProblem.InExtended : TableProblem.Overlap);
                }
            }

            if (free < 0)
            {
                throw new TableException(TableProblem.NoFreeSlot);
            }

            var target = after.AsSpan(SlotsAt + free * SlotSize, SlotSize);
            target.Clear();
            target[4] = TypeOf(entry);
            (target[1], target[2], target[3]) = (0xFE, 0xFF, 0xFF); // cylinders, heads and sectors: nobody counts in them any more
            (target[5], target[6], target[7]) = (0xFE, 0xFF, 0xFF);
            BinaryPrimitives.WriteUInt32LittleEndian(target[8..], (uint)start);
            BinaryPrimitives.WriteUInt32LittleEndian(target[12..], (uint)length);
        }

        return [new TableArea(0, before, after)];
    }

    private static byte TypeOf(TableEntry entry) => entry.Kind switch
    {
        ContentKind.Fat => entry.IsLargeFat ? (byte)0x0C : (byte)0x0E,
        ContentKind.Ntfs or ContentKind.ExFat or ContentKind.ReFs or ContentKind.BitLocker => 0x07,
        ContentKind.HfsPlus or ContentKind.Apfs => 0xAF,
        _ => 0x83,
    };

    // ---- GPT -------------------------------------------------------------------------------------------------------------------------------

    private static (long First, long Last) Usable(IBlockSource disk)
    {
        var sectors = disk.Length / disk.SectorSize;
        var forEntries = (EntryCount * EntrySize + disk.SectorSize - 1) / disk.SectorSize;
        return (2 + forEntries, sectors - 2 - forEntries);
    }

    private static byte[] NewHeader(IBlockSource disk)
    {
        var header = new byte[HeaderSize];
        "EFI PART"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 0x00010000);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), HeaderSize);
        var (first, last) = Usable(disk);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(40), first);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(48), last);
        Guid.NewGuid().TryWriteBytes(header.AsSpan(56));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(80), EntryCount);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(84), EntrySize);
        return header;
    }

    /// <summary>The table that can be read – the first one or its copy – with the new partitions; both are written, so a damaged one is whole again.</summary>
    private static List<TableArea> AddToGpt(IBlockSource disk, PartitionTable table, IReadOnlyList<TableEntry> entries)
    {
        var header = Read(disk, table.IsFromBackup ? disk.Length - disk.SectorSize : disk.SectorSize, disk.SectorSize);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
        var entriesAt = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(72));
        var (count, entrySize) = (BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(80)), BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(84)));
        if (size is < HeaderSize or > 512 || count is < 1 or > EntryCount || entrySize != EntrySize || entriesAt <= 1)
        {
            throw new TableException(TableProblem.Damaged);
        }

        var slots = Read(disk, entriesAt * disk.SectorSize, count * entrySize);
        if (Crc32.Compute(slots) != BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(88)))
        {
            throw new TableException(TableProblem.Damaged);
        }

        return WriteGpt(disk, header[..size], slots, entries);
    }

    private static List<TableArea> WriteGpt(IBlockSource disk, byte[] header, byte[] slots, IReadOnlyList<TableEntry> entries)
    {
        var (first, last) = (BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(40)), BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(48)));
        var (sectors, room) = (disk.Length / disk.SectorSize, (slots.Length + disk.SectorSize - 1) / disk.SectorSize);
        slots = (byte[])slots.Clone();
        foreach (var entry in entries.OrderBy(entry => entry.Start))
        {
            var (from, to) = (entry.Start / disk.SectorSize, entry.End / disk.SectorSize - 1);
            if (from < Math.Max(first, 2 + room) || to > last || to >= sectors - 1 - room)
            {
                throw new TableException(TableProblem.Outside);
            }

            var free = Enumerable.Range(0, slots.Length / EntrySize).Where(slot => !slots.AsSpan(slot * EntrySize, 16).ContainsAnyExcept((byte)0)).Select(slot => (int?)slot).FirstOrDefault() ?? throw new TableException(TableProblem.NoFreeSlot);
            var target = slots.AsSpan(free * EntrySize, EntrySize);
            target.Clear();
            (entry.Kind is ContentKind.HfsPlus ? AppleHfs : entry.Kind is ContentKind.Apfs ? AppleApfs : entry.Kind is ContentKind.Ext or ContentKind.Xfs or ContentKind.Btrfs ? LinuxData : BasicData).TryWriteBytes(target);
            Guid.NewGuid().TryWriteBytes(target[16..]);
            BinaryPrimitives.WriteInt64LittleEndian(target[32..], from);
            BinaryPrimitives.WriteInt64LittleEndian(target[40..], to);
            Encoding.Unicode.GetBytes(entry.Name.Length > 35 ? entry.Name[..35] : entry.Name).CopyTo(target[56..]);
        }

        var lastSector = sectors - 1;
        var mbr = Read(disk, 0, disk.SectorSize);
        return
        [
            new TableArea(0, mbr, ProtectiveMbr(mbr, sectors)),
            Area(disk, disk.SectorSize, HeaderFor(header, slots, 1, lastSector, 2, disk.SectorSize)),
            Area(disk, 2L * disk.SectorSize, Padded(slots, disk.SectorSize)),
            Area(disk, (lastSector - room) * disk.SectorSize, Padded(slots, disk.SectorSize)),
            Area(disk, lastSector * disk.SectorSize, HeaderFor(header, slots, lastSector, 1, lastSector - room, disk.SectorSize)),
        ];
    }

    private static byte[] HeaderFor(byte[] header, byte[] slots, long own, long other, long entriesAt, int sectorSize)
    {
        var result = Padded(header, sectorSize);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(24), own);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(32), other);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(72), entriesAt);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(88), Crc32.Compute(slots));
        result.AsSpan(16, 4).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16), Crc32.Compute(result.AsSpan(0, header.Length)));
        return result;
    }

    /// <summary>The first sector says to programs that know no GPT that the disk is full. One that says so already stays as it is.</summary>
    private static byte[] ProtectiveMbr(byte[] before, long sectors)
    {
        var after = (byte[])before.Clone();
        var isMbr = before[510] == 0x55 && before[511] == 0xAA;
        var types = Enumerable.Range(0, 4).Select(slot => before[SlotsAt + slot * SlotSize + 4]).ToList();
        if (isMbr && types.Contains(Protective))
        {
            return after;
        }

        if (isMbr && types.Exists(type => type != 0))
        {
            throw new TableException(TableProblem.Damaged); // two tables at once: nobody can say which one counts
        }

        after.AsSpan(SlotsAt, 4 * SlotSize).Clear();
        var slot = after.AsSpan(SlotsAt, SlotSize);
        (slot[2], slot[4], slot[5], slot[6], slot[7]) = (2, Protective, 0xFF, 0xFF, 0xFF);
        BinaryPrimitives.WriteUInt32LittleEndian(slot[8..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(slot[12..], (uint)Math.Min(sectors - 1, uint.MaxValue));
        (after[510], after[511]) = (0x55, 0xAA);
        return after;
    }

    // ---- Sectors ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>Only what really changes, and only where tables stand.</summary>
    private static IReadOnlyList<TableArea> Reduce(List<TableArea> areas) => [.. areas.Where(area => !area.Before.AsSpan().SequenceEqual(area.After))];

    private static TableArea Area(IBlockSource disk, long offset, byte[] after) => new(offset, Read(disk, offset, after.Length), after);

    private static byte[] Padded(byte[] data, int sectorSize)
    {
        var result = new byte[(data.Length + sectorSize - 1) / sectorSize * sectorSize];
        data.CopyTo(result, 0);
        return result;
    }

    private static byte[] Read(IBlockSource disk, long offset, int count)
    {
        if (!IsTableArea(offset, count, disk.Length))
        {
            throw new TableException(TableProblem.Damaged);
        }

        var data = disk.Read(offset, count);
        return data.Length == count ? data : throw new IOException("The sectors of the partition table cannot be read.");
    }
}
