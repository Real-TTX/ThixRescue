using System.Buffers.Binary;
using System.Text;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// ext2, ext3 and ext4, read as it lies there: nothing is refused because a counter or a flag is wrong, a damaged superblock is replaced by one of its copies, and what
/// the journal holds after a crash is laid over the blocks (<see cref="ExtJournal"/>) – the disk itself stays untouched.
/// </summary>
internal sealed class ExtTree : IFileTree
{
    private const int SuperOffset = 1024;
    private const ushort Magic = 0xEF53;
    private const uint RootInode = 2;

    private const uint IncompatRecover = 0x4;
    private const uint IncompatMetaGroups = 0x10;

    /// <summary>So many blocks without a content one after the other, and the size of the file is damaged.</summary>
    private const int MaximumHoles = 1 << 20;

    private const long MaximumJournal = 8L << 30;
    private const uint Incompat64Bit = 0x80;

    private const uint FlagEncrypted = 0x800;
    private const uint FlagExtents = 0x80000;
    private const uint FlagInline = 0x10000000;

    private const int MaximumExtentDepth = 6;
    private const long MaximumFolder = 1L << 30;

    private readonly IBlockSource _source;
    private readonly Geometry _geometry;
    private readonly Dictionary<uint, byte[]?> _bitmaps = [];
    private readonly IExtOverlay? _overlay;

    private sealed record Geometry(int BlockSize, long Blocks, long FirstDataBlock, uint BlocksPerGroup, uint InodesPerGroup, uint Inodes, int InodeSize, int DescriptorSize, uint Incompatible, uint FirstMetaGroup, uint JournalInode, uint Group, int ClusterBlocks)
    {
        public int DescriptorsPerBlock => BlockSize / DescriptorSize;
    }

    internal sealed record Inode(uint Number, ushort Mode, long Size, uint Flags, DateTimeOffset? Modified, byte[] Raw)
    {
        /// <summary>It belongs to a file: it has a kind and a name, and was not deleted.</summary>
        public bool IsInUse => Mode >> 12 != 0 && new Fields(Raw).UInt16(26) > 0 && new Fields(Raw).UInt32(20) == 0;

        /// <summary>Another number than before: the inode was given to a new file.</summary>
        public uint Generation => new Fields(Raw).UInt32(100);

        public bool IsInline => (Flags & FlagInline) != 0;

        public FileKind Kind => (Mode >> 12) switch { 4 => FileKind.Folder, 8 => FileKind.File, 10 => FileKind.Link, _ => FileKind.Special };

        /// <summary>The 60 bytes with the blocks of the file.</summary>
        public ReadOnlySpan<byte> Map => Raw.AsSpan(40, 60);
    }

    private ExtTree(IBlockSource source, Geometry geometry, IExtOverlay? overlay, FileEntry? root = null)
    {
        (_source, _geometry, _overlay) = (source, geometry, overlay);
        Root = root ?? new FileEntry { Name = "", Kind = FileKind.Folder, Handle = ReadInode(RootInode) };
    }

    public FileEntry Root { get; }

    /// <summary>Blocks that come from the journal.</summary>
    public int Replayed => (_overlay as ExtJournal)?.Count ?? 0;

    public static ExtTree Open(IBlockSource source)
    {
        foreach (var offset in SuperblockPlaces(source.Length))
        {
            byte[] super;
            try
            {
                super = source.ReadExactly(offset, 1024);
            }
            catch (IOException)
            {
                continue;
            }

            if (Describe(super, source.Length) is not { } geometry)
            {
                continue;
            }

            try
            {
                ExtJournal? journal = null;
                if ((geometry.Incompatible & IncompatRecover) != 0 && geometry.JournalInode != 0)
                {
                    journal = ReadJournal(source, geometry);
                }

                var tree = new ExtTree(source, geometry, journal);
                if (((Inode)tree.Root.Handle!).Kind == FileKind.Folder)
                {
                    return tree;
                }
            }
            catch (IOException)
            {
                // the next copy may lead further
            }
        }

        throw new IOException("No superblock of ext leads to a root folder.");
    }

