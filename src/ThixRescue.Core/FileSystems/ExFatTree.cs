using System.Text;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>A file or folder of exFAT: a set of entries.</summary>
/// <param name="IsInOnePiece">Its clusters follow one another, and the table says nothing of them.</param>
internal sealed record ExFatEntry(string Name, bool IsDeleted, bool IsFolder, uint Start, long Size, long Valid, bool IsInOnePiece, DateTimeOffset? Modified);

/// <summary>The structures of exFAT: clusters, chains, the bitmap and the entries of folders.</summary>
internal sealed class ExFatVolume
{
    private const int EntrySize = 32;
    private const byte InUse = 0x80;
    private const byte TypeBitmap = 0x81;
    private const byte TypeFile = 0x85;
    private const byte TypeStream = 0xC0;
    private const byte TypeName = 0xC1;
    private const uint LastCluster = 0xFFFFFFF8;
    private const int MaximumFolder = 64 * 1024 * 1024;

    private readonly IBlockSource _source;
    private readonly long _table;
    private readonly long _data;
    private readonly uint _clusters;
    private readonly uint _root;

    /// <exception cref="IOException">The boot sector makes no sense.</exception>
    public ExFatVolume(IBlockSource source)
    {
        _source = source;
        var boot = new Fields(source.ReadExactly(0, 512));
        var (sector, perCluster) = (boot.UInt8(108), boot.UInt8(109));
        if (!boot.Slice(3, 8).SequenceEqual("EXFAT   "u8) || sector is < 9 or > 12 || perCluster > 25 - sector)
        {
            throw new IOException("The boot sector of exFAT is damaged.");
        }

        Cluster = 1 << (sector + perCluster);
        _table = (long)boot.UInt32(80) << sector;
        _data = (long)boot.UInt32(88) << sector;
        _clusters = Math.Min(boot.UInt32(92), 0xFFFFFFF5);
        _root = boot.UInt32(96);
        if (!IsValid(_root))
        {
            throw new IOException("The boot sector of exFAT is damaged.");
        }
    }

    /// <summary>Whether the table begins where the boot sector says. Tells the boot sector from its copy some sectors behind.</summary>
    public static bool HasTable(IBlockSource source, Fields boot)
    {
        try
        {
            return new Fields(source.ReadExactly((long)boot.UInt32(80) << Math.Min(boot.UInt8(108), (byte)12), 512)).UInt32(0) == 0xFFFFFFF8;
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return false;
        }
    }

    public int Cluster { get; }

    public byte[] ReadRoot() => ReadFolder(_root, 0, isInOnePiece: false, null) is { Length: > 0 } content ? content : throw new IOException("The root folder cannot be read.");

    /// <summary>Which clusters are in use; null when nothing says so.</summary>
    public BitMap? ReadBitMap(byte[] root)
    {
        for (var at = 0; at + EntrySize <= root.Length && root[at] != 0; at += EntrySize)
        {
            var entry = new Fields(root.AsSpan(at, EntrySize).ToArray());
            if (entry.UInt8(0) == TypeBitmap && (entry.UInt8(1) & 1) == 0)
            {
                var size = (long)Math.Min(entry.UInt64(24), _clusters / 8 + 1UL);
                return new BitMap(ClusterStream.Open(_source, ChainOf(entry.UInt32(20), (size + Cluster - 1) / Cluster), size, size));
            }
        }

        return null;
    }

    public bool IsValid(uint cluster) => cluster >= 2 && cluster - 2 < _clusters;

    public long PlaceOf(uint cluster) => _data + (cluster - 2L) * Cluster;

    /// <summary>The number of a cluster in the bitmap.</summary>
    public long IndexOf(long place) => (place - _data) / Cluster;

    public long ClustersFrom(uint cluster) => _clusters + 2L - cluster;

    private uint NextOf(uint cluster) => new Fields(_source.ReadExactly(_table + cluster * 4L, 4)).UInt32(0);

