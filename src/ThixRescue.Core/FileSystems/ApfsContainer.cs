using System.Runtime.InteropServices;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// A container of APFS: several volumes share its blocks. Nothing is ever changed in place, a state of the container is a superblock with a number; the last ones are kept in a ring.
/// Every block of metadata has a checksum.
/// </summary>
internal sealed class ApfsContainer
{
    private const uint Magic = 0x4253584E;
    private const int MaximumVolumes = 100;
    private const int MaximumRing = 65536;
    private const uint KindMap = 12;
    private const long CacheSize = 64L << 20;

    private readonly BlockCache<long> _cache = new(CacheSize);

    /// <summary>One state: the superblock with its number.</summary>
    internal sealed record State(ulong Number, Fields Super)
    {
        /// <summary>Where the numbers of the volumes are looked up.</summary>
        public ulong Map => Super.UInt64(160);

        public IEnumerable<ulong> Volumes => Enumerable.Range(0, (int)Math.Min(Super.UInt32(180), MaximumVolumes)).Select(index => Super.UInt64(184 + index * 8)).Where(number => number != 0);
    }

    /// <exception cref="IOException">There is no container, or no state of it can be read.</exception>
    public ApfsContainer(IBlockSource source)
    {
        Source = source;
        var first = new Fields(source.ReadExactly(0, 4096));
        BlockSize = (int)Math.Min(first.UInt32(36), 1 << 20);
        if (first.UInt32(32) != Magic || BlockSize is < 4096 or > 65536 || (BlockSize & BlockSize - 1) != 0)
        {
            throw new IOException("The container has no superblock.");
        }

        if (first.Slice(1280, 16).ContainsAnyExcept((byte)0))
        {
            IsFusion = true;
        }

        // the ring; its length has a mark when it is not in one piece, which no disk of usual size needs
        var (ringStart, ringLength) = ((long)Math.Min(first.UInt64(112), long.MaxValue), first.UInt32(104));
        var states = new List<State>();
        for (long block = 0; block < Math.Min(ringLength & 0x7FFFFFFF, MaximumRing); block++)
        {
            if (ringLength >> 31 == 0 && TryRead(ringStart + block) is { } data && new Fields(data) is var super && super.UInt32(32) == Magic)
            {
                states.Add(new State(super.UInt64(16), super));
            }
        }

        if (TryRead(0) is { } own)
        {
            states.Add(new State(new Fields(own).UInt64(16), new Fields(own)));
        }

        States = [.. states.OrderByDescending(state => state.Number).DistinctBy(state => state.Number)];
        if (States.Count == 0)
        {
            throw new IOException("No state of the container can be read.");
        }
    }

    public IBlockSource Source { get; }

    public int BlockSize { get; }

    /// <summary>One container over a fast and a slow disk.</summary>
    public bool IsFusion { get; }

    /// <summary>The newest first.</summary>
    public IReadOnlyList<State> States { get; }

    /// <summary>A block of metadata, when it is whole.</summary>
    /// <exception cref="IOException">It cannot be read, or its checksum is wrong.</exception>
    public byte[] Read(long block, int blocks = 1)
    {
        if (blocks == 1 && _cache.Find(block) is { } known)
        {
            return known;
        }

        if (block < 0 || block > Source.Length / BlockSize || blocks is < 1 or > 256)
        {
            throw new IOException("A block of the container is damaged.");
        }

        var data = Source.ReadExactly(block * BlockSize, blocks * BlockSize);
        if (!IsWhole(data))
        {
            throw new IOException("A block of the container is damaged.");
        }

        if (blocks == 1)
        {
            _cache.Keep(block, data);
        }

        return data;
    }

    public byte[]? TryRead(long block)
    {
        try
        {
            return Read(block);
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }
    }

    /// <summary>The checksum of Fletcher over everything behind it.</summary>
    internal static bool IsWhole(ReadOnlySpan<byte> data)
    {
        const ulong Modulus = 0xFFFFFFFF;
        ulong first = 0, second = 0;
        var words = MemoryMarshal.Cast<byte, uint>(data[8..]);
        for (var index = 0; index < words.Length;)
        {
            for (var end = Math.Min(words.Length, index + 1024); index < end; index++)
            {
                first += words[index];
                second += first;
            }

            first %= Modulus;
            second %= Modulus;
        }

        var low = Modulus - (first + second) % Modulus;
        var high = Modulus - (first + low) % Modulus;
        return MemoryMarshal.Read<ulong>(data) == (high << 32 | low);
    }

    // ---- Numbers of blocks -----------------------------------------------------------------------------------------------------------------

