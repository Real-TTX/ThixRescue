using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// The address space of a Btrfs: its chunks lie in a profile of their own (single, two copies, RAID 0, 1, 10, 5, 6) on the devices. Reads addresses, tries the other
/// copies when one is wrong or missing, and walks the trees, whose nodes carry their own address and checksum.
/// </summary>
internal sealed class BtrfsSpace
{
    private const int SuperSize = 4096;
    private const int KeySize = 17;
    private const int ChunkHeader = 48;
    private const int StripeSize = 32;
    private const int NodeHeader = 101;
    private const int LeafItem = 25;
    private const int Pointer = 33;
    private const byte TypeChunk = 228;
    private const int MaximumDepth = 8;
    private const int KeptNodes = 2048;

    private readonly Dictionary<ulong, IBlockSource> _devices = [];
    private readonly SortedList<ulong, Chunk> _chunks = [];
    private readonly Dictionary<ulong, Fields> _nodes = [];
    private readonly object _gate = new();
    private readonly int _nodeSize;

    /// <summary>A part of the address space; <see cref="Copies"/> are ways to read it, each the whole chunk.</summary>
    private sealed record Chunk(ulong Start, long Length, IReadOnlyList<IBlockSource?> Copies);

    public BtrfsSpace(Fields super, IReadOnlyList<IBlockSource> devices)
    {
        _nodeSize = (int)super.UInt32(148);
        SectorSize = (int)super.UInt32(144);
        HasCrc32C = super.UInt16(196) == 0;
        if (_nodeSize is < 4096 or > 65536 || !int.IsPow2(_nodeSize) || SectorSize is < 512 or > 65536 || !int.IsPow2(SectorSize))
        {
            throw new IOException("The superblock of Btrfs is damaged.");
        }

        foreach (var device in devices)
        {
            if (Superblocks([device]).FirstOrDefault() is { Length: > 0 } own && own.Slice(32, 16).SequenceEqual(super.Slice(32, 16)))
            {
                _devices.TryAdd(own.UInt64(201), device);
            }
        }

        ReadSystemChunks(super);
        var root = super.UInt64(88);
        foreach (var (key, data) in Range(root, new BtrfsKey(256, TypeChunk, 0), new BtrfsKey(256, TypeChunk, ulong.MaxValue)).ToList())
        {
            Add(key.Offset, data);
        }

        _nodes.Clear(); // what was read through the few chunks of the superblock is read again through the whole map
        RootOfRoots = super.UInt64(80);
    }

    public int SectorSize { get; }

    public bool HasCrc32C { get; }

    public ulong RootOfRoots { get; }

    /// <summary>The superblocks of the devices, the newest first.</summary>
    public static IEnumerable<Fields> Superblocks(IReadOnlyList<IBlockSource> devices)
    {
        var found = new List<Fields>();
        foreach (var device in devices)
        {
            foreach (var offset in new[] { 64L << 10, 64L << 20, 256L << 30 })
            {
                try
                {
                    var super = new Fields(device.Read(offset, SuperSize));
                    if (super.Length == SuperSize && super.Slice(64, 8).SequenceEqual("_BHRfS_M"u8) && super.UInt64(48) == (ulong)offset
                        && (super.UInt16(196) != 0 || Checksums.Crc32C(super.Bytes[32..]) == super.UInt32(0)))
                    {
                        found.Add(super);
                    }
                }
                catch (IOException)
                {
                    // the next copy
                }
            }
        }

        return found.OrderByDescending(super => super.UInt64(72));
    }

    /// <summary>The bytes at an address. With a test the copy that passes is taken (it gets a block and its place in the range).</summary>
    public byte[] Read(ulong address, int count, Func<byte[], int, bool>? isRight = null)
    {
        var result = new byte[count];
        for (var done = 0; done < count;)
        {
            var chunk = Find(address + (ulong)done);
            var offset = (long)(address + (ulong)done - chunk.Start);
            var length = (int)Math.Min(chunk.Length - offset, count - done);
            Read(chunk, offset, length, done, isRight).CopyTo(result, done);
            done += length;
        }

        return result;
    }