    public void Dispose()
    {
    }

    public IReadOnlyList<FileEntry> List(FileEntry folder)
    {
        var inode = (Inode)folder.Handle!;
        var content = inode.Size is > 0 and <= MaximumFolder ? inode.Size : throw new IOException("The folder is damaged.");
        var entries = new List<FileEntry>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        IOException? failure = null;
        var isInline = (inode.Flags & FlagInline) != 0;
        var step = isInline ? (int)content : _geometry.BlockSize;
        for (long position = 0; position < content; position += step)
        {
            try
            {
                var block = new byte[(int)Math.Min(step, content - position)];
                ReadContent(inode, position, block);
                // an inline folder begins with the number of its parent instead of "." and ".."
                foreach (var (number, name) in ReadNames(block, isInline ? 4 : 0))
                {
                    if (number <= _geometry.Inodes && names.Add(name) && Describe(folder, name, number) is { } entry)
                    {
                        entries.Add(entry);
                    }
                }
            }
            catch (IOException exception) when (exception is not Volumes.SourceLostException)
            {
                failure = exception; // the other blocks of the folder are still worth something
            }
        }

        return entries.Count == 0 && failure is not null ? throw failure : FileTrees.Sorted(entries);
    }

    public Stream Open(FileEntry file) => Open((Inode)file.Handle!);

    internal Stream Open(Inode inode)
    {
        return (inode.Flags & FlagEncrypted) != 0 ? throw new IOException("The file is encrypted.") : new ContentStream(inode.Size, (offset, buffer) => ReadContent(inode, offset, buffer));
    }

    // ---- Superblock and inodes -----------------------------------------------------------------------------------------

    /// <summary>The superblock, then its copies in the groups 1, 3, 5 and 7 for blocks of 1, 2, 4 and 64 KiB.</summary>
    private static IEnumerable<long> SuperblockPlaces(long length) =>
        new[] { (long)SuperOffset }.Concat(new[] { 1024L, 2048, 4096, 65536 }.SelectMany(block => new[] { 1, 3, 5, 7 }.Select(group => (block == 1024 ? 1 : 0) * block + group * block * 8 * block)))
            .Where(offset => offset + 1024 <= length);

    private static Geometry? Describe(byte[] super, long length)
    {
        var fields = new Fields(super);
        var logarithm = fields.UInt32(24);
        if (fields.UInt16(56) != Magic || logarithm > 6)
        {
            return null;
        }

        var incompatible = fields.UInt32(96);
        var is64Bit = (incompatible & Incompat64Bit) != 0;
        var blockSize = 1024 << (int)logarithm;
        var blocks = fields.UInt32(4) | (is64Bit ? (long)fields.UInt32(336) << 32 : 0);
        var inodeSize = fields.UInt32(76) == 0 ? 128 : fields.UInt16(88);
        var descriptorSize = is64Bit ? Math.Max((ushort)32, fields.UInt16(254)) : 32;
        var geometry = new Geometry(blockSize, blocks, fields.UInt32(20), fields.UInt32(32), fields.UInt32(40), fields.UInt32(0), inodeSize, descriptorSize, incompatible, fields.UInt32(260), fields.UInt32(224), fields.UInt16(90),
            (fields.UInt32(100) & 0x200) != 0 && fields.UInt32(28) is var cluster && cluster >= logarithm && cluster - logarithm < 16 ? 1 << (int)(cluster - logarithm) : 1);
        return geometry is { BlocksPerGroup: >= 256, InodesPerGroup: > 0, Inodes: > 0 } && blocks > 0 && blocks < long.MaxValue / blockSize
               && inodeSize >= 128 && inodeSize <= blockSize && int.IsPow2(inodeSize) && descriptorSize <= blockSize && int.IsPow2(descriptorSize) && length > 0
            ? geometry : null;
    }