    /// <summary>The place of a block that is known by a number, as it was at a state; null when there is none.</summary>
    public long? Find(ulong map, ulong number, ulong state)
    {
        var tree = new ApfsNodes(this, (long)Math.Min(new Fields(Read((long)Math.Min(map, long.MaxValue))).UInt64(48), long.MaxValue), place => (long)Math.Min(place, long.MaxValue));
        long? found = null;
        foreach (var (key, value) in tree.Range(key => key.UInt64(0) != number ? key.UInt64(0).CompareTo(number) : key.UInt64(8) > state ? 1 : 0))
        {
            found = (value.UInt32(0) & 1) != 0 ? null : (long)Math.Min(value.UInt64(8), long.MaxValue); // a mark says it was deleted
        }

        return found;
    }

    /// <summary>The superblock of a volume at a state.</summary>
    public Fields ReadVolume(State state, ulong number)
    {
        var super = new Fields(Read(Find(state.Map, number, state.Number) ?? throw new IOException("The volume is not known any more.")));
        return super.UInt32(32) == ApfsTree.Magic ? super : throw new IOException("The superblock of the volume is damaged.");
    }

    // ---- What is in use ------------------------------------------------------------------------------------------------------------------------

    /// <summary>Which blocks are in use; null when that cannot be read.</summary>
    public Func<long, bool>? ReadUsed()
    {
        try
        {
            var state = States[0];
            if (FindInMemory(state, state.Super.UInt64(152)) is not { } place)
            {
                return null;
            }

            var space = new Fields(Read(place.Block, place.Blocks));
            var (perChunk, perList, perGroup) = (space.UInt32(36), space.UInt32(40), space.UInt32(44));
            var (lists, groups, start) = (space.UInt32(64), space.UInt32(68), (int)Math.Min(space.UInt32(80), int.MaxValue));
            if (perChunk == 0 || perList == 0 || perChunk > (uint)BlockSize * 8 || lists > 1 << 24)
            {
                return null;
            }

            var places = new List<ulong>();
            for (var index = 0; index < (groups > 0 ? groups : lists) && start + index * 8 < space.Length; index++)
            {
                places.Add(space.UInt64(start + index * 8));
            }

            if (groups > 0)
            {
                places = [.. places.SelectMany(group => new Fields(Read((long)group)) is var fields ? Enumerable.Range(0, (int)Math.Min(fields.UInt32(36), perGroup)).Select(index => fields.UInt64(40 + index * 8)) : [])];
            }

            // a chunk without a bitmap is free as a whole
            var maps = new Dictionary<long, long>();
            foreach (var list in places)
            {
                var fields = new Fields(Read((long)Math.Min(list, long.MaxValue)));
                for (var index = 0; index < Math.Min(fields.UInt32(36), perList); index++)
                {
                    var chunk = fields.At(40 + index * 32);
                    if (chunk.UInt64(24) != 0)
                    {
                        maps[(long)(chunk.UInt64(8) / perChunk)] = (long)Math.Min(chunk.UInt64(24), long.MaxValue);
                    }
                }
            }

            var freed = ReadFreed(state, space.UInt64(248));
            var kept = new BlockCache<long>(16 << 20);
            return block =>
            {
                if (freed.Contains(block))
                {
                    return false;
                }

                if (!maps.TryGetValue(block / perChunk, out var map))
                {
                    return false;
                }

                if (kept.Find(map) is not { } bits)
                {
                    bits = Source.ReadExactly(map * BlockSize, BlockSize);
                    kept.Keep(map, bits);
                }

                var within = block % perChunk;
                return (bits[within / 8] >> (int)(within % 8) & 1) != 0;
            };
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }
    }

    /// <summary>What was deleted last waits in a queue, and counts as in use until then.</summary>
    private HashSet<long> ReadFreed(State state, ulong number)
    {
        var freed = new HashSet<long>();
        if (number == 0 || FindInMemory(state, number) is not { } place)
        {
            return freed;
        }

        var tree = new ApfsNodes(this, place.Block, child => FindInMemory(state, child)?.Block);
        foreach (var (key, value) in tree.Range(_ => 0))
        {
            // without a value it is a single block
            for (long block = 0; block < (value.Length == 0 ? 1 : (long)Math.Min(value.UInt64(0), 1 << 24)) && freed.Count < 1 << 26; block++)
            {
                freed.Add((long)Math.Min(key.UInt64(8), long.MaxValue / 2) + block);
            }
        }

        return freed;
    }

