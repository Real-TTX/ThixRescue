using System.Buffers.Binary;
using System.Text;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.FileSystems;

/// <summary>An object of ZFS: a file, a folder, a list – its blocks in a tree of pointers, and a few bytes of its own (the bonus).</summary>
internal sealed class ZfsObject
{
    public const int SmallestSize = 512;

    private const int HeadSize = 64;
    private const byte FlagSpill = 4;

    private readonly ZfsPool _pool;
    private readonly Fields _fields;
    private readonly int _levels;
    private readonly int _pointers;
    private readonly int _indirectShift;
    private readonly ulong _lastBlock;

    /// <exception cref="IOException">The description makes no sense.</exception>
    public ZfsObject(ZfsPool pool, byte[] data, int offset)
    {
        _pool = pool;
        var fields = new Fields(data).At(offset);
        _fields = new Fields(fields.Slice(0, Math.Min((fields.UInt8(12) + 1) * SmallestSize, fields.Length)).ToArray());
        (Kind, _indirectShift, _levels, _pointers) = (fields.UInt8(0), fields.UInt8(1), fields.UInt8(2), fields.UInt8(3));
        (BlockSize, _lastBlock) = (fields.UInt16(8) * 512, fields.UInt64(16));
        if (Kind != 0 && (_pointers is 0 or > 3 || _levels is 0 or > 8 || _indirectShift is < 9 or > 24 || _lastBlock > (1UL << 56) / (ulong)Math.Max(512, BlockSize)))
        {
            throw new IOException("The description of an object is damaged.");
        }

        BonusKind = fields.UInt8(4);
        Bonus = _fields.At(HeadSize + _pointers * ZfsPointer.Size);
        BonusLength = Math.Min(fields.UInt16(10), Bonus.Length);
        Spill = (fields.UInt8(7) & FlagSpill) != 0 ? new ZfsPointer(_fields.At(_fields.Length - ZfsPointer.Size)) : null;
    }

    /// <summary>What it is; 0: the place is free.</summary>
    public byte Kind { get; }

    public int BlockSize { get; }

    public byte BonusKind { get; }

    public Fields Bonus { get; }

    public int BonusLength { get; }

    /// <summary>Attributes that did not fit into the bonus.</summary>
    public ZfsPointer? Spill { get; }

    /// <summary>The bytes all its blocks hold.</summary>
    public long Length => Kind == 0 ? 0 : ((long)_lastBlock + 1) * BlockSize;

    public long Blocks => Kind == 0 ? 0 : (long)_lastBlock + 1;

    /// <summary>A block; null for a hole.</summary>
    public byte[]? ReadBlock(long number)
    {
        if (number < 0 || number >= Blocks || BlockSize == 0)
        {
            return null;
        }

        var perBlock = _indirectShift - 7; // a pointer has 128 bytes
        var pointers = _fields.At(HeadSize);
        for (var level = _levels - 1; level >= 0; level--)
        {
            var index = level * perBlock > 52 ? 0 : number >> (level * perBlock);
            index = level == _levels - 1 ? index : index & (1L << perBlock) - 1;
            if (level == _levels - 1 && index >= _pointers)
            {
                throw new IOException("The description of an object is damaged.");
            }

            var pointer = new ZfsPointer(pointers.At((int)index * ZfsPointer.Size));
            if (pointer.IsHole)
            {
                return null;
            }

            if (pointer.IsProtected)
            {
                throw new IOException("The dataset is encrypted.");
            }

            var block = _pool.Read(pointer);
            if (level == 0)
            {
                return block.Length >= BlockSize ? block : throw new IOException("The description of an object is damaged.");
            }

            pointers = new Fields(block);
        }

        return null;
    }

    /// <summary>Fills a buffer; holes and what lies behind the last block are zeros.</summary>
    public void Read(long offset, Span<byte> buffer)
    {
        if (BlockSize == 0)
        {
            throw new IOException("The description of an object is damaged.");
        }

        // several blocks at once keep all disks busy; they are in the cache then
        var (first, last) = (offset / BlockSize, (offset + buffer.Length - 1) / BlockSize);
        if (last - first is > 0 and < 64)
        {
            Parallel.For(first, last + 1, number =>
            {
                try
                {
                    ReadBlock(number);
                }
                catch (IOException)
                {
                    // it fails again below, where the place is known
                }
            });
        }

        for (var done = 0; done < buffer.Length;)
        {
            var (number, within) = Math.DivRem(offset + done, BlockSize);
            var count = (int)Math.Min(BlockSize - within, buffer.Length - done);
            var target = buffer.Slice(done, count);
            if (ReadBlock(number) is { } block)
            {
                block.AsSpan((int)within, count).CopyTo(target);
            }
            else
            {
                target.Clear();
            }

            done += count;
        }
    }
}

/// <summary>A value of a list with names.</summary>
/// <param name="Width">The bytes of one number.</param>
internal sealed record ZfsValue(string Name, int Width, byte[] Data)
{
    public ulong Number => Data.Length >= 8 ? BinaryPrimitives.ReadUInt64BigEndian(Data) : 0;

