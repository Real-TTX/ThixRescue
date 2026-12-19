using System.Text;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>An entry of a folder of FAT.</summary>
internal sealed record FatEntry(string Name, bool IsDeleted, bool IsFolder, uint Start, uint Size, DateTimeOffset? Modified);

/// <summary>The structures of FAT12, FAT16 and FAT32: the table, the clusters and the entries of folders. The table is read in parts, from its second copy where the first cannot be read.</summary>
internal sealed class FatVolume
{
    public const int EntrySize = 32;
    public const byte DeletedMark = 0xE5;
    public const byte LongName = 0x0F;
    public const byte FolderFlag = 0x10;
    public const int MaximumFolder = 16 * 1024 * 1024;

    private const byte LabelFlag = 0x08;
    private const int PageSize = 65536;
    private const int KeptPages = 1024;

    private readonly IBlockSource _source;
    private readonly Dictionary<long, byte[]> _pages = [];
    private readonly long _table;
    private readonly long _tableLength;
    private readonly int _tables;
    private readonly long _root;
    private readonly int _rootLength;
    private readonly uint _rootCluster;
    private readonly long _data;

    /// <exception cref="IOException">The boot sector makes no sense.</exception>
    public FatVolume(IBlockSource source)
    {
        _source = source;
        var boot = new Fields(source.ReadExactly(0, 512));
        int sector = boot.UInt16(11);
        Cluster = sector * boot.UInt8(13);
        var tableSectors = boot.UInt16(22) is var small and > 0 ? small : boot.UInt32(36);
        var sectors = boot.UInt16(19) is var few and > 0 ? few : boot.UInt32(32);
        _tables = boot.UInt8(16);
        if (sector is not (512 or 1024 or 2048 or 4096) || Cluster is < 512 or > 256 * 1024 || _tables is 0 or > 4 || tableSectors is 0 or > 1 << 22 || boot.UInt16(14) == 0)
        {
            throw new IOException("The boot sector of FAT is damaged.");
        }

        _table = boot.UInt16(14) * (long)sector;
        _tableLength = tableSectors * (long)sector;
        _root = _table + _tables * _tableLength;
        _rootLength = boot.UInt16(17) * EntrySize;
        _data = _root + (_rootLength + sector - 1) / sector * sector;
        Clusters = (uint)Math.Clamp((sectors * (long)sector - _data) / Cluster, 0, 0x0FFFFFF0);
        Bits = Clusters < 4085 ? 12 : Clusters < 65525 ? 16 : 32;
        _rootCluster = Bits == 32 ? boot.UInt32(44) : 0;
        if (Clusters == 0 || Bits != 32 && _rootLength == 0 || Bits == 32 && !IsValid(_rootCluster))
        {
            throw new IOException("The boot sector of FAT is damaged.");
        }
    }

    /// <summary>Whether a table begins where the boot sector says: it repeats a byte of it. Tells the boot sector from its copy some sectors behind.</summary>
    public static bool HasTable(IBlockSource source, Fields boot)
    {
        var tableSectors = boot.UInt16(22) is var small and > 0 ? small : boot.UInt32(36);
        for (var copy = 0; copy < Math.Min((int)boot.UInt8(16), 4); copy++)
        {
            try
            {
                var start = new Fields(source.ReadExactly((boot.UInt16(14) + copy * (long)tableSectors) * boot.UInt16(11), 512));
                if (start.UInt8(0) == boot.UInt8(21) && start.UInt8(0) >= 0xF0 && start.UInt8(1) == 0xFF)
                {
                    return true;
                }
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                // the second table may be readable
            }
        }

        return false;
    }

    public int Cluster { get; }

    public uint Clusters { get; }

    public int Bits { get; }

    /// <summary>The cluster the root begins with, 0 for FAT12 and FAT16, which keep it in front of the clusters.</summary>
    public uint RootCluster => _rootCluster;

    public byte[] ReadRoot() => Bits == 32 ? ReadChain(_rootCluster) : _source.ReadExactly(_root, _rootLength);

    public bool IsValid(uint cluster) => cluster >= 2 && cluster < Clusters + 2;

    public bool IsFree(uint cluster) => IsValid(cluster) && NextOf(cluster) == 0;

    public long PlaceOf(uint cluster) => _data + (cluster - 2L) * Cluster;