    /// <summary>Some blocks live in memory while the container is in use; the ring says where each state has put them.</summary>
    private (long Block, int Blocks)? FindInMemory(State state, ulong number)
    {
        var first = new Fields(Source.ReadExactly(0, 4096));
        var (start, length) = ((long)first.UInt64(112), first.UInt32(104));
        for (long block = 0; block < Math.Min(length, MaximumRing); block++)
        {
            if (TryRead(start + block) is not { } data || new Fields(data) is var map && ((map.UInt32(24) & 0xFFFF) != KindMap || map.UInt64(16) != state.Number))
            {
                continue;
            }

            for (var index = 0; index < Math.Min(map.UInt32(36), 200); index++)
            {
                var entry = map.At(40 + index * 40);
                if (entry.UInt64(24) == number)
                {
                    return ((long)Math.Min(entry.UInt64(32), long.MaxValue), (int)Math.Clamp(entry.UInt32(8) / BlockSize, 1, 256));
                }
            }
        }

        return null;
    }
}

/// <summary>A B-tree of APFS.</summary>
/// <param name="resolve">The place of a node from the number its parent knows it by; null when it is not known.</param>
internal sealed class ApfsNodes(ApfsContainer container, long root, Func<ulong, long?> resolve)
{
    private const ushort FlagRoot = 1;
    private const ushort FlagLeaf = 2;
    private const ushort FlagFixed = 4;
    private const int HeadSize = 56;
    private const int TailSize = 40;
    private const int MaximumDepth = 16;

    /// <summary>A node that could not be read: what lies below it is missing.</summary>
    public bool IsDamaged { get; private set; }

    public long Root => root;

    /// <summary>The entries for which the comparison says 0: -1 is below, 1 above them. A damaged part does not hide the others.</summary>
    public IEnumerable<(Fields Key, Fields Value)> Range(Func<Fields, int> compare) => Range(root, compare, 0, null);

    /// <summary>All entries of the nodes that are not known yet; their places join the known ones.</summary>
    public IEnumerable<(Fields Key, Fields Value)> New(HashSet<long> known) => Range(root, _ => 0, 0, known);

    /// <summary>The places of all nodes.</summary>
    public HashSet<long> Places(CancellationToken cancellationToken)
    {
        var places = new HashSet<long>();
        var open = new Stack<(long Place, int Depth)>([(root, 0)]);
        while (open.TryPop(out var node))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Depth > MaximumDepth || !places.Add(node.Place) || container.TryRead(node.Place) is not { } data || new Fields(data).UInt16(34) == 0)
            {
                continue;
            }

            foreach (var (_, value) in Entries(new Fields(data)))
            {
                if (resolve(value.UInt64(0)) is { } child)
                {
                    open.Push((child, node.Depth + 1));
                }
            }
        }

        return places;
    }

    private IEnumerable<(Fields Key, Fields Value)> Range(long place, Func<Fields, int> compare, int depth, HashSet<long>? known)
    {
        if (depth > MaximumDepth || known?.Add(place) == false)
        {
            yield break;
        }

        Fields node;
        try
        {
            node = new Fields(container.Read(place));
        }
        catch (IOException exception) when (exception is not SourceLostException && depth > 0)
        {
            IsDamaged = true;
            yield break;
        }

        var entries = Entries(node);
        if ((node.UInt16(32) & FlagLeaf) != 0)
        {
            foreach (var entry in entries)
            {
                if (compare(entry.Key) == 0)
                {
                    yield return entry;
                }
            }

            yield break;
        }

        for (var index = 0; index < entries.Count; index++)
        {
            if (compare(entries[index].Key) > 0)
            {
                yield break;
            }

            if (index + 1 < entries.Count && compare(entries[index + 1].Key) < 0)
            {
                continue;
            }

            if (resolve(entries[index].Value.UInt64(0)) is not { } child)
            {
                IsDamaged = true;
                continue;
            }

            foreach (var entry in Range(child, compare, depth + 1, known))
            {
                yield return entry;
            }
        }
    }

    /// <summary>The keys count from behind the table of contents, the values back from the end.</summary>
    internal static List<(Fields Key, Fields Value)> Entries(Fields node)
    {
        var (flags, count) = (node.UInt16(32), node.UInt32(36));
        var table = HeadSize + node.UInt16(40);
        var keys = table + node.UInt16(42);
        var isFixed = (flags & FlagFixed) != 0;
        var end = node.Length - ((flags & FlagRoot) != 0 ? TailSize : 0);
        var entries = new List<(Fields, Fields)>();
        for (var index = 0; index < Math.Min(count, node.Length / 4); index++)
        {
            var place = table + index * (isFixed ? 4 : 8);
            if (place + (isFixed ? 4 : 8) > node.Length)
            {
                break;
            }

            int key = node.UInt16(place), value = node.UInt16(place + (isFixed ? 2 : 4));
            entries.Add((node.At(keys + key), value == 0xFFFF || value > end ? default : node.At(end - value)));
        }

        return entries;
    }
}
