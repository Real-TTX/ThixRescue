using System.Buffers.Binary;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Volumes;

/// <summary>
/// A thin pool of the device mapper (LVM thin volumes and snapshots, newer QNAP): a tree per volume says where in the pool a block of it lies. The nodes are
/// 4 KiB blocks of the metadata: a header of 32 bytes, the keys, the values; the first tree leads from the number of a volume to its own one.
/// </summary>
internal sealed class ThinPool
{
    private const uint Magic = 27_022_010;
    private const int BlockSize = 4096;
    private const int HeaderSize = 32;
    private const int MaximumDepth = 12;
    private const int KeptNodes = 4096;

    private readonly object _gate = new();
    private readonly Dictionary<long, byte[]> _nodes = [];
    private readonly IBlockSource _metadata;
    private readonly IBlockSource _data;
    private readonly long _root;
    private readonly int _blockSize;

    private ThinPool(IBlockSource metadata, IBlockSource data, long root, int blockSize) => (_metadata, _data, _root, _blockSize) = (metadata, data, root, blockSize);

    /// <summary>The pool, or null when its superblock is not there.</summary>
    public static ThinPool? Open(IBlockSource metadata, IBlockSource data)
    {
        byte[] super;
        try
        {
            super = metadata.Read(0, BlockSize);
        }
        catch (IOException)
        {
            return null;
        }

        if (super.Length < BlockSize || U64(super, 32) != Magic)
        {
            return null;
        }

        var sectors = BinaryPrimitives.ReadUInt32LittleEndian(super.AsSpan(336));
        return sectors is >= 128 and <= 2_097_152 ? new ThinPool(metadata, data, (long)U64(super, 320), (int)sectors * 512) : null;
    }

    /// <summary>A thin volume; <paramref name="origin"/> shows through where nothing was written yet (an external origin).</summary>
    public IBlockSource? OpenDevice(ulong device, long length, IBlockSource? origin)
    {
        try
        {
            return Find(_root, device) is { } root ? new ThinVolume(this, (long)root, length, origin) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>The value of a key in a tree; null when it is not there.</summary>
    private ulong? Find(long root, ulong key)
    {
        var block = root;
        for (var depth = 0; depth < MaximumDepth; depth++)
        {
            var node = Node(block);
            var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(16));
            var maximum = (int)BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(20));
            if (count < 0 || maximum <= 0 || count > maximum || maximum > (BlockSize - HeaderSize) / 16)
            {
                throw new IOException("The metadata of the thin pool is damaged.");
            }

            var (low, high) = (-1, count); // the last key that is not larger
            while (high - low > 1)
            {
                var middle = (low + high) / 2;
                (low, high) = U64(node, HeaderSize + middle * 8) <= key ? (middle, high) : (low, middle);
            }

            if (low < 0)
            {
                return null;
            }

            var value = U64(node, HeaderSize + maximum * 8 + low * 8);
            if ((BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(4)) & 2) != 0) // a leaf
            {
                return U64(node, HeaderSize + low * 8) == key ? value : null;
            }

            block = (long)value;
        }

        throw new IOException("The metadata of the thin pool is damaged.");
    }

    private byte[] Node(long block)
    {
        lock (_gate)
        {
            if (_nodes.TryGetValue(block, out var known))
            {
                return known;
            }
        }

        var node = block <= 0 || block > _metadata.Length / BlockSize ? [] : _metadata.Read(block * BlockSize, BlockSize);
        if (node.Length < BlockSize || (long)U64(node, 8) != block)
        {
            throw new IOException("The metadata of the thin pool is damaged.");
        }

        lock (_gate)
        {
            if (_nodes.Count >= KeptNodes)
            {
                _nodes.Clear();
            }

            return _nodes[block] = node;
        }
    }

    private static ulong U64(byte[] data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset));

    private sealed class ThinVolume(ThinPool pool, long root, long length, IBlockSource? origin) : IBlockSource
    {
        public long Length => length;

        public int SectorSize => 512;

        public byte[] Read(long offset, int count)
        {
            if (offset < 0 || offset >= length || count <= 0)
            {
                return [];
            }

            var result = new byte[Math.Min(count, length - offset)];
            for (var done = 0; done < result.Length;)
            {
                var position = offset + done;
                var within = (int)(position % pool._blockSize);
                var size = Math.Min(pool._blockSize - within, result.Length - done);
                if (pool.Find(root, (ulong)(position / pool._blockSize)) is { } value)
                {
                    // the upper 40 bits are the block in the pool, the lower ones the time it was written
                    var data = pool._data.Read((long)(value >> 24) * pool._blockSize + within, size);
                    if (data.Length < size)
                    {
                        throw new IOException("The metadata of the thin pool is damaged.");
                    }

                    data.CopyTo(result, done);
                }
                else if (origin is not null && position < origin.Length)
                {
                    origin.Read(position, size).CopyTo(result, done);
                }

                done += size;
            }

            return result;
        }
    }
}
