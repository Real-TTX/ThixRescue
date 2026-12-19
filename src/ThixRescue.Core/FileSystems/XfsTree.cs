using System.Text;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// XFS in its versions 4 and 5 (Unraid, many NAS and servers). An inode tells its place by its number, so nothing but the superblock is needed to begin with. The log
/// is not replayed: after a crash the very last changes are missing.
/// </summary>
internal sealed class XfsTree : IFileTree
{
    private const ushort InodeMagic = 0x494E;
    private const uint BtreeMagic4 = 0x424D4150; // BMAP
    private const uint BtreeMagic5 = 0x424D4133; // BMA3
    private const uint FolderBlock4 = 0x58443242; // XD2B: names and index in one block
    private const uint FolderBlock5 = 0x58444233; // XDB3
    private const uint FolderData4 = 0x58443244; // XD2D
    private const uint FolderData5 = 0x58444433; // XDD3

    /// <summary>The names of a folder lie below this place of it, its index above.</summary>
    private const long FolderIndex = 1L << 35;

    private const int MaximumExtents = 20_000_000;
    private const int MaximumLevels = 12;

    private readonly IBlockSource _source;
    private readonly int _blockSize;
    private readonly long _blocks;
    private readonly long _groupBlocks;
    private readonly uint _groups;
    private readonly int _inodeSize;
    private readonly int _groupBits;
    private readonly int _inodeBits;
    private readonly int _folderBlock;
    private readonly bool _isVersion5;
    private readonly bool _hasTypes;

    private sealed record Inode(ulong Number, ushort Mode, int Format, long Size, long Extents, bool IsRealTime, DateTimeOffset? Modified, byte[] Fork)
    {
        public FileKind Kind => (Mode >> 12) switch { 4 => FileKind.Folder, 8 => FileKind.File, 10 => FileKind.Link, _ => FileKind.Special };
    }

    /// <summary>Blocks of a file that lie together; <see cref="Block"/> is -1 for space that was reserved and never written.</summary>
    private readonly record struct Extent(long Start, long Block, long Count);

    private XfsTree(IBlockSource source, Fields super)
    {
        _source = source;
        _blockSize = (int)super.UInt32(4);
        _blocks = (long)super.UInt64(8);
        _groupBlocks = super.UInt32(84);
        _groups = super.UInt32(88);
        _inodeSize = super.UInt16(104);
        _inodeBits = super.UInt8(123);
        _groupBits = super.UInt8(124);
        _isVersion5 = (super.UInt16(100) & 15) == 5;
        _hasTypes = _isVersion5 ? (super.UInt32(216) & 1) != 0 : (super.UInt32(200) & 0x200) != 0;
        if (_blockSize is < 512 or > 65536 || !int.IsPow2(_blockSize) || _groupBlocks == 0 || _groups == 0 || _inodeSize is < 256 or > 2048 || _inodeBits > 8 || _groupBits is < 1 or > 32 || super.UInt8(192) > 7)
        {
            throw new IOException("The superblock of XFS is damaged.");
        }

        _folderBlock = _blockSize << super.UInt8(192);
        var root = ReadInode(super.UInt64(56));
        Root = root.Kind == FileKind.Folder ? new FileEntry { Name = "", Kind = FileKind.Folder, Handle = root } : throw new IOException("The root folder of XFS is damaged.");
    }

    public FileEntry Root { get; }

    public static XfsTree Open(IBlockSource source)
    {
        var super = new Fields(source.ReadExactly(0, 512), isBigEndian: true);
        return super.StartsWith("XFSB"u8) ? new XfsTree(source, super) : throw new IOException("No superblock of XFS.");
    }

    public void Dispose()
    {
    }

    public IReadOnlyList<FileEntry> List(FileEntry folder)
    {
        var inode = (Inode)folder.Handle!;
        var entries = new List<FileEntry>();
        if (inode.Format == 1)
        {
            foreach (var (number, name) in ReadShortFolder(new Fields(inode.Fork, isBigEndian: true)))
            {
                Add(folder, entries, number, name);
            }

            return FileTrees.Sorted(entries);
        }

        IOException? failure = null;
        foreach (var extent in ExtentsOf(inode).Where(extent => extent.Start * _blockSize < FolderIndex && extent.Block >= 0))
        {
            for (long block = 0; block * _folderBlock < extent.Count * _blockSize && extent.Start * _blockSize + block * _folderBlock < inode.Size; block++)
            {
                try
                {
                    foreach (var (number, name) in ReadFolderBlock(new Fields(ReadBlocks(extent.Block + block * (_folderBlock / _blockSize), _folderBlock / _blockSize), isBigEndian: true)))
                    {
                        Add(folder, entries, number, name);
                    }
                }
                catch (IOException exception) when (exception is not SourceLostException)
                {
                    failure = exception; // the other blocks of the folder are still worth something
                }
            }
        }

        return entries.Count == 0 && failure is not null ? throw failure : FileTrees.Sorted(entries);
    }