    private static byte[] Read(Chunk chunk, long offset, int length, int place, Func<byte[], int, bool>? isRight)
    {
        var isLost = false;
        var hasRead = false;
        foreach (var copy in chunk.Copies)
        {
            try
            {
                if (copy?.ReadExactly(offset, length) is { } data)
                {
                    hasRead = true;
                    if (isRight?.Invoke(data, place) != false)
                    {
                        return data;
                    }
                }
            }
            catch (SourceLostException)
            {
                isLost = true;
            }
            catch (IOException)
            {
                // the next copy
            }
        }

        return isLost ? throw new SourceLostException("A disk of the file system does not answer any more.")
            : throw new IOException(hasRead ? "The checksum is wrong: the content is damaged." : "This part of the file system cannot be read.");
    }

    // ---- Chunks ----------------------------------------------------------------------------------------------------------

    private void ReadSystemChunks(Fields super)
    {
        var size = Math.Min(super.UInt32(160), 2048);
        for (var offset = 0; offset + KeySize + ChunkHeader < size;)
        {
            var item = super.At(811 + offset);
            var stripes = item.UInt16(KeySize + 44);
            if (item.UInt8(8) != TypeChunk || stripes == 0)
            {
                return;
            }

            Add(item.UInt64(9), item.At(KeySize));
            offset += KeySize + ChunkHeader + stripes * StripeSize;
        }
    }

    private void Add(ulong start, Fields chunk)
    {
        var length = (long)Math.Min(chunk.UInt64(0), long.MaxValue);
        int stripes = chunk.UInt16(44);
        if (length <= 0 || stripes == 0 || chunk.Length < ChunkHeader + stripes * StripeSize)
        {
            return;
        }

        var type = chunk.UInt64(24);
        var subStripes = Math.Max(1, (int)chunk.UInt16(46));
        var parities = (type & BtrfsChunkTree.Raid5) != 0 ? 1 : (type & BtrfsChunkTree.Raid6) != 0 ? 2 : 0;
        var isStriped = (type & (BtrfsChunkTree.Raid0 | BtrfsChunkTree.Raid10)) != 0 || parities > 0;
        var copies = (type & BtrfsChunkTree.Raid10) != 0 ? subStripes : 1;
        var perStripe = !isStriped ? length : stripes / copies - parities is var data and > 0 ? length / data : 0;
        if (perStripe <= 0)
        {
            return;
        }

        IBlockSource? Stripe(int index)
        {
            var stripe = chunk.At(ChunkHeader + index * StripeSize);
            var offset = (long)Math.Min(stripe.UInt64(8), long.MaxValue / 2);
            return _devices.TryGetValue(stripe.UInt64(0), out var device) && offset < device.Length ? new BlockRange(device, offset, perStripe) : null;
        }

        var sources = Enumerable.Range(0, stripes).Select(Stripe).ToList();
        _chunks[start] = new Chunk(start, length, !isStriped ? sources : parities > 0 ? [Striped(sources, perStripe, parities)]
            : [.. Enumerable.Range(0, copies).Select(copy => Striped([.. sources.Where((_, index) => index % copies == copy)], perStripe, 0))]);
    }

    private static VirtualArray? Striped(List<IBlockSource?> sources, long length, int parities) =>
        ArrayGeometry.CreateBtrfs(sources.Count, parities, length) is { } geometry && sources.Exists(source => source is not null)
            ? new VirtualArray(geometry, [.. sources.Select(source => source is null ? null : new MemberData(source, 0, length))], isCached: false) : null;

    private Chunk Find(ulong address)
    {
        var (low, high) = (-1, _chunks.Count);
        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            (low, high) = _chunks.Keys[middle] <= address ? (middle, high) : (low, middle);
        }

