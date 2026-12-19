using System.Buffers.Binary;
using System.Text;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// Btrfs on one or several devices (<see cref="BtrfsSpace"/> finds the blocks). Every block of metadata and – where the file system keeps checksums of them – every sector
/// of a file is checked; a wrong one is taken from its other copy, or the file is reported as damaged instead of being handed out silently wrong. All subvolumes
/// are shown as folders, also when another one than the top is set as the default (as Synology does).
/// </summary>
internal sealed class BtrfsTree : IFileTree
{
    private const ulong TreeOfRoots = 1;
    private const ulong TreeOfFiles = 5;
    private const ulong TreeOfChecksums = 7;
    private const ulong ChecksumObject = ulong.MaxValue - 9;

    private const byte TypeInode = 1;
    private const byte TypeFolderIndex = 96;
    private const byte TypeExtent = 108;
    private const byte TypeChecksum = 128;
    private const byte TypeRoot = 132;

    private const ulong FlagNoChecksum = 1;
    private const int MaximumEntries = 5_000_000;

    private readonly BtrfsSpace _space;
    private readonly Dictionary<ulong, (ulong Block, ulong Folder)?> _roots = [];
    private readonly (ulong Block, ulong Folder)? _checksums;

    private sealed record Node(ulong Tree, ulong Block, ulong Number, ulong Flags);

    private BtrfsTree(BtrfsSpace space)
    {
        _space = space;
        _checksums = RootOf(TreeOfChecksums);
        var files = RootOf(TreeOfFiles) ?? throw new IOException("The file system has no tree of files.");
        Root = new FileEntry { Name = "", Kind = FileKind.Folder, Handle = new Node(TreeOfFiles, files.Block, files.Folder, 0) };
        List(Root); // shows at once whether the trees can be read
    }

    public FileEntry Root { get; }

    /// <param name="devices">The devices that are there; one with its superblock is enough as long as the profile allows it.</param>
    public static BtrfsTree Open(IReadOnlyList<IBlockSource> devices)
    {
        IOException? failure = null;
        foreach (var super in BtrfsSpace.Superblocks(devices))
        {
            try
            {
                return new BtrfsTree(new BtrfsSpace(super, devices));
            }
            catch (IOException exception)
            {
                failure = exception;
            }
        }

        throw failure ?? new IOException("No superblock of Btrfs.");
    }

    public void Dispose()
    {
    }

    public IReadOnlyList<FileEntry> List(FileEntry folder)
    {
        var node = (Node)folder.Handle!;
        var entries = new List<FileEntry>();
        foreach (var (_, data) in _space.Range(node.Block, new BtrfsKey(node.Number, TypeFolderIndex, 0), new BtrfsKey(node.Number, TypeFolderIndex, ulong.MaxValue)))
        {
            if (entries.Count < MaximumEntries && Describe(folder, node, data) is { } entry)
            {
                entries.Add(entry);
            }
        }

        return FileTrees.Sorted(entries);
    }

    public Stream Open(FileEntry file)
    {
        var node = (Node)file.Handle!;
        var reader = new ExtentReader(this, node);
        return new ContentStream(file.Size, reader.Read);
    }

    private (ulong Block, ulong Folder)? RootOf(ulong tree)
    {
        lock (_roots)
        {
            if (_roots.TryGetValue(tree, out var known))
            {
                return known;
            }
        }

        // a snapshot has the number of its transaction in the key: the first item of the tree counts
        (ulong, ulong)? found = null;
        foreach (var (_, data) in _space.Range(_space.RootOfRoots, new BtrfsKey(tree, TypeRoot, 0), new BtrfsKey(tree, TypeRoot, ulong.MaxValue)))
        {
            found = data.Length >= 184 && data.UInt64(176) != 0 ? (data.UInt64(176), data.UInt64(168)) : null;
        }

        lock (_roots)
        {
            return _roots[tree] = found;
        }
    }