    public Stream Open(FileEntry file)
    {
        var inode = (Inode)file.Handle!;
        if (inode.IsRealTime)
        {
            throw new IOException("The file lies on a separate device for real-time data.");
        }

        var extents = ExtentsOf(inode);
        return new ContentStream(inode.Size, (offset, buffer) => ReadContent(extents, offset, buffer));
    }

    // ---- Inodes ------------------------------------------------------------------------------------------------------------------

    private Inode ReadInode(ulong number)
    {
        var group = number >> (_groupBits + _inodeBits);
        var block = (long)(number >> _inodeBits & ((1UL << _groupBits) - 1));
        if (group >= _groups || block >= _groupBlocks)
        {
            throw new IOException("An entry points to an inode that does not exist.");
        }

        var within = (int)(number & ((1UL << _inodeBits) - 1)) * _inodeSize;
        var raw = _source.ReadExactly(((long)group * _groupBlocks + block) * _blockSize + within, _inodeSize);
        var fields = new Fields(raw, isBigEndian: true);
        var version = fields.UInt8(4);
        if (fields.UInt16(0) != InodeMagic || version >= 3 && fields.UInt64(152) != number)
        {
            throw new IOException("An inode of the file system is damaged.");
        }

        var core = version >= 3 ? 176 : 100;
        var flags = version >= 3 ? fields.UInt64(120) : 0;
        int attributes = fields.UInt8(82) * 8;
        var end = attributes > 0 && core + attributes < _inodeSize ? core + attributes : _inodeSize;
        var time = fields.UInt64(40);
        var modified = (flags & 8) != 0 ? FileTrees.Time((long)(time / 1_000_000_000) - 2_147_483_648, (uint)(time % 1_000_000_000)) : FileTrees.Time((int)(time >> 32), (uint)time);
        return new Inode(number, fields.UInt16(2), fields.UInt8(5), (long)Math.Min(fields.UInt64(56), long.MaxValue), (flags & 16) != 0 ? (long)Math.Min(fields.UInt64(24), MaximumExtents) : fields.UInt32(76),
            (fields.UInt16(90) & 1) != 0, modified, raw[core..end]);
    }

    private void Add(FileEntry folder, List<FileEntry> entries, ulong number, string name)
    {
        if (name is "" or "." or ".." || name.Contains('/') || name.Contains('\0'))
        {
            return;
        }

        try
        {
            var inode = ReadInode(number);
            entries.Add(new FileEntry
            {
                Name = name, Path = folder.PathOf(name), Kind = inode.Kind, Size = inode.Kind == FileKind.File ? inode.Size : 0, Modified = inode.Modified, Handle = inode, Target = inode.Kind == FileKind.Link ? TargetOf(inode) : "",
            });
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            // the entry is lost, the folder is not
        }
    }

    private string TargetOf(Inode inode)
    {
        if (inode.Size is <= 0 or > 1024)
        {
            return "";
        }

        try
        {
            if (inode.Format == 1)
            {
                return Encoding.UTF8.GetString(inode.Fork, 0, (int)Math.Min(inode.Size, inode.Fork.Length));
            }

            var header = _isVersion5 ? 56 : 0;
            var block = ReadBlocks(ExtentsOf(inode)[0].Block, 1);
            return Encoding.UTF8.GetString(block, header, (int)Math.Min(inode.Size, block.Length - header));
        }
        catch (Exception exception) when (exception is IOException or ArgumentOutOfRangeException)
        {
            return "";
        }
    }

    // ---- Folders -------------------------------------------------------------------------------------------------------------------

    private IEnumerable<(ulong Number, string Name)> ReadShortFolder(Fields fork)
    {
        int count = fork.UInt8(0);
        var isLong = fork.UInt8(1) > 0; // numbers of 8 bytes instead of 4
        var position = 2 + (isLong ? 8 : 4);
        for (var index = 0; index < Math.Max(count, (int)fork.UInt8(1)) && position + 3 < fork.Length; index++)
        {
            int length = fork.UInt8(position);
            var name = Encoding.UTF8.GetString(fork.Slice(position + 3, length));
            position += 3 + length + (_hasTypes ? 1 : 0);
            yield return (isLong ? fork.UInt64(position) : fork.UInt32(position), name);
            position += isLong ? 8 : 4;
        }
    }