    /// <summary>The cluster that follows; 0 for a free one, the largest number at the end.</summary>
    public uint NextOf(uint cluster)
    {
        if (!IsValid(cluster))
        {
            return 0;
        }

        switch (Bits)
        {
            case 12:
                var value = (uint)(Value(cluster + cluster / 2, 2) >> (int)(cluster % 2 * 4)) & 0xFFF;
                return value >= 0xFF8 ? uint.MaxValue : value;
            case 16:
                value = Value(cluster * 2L, 2);
                return value >= 0xFFF8 ? uint.MaxValue : value;
            default:
                value = Value(cluster * 4L, 4) & 0x0FFFFFFF;
                return value >= 0x0FFFFFF8 ? uint.MaxValue : value;
        }
    }

    /// <summary>The runs of a chain (bytes), as far as it goes and is needed.</summary>
    public List<(long Start, long Length)> ChainOf(uint start, long count)
    {
        var runs = new List<(long Start, long Length)>();
        var first = start;
        for (var cluster = start; count > 0 && IsValid(cluster); count--)
        {
            Append(runs, cluster);
            cluster = NextOf(cluster);
            if (cluster == first)
            {
                break;
            }
        }

        return runs;
    }

    public void Append(List<(long Start, long Length)> runs, uint cluster)
    {
        if (runs.Count > 0 && runs[^1] is var last && last.Start + last.Length == PlaceOf(cluster))
        {
            runs[^1] = (last.Start, last.Length + Cluster);
        }
        else
        {
            runs.Add((PlaceOf(cluster), Cluster));
        }
    }

    /// <summary>The content of a folder; what cannot be read of it is empty.</summary>
    public byte[] ReadChain(uint start)
    {
        var content = new MemoryStream();
        var seen = new HashSet<uint>();
        for (var cluster = start; IsValid(cluster) && seen.Add(cluster) && content.Length < MaximumFolder; cluster = NextOf(cluster))
        {
            try
            {
                content.Write(_source.ReadExactly(PlaceOf(cluster), Cluster));
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                // an unreadable part does not hide the ones behind it: entries that are passed over, not the end
                var empty = new byte[Cluster];
                for (var at = 0; at < empty.Length; at += EntrySize)
                {
                    (empty[at], empty[at + 11]) = (DeletedMark, 0xC0);
                }

                content.Write(empty);
            }
        }

        return content.ToArray();
    }

    private uint Value(long position, int size)
    {
        var page = Page(position / PageSize);
        var fields = new Fields(page);
        return size == 2 ? fields.UInt16((int)(position % PageSize)) : fields.UInt32((int)(position % PageSize));
    }

    private byte[] Page(long number)
    {
        lock (_pages)
        {
            if (_pages.TryGetValue(number, out var known))
            {
                return known;
            }

            if (_pages.Count >= KeptPages)
            {
                _pages.Clear();
            }

            return _pages[number] = ReadPage(number * PageSize);
        }
    }

    private byte[] ReadPage(long position)
    {
        var count = (int)Math.Clamp(_tableLength - position, 0, PageSize);
        for (var copy = 0; ; copy++)
        {
            try
            {
                return _source.ReadExactly(_table + copy * _tableLength + position, count);
            }
            catch (IOException exception) when (exception is not SourceLostException && copy + 1 < _tables)
            {
                // the second table says the same
            }
        }
    }

    // ---- Entries ---------------------------------------------------------------------------------------------------------------------------

    public static List<FatEntry> ReadFolder(byte[] content)
    {
        var entries = new List<FatEntry>();
        var parts = new List<(byte Checksum, string Text)>(); // the pieces of a long name, the last one first
        for (var at = 0; at + EntrySize <= content.Length && content[at] != 0; at += EntrySize)
        {
            var fields = new Fields(content.AsSpan(at, EntrySize).ToArray());
            var attributes = fields.UInt8(11);
            if ((attributes & 0x3F) == LongName)
            {
                parts.Add((fields.UInt8(13), Encoding.Unicode.GetString([.. fields.Slice(1, 10), .. fields.Slice(14, 12), .. fields.Slice(28, 4)])));
                continue;
            }

            var isMarked = fields.UInt8(0) == DeletedMark;
            var name = LongNameOf(parts, content.AsSpan(at, 11), isMarked) ?? ShortNameOf(fields, isMarked);
            parts.Clear();
            if ((attributes & LabelFlag) != 0 || name is "." or ".." or "" || (attributes & 0xC0) != 0)
            {
                continue;
            }

            entries.Add(new FatEntry(name, isMarked || (fields.UInt8(12) & 0x80) != 0, (attributes & FolderFlag) != 0, fields.UInt16(26) | (uint)fields.UInt16(20) << 16, fields.UInt32(28), TimeOf(fields.UInt16(24), fields.UInt16(22))));
        }

        return entries;
    }