    private FileEntry? Describe(FileEntry folder, Node parent, Fields item)
    {
        var name = Encoding.UTF8.GetString(item.Slice(30, item.UInt16(27)));
        if (name.Length == 0 || name.Contains('/') || name is "." or "..")
        {
            return null;
        }

        var child = new Node(parent.Tree, parent.Block, item.UInt64(0), 0);
        Fields? inode;
        try
        {
            if (item.UInt8(8) == TypeRoot) // a subvolume or snapshot
            {
                if (RootOf(child.Number) is not { } root)
                {
                    return null;
                }

                child = new Node(child.Number, root.Block, root.Folder, 0);
            }

            inode = _space.Find(child.Block, new BtrfsKey(child.Number, TypeInode, 0));
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }

        if (inode is not { } values)
        {
            return null;
        }

        child = child with { Flags = values.UInt64(64) };
        var kind = (values.UInt32(52) >> 12 & 15) switch { 4 => FileKind.Folder, 8 => FileKind.File, 10 => FileKind.Link, _ => FileKind.Special };
        var size = (long)Math.Min(values.UInt64(16), long.MaxValue);
        return new FileEntry
        {
            Name = name, Path = folder.PathOf(name), Kind = kind, Size = kind == FileKind.File ? size : 0, Modified = FileTrees.Time((long)values.UInt64(136), values.UInt32(144)), Handle = child,
            Target = kind == FileKind.Link ? TargetOf(child, size) : "",
        };
    }

    private string TargetOf(Node node, long size)
    {
        try
        {
            var target = new byte[Math.Clamp(size, 0, 4096)];
            new ExtentReader(this, node).Read(0, target);
            return Encoding.UTF8.GetString(target);
        }
        catch (IOException)
        {
            return "";
        }
    }

    // ---- Contents -------------------------------------------------------------------------------------------------------------

    /// <summary>Reads one file; keeps the last extent that had to be unpacked.</summary>
    private sealed class ExtentReader(BtrfsTree tree, Node node)
    {
        private readonly object _gate = new();
        private (ulong Address, byte[] Data)? _unpacked;

        public void Read(long offset, Span<byte> buffer)
        {
            lock (_gate)
            {
                for (var done = 0; done < buffer.Length;)
                {
                    var position = offset + done;
                    var found = tree._space.Before(node.Block, new BtrfsKey(node.Number, TypeExtent, (ulong)position));
                    var target = buffer[done..];
                    done += found is { } item && item.Key.Number == node.Number && item.Key.Type == TypeExtent
                        ? ReadExtent((long)item.Key.Offset, item.Data, position, target) : Hole(position, target);
                }
            }
        }

        /// <summary>Zeros up to the next extent.</summary>
        private int Hole(long position, Span<byte> target)
        {
            var next = tree._space.Range(node.Block, new BtrfsKey(node.Number, TypeExtent, (ulong)position + 1), new BtrfsKey(node.Number, TypeExtent, ulong.MaxValue)).Select(item => (long?)item.Key.Offset).FirstOrDefault();
            var length = next is { } end ? (int)Math.Min(end - position, target.Length) : target.Length;
            target[..length].Clear();
            return length;
        }

        private int ReadExtent(long start, Fields extent, long position, Span<byte> target)
        {
            var within = position - start;
            var compression = extent.UInt8(16);
            if (extent.UInt8(17) != 0)
            {
                throw new IOException("The file is encrypted.");
            }

            if (extent.UInt8(20) == 0)
            {
                var content = extent.Bytes[21..];
                var size = (long)extent.UInt64(8);
                if (within >= size)
                {
                    return Hole(position, target);
                }

                var plain = compression == 0 ? content : Unpack(compression, content.ToArray(), (int)Math.Min(size, 1 << 20));
                var count = (int)Math.Min(target.Length, size - within);
                if (within + count > plain.Length)
                {
                    throw new IOException("The content of the file is damaged.");
                }

                plain.Slice((int)within, count).CopyTo(target);
                return count;
            }

            var length = (long)extent.UInt64(45);
            if (within >= length)
            {
                return Hole(position, target);
            }

            var wanted = (int)Math.Min(target.Length, length - within);
            var address = extent.UInt64(21);
            if (address == 0 || extent.UInt8(20) == 2) // a hole, or reserved and never written
            {
                target[..wanted].Clear();
                return wanted;
            }

            var inExtent = (long)extent.UInt64(37) + within;
            var isChecked = (node.Flags & FlagNoChecksum) == 0;
            if (compression == 0)
            {
                tree.ReadData(address + (ulong)inExtent, target[..wanted], isChecked);
                return wanted;
            }

            if (_unpacked?.Address != address)
            {
                var packed = extent.UInt64(29);
                var plain = extent.UInt64(8);
                if (packed is 0 or > 1 << 20 || plain is 0 or > 1 << 20)
                {
                    throw new IOException("The content of the file is damaged.");
                }

                var data = new byte[packed];
                tree.ReadData(address, data, isChecked);
                _unpacked = (address, Unpack(compression, data, (int)plain));
            }

            if (inExtent + wanted > _unpacked!.Value.Data.Length)
            {
                throw new IOException("The content of the file is damaged.");
            }

            _unpacked.Value.Data.AsSpan((int)inExtent, wanted).CopyTo(target);
            return wanted;
        }