        return low >= 0 && _chunks.Values[low] is var chunk && address - chunk.Start < (ulong)chunk.Length ? chunk : throw new IOException("An address outside of all chunks: the file system is damaged.");
    }

    // ---- Trees -------------------------------------------------------------------------------------------------------------

    /// <summary>The items from one key to another (both included), in their order.</summary>
    public IEnumerable<(BtrfsKey Key, Fields Data)> Range(ulong root, BtrfsKey from, BtrfsKey to) => Range(root, from, to, 0);

    public Fields? Find(ulong root, BtrfsKey key) => Before(root, key) is { } found && found.Key == key ? found.Data : null;

    /// <summary>The last item whose key is not larger.</summary>
    public (BtrfsKey Key, Fields Data)? Before(ulong root, BtrfsKey key)
    {
        var address = root;
        for (var depth = 0; depth < MaximumDepth; depth++)
        {
            var node = Node(address);
            var isLeaf = node.UInt8(100) == 0;
            var size = isLeaf ? LeafItem : Pointer;
            var (low, high) = (-1, CountOf(node, size));
            while (high - low > 1)
            {
                var middle = (low + high) / 2;
                (low, high) = BtrfsKey.Read(node.At(NodeHeader + middle * size)).CompareTo(key) <= 0 ? (middle, high) : (low, middle);
            }

            if (low < 0)
            {
                return null;
            }

            if (isLeaf)
            {
                return ItemAt(node, low);
            }

            address = node.UInt64(NodeHeader + low * Pointer + KeySize);
        }

        throw new IOException("A tree of the file system is damaged.");
    }

    private IEnumerable<(BtrfsKey Key, Fields Data)> Range(ulong address, BtrfsKey from, BtrfsKey to, int depth)
    {
        if (depth >= MaximumDepth)
        {
            throw new IOException("A tree of the file system is damaged.");
        }

        var node = Node(address);
        var isLeaf = node.UInt8(100) == 0;
        var size = isLeaf ? LeafItem : Pointer;
        var count = CountOf(node, size);
        for (var index = 0; index < count; index++)
        {
            var key = BtrfsKey.Read(node.At(NodeHeader + index * size));
            if (key.CompareTo(to) > 0)
            {
                yield break;
            }

            if (isLeaf)
            {
                if (key.CompareTo(from) >= 0)
                {
                    yield return ItemAt(node, index);
                }
            }
            else if (index + 1 >= count || BtrfsKey.Read(node.At(NodeHeader + (index + 1) * size)).CompareTo(from) > 0)
            {
                foreach (var item in Range(node.UInt64(NodeHeader + index * Pointer + KeySize), from, to, depth + 1))
                {
                    yield return item;
                }
            }
        }
    }

    private int CountOf(Fields node, int itemSize) => node.UInt32(96) is var count && count <= (_nodeSize - NodeHeader) / itemSize ? (int)count : throw new IOException("A tree of the file system is damaged.");

    private static (BtrfsKey, Fields) ItemAt(Fields node, int index)
    {
        var item = node.At(NodeHeader + index * LeafItem);
        var (offset, size) = (item.UInt32(17), item.UInt32(21));
        return offset > 65536 || size > 65536 ? throw new IOException("A tree of the file system is damaged.")
            : (BtrfsKey.Read(item), new Fields(node.Slice(NodeHeader + (int)offset, (int)size).ToArray()));
    }

    private Fields Node(ulong address)
    {
        lock (_gate)
        {
            if (_nodes.TryGetValue(address, out var known))
            {
                return known;
            }
        }

        var node = new Fields(Read(address, _nodeSize, (data, _) =>
        {
            var fields = new Fields(data);
            return fields.UInt64(48) == address && (!HasCrc32C || Checksums.Crc32C(fields.Bytes[32..]) == fields.UInt32(0));
        }));
        lock (_gate)
        {
            if (_nodes.Count >= KeptNodes)
            {
                _nodes.Clear();
            }

            return _nodes[address] = node;
        }
    }
}