    private static ExtJournal? ReadJournal(IBlockSource source, Geometry geometry)
    {
        try
        {
            var bare = new ExtTree(source, geometry, null);
            var inode = bare.ReadInode(geometry.JournalInode);
            return ExtJournal.Read(number => bare.Locate(inode, number).Block, block => bare.ReadBlocks(block, 1), inode.Size / geometry.BlockSize, geometry.BlockSize);
        }
        catch (IOException)
        {
            return null; // without it the last changes before the crash are missing, not more
        }
    }

    // ---- For what was deleted (ExtDeleted) -----------------------------------------------------------------------------------

    /// <summary>The same file system with other versions of its blocks.</summary>
    internal ExtTree At(IExtOverlay overlay) => new(_source, _geometry, overlay, Root);

    internal ExtHistory? ReadHistory(Action<double>? report, CancellationToken cancellationToken)
    {
        if (_geometry.JournalInode == 0)
        {
            return null;
        }

        var inode = ReadInode(_geometry.JournalInode);
        return inode.Size < 2L * _geometry.BlockSize || inode.Size > MaximumJournal ? null : ExtHistory.Read((offset, count) =>
        {
            var data = new byte[count];
            ReadContent(inode, offset, data);
            return data;
        }, inode.Size, _geometry.BlockSize, report, cancellationToken);
    }

    /// <summary>Those of the blocks that belong to a table of inodes, with the number of their first one.</summary>
    internal IEnumerable<(long Block, uint First)> InodeBlocks(IEnumerable<long> blocks)
    {
        var perBlock = _geometry.BlockSize / _geometry.InodeSize;
        var length = (_geometry.InodesPerGroup + perBlock - 1) / perBlock;
        var groups = Math.Min((_geometry.Inodes + (long)_geometry.InodesPerGroup - 1) / _geometry.InodesPerGroup, _geometry.Blocks / _geometry.BlocksPerGroup + 1);
        var tables = new List<(long Start, uint Group)>();
        for (uint group = 0; group < groups; group++)
        {
            try
            {
                tables.Add((InodeTable(group), group));
            }
            catch (IOException exception) when (exception is not Volumes.SourceLostException)
            {
                // the inodes of this group are lost
            }
        }

        tables.Sort();
        var starts = tables.Select(table => table.Start).ToArray();
        foreach (var block in blocks)
        {
            var index = Array.BinarySearch(starts, block);
            index = index < 0 ? ~index - 1 : index;
            if (index >= 0 && block - starts[index] < length)
            {
                yield return (block, tables[index].Group * _geometry.InodesPerGroup + (uint)(block - starts[index]) * (uint)perBlock + 1);
            }
        }
    }

    /// <summary>The inodes of a block of a table.</summary>
    internal IEnumerable<Inode> ReadInodes(byte[] block, uint first)
    {
        for (var index = 0; (index + 1) * _geometry.InodeSize <= block.Length; index++)
        {
            yield return Parse(first + (uint)index, block.AsSpan(index * _geometry.InodeSize, _geometry.InodeSize).ToArray());
        }
    }

    /// <summary>The file of an earlier version does not exist any more: its inode is free, or belongs to another one.</summary>
    internal bool IsGone(Inode before)
    {
        try
        {
            var now = ReadInode(before.Number);
            return before.Number > 10 && (!now.IsInUse || now.Generation != before.Generation);
        }
        catch (IOException exception) when (exception is not Volumes.SourceLostException)
        {
            return false;
        }
    }

    /// <summary>Where the content of a file lies, without its holes.</summary>
    internal int BlockSize => _geometry.BlockSize;

