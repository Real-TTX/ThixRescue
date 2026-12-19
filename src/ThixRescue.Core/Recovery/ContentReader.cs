using System.Buffers.Binary;
using System.Text;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery;

/// <summary>Tells the file system that begins at a place from its first sectors: what it is, its name, its UUID and how large it says it is.</summary>
public static class ContentReader
{
    private const long MaximumSize = 1L << 60;

    public static ContentInfo? Read(IBlockSource area, long start)
    {
        var head = Try(area, 0, 4096);
        if (head.Length < 4096)
        {
            return null;
        }

        return (Boot(head) ?? Xfs(head) ?? Luks(head) ?? Apfs(head) ?? Swap(head) ?? Ext(head) ?? Hfs(head) ?? Btrfs(Try(area, 0x10000, 4096))) is { } found
            ? found with { Start = start, Size = found.Size is > 0 and < MaximumSize ? found.Size : 0, Label = found.Kind switch { ContentKind.Ntfs => NtfsLabel(area, head), ContentKind.ExFat => ExFatLabel(area, head), ContentKind.Fat => FatLabel(area, head) is { Length: > 0 } name ? name : found.Label, _ => found.Label } }
            : null;
    }

    private static ContentInfo? Boot(byte[] head)
    {
        var name = Encoding.ASCII.GetString(head, 3, 8);
        var bytesPerSector = U16(head, 11);
        switch (name)
        {
            case "NTFS    ":
                return new ContentInfo(ContentKind.Ntfs, 0, I64(head, 40) * bytesPerSector, "", $"{BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(72)):x16}");
            case "EXFAT   ":
                return head[108] is >= 9 and <= 12 ? new ContentInfo(ContentKind.ExFat, 0, I64(head, 72) << head[108], "", $"{U32(head, 100):x8}") : null;
            case "-FVE-FS-":
                return new ContentInfo(ContentKind.BitLocker, 0, I64(head, 40) * bytesPerSector);
            case "ReFS\0\0\0\0":
                return new ContentInfo(ContentKind.ReFs, 0, I64(head, 24) * U32(head, 32), "", $"{BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(56)):x16}");
        }

        // a stick with BitLocker To Go begins like a FAT, with a mark further behind
        if (head.AsSpan(424, 16).SequenceEqual((ReadOnlySpan<byte>)[0x3B, 0xD6, 0x67, 0x49, 0x29, 0x2E, 0xD8, 0x4A, 0x83, 0x99, 0xF6, 0xA3, 0x39, 0xE3, 0xD0, 0x01]))
        {
            return new ContentInfo(ContentKind.BitLocker, 0, 0);
        }

        if (head[510] != 0x55 || head[511] != 0xAA || bytesPerSector is not (512 or 1024 or 2048 or 4096))
        {
            return null;
        }

        var isFat32 = Encoding.ASCII.GetString(head, 82, 5) == "FAT32";
        if (!isFat32 && Encoding.ASCII.GetString(head, 54, 4) is not ("FAT1" or "FAT "))
        {
            return null;
        }

        var sectors = U16(head, 19) is var small and > 0 ? small : U32(head, 32);
        var at = isFat32 ? 67 : 39;
        var label = Encoding.ASCII.GetString(head, at + 4, 11).Trim();
        return new ContentInfo(ContentKind.Fat, 0, (long)sectors * bytesPerSector, label == "NO NAME" ? "" : Printable(label), $"{U32(head, at):x8}");
    }

    /// <summary>The name of an NTFS: the fourth record of the MFT has it. Empty when it lies on another disk of an array.</summary>
    private static string NtfsLabel(IBlockSource area, byte[] head)
    {
        var perCluster = head[13] > 128 ? 1 << Math.Min(256 - head[13], 12) : head[13];
        var cluster = (long)U16(head, 11) * perCluster;
        var size = (sbyte)head[64] is var value && value < 0 ? 1L << Math.Min(-value, 16) : value * cluster;
        var table = I64(head, 48);
        if (cluster is <= 0 or > 2 * 1024 * 1024 || size is < 512 or > 65536 || table is <= 0 or > 1L << 40)
        {
            return "";
        }

        var record = new Metadata.Fields(Try(area, table * cluster + 3 * size, (int)size));
        if (!record.StartsWith("FILE"u8) || record.UInt32(44) != 3)
        {
            return "";
        }

        for (int position = record.UInt16(20); position + 24 < record.Length && record.UInt32(position) is var type and not 0xFFFFFFFF;)
        {
            if (type == 0x60 && record.UInt8(position + 8) == 0)
            {
                return Printable(Encoding.Unicode.GetString(record.Slice(position + record.UInt16(position + 20), (int)Math.Min(record.UInt32(position + 16), 256))));
            }

            var length = record.UInt32(position + 4);
            if (length is < 16 or > 65536)
            {
                break;
            }

            position += (int)length;
        }

        return "";
    }