    /// <summary>The runs of a chain in the table, as far as it goes.</summary>
    public List<(long Start, long Length)> ChainOf(uint start, long count)
    {
        var runs = new List<(long Start, long Length)>();
        var seen = new HashSet<uint>();
        for (var cluster = start; count > 0 && IsValid(cluster) && seen.Add(cluster); count--)
        {
            Append(runs, cluster);
            if (count > 1)
            {
                cluster = NextOf(cluster);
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

    /// <param name="size">The size of the folder, 0 for the root, which does not say it.</param>
    /// <param name="isFree">For a deleted folder: only clusters that are free can still belong to it.</param>
    public byte[] ReadFolder(uint start, long size, bool isInOnePiece, Func<uint, bool>? isFree)
    {
        var content = new MemoryStream();
        var seen = new HashSet<uint>();
        var limit = size > 0 ? Math.Min(size, MaximumFolder) : MaximumFolder;
        for (var cluster = start; IsValid(cluster) && seen.Add(cluster) && content.Length < limit;)
        {
            if (isFree is not null && !isFree(cluster))
            {
                break;
            }

            try
            {
                content.Write(_source.ReadExactly(PlaceOf(cluster), Cluster));
                var next = isInOnePiece ? cluster + 1 : NextOf(cluster);
                cluster = next == 0 && isFree is not null ? cluster + 1 : next >= LastCluster ? 0 : next;
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                break;
            }
        }

        return content.ToArray();
    }

    // ---- Entries ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>A file is a set of entries: itself, its stream, its name in pieces of 15 characters.</summary>
    public static IEnumerable<ExFatEntry> ReadEntries(byte[] content)
    {
        for (var at = 0; at + EntrySize <= content.Length; at += EntrySize)
        {
            var type = content[at];
            if ((type | InUse) != TypeFile)
            {
                continue;
            }

            int count = content[at + 1];
            if (count is < 2 or > 18 || at + (count + 1) * EntrySize > content.Length)
            {
                continue;
            }

            var set = content.AsSpan(at, (count + 1) * EntrySize).ToArray();
            var (file, stream) = (new Fields(set), new Fields(set).At(EntrySize));
            if ((stream.UInt8(0) | InUse) != TypeStream)
            {
                continue;
            }

            var name = new StringBuilder();
            for (var part = 2; part <= count && (set[part * EntrySize] | InUse) == TypeName; part++)
            {
                name.Append(Encoding.Unicode.GetString(set, part * EntrySize + 2, 30));
            }

            var length = Math.Min(stream.UInt8(3), name.Length);
            if (length == 0 || name.ToString(0, length) is var text && (text.Contains('/') || text.Contains('\0')) || ChecksumOf(set) is var sum && sum != file.UInt16(2))
            {
                continue; // the checksum is that of the set while it was in use: a torn set is none
            }

            yield return new ExFatEntry(text, (type & InUse) == 0, (file.UInt16(4) & 0x10) != 0, stream.UInt32(20), (long)Math.Min(stream.UInt64(24), 1UL << 60), (long)Math.Min(stream.UInt64(8), 1UL << 60), (stream.UInt8(1) & 2) != 0,
                TimeOf(file.UInt32(12), file.UInt8(23)));
            at += count * EntrySize;
        }
    }

    private static ushort ChecksumOf(byte[] set)
    {
        ushort sum = 0;
        for (var index = 0; index < set.Length; index++)
        {
            if (index is 2 or 3)
            {
                continue;
            }

            var value = index % EntrySize == 0 ? (byte)(set[index] | InUse) : set[index];
            sum = (ushort)((sum << 15 | sum >> 1) + value);
        }

        return sum;
    }

    /// <summary>The time with its zone in quarters of an hour, when the system knew it.</summary>
    private static DateTimeOffset? TimeOf(uint time, byte zone)
    {
        if (FatVolume.TimeOf((ushort)(time >> 16), (ushort)time) is not { } local)
        {
            return null;
        }

        if ((zone & 0x80) == 0)
        {
            return local;
        }

        var quarters = (sbyte)(zone << 1) >> 1;
        return Math.Abs(quarters) > 14 * 4 ? local : new DateTimeOffset(DateTime.SpecifyKind(local.DateTime, DateTimeKind.Unspecified), TimeSpan.FromMinutes(quarters * 15)).ToUniversalTime();
    }
}

/// <summary>The files of exFAT.</summary>
internal sealed class ExFatTree : IFileTree
{
    private readonly IBlockSource _source;
    private readonly ExFatVolume _volume;

    /// <summary>The entry of a folder, and the folders above: one that contains itself is not opened again.</summary>
    private sealed record Place(ExFatEntry? Entry, Place? Parent)
    {
        public bool IsBelow(uint start)
        {
            for (var place = this; place is not null; place = place.Parent)
            {
                if (place.Entry?.Start == start)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private ExFatTree(IBlockSource source)
    {
        (_source, _volume) = (source, new ExFatVolume(source));
        Root = new FileEntry { Name = "", Kind = FileKind.Folder, Handle = new Place(null, null) };
    }

    public FileEntry Root { get; }

    public static ExFatTree Open(IBlockSource source)
    {
        var tree = new ExFatTree(source);
        tree.List(tree.Root); // shows at once whether it can be read
        return tree;
    }

    public IReadOnlyList<FileEntry> List(FileEntry folder)
    {
        var place = (Place)folder.Handle!;
        var content = place.Entry is { } own ? _volume.ReadFolder(own.Start, own.Size, own.IsInOnePiece, null) : _volume.ReadRoot();
        return FileTrees.Sorted(ExFatVolume.ReadEntries(content).Where(entry => !entry.IsDeleted && !(entry.IsFolder && place.IsBelow(entry.Start))).Select(entry => new FileEntry
        {
            Name = entry.Name, Path = folder.PathOf(entry.Name), Kind = entry.IsFolder ? FileKind.Folder : FileKind.File, Size = entry.IsFolder ? 0 : entry.Size, Modified = entry.Modified,
            Handle = new Place(entry, place),
        }));
    }

    public Stream Open(FileEntry file)
    {
        var entry = ((Place)file.Handle!).Entry!;
        var count = (entry.Size + _volume.Cluster - 1) / _volume.Cluster;
        var runs = entry.Size == 0 ? [] : !_volume.IsValid(entry.Start) ? throw new IOException("The entry of the file is damaged.")
            : entry.IsInOnePiece ? [(_volume.PlaceOf(entry.Start), Math.Min(count, _volume.ClustersFrom(entry.Start)) * _volume.Cluster)] : _volume.ChainOf(entry.Start, count);
        return ClusterStream.Open(_source, runs, entry.Size, Math.Min(entry.Valid, entry.Size));
    }

    public void Dispose()
    {
    }
}