    internal IEnumerable<(long Block, long Count)> RunsOf(Inode inode)
    {
        if (inode.IsInline)
        {
            yield break;
        }

        var blocks = (inode.Size + _geometry.BlockSize - 1) / _geometry.BlockSize;
        long found = 0, empty = 0;
        for (long number = 0; number < blocks && found <= _geometry.Blocks && empty < MaximumHoles;)
        {
            var (block, count) = Locate(inode, number);
            if (block != 0)
            {
                yield return (block, Math.Min(count, blocks - number));
                (found, empty) = (found + Math.Max(1, count), 0);
            }
            else
            {
                empty++;
            }

            number += Math.Max(1, count);
        }
    }

    /// <summary>How many of these blocks are in use now.</summary>
    internal long CountUsed(long first, long count)
    {
        long used = 0;
        for (var block = first; block < first + count;)
        {
            var (group, index) = Math.DivRem(block - _geometry.FirstDataBlock, _geometry.BlocksPerGroup);
            var bitmap = BitmapOf((uint)group);
            var end = Math.Min(first + count, block + _geometry.BlocksPerGroup - index);
            for (; block < end; block++, index++)
            {
                var bit = index / _geometry.ClusterBlocks;
                used += bitmap is not null && bit / 8 < bitmap.Length && (bitmap[bit / 8] >> (int)(bit % 8) & 1) != 0 ? 1 : 0;
            }
        }

        return used;
    }

    /// <summary>The parts of the volume that are not in use (bytes), also what lies behind the file system.</summary>
    internal IReadOnlyList<(long Start, long Length)> FreeRuns(CancellationToken cancellationToken)
    {
        var free = new List<(long Start, long Length)>();
        long first = -1;
        for (var block = _geometry.FirstDataBlock; block < _geometry.Blocks;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var group = (block - _geometry.FirstDataBlock) / _geometry.BlocksPerGroup;
            var bitmap = BitmapOf((uint)group);
            var end = Math.Min(_geometry.Blocks, block + _geometry.BlocksPerGroup);
            for (long index = 0; block < end; block++, index++)
            {
                var bit = index / _geometry.ClusterBlocks;
                if (bitmap is null || bit / 8 >= bitmap.Length || (bitmap[bit / 8] >> (int)(bit % 8) & 1) == 0)
                {
                    first = first < 0 ? block : first;
                }
                else if (first >= 0)
                {
                    free.Add((first * _geometry.BlockSize, (block - first) * _geometry.BlockSize));
                    first = -1;
                }
            }
        }

        var last = first >= 0 ? first * _geometry.BlockSize : _geometry.Blocks * _geometry.BlockSize;
        if (last < _source.Length)
        {
            free.Add((last, _source.Length - last));
        }

        return free;
    }

    private byte[]? BitmapOf(uint group)
    {
        lock (_bitmaps)
        {
            if (_bitmaps.TryGetValue(group, out var known))
            {
                return known;
            }

            byte[]? bitmap = null;
            try
            {
                var descriptor = DescriptorOf(group);
                var block = descriptor.UInt32(0) | (_geometry.DescriptorSize >= 64 ? (long)descriptor.UInt32(32) << 32 : 0);
                const int uninitialised = 2; // nothing was ever written to this group
                bitmap = (descriptor.UInt16(18) & uninitialised) != 0 || block <= 0 || block >= _geometry.Blocks ? null : ReadBlocks(block, 1);
            }
            catch (IOException exception) when (exception is not Volumes.SourceLostException)
            {
                // nothing is known of this group: its blocks count as free
            }

            return _bitmaps[group] = bitmap;
        }
    }

    internal uint? ParentOf(uint folder)
    {
        var inode = ReadInode(folder);
        if (inode.Kind != FileKind.Folder || inode.Size < 24)
        {
            return null;
        }

        // the first two entries are the folder itself and the one above
        var block = new byte[Math.Min(inode.Size, _geometry.BlockSize)];
        ReadContent(inode, 0, block);
        var fields = new Fields(block);
        return inode.IsInline ? fields.UInt32(0) : fields.UInt8(12 + 8) == (byte)'.' && fields.UInt8(12 + 9) == (byte)'.' ? fields.UInt32(12) : null;
    }