    /// <summary>The name of a FAT: an entry at the start of its root folder. Windows leaves the one in the boot sector at "NO NAME".</summary>
    private static string FatLabel(IBlockSource area, byte[] head)
    {
        long sector = U16(head, 11);
        var tables = U16(head, 22) is var small and > 0 ? small : U32(head, 36);
        var root = U16(head, 14) + head[16] * (long)tables;
        root += U16(head, 22) == 0 ? (Math.Max(2, U32(head, 44)) - 2L) * head[13] : 0;
        var folder = new Metadata.Fields(Try(area, root * sector, 512));
        for (var position = 0; position + 32 <= folder.Length && folder.UInt8(position) != 0; position += 32)
        {
            if ((folder.UInt8(position + 11) & 0x3F) is 0x08 or 0x28 && folder.UInt8(position) != 0xE5)
            {
                return Printable(Encoding.Latin1.GetString(folder.Slice(position, 11)));
            }
        }

        return "";
    }

    /// <summary>The name of an exFAT: an entry at the start of its root folder.</summary>
    private static string ExFatLabel(IBlockSource area, byte[] head)
    {
        var (sector, cluster) = (1L << head[108], 1L << (head[108] + Math.Min(head[109], (byte)16)));
        var folder = new Metadata.Fields(Try(area, U32(head, 88) * sector + (Math.Max(2, U32(head, 96)) - 2L) * cluster, 512));
        for (var position = 0; position + 32 <= folder.Length && folder.UInt8(position) != 0; position += 32)
        {
            if (folder.UInt8(position) == 0x83)
            {
                return Printable(Encoding.Unicode.GetString(folder.Slice(position + 2, Math.Min((int)folder.UInt8(position + 1), 11) * 2)));
            }
        }

        return "";
    }

    private static ContentInfo? Ext(byte[] head)
    {
        const int super = 1024;
        if (U16(head, super + 56) != 0xEF53 || U32(head, super + 24) > 6)
        {
            return null;
        }

        var is64Bit = (U32(head, super + 96) & 0x80) != 0;
        var blocks = U32(head, super + 4) | (is64Bit ? (long)U32(head, super + 336) << 32 : 0);
        return new ContentInfo(ContentKind.Ext, 0, blocks << (int)(10 + U32(head, super + 24)), Printable(Text(head, super + 120, 16)), Uuid(head, super + 104));
    }