    /// <summary>The long name in front of an entry, when its checksum fits – for a deleted one with the first letter the short name had.</summary>
    private static string? LongNameOf(List<(byte Checksum, string Text)> parts, ReadOnlySpan<byte> shortName, bool isDeleted)
    {
        if (parts.Count == 0)
        {
            return null;
        }

        // the pieces directly in front belong together when they carry the same checksum
        var checksum = parts[^1].Checksum;
        var own = parts.AsEnumerable().Reverse().TakeWhile(part => part.Checksum == checksum).Select(part => part.Text).ToList();
        var text = string.Concat(own);
        var end = text.IndexOf('\0');
        text = (end < 0 ? text : text[..end]).TrimEnd('\uFFFF');
        if (text.Length == 0 || text.Contains('/'))
        {
            return null;
        }

        Span<byte> name = stackalloc byte[11];
        shortName.CopyTo(name);
        if (!isDeleted)
        {
            return ChecksumOf(name) == checksum ? text : null;
        }

        for (var first = 0x20; first < 0x100; first++)
        {
            name[0] = (byte)first;
            if (ChecksumOf(name) == checksum)
            {
                return text;
            }
        }

        return null;
    }

    private static byte ChecksumOf(ReadOnlySpan<byte> name)
    {
        byte sum = 0;
        foreach (var value in name)
        {
            sum = (byte)((sum << 7 | sum >> 1) + value);
        }

        return sum;
    }

    private static string ShortNameOf(Fields entry, bool isDeleted)
    {
        var flags = entry.UInt8(12);
        var stem = Encoding.Latin1.GetString(entry.Slice(0, 8)).TrimEnd();
        var extension = Encoding.Latin1.GetString(entry.Slice(8, 3)).TrimEnd();
        if (stem.Length == 0 || stem.Any(char.IsControl) || extension.Any(char.IsControl))
        {
            return "";
        }

        stem = isDeleted ? "_" + stem[1..] : stem;
        stem = (flags & 0x08) != 0 ? stem.ToLowerInvariant() : stem;
        extension = (flags & 0x10) != 0 ? extension.ToLowerInvariant() : extension;
        return extension.Length == 0 ? stem : $"{stem}.{extension}";
    }

    internal static DateTimeOffset? TimeOf(ushort date, ushort time)
    {
        try
        {
            // FAT keeps the time of the clock, whatever its zone was: it is taken as the local one
            return date == 0 ? null : new DateTimeOffset(new DateTime(1980 + (date >> 9), date >> 5 & 15, date & 31, time >> 11, time >> 5 & 63, Math.Min(59, (time & 31) * 2), DateTimeKind.Local));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

/// <summary>The files of FAT12, FAT16 and FAT32. Own code, because a chain of clusters that runs in a circle must end.</summary>
internal sealed class FatTree : IFileTree
{
    private readonly IBlockSource _source;
    private readonly FatVolume _volume;

    /// <summary>The first cluster of a folder, and the folders above: one that contains itself is not opened again.</summary>
    private sealed record Place(uint Start, uint Size, Place? Parent)
    {
        public bool IsBelow(uint start)
        {
            for (var place = this; place is not null; place = place.Parent)
            {
                if (place.Start == start)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private FatTree(IBlockSource source)
    {
        (_source, _volume) = (source, new FatVolume(source));
        Root = new FileEntry { Name = "", Kind = FileKind.Folder, Handle = new Place(_volume.RootCluster, 0, null) };
    }

    public FileEntry Root { get; }

    public static FatTree Open(IBlockSource source)
    {
        var tree = new FatTree(source);
        tree.List(tree.Root); // shows at once whether it can be read
        return tree;
    }

    public IReadOnlyList<FileEntry> List(FileEntry folder)
    {
        var place = (Place)folder.Handle!;
        var content = place.Parent is null ? _volume.ReadRoot() : _volume.ReadChain(place.Start);
        return FileTrees.Sorted(FatVolume.ReadFolder(content).Where(entry => !entry.IsDeleted && !(entry.IsFolder && place.IsBelow(entry.Start))).Select(entry => new FileEntry
        {
            Name = entry.Name, Path = folder.PathOf(entry.Name), Kind = entry.IsFolder ? FileKind.Folder : FileKind.File, Size = entry.IsFolder ? 0 : entry.Size, Modified = entry.Modified,
            Handle = new Place(entry.Start, entry.Size, place),
        }));
    }

    public Stream Open(FileEntry file)
    {
        var place = (Place)file.Handle!;
        return ClusterStream.Open(_source, _volume.ChainOf(place.Start, (place.Size + (long)_volume.Cluster - 1) / _volume.Cluster), place.Size, place.Size);
    }

    public void Dispose()
    {
    }
}