    internal IEnumerable<(uint Inode, string Name)> Entries(uint folder)
    {
        var inode = ReadInode(folder);
        for (long position = 0; inode.Kind == FileKind.Folder && position < Math.Min(inode.Size, MaximumFolder); position += _geometry.BlockSize)
        {
            var block = new byte[Math.Min(_geometry.BlockSize, inode.Size - position)];
            ReadContent(inode, position, block);
            foreach (var entry in ReadNames(block, inode.IsInline ? 4 : 0))
            {
                yield return entry;
            }
        }
    }

    internal Inode ReadInode(uint number)
    {
        if (number == 0 || number > _geometry.Inodes)
        {
            throw new IOException("An entry points to an inode that does not exist.");
        }

        var (group, index) = Math.DivRem(number - 1, _geometry.InodesPerGroup);
        var offset = index * (long)_geometry.InodeSize;
        var table = InodeTable(group);
        var block = ReadBlocks(table + offset / _geometry.BlockSize, 1);
        return Parse(number, block.AsSpan((int)(offset % _geometry.BlockSize), _geometry.InodeSize).ToArray());
    }

    private Inode Parse(uint number, byte[] raw)
    {
        var fields = new Fields(raw);
        var mode = fields.UInt16(0);
        var size = fields.UInt32(4) | (mode >> 12 is 4 or 8 ? (long)fields.UInt32(108) << 32 : 0);
        var extra = _geometry.InodeSize > 128 && fields.UInt16(128) >= 12 ? fields.UInt32(136) : 0;
        var seconds = (int)fields.UInt32(16) + ((long)(extra & 3) << 32);
        return new Inode(number, mode, Math.Max(0, size), fields.UInt32(32), FileTrees.Time(seconds, extra >> 2), raw);
    }

    private Fields DescriptorOf(uint group)
    {
        var block = group / _geometry.DescriptorsPerBlock;
        long position;
        if ((_geometry.Incompatible & IncompatMetaGroups) != 0 && block >= _geometry.FirstMetaGroup)
        {
            // every so many groups have their descriptors in the first of them, behind the superblock if it has a copy
            var first = (long)block * _geometry.DescriptorsPerBlock;
            position = _geometry.FirstDataBlock + first * _geometry.BlocksPerGroup + (HasSuperblock(first) ? 1 : 0);
        }
        else
        {
            // behind the superblock that is used: when that is a copy, the first table is likely damaged, too
            position = _geometry.FirstDataBlock + _geometry.Group * (long)_geometry.BlocksPerGroup + 1 + block;
        }

        return new Fields(ReadBlocks(position, 1)).At((int)(group % _geometry.DescriptorsPerBlock) * _geometry.DescriptorSize);
    }

    private long InodeTable(uint group)
    {
        var descriptor = DescriptorOf(group);
        var table = descriptor.UInt32(8) | (_geometry.DescriptorSize >= 64 ? (long)descriptor.UInt32(40) << 32 : 0);
        return table > 0 && table < _geometry.Blocks ? table : throw new IOException("The description of a block group is damaged.");
    }

    private static bool HasSuperblock(long group)
    {
        if (group <= 1)
        {
            return true;
        }

        foreach (var root in (int[])[3, 5, 7])
        {
            long power = root;
            while (power < group)
            {
                power *= root;
            }

            if (power == group)
            {
                return true;
            }
        }

        return false;
    }

    // ---- Folders -----------------------------------------------------------------------------------------------------------

    private FileEntry? Describe(FileEntry folder, string name, uint number)
    {
        Inode inode;
        try
        {
            inode = ReadInode(number);
        }
        catch (IOException exception) when (exception is not Volumes.SourceLostException)
        {
            return null;
        }

        if (inode.Mode == 0)
        {
            return null;
        }

        return new FileEntry
        {
            Name = name, Path = folder.PathOf(name), Kind = inode.Kind, Size = inode.Kind == FileKind.File ? inode.Size : 0, Modified = inode.Modified, Handle = inode, Target = inode.Kind == FileKind.Link ? TargetOf(inode) : "",
        };
    }

