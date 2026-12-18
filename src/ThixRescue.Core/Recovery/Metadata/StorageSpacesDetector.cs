using System.Text;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// Windows Storage Spaces: the partition of a pool disk begins with a header of 512 bytes ("SPACEDB ") that names the pool and the disk. 4 KiB into the
/// partition lies, on most disks of the pool, a copy of the pool's store: blocks of 64 bytes that make up records for the pool, its disks, its spaces and
/// their extents. From there come the name of the pool and the list of its disks. Big endian. (Offsets as in the MIT-licensed reader of LTRData.DiscUtils.)
/// </summary>
internal static class StorageSpacesDetector
{
    private const int HeaderSize = 512;
    private const int ChecksumField = 0x0C;

    private const int StoreOffset = 4096;
    private const int BlockSize = 64;
    private const int FirstBlock = HeaderSize / BlockSize;
    private const int MaximumStore = 4 * 1024 * 1024;
    private const int ReadBlocks = 16 * 1024;

    private const byte RecordPool = 1;
    private const byte RecordDisk = 2;

    private const ushort StatusInvalid = 0;
    private const ushort StatusCommitted = 3;
    private const ushort StatusResyncing = 5;

    private const ushort FlagReplaced = 1;
    private const ushort FlagCommitting = 2;

    /// <summary>The parts of a record stand at these places of a block: number of the record, part, type, flags, content.</summary>
    private const int RecordNumber = 8;
    private const int PartNumber = 12;
    private const int PartContent = 16;
    private const int RecordFlags = 20;
    private const int FirstContent = 24;

    /// <summary>As much of the record of the pool as its name can need.</summary>
    private const int MaximumPoolRecord = 1024;

    private sealed record Store(long Sequence, string Name, List<string> Disks);

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        var header = area.ReadFields(0, HeaderSize, isBigEndian: true);
        var version = header.UInt16(0x08);
        if (!header.StartsWith("SPACEDB "u8) || version is 0 or > 3 || !IsIntact(header))
        {
            return [];
        }

        var pool = header.Guid(version == 1 ? 0x10 : 0x20, isBigEndian: true);
        var disk = header.Guid(version == 1 ? 0x20 : 0x30, isBigEndian: true).ToString();
        var store = ReadStore(area, pool) ?? new Store(0, "", []);
        return [new Membership
        {
            Kind = MetadataKind.StorageSpaces,
            ArrayId = pool.ToString(),
            ArrayName = store.Name,
            Level = RaidLevel.Pool,
            Places = store.Disks.Count,
            Place = store.Disks.IndexOf(disk),
            Events = store.Sequence, // the counter in the header belongs to this disk alone and says nothing about the others
            MemberId = disk,
            MemberIds = store.Disks,
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.Start,
            Format = $"Storage Spaces {version}",
        }];
    }

    private static bool IsIntact(Fields header) =>
        header.UInt16(0x0A) == HeaderSize && ~Checksums.Crc32(0xFFFFFFFF, header.Slice(0, HeaderSize), ChecksumField, 0) == header.UInt32(ChecksumField);

    private static Store? ReadStore(MetadataArea area, Guid pool)
    {
        var header = area.ReadFields(StoreOffset, HeaderSize, isBigEndian: true);
        var status = header.UInt16(0x30);
        if (!header.StartsWith("SDBC    "u8) || !IsIntact(header) || header.Guid(0x10, isBigEndian: true) != pool || header.UInt32(0x24) != BlockSize
            || status is StatusInvalid or StatusResyncing)
        {
            return null;
        }

        var isCommitted = status == StatusCommitted;
        var disks = new List<string>();
        var poolRecord = new List<byte>();
        var poolNumber = 0U;
        var nextPart = 0;
        foreach (var block in Blocks(area, Math.Min(header.UInt32(0x28), MaximumStore / BlockSize)))
        {
            var number = block.UInt32(RecordNumber);
            var part = block.UInt16(PartNumber);
            if (part == 0 && IsCurrent(block, isCommitted) && block.UInt8(PartContent) == RecordDisk)
            {
                disks.Add(GuidOf(block.At(FirstContent)).Guid.ToString());
            }
            else if (part == 0 && IsCurrent(block, isCommitted) && block.UInt8(PartContent) == RecordPool)
            {
                (poolNumber, nextPart) = (number, 1);
                poolRecord = [.. block.At(FirstContent).Slice(0, BlockSize - FirstContent)];
            }
            else if (number == poolNumber && part == nextPart && poolRecord.Count is > 0 and < MaximumPoolRecord)
            {
                nextPart++;
                poolRecord.AddRange(block.Slice(PartContent, BlockSize - PartContent));
            }
        }

        return new Store(Units.Counter(header.UInt64(isCommitted ? 0x40 : 0x38)), NameIn(new Fields([.. poolRecord], true)), disks);
    }

    /// <summary>The blocks of the store that are in use. Those of one record need not lie together.</summary>
    private static IEnumerable<Fields> Blocks(MetadataArea area, long end)
    {
        for (long first = FirstBlock; first < end; first += ReadBlocks)
        {
            var count = (int)Math.Min(ReadBlocks, end - first);
            if (area.Read(StoreOffset + first * BlockSize, count * BlockSize) is not { } data)
            {
                yield break;
            }

            for (var index = 0; index < count; index++)
            {
                var block = new Fields(data, true, index * BlockSize);
                if (block.StartsWith("SDBB"u8) && block.UInt32(RecordNumber) != 0)
                {
                    yield return block;
                }
            }
        }
    }

    /// <summary>While a change is written, the store holds the old and the new records: its status says which of them count.</summary>
    private static bool IsCurrent(Fields block, bool isCommitted)
    {
        var flags = block.UInt16(RecordFlags);
        return (flags & FlagCommitting) != 0 ? isCommitted : !isCommitted || (flags & FlagReplaced) == 0;
    }

    /// <summary>Every record begins with two numbers of variable width (their length is in front) and its GUID.</summary>
    private static (Guid Guid, int End) GuidOf(Fields content)
    {
        var offset = 1 + content.UInt8(0);
        offset += 1 + content.UInt8(offset);
        return (content.Guid(offset, isBigEndian: true), offset + 16);
    }

    private static string NameIn(Fields pool)
    {
        var offset = GuidOf(pool).End;
        var length = Math.Min(pool.UInt16(offset) * 2, Math.Max(0, pool.Length - offset - 2) & ~1);
        var name = Encoding.BigEndianUnicode.GetString(pool.Slice(offset + 2, length));
        return Fields.Clean(Encoding.UTF8.GetBytes(name));
    }
}