        private static byte[] Unpack(byte compression, byte[] packed, int size)
        {
            try
            {
                return compression switch
                {
                    1 => Compression.Zlib(packed, size),
                    2 => Compression.BtrfsLzo(packed, size),
                    3 => Compression.Zstd(packed, size),
                    _ => throw new IOException("The file is packed in a way that is not known."),
                };
            }
            catch (Exception exception) when (exception is not (IOException or OutOfMemoryException))
            {
                throw new IOException("The content of the file is damaged.", exception);
            }
        }
    }

    /// <summary>Contents of files: whole sectors are read and compared with their checksums; the copy that is right is taken.</summary>
    private void ReadData(ulong address, Span<byte> target, bool isChecked)
    {
        var sector = (ulong)_space.SectorSize;
        if (!isChecked || _checksums is not { } checksums || !_space.HasCrc32C)
        {
            _space.Read(address, target.Length).CopyTo(target);
            return;
        }

        for (var done = 0; done < target.Length;)
        {
            var first = (address + (ulong)done) / sector * sector;
            var skipped = (int)(address + (ulong)done - first);
            var sectors = (int)Math.Min((ulong)(target.Length - done + skipped) + sector - 1, 1 << 20) / (int)sector;
            var sums = ChecksumsOf(checksums.Block, first, sectors);
            var data = _space.Read(first, sectors * (int)sector, (bytes, offset) =>
            {
                for (var index = 0; index < bytes.Length / (int)sector; index++)
                {
                    var number = offset / (int)sector + index;
                    if (sums[number] is { } sum && Checksums.Crc32C(bytes.AsSpan(index * (int)sector, (int)sector)) != sum)
                    {
                        return false;
                    }
                }

                return true;
            });
            var length = Math.Min(data.Length - skipped, target.Length - done);
            data.AsSpan(skipped, length).CopyTo(target[done..]);
            done += length;
        }
    }

    private uint?[] ChecksumsOf(ulong root, ulong first, int count)
    {
        var sums = new uint?[count];
        var sector = (ulong)_space.SectorSize;
        void Take(BtrfsKey key, Fields data)
        {
            for (var index = 0; index + 4 <= data.Length; index += 4)
            {
                var place = key.Offset + (ulong)(index / 4) * sector;
                if (place >= first && (place - first) / sector < (ulong)count)
                {
                    sums[(place - first) / sector] = data.UInt32(index);
                }
            }
        }

        // an item has the checksums of many sectors: the first one may begin before
        if (_space.Before(root, new BtrfsKey(ChecksumObject, TypeChecksum, first)) is { } before && before.Key is { Number: ChecksumObject, Type: TypeChecksum })
        {
            Take(before.Key, before.Data);
        }

        foreach (var (key, data) in _space.Range(root, new BtrfsKey(ChecksumObject, TypeChecksum, first + 1), new BtrfsKey(ChecksumObject, TypeChecksum, first + (ulong)count * sector - 1)))
        {
            Take(key, data);
        }

        return sums;
    }
}

/// <summary>A key of the trees of Btrfs: ordered by number, type and offset.</summary>
internal readonly record struct BtrfsKey(ulong Number, byte Type, ulong Offset) : IComparable<BtrfsKey>
{
    public int CompareTo(BtrfsKey other) => Number != other.Number ? Number.CompareTo(other.Number) : Type != other.Type ? Type.CompareTo(other.Type) : Offset.CompareTo(other.Offset);

    public static BtrfsKey Read(Fields data) => new(data.UInt64(0), data.UInt8(8), data.UInt64(9));
}