    /// <param name="withRests">Also names that stand in the space behind another entry: they were deleted.</param>
    internal static IEnumerable<(uint Inode, string Name)> ReadNames(byte[] block, int start, bool withRests = false)
    {
        for (var position = start; position + 8 <= block.Length;)
        {
            var inode = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(position));
            int length = BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(position + 4));
            length = length is 0 or 65535 && block.Length == 65536 ? 65536 : length; // does not fit into its 16 bits
            int nameLength = block[position + 6];
            if (length < 8 || length % 4 != 0 || position + length > block.Length || nameLength + 8 > length)
            {
                yield break;
            }

            if (inode != 0 && nameLength > 0)
            {
                var name = Encoding.UTF8.GetString(block, position + 8, nameLength);
                if (name is not ("." or "..") && !name.Contains('/') && !name.Contains('\0'))
                {
                    yield return (inode, name);
                }
            }

            if (withRests && length >= 8 + ((nameLength + 3) & ~3) + 12)
            {
                var rest = position + 8 + ((nameLength + 3) & ~3);
                foreach (var entry in ReadNames(block.AsSpan(rest, position + length - rest).ToArray(), 0))
                {
                    yield return entry;
                }
            }

            position += length;
        }
    }

    private string TargetOf(Inode inode)
    {
        if (inode.Size is <= 0 or > 4096)
        {
            return "";
        }

        try
        {
            var target = new byte[inode.Size];
            if (inode.Size < 60 && (inode.Flags & FlagExtents) == 0)
            {
                inode.Map[..target.Length].CopyTo(target);
            }
            else
            {
                ReadContent(inode, 0, target);
            }

            return Encoding.UTF8.GetString(target);
        }
        catch (IOException)
        {
            return "";
        }
    }

    // ---- Contents -----------------------------------------------------------------------------------------------------------

    private void ReadContent(Inode inode, long offset, Span<byte> buffer)
    {
        if ((inode.Flags & FlagInline) != 0)
        {
            ReadInline(inode, offset, buffer);
            return;
        }

        for (var done = 0; done < buffer.Length;)
        {
            var position = offset + done;
            var within = (int)(position % _geometry.BlockSize);
            var (block, count) = Locate(inode, position / _geometry.BlockSize);
            var length = (int)Math.Min(count * (long)_geometry.BlockSize - within, buffer.Length - done);
            var target = buffer.Slice(done, length);
            if (block == 0)
            {
                target.Clear(); // a hole
            }
            else
            {
                var blocks = (within + length + _geometry.BlockSize - 1) / _geometry.BlockSize;
                ReadBlocks(block, blocks).AsSpan(within, length).CopyTo(target);
            }

            done += length;
        }
    }

    /// <summary>The first 60 bytes of a tiny file stand in place of its blocks, the rest in the attribute "system.data" behind the inode.</summary>
    private static void ReadInline(Inode inode, long offset, Span<byte> buffer)
    {
        var content = inode.Map.ToArray();
        var fields = new Fields(inode.Raw);
        var start = 128 + fields.UInt16(128);
        if (inode.Size > 60 && fields.UInt32(start) == 0xEA020000)
        {
            for (var position = start + 4; fields.UInt32(position) != 0;)
            {
                int nameLength = fields.UInt8(position);
                if (fields.UInt8(position + 1) == 7 && fields.Text(position + 16, nameLength) == "data")
                {
                    content = [.. content, .. fields.Slice(start + 4 + fields.UInt16(position + 2), (int)Math.Min(fields.UInt32(position + 8), 65536))];
                    break;
                }

                position += (16 + nameLength + 3) & ~3;
            }
        }

        if (offset + buffer.Length > content.Length)
        {
            throw new IOException("The content of the file is missing.");
        }

        content.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
    }

    /// <summary>Where a block of a file lies, and how many follow it there; 0 for a hole.</summary>
    private (long Block, long Count) Locate(Inode inode, long number) => (inode.Flags & FlagExtents) != 0 ? LocateByExtents(inode, number) : LocateByList(inode, number);

    private (long Block, long Count) LocateByExtents(Inode inode, long number)
    {
        var node = inode.Map.ToArray();
        var end = long.MaxValue; // where the next branch begins
        for (var level = 0; level < MaximumExtentDepth; level++)
        {
            var fields = new Fields(node);
            int count = fields.UInt16(2);
            if (fields.UInt16(0) != 0xF30A || 12 + count * 12 > node.Length)
            {
                throw new IOException("The list of the blocks of a file is damaged.");
            }

            var index = -1;
            while (index + 1 < count && fields.UInt32(12 + (index + 1) * 12) <= number)
            {
                index++;
            }

            var entry = fields.At(12 + index * 12);
            if (index + 1 < count)
            {
                end = Math.Min(end, fields.UInt32(12 + (index + 1) * 12));
            }

            if (index < 0)
            {
                return (0, end == long.MaxValue ? 1 << 20 : end - number);
            }

            if (fields.UInt16(6) == 0)
            {
                long first = entry.UInt32(0);
                int length = entry.UInt16(4);
                var isUnwritten = length > 32768; // reserved, reads as zeros
                length = isUnwritten ? length - 32768 : length;
                if (number >= first + length)
                {
                    return (0, end == long.MaxValue ? 1 << 20 : end - number);
                }

                var start = entry.UInt32(8) | (long)entry.UInt16(6) << 32;
                return (isUnwritten ? 0 : Checked(start + number - first), first + length - number);
            }

            node = ReadBlocks(Checked(entry.UInt32(4) | (long)entry.UInt16(8) << 32), 1);
        }

        throw new IOException("The list of the blocks of a file is damaged.");
    }

    /// <summary>ext2 and ext3: twelve blocks, then lists of one, two and three levels.</summary>
    private (long Block, long Count) LocateByList(Inode inode, long number)
    {
        var map = new Fields(inode.Map.ToArray());
        if (number < 12)
        {
            return Run(map, (int)number, 12);
        }

        number -= 12;
        long perBlock = _geometry.BlockSize / 4;
        var span = perBlock;
        for (var level = 1; level <= 3; level++, span *= perBlock)
        {
            if (number >= span)
            {
                number -= span;
                continue;
            }

            var list = (long)map.UInt32((11 + level) * 4);
            for (var below = span / perBlock; ; below /= perBlock)
            {
                if (list == 0)
                {
                    return (0, Math.Max(1, below * perBlock - number));
                }

                var fields = new Fields(ReadBlocks(Checked(list), 1));
                if (below == 1)
                {
                    return Run(fields, (int)number, (int)perBlock);
                }

                list = fields.UInt32((int)(number / below) * 4);
                number %= below;
            }
        }

        throw new IOException("The file is larger than its list of blocks can be.");
    }

    /// <summary>The blocks that follow each other in a list.</summary>
    private (long Block, long Count) Run(Fields list, int index, int end)
    {
        long first = list.UInt32(index * 4);
        var count = 1;
        while (index + count < end && count < 4096 && list.UInt32((index + count) * 4) == (first == 0 ? 0 : first + count))
        {
            count++;
        }

        return (first == 0 ? 0 : Checked(first), count);
    }

    private long Checked(long block) => block > 0 && block < _geometry.Blocks ? block : throw new IOException("A file points to blocks that do not exist.");

    /// <summary>Blocks of the file system, newer versions from the journal laid over them.</summary>
    internal byte[] ReadBlocks(long block, int count)
    {
        var size = _geometry.BlockSize;
        var data = _source.ReadExactly(block * size, count * size);
        if (_overlay is { } overlay)
        {
            for (var index = 0; index < count; index++)
            {
                overlay.Replace(block + index, data.AsSpan(index * size, size));
            }
        }

        return data;
    }
}
