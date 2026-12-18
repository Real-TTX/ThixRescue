using System.Buffers.Binary;
using System.Text;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery;

/// <summary>
/// Reads the partition table of a disk: GPT (the copy at the end when the first one is gone) or MBR with its logical drives. A table may count in other
/// sectors than the disk shows now – a USB dock may turn 512 into 4096 bytes and back –, so both sizes are tried.
/// </summary>
public static class PartitionReader
{
    private const int MaximumLogicalDrives = 128;

    public static PartitionTable Read(IBlockSource disk)
    {
        foreach (var sectorSize in new[] { disk.SectorSize, 512, 4096 }.Distinct())
        {
            if (ReadGpt(disk, sectorSize, sectorSize) is { } table)
            {
                return table;
            }
        }

        if (ReadGpt(disk, disk.Length - disk.SectorSize, disk.SectorSize) is { } backup)
        {
            return backup with { IsFromBackup = true };
        }

        return ReadMbr(disk) ?? new PartitionTable { SectorSize = disk.SectorSize };
    }

    /// <summary>A GPT header at the offset that does not belong to this disk by its place (the end of an array): its disk GUID and the size of its disk.</summary>
    public static (string DiskGuid, long ClaimedSize)? ReadForeignBackup(ReadOnlySpan<byte> header, int sectorSize)
    {
        if (!IsGptHeader(header))
        {
            return null;
        }

        var own = BinaryPrimitives.ReadInt64LittleEndian(header[24..]);
        var other = BinaryPrimitives.ReadInt64LittleEndian(header[32..]);
        return other == 1 && own > 1 ? (new Guid(header.Slice(56, 16)).ToString(), (own + 1) * sectorSize) : null;
    }

    private static bool IsGptHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 92 || !header[..8].SequenceEqual("EFI PART"u8))
        {
            return false;
        }

        var size = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
        if (size is < 92 or > 512 || size > header.Length)
        {
            return false;
        }

        var copy = header[..size].ToArray();
        copy.AsSpan(16, 4).Clear();
        return Crc32.Compute(copy) == BinaryPrimitives.ReadUInt32LittleEndian(header[16..]);
    }

    private static PartitionTable? ReadGpt(IBlockSource disk, long headerOffset, int sectorSize)
    {
        var header = Try(disk, headerOffset, 512);
        if (!IsGptHeader(header))
        {
            return null;
        }

        var own = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(24));
        var other = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(32));
        var entriesAt = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(72));
        var count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(80));
        var entrySize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(84));
        if (count is <= 0 or > 1024 || entrySize is < 128 or > 1024 || entriesAt is < 0 or > long.MaxValue / 4096)
        {
            return null;
        }

        var entries = Try(disk, entriesAt * sectorSize, count * entrySize);
        var partitions = new List<PartitionInfo>();
        for (var index = 0; (index + 1) * entrySize <= entries.Length; index++)
        {
            var entry = entries.AsSpan(index * entrySize, entrySize);
            var type = new Guid(entry[..16]);
            var first = BinaryPrimitives.ReadInt64LittleEndian(entry[32..]);
            var last = BinaryPrimitives.ReadInt64LittleEndian(entry[40..]);
            if (type == Guid.Empty || first <= 0 || last < first || last > long.MaxValue / 8192)
            {
                continue;
            }

            var name = Encoding.Unicode.GetString(entry.Slice(56, 72));
            var end = name.IndexOf('\0');
            partitions.Add(new PartitionInfo(partitions.Count + 1, first * sectorSize, (last - first + 1) * sectorSize, type.ToString(), end < 0 ? name : name[..end]));
        }

        return new PartitionTable
        {
            Style = PartitionStyle.Gpt,
            SectorSize = sectorSize,
            DiskGuid = new Guid(header.AsSpan(56, 16)).ToString(),
            ClaimedSize = Math.Max(own, other) is var lastSector and > 0 and < long.MaxValue / 8192 ? (lastSector + 1) * sectorSize : 0,
            Partitions = partitions,
        };
    }

    private static PartitionTable? ReadMbr(IBlockSource disk)
    {
        var sector = Try(disk, 0, 512);
        if (!IsMbr(sector) || IsBootSector(sector))
        {
            return null;
        }

        var partitions = new List<PartitionInfo>();
        long extended = 0;
        foreach (var (type, start, length) in Entries(sector))
        {
            if (type is 0x05 or 0x0F or 0x85)
            {
                extended = start;
            }
            else if (type != 0xEE)
            {
                partitions.Add(new PartitionInfo(partitions.Count + 1, start * 512, length * 512, $"0x{type:x2}"));
            }
        }

        // the logical drives: a chain of sectors, each with one drive and the way to the next
        var next = extended;
        for (var guard = 0; next > 0 && guard < MaximumLogicalDrives; guard++)
        {
            var link = Try(disk, next * 512, 512);
            if (!IsMbr(link))
            {
                break;
            }

            var here = next;
            next = 0;
            foreach (var (type, start, length) in Entries(link))
            {
                if (type is 0x05 or 0x0F or 0x85)
                {
                    next = extended + start > here ? extended + start : 0;
                }
                else
                {
                    partitions.Add(new PartitionInfo(partitions.Count + 1, (here + start) * 512, length * 512, $"0x{type:x2}"));
                }
            }
        }

        return partitions.Count == 0 ? null : new PartitionTable
        {
            Style = PartitionStyle.Mbr,
            SectorSize = 512,
            DiskGuid = $"{BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(440)):x8}",
            ClaimedSize = partitions.Max(partition => partition.End),
            Partitions = partitions,
        };
    }

    private static bool IsMbr(byte[] sector) => sector.Length == 512 && sector[510] == 0x55 && sector[511] == 0xAA;

    /// <summary>A file system that begins at the first sector ends it with 55 AA, too: its "partitions" would be code and text.</summary>
    private static bool IsBootSector(byte[] sector)
    {
        var text = Encoding.ASCII.GetString(sector, 0, 96);
        return text.Contains("NTFS    ", StringComparison.Ordinal) || text.Contains("EXFAT   ", StringComparison.Ordinal) || text.Contains("-FVE-FS-", StringComparison.Ordinal)
               || ((sector[0] is 0xEB or 0xE9) && (text.Contains("FAT1", StringComparison.Ordinal) || text.Contains("FAT32", StringComparison.Ordinal)));
    }

    private static IEnumerable<(byte Type, long Start, long Length)> Entries(byte[] sector)
    {
        for (var index = 0; index < 4; index++)
        {
            var offset = 446 + index * 16;
            var status = sector[offset];
            var type = sector[offset + 4];
            long start = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(offset + 8));
            long length = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(offset + 12));
            if (status is 0 or 0x80 && type != 0 && start > 0 && length > 0)
            {
                yield return (type, start, length);
            }
        }
    }

    private static byte[] Try(IBlockSource disk, long offset, int count)
    {
        try
        {
            return disk.Read(offset, count);
        }
        catch (IOException)
        {
            return [];
        }
    }
}

/// <summary>CRC-32 (IEEE 802.3), as GPT and others use it.</summary>
internal static class Crc32
{
    private static readonly uint[] Table = [.. Enumerable.Range(0, 256).Select(value =>
    {
        var crc = (uint)value;
        for (var bit = 0; bit < 8; bit++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }

        return crc;
    })];

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc = Table[(byte)(crc ^ value)] ^ (crc >> 8);
        }

        return ~crc;
    }
}