    public ushort[] Shorts => [.. Data.Chunk(2).Where(pair => pair.Length == 2).Select(pair => BinaryPrimitives.ReadUInt16BigEndian(pair))];
}

/// <summary>A set of objects: the one of the pool itself, or a dataset. Object 0 is the list of all others.</summary>
internal sealed class ZfsObjects
{
    private const int HeadSize = 512 + 192 + 16;
    private const int KindPool = 1;
    private const int KindFiles = 2;
    private const int KindDisk = 3;
    private const int MaximumBlocks = 1 << 20;
    private const int MaximumValues = 10_000_000;

    private const ulong SmallList = 0x8000000000000003;
    private const ulong LeafMark = 0x8000000000000000;
    private const uint LeafMagic = 0x2AB1EAF;

    private readonly ZfsPool _pool;
    private readonly ZfsObject _list;

    public ZfsObjects(ZfsPool pool, ZfsPointer pointer)
    {
        _pool = pool;
        var head = pool.Read(pointer);
        _list = new ZfsObject(pool, head, 0);
        Kind = (int)Math.Min(new Fields(head).UInt64(HeadSize - 16), int.MaxValue);
        if (_list.Kind == 0 || Kind is 0 or > 5)
        {
            throw new IOException("The set of objects is damaged.");
        }
    }

    private int Kind { get; }

    public bool IsPool => Kind == KindPool;

    /// <summary>A file system; else the disk of a virtual machine.</summary>
    public bool IsFiles => Kind == KindFiles;

    public bool IsDisk => Kind == KindDisk;

    public ZfsObject Read(ulong number)
    {
        if (number == 0 || number >= (ulong)(_list.Length / ZfsObject.SmallestSize))
        {
            throw new IOException("There is no such object.");
        }

        var position = (long)number * ZfsObject.SmallestSize;
        var block = _list.ReadBlock(position / _list.BlockSize) ?? throw new IOException("There is no such object.");
        var found = new ZfsObject(_pool, block, (int)(position % _list.BlockSize));
        return found.Kind == 0 ? throw new IOException("There is no such object.") : found;
    }

    // ---- Lists with names -----------------------------------------------------------------------------------------------------------------

    /// <summary>The values of a list. What cannot be read of a large one is left out, unless it is everything.</summary>
    public IReadOnlyList<ZfsValue> ReadList(ulong number) => ReadList(Read(number));

    public static IReadOnlyList<ZfsValue> ReadList(ZfsObject list)
    {
        var first = list.ReadBlock(0) ?? throw new IOException("A list of the pool is damaged.");
        var values = new List<ZfsValue>();
        if (new Fields(first).UInt64(0) == SmallList)
        {
            for (var at = 64; at + 64 <= first.Length; at += 64)
            {
                var entry = new Fields(first).At(at);
                if (entry.UInt8(14) != 0)
                {
                    var value = new byte[8];
                    BinaryPrimitives.WriteUInt64BigEndian(value, entry.UInt64(0));
                    values.Add(new ZfsValue(NameOf(entry.Slice(14, 50)), 8, value));
                }
            }

            return values;
        }

        IOException? failure = null;
        for (long block = 1; block < Math.Min(list.Blocks, MaximumBlocks) && values.Count < MaximumValues; block++)
        {
            try
            {
                if (list.ReadBlock(block) is { } leaf && new Fields(leaf) is var fields && fields.UInt64(0) == LeafMark && fields.UInt32(24) == LeafMagic)
                {
                    ReadLeaf(fields, values);
                }
            }
            catch (IOException exception) when (exception is not Volumes.SourceLostException)
            {
                failure = exception;
            }
        }

        return values.Count == 0 && failure is not null ? throw failure : values;
    }

    /// <summary>A leaf: a table, then pieces of 24 bytes; an entry names the first piece of its name and of its value, each piece names the next.</summary>
    private static void ReadLeaf(Fields leaf, List<ZfsValue> values)
    {
        const int PieceSize = 24;
        const byte Entry = 252;
        var start = 48 + leaf.Length / 32 * 2;
        var count = (leaf.Length - start) / PieceSize;
        for (var piece = 0; piece < count; piece++)
        {
            var entry = leaf.At(start + piece * PieceSize);
            if (entry.UInt8(0) != Entry)
            {
                continue;
            }

            var name = Collect(entry.UInt16(4), entry.UInt16(6));
            var value = Collect(entry.UInt16(8), Math.Max((byte)1, entry.UInt8(1)) * entry.UInt16(10));
            if (name is { Length: > 0 } && value is not null)
            {
                values.Add(new ZfsValue(NameOf(name), entry.UInt8(1), value));
            }
        }

        byte[]? Collect(int piece, int length)
        {
            if (length > leaf.Length)
            {
                return null;
            }

            var data = new byte[length];
            for (var done = 0; done < length;)
            {
                var part = piece < count ? leaf.At(start + piece * PieceSize) : default;
                if (part.UInt8(0) != 251)
                {
                    return null;
                }

                var size = Math.Min(21, length - done);
                part.Slice(1, size).CopyTo(data.AsSpan(done));
                done += size;
                piece = part.UInt16(22);
            }

            return data;
        }
    }

    private static string NameOf(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
    }
}