    private IEnumerable<(ulong Number, string Name)> ReadFolderBlock(Fields block)
    {
        var magic = block.UInt32(0);
        if (magic is not (FolderBlock4 or FolderBlock5 or FolderData4 or FolderData5))
        {
            throw new IOException("A block of a folder is damaged.");
        }

        var end = block.Length;
        if (magic is FolderBlock4 or FolderBlock5)
        {
            end -= 8 + (int)Math.Min(block.UInt32(block.Length - 8), (uint)block.Length / 8) * 8; // the index of the names
        }

        for (var position = magic is FolderBlock5 or FolderData5 ? 64 : 16; position + 12 <= end;)
        {
            if (block.UInt16(position) == 0xFFFF) // free space
            {
                int free = block.UInt16(position + 2);
                if (free < 8)
                {
                    yield break;
                }

                position += free;
                continue;
            }

            int length = block.UInt8(position + 8);
            if (length == 0)
            {
                yield break;
            }

            yield return (block.UInt64(position), Encoding.UTF8.GetString(block.Slice(position + 9, length)));
            position += (9 + length + (_hasTypes ? 1 : 0) + 2 + 7) & ~7;
        }
    }

    // ---- Contents --------------------------------------------------------------------------------------------------------------------

    private IReadOnlyList<Extent> ExtentsOf(Inode inode)
    {
        var fork = new Fields(inode.Fork, isBigEndian: true);
        var extents = new List<Extent>();
        switch (inode.Format)
        {
            case 2:
                ReadExtents(fork, 0, (int)Math.Min(inode.Extents, inode.Fork.Length / 16), extents);
                break;
            case 3:
                int count = fork.UInt16(2);
                var maximum = (inode.Fork.Length - 4) / 16;
                for (var index = 0; index < Math.Min(count, maximum); index++)
                {
                    ReadBranch((long)fork.UInt64(4 + maximum * 8 + index * 8), fork.UInt16(0) - 1, extents);
                }

                break;
            default:
                return inode.Size == 0 ? [] : throw new IOException("The list of the blocks of a file is damaged.");
        }

        return [.. extents.OrderBy(extent => extent.Start)];
    }

    private void ReadBranch(long number, int level, List<Extent> extents)
    {
        var block = new Fields(ReadBlocks(number, 1), isBigEndian: true);
        var header = block.UInt32(0) switch { BtreeMagic4 => 24, BtreeMagic5 => 72, _ => throw new IOException("The list of the blocks of a file is damaged.") };
        int count = block.UInt16(6);
        var maximum = (_blockSize - header) / 16;
        if (block.UInt16(4) != level || level is < 0 or > MaximumLevels || count > maximum || extents.Count > MaximumExtents)
        {
            throw new IOException("The list of the blocks of a file is damaged.");
        }

        if (level == 0)
        {
            ReadExtents(block, header, count, extents);
            return;
        }

        for (var index = 0; index < count; index++)
        {
            ReadBranch((long)block.UInt64(header + maximum * 8 + index * 8), level - 1, extents);
        }
    }

    private void ReadExtents(Fields list, int start, int count, List<Extent> extents)
    {
        for (var index = 0; index < count; index++)
        {
            var (first, second) = (list.UInt64(start + index * 16), list.UInt64(start + index * 16 + 8));
            var isUnwritten = first >> 63 != 0;
            var extent = new Extent((long)(first << 1 >> 10), isUnwritten ? -1 : (long)((first & 0x1FF) << 43 | second >> 21), (long)(second & 0x1FFFFF));
            extents.Add(extent.Start < long.MaxValue / 4 / _blockSize ? extent : throw new IOException("The list of the blocks of a file is damaged."));
        }
    }

    private void ReadContent(IReadOnlyList<Extent> extents, long offset, Span<byte> buffer)
    {
        for (var done = 0; done < buffer.Length;)
        {
            var position = offset + done;
            var number = position / _blockSize;
            var within = (int)(position % _blockSize);
            var (low, high) = (-1, extents.Count);
            while (high - low > 1)
            {
                var middle = (low + high) / 2;
                (low, high) = extents[middle].Start <= number ? (middle, high) : (low, middle);
            }

            var target = buffer[done..];
            if (low >= 0 && number < extents[low].Start + extents[low].Count)
            {
                var extent = extents[low];
                var length = (int)Math.Min((extent.Start + extent.Count - number) * _blockSize - within, target.Length);
                if (extent.Block < 0)
                {
                    target[..length].Clear();
                }
                else
                {
                    ReadBlocks(extent.Block + number - extent.Start, (within + length + _blockSize - 1) / _blockSize).AsSpan(within, length).CopyTo(target);
                }

                done += length;
                continue;
            }

            // a hole up to the next extent
            var hole = high < extents.Count ? (int)Math.Min(extents[high].Start * _blockSize - position, target.Length) : target.Length;
            target[..hole].Clear();
            done += hole;
        }
    }

    /// <summary>Blocks by their number in the file system: the group and the block in it.</summary>
    private byte[] ReadBlocks(long number, int count)
    {
        var group = number >> _groupBits;
        var block = group * _groupBlocks + (number & ((1L << _groupBits) - 1));
        return number >= 0 && group < _groups && block + count <= _blocks ? _source.ReadExactly(block * _blockSize, count * _blockSize) : throw new IOException("A file points to blocks that do not exist.");
    }
}