    private static ContentInfo? Xfs(byte[] head) => !head.AsSpan(0, 4).SequenceEqual("XFSB"u8) ? null
        : new ContentInfo(ContentKind.Xfs, 0, BinaryPrimitives.ReadInt64BigEndian(head.AsSpan(8)) * BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4)), Printable(Text(head, 108, 12)), Uuid(head, 32));

    private static ContentInfo? Btrfs(byte[] super) => super.Length < 4096 || !super.AsSpan(64, 8).SequenceEqual("_BHRfS_M"u8) ? null
        : new ContentInfo(ContentKind.Btrfs, 0, I64(super, 112), Printable(Text(super, 299, 256)), Uuid(super, 32));

    private static ContentInfo? Hfs(byte[] head)
    {
        var magic = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1024));
        return magic is not (0x482B or 0x4858) ? null
            : new ContentInfo(ContentKind.HfsPlus, 0, (long)BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(1024 + 44)) * BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(1024 + 40)));
    }

    private static ContentInfo? Apfs(byte[] head) => !head.AsSpan(32, 4).SequenceEqual("NXSB"u8) ? null
        : new ContentInfo(ContentKind.Apfs, 0, I64(head, 40) * U32(head, 36), "", Uuid(head, 72));

    private static ContentInfo? Luks(byte[] head)
    {
        ReadOnlySpan<byte> magic = [0x4C, 0x55, 0x4B, 0x53, 0xBA, 0xBE];
        return head.AsSpan(0, 6).SequenceEqual(magic) ? new ContentInfo(ContentKind.Luks, 0, 0, "", Printable(Text(head, 168, 40))) : null;
    }

    private static ContentInfo? Swap(byte[] head) => !head.AsSpan(4086, 10).SequenceEqual("SWAPSPACE2"u8) ? null
        : new ContentInfo(ContentKind.Swap, 0, ((long)U32(head, 1028) + 1) * 4096, Printable(Text(head, 1052, 16)), Uuid(head, 1036));

    private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));

    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));

    private static long I64(byte[] data, int offset) => BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(offset));

    /// <summary>A UUID as Linux writes it (the bytes in their order).</summary>
    internal static string Uuid(ReadOnlySpan<byte> data, int offset) => new Guid(data.Slice(offset, 16), bigEndian: true).ToString();

    private static string Text(byte[] data, int offset, int length)
    {
        var span = data.AsSpan(offset, length);
        var end = span.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? span : span[..end]);
    }

    private static string Printable(string text) => string.Concat(text.Where(character => !char.IsControl(character) && character != '\uFFFD')).Trim();

    private static byte[] Try(IBlockSource source, long offset, int count)
    {
        try
        {
            return source.Read(offset, count);
        }
        catch (IOException)
        {
            return [];
        }
    }
}

/// <summary>
/// Looks for traces of a file system inside a sample: XFS (version 5) and Btrfs write the UUID of the file system into every block of metadata, so a disk of
/// an array tells where it belongs even when its beginning says nothing. A UUID counts only when it was met more than once.
/// </summary>
internal sealed class TraceCollector
{
    private readonly Dictionary<string, int> _hits = [];

    public void Add(ReadOnlySpan<byte> sample)
    {
        if (sample.Length < 4096 || sample.IndexOfAnyExcept((byte)0) < 0)
        {
            return;
        }

        var uuid = XfsUuid(sample) ?? BtrfsUuid(sample);
        if (uuid is not null)
        {
            _hits[uuid] = _hits.GetValueOrDefault(uuid) + 1;
        }
    }

    public IEnumerable<Trace> Found => _hits.Where(hit => hit.Value >= 2).OrderByDescending(hit => hit.Value).Take(4).Select(hit => new Trace(TraceKind.FileSystemUuid, hit.Key, hit.Value));

    private static string? XfsUuid(ReadOnlySpan<byte> block)
    {
        // an inode of version 3 ("IN", version, di_uuid at 160), or the header of a block of a directory, a tree or an allocation group
        var offset = block[..2].SequenceEqual("IN"u8) && block[4] == 3 ? 160
            : block[..4].SequenceEqual("XAGF"u8) ? 64
            : block[..4].SequenceEqual("XAGI"u8) ? 296
            : block[..4].SequenceEqual("XDB3"u8) || block[..4].SequenceEqual("XDD3"u8) || block[..4].SequenceEqual("XDF3"u8) ? 24
            : block[..4].SequenceEqual("XFSB"u8) ? 32 : -1;
        return offset < 0 || block.Slice(offset, 16).IndexOfAnyExcept((byte)0) < 0 ? null : ContentReader.Uuid(block, offset);
    }

    private static string? BtrfsUuid(ReadOnlySpan<byte> block)
    {
        var address = BinaryPrimitives.ReadInt64LittleEndian(block[48..]);
        var generation = BinaryPrimitives.ReadInt64LittleEndian(block[80..]);
        var items = BinaryPrimitives.ReadUInt32LittleEndian(block[96..]);
        var isNode = address > 0 && address % 4096 == 0 && address < 1L << 56 && generation is > 0 and < 1L << 40 && items is > 0 and < 2000 && block[100] < 8
                     && block[63] == 1 // the last byte of the flags: the revision of the back references
                     && block[4..32].IndexOfAnyExcept((byte)0) < 0; // a CRC-32C fills 4 of 32 bytes
        return isNode && block.Slice(32, 16).IndexOfAnyExcept((byte)0) >= 0 ? ContentReader.Uuid(block, 32) : null;
    }
}
