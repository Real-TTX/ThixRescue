namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// The chunk tree of Btrfs says on which devices every part of the file system lies and in which RAID profile. The superblock carries the few chunks that hold
/// the tree itself, so it can be read when this device has a copy of it.
/// </summary>
internal sealed class BtrfsChunkTree
{
    public const int StripeLength = 64 * 1024;

    public const ulong Raid0 = 1 << 3;
    public const ulong Raid1 = 1 << 4;
    public const ulong Raid10 = 1 << 6;
    public const ulong Raid5 = 1 << 7;
    public const ulong Raid6 = 1 << 8;
    public const ulong Raid1C3 = 1 << 9;
    public const ulong Raid1C4 = 1 << 10;

    private const ulong Profiles = 0x7F8;
    private const ulong Data = 1;

    private const int SystemChunks = 0x32B;
    private const int SystemChunksSize = 2048;

    private const int KeySize = 17;
    private const int ChunkHeader = 48;
    private const int StripeSize = 32;

    private const int NodeHeader = 101;
    private const int LeafItemSize = 25;
    private const int PointerSize = 33;
    private const byte DeviceItem = 216;
    private const byte ChunkItem = 228;

    private const int MaximumNodes = 32;

    private readonly HashSet<ulong> _devices = [];
    private readonly HashSet<ulong> _dataProfiles = [];
    private readonly List<(ulong Logical, Fields Chunk)> _system = [];

    private BtrfsChunkTree()
    {
    }

    /// <summary>The numbers of the devices that were found (all of them when the tree could be read).</summary>
    public IReadOnlyCollection<ulong> Devices => _devices;

    /// <summary>The profiles in use for file contents; 0 stands for "single". Empty: not known here.</summary>
    public IReadOnlyCollection<ulong> DataProfiles => _dataProfiles;

    public static BtrfsChunkTree Read(MetadataArea area, Fields superblock)
    {
        var tree = new BtrfsChunkTree();
        tree.ReadSystemChunks(superblock);
        tree.ReadNodes(area, superblock);
        return tree;
    }

    private void ReadSystemChunks(Fields superblock)
    {
        var chunks = new Fields(superblock.Slice(SystemChunks, SystemChunksSize).ToArray());
        var size = Math.Min(superblock.UInt32(0xA0), SystemChunksSize);
        for (var offset = 0; offset + KeySize + ChunkHeader < size;)
        {
            var chunk = chunks.At(offset + KeySize);
            var stripes = chunk.UInt16(44);
            if (chunks.UInt8(offset + 8) != ChunkItem || stripes == 0)
            {
                return;
            }

            _system.Add((chunks.UInt64(offset + 9), chunk));
            AddDevices(chunk);
            offset += KeySize + ChunkHeader + stripes * StripeSize;
        }
    }

    private void AddDevices(Fields chunk)
    {
        for (var index = 0; index < chunk.UInt16(44) && ChunkHeader + (index + 1) * StripeSize <= chunk.Length; index++)
        {
            _devices.Add(chunk.UInt64(ChunkHeader + index * StripeSize));
        }
    }

    private void ReadNodes(MetadataArea area, Fields superblock)
    {
        var device = superblock.UInt64(0xC9);
        var nodeSize = superblock.UInt32(0x94);
        if (nodeSize is < 4096 or > 65536)
        {
            return;
        }

        var open = new Queue<ulong>([superblock.UInt64(0x58)]);
        for (var count = 0; count < MaximumNodes && open.TryDequeue(out var logical); count++)
        {
            foreach (var position in Positions(logical, device))
            {
                var node = area.ReadFields(position, (int)nodeSize);
                if (node.UInt64(0x30) != logical || node.Length == 0)
                {
                    continue; // another copy may be intact
                }

                ReadNode(node, open);
                break;
            }
        }
    }

    private void ReadNode(Fields node, Queue<ulong> open)
    {
        var count = node.UInt32(0x60);
        var isLeaf = node.UInt8(0x64) == 0;
        var size = isLeaf ? LeafItemSize : PointerSize;
        for (var index = 0; index < count && NodeHeader + (index + 1) * size <= node.Length; index++)
        {
            var item = node.At(NodeHeader + index * size);
            if (!isLeaf)
            {
                if (open.Count < MaximumNodes)
                {
                    open.Enqueue(item.UInt64(KeySize));
                }

                continue;
            }

            var content = node.At(NodeHeader + (int)Math.Min(item.UInt32(KeySize), (uint)node.Length));
            switch (item.UInt8(8))
            {
                case DeviceItem when content.Length >= 8:
                    _devices.Add(content.UInt64(0));
                    break;
                case ChunkItem when (content.UInt64(24) & Data) != 0:
                    _dataProfiles.Add(content.UInt64(24) & Profiles & ~(1UL << 5)); // two copies on one device are no redundancy between devices
                    break;
            }
        }
    }

    /// <summary>Where the device has the block with this address in the file system.</summary>
    private IEnumerable<long> Positions(ulong logical, ulong device)
    {
        foreach (var (start, chunk) in _system.Where(item => logical >= item.Logical && logical - item.Logical < item.Chunk.UInt64(0)))
        {
            for (var index = 0; index < chunk.UInt16(44); index++)
            {
                var stripe = chunk.At(ChunkHeader + index * StripeSize);
                if (stripe.Length >= StripeSize && stripe.UInt64(0) == device && Offset(logical - start, chunk, index) is { } offset && stripe.UInt64(8) <= long.MaxValue - offset)
                {
                    yield return (long)stripe.UInt64(8) + (long)offset;
                }
            }
        }
    }

    /// <summary>How far into its part of the chunk the stripe holds the address; null: another stripe does.</summary>
    private static ulong? Offset(ulong address, Fields chunk, int stripe)
    {
        var stripes = (ulong)chunk.UInt16(44);
        var (number, rest) = Math.DivRem(address, StripeLength);
        switch (chunk.UInt64(24) & Profiles)
        {
            case Raid0:
                return number % stripes == (ulong)stripe ? number / stripes * StripeLength + rest : null;
            case Raid10:
                var copies = Math.Max(1, (ulong)chunk.UInt16(46));
                var groups = Math.Max(1, stripes / copies);
                return number % groups == (ulong)stripe / copies ? number / groups * StripeLength + rest : null;
            case Raid5 or Raid6:
                var parities = (chunk.UInt64(24) & Profiles) == Raid5 ? 1UL : 2UL;
                var (row, column) = Math.DivRem(number, Math.Max(1, stripes - Math.Min(stripes, parities)));
                return (row + column) % stripes == (ulong)stripe ? row * StripeLength + rest : null;
            default:
                return address;
        }
    }
}
