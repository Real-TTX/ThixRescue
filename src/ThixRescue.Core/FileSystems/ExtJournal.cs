using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// The journal of ext3 and ext4 after a crash: the transactions that were finished hold newer versions of blocks than their places on the disk. Only where they are
/// is kept; they are read when the block is needed. Big endian, and every block of the journal's own begins with its magic number.
/// </summary>
internal sealed class ExtJournal : IExtOverlay
{
    private const uint Magic = 0xC03B3998;

    private const uint TypeDescriptor = 1;
    private const uint TypeCommit = 2;
    private const uint TypeRevoke = 5;

    private const uint Feature64Bit = 0x2;
    private const uint FeatureChecksum2 = 0x8;
    private const uint FeatureChecksum3 = 0x10;
    private const uint FeatureFastCommit = 0x20;

    /// <summary>The entry of a block in a descriptor: the block it is a version of.</summary>
    internal readonly record struct Tag(long Target, bool IsEscaped, uint Checksum);

    private const uint TagEscaped = 1;
    private const uint TagSameId = 2;
    private const uint TagLast = 8;

    private readonly Dictionary<long, (long Block, bool IsEscaped)> _newer = [];
    private readonly Func<long, byte[]> _readBlock;

    private ExtJournal(Func<long, byte[]> readBlock) => _readBlock = readBlock;

    public int Count => _newer.Count;

    /// <param name="locate">The block of the file system that holds a block of the journal.</param>
    /// <param name="readBlock">Reads a block of the file system.</param>
    public static ExtJournal? Read(Func<long, long> locate, Func<long, byte[]> readBlock, long blocks, int blockSize)
    {
        var super = new Fields(readBlock(locate(0)), isBigEndian: true);
        if (super.UInt32(0) != Magic || super.UInt32(12) != blockSize || super.UInt32(28) == 0)
        {
            return null; // not there, or nothing is left to do
        }

        var features = super.UInt32(4) == 4 ? super.UInt32(40) : 0;
        var end = EndOf(super, blocks);
        long first = super.UInt32(20);
        if (first <= 0 || first >= end)
        {
            return null;
        }

        var journal = new ExtJournal(readBlock);
        var revoked = new Dictionary<long, uint>();
        var transactions = new List<(uint Sequence, List<(long Target, long Source, bool IsEscaped)> Blocks)>();
        var position = (long)super.UInt32(28);
        var sequence = super.UInt32(24);
        var current = new List<(long, long, bool)>();
        var currentRevoked = new List<long>();

        long Next()
        {
            var block = locate(position);
            position = position + 1 >= end ? first : position + 1;
            return block;
        }

        try
        {
            for (long steps = 0; steps < end; steps++)
            {
                var block = new Fields(readBlock(Next()), isBigEndian: true);
                if (block.UInt32(0) != Magic || block.UInt32(8) != sequence)
                {
                    break; // the last transaction that was finished lies behind us
                }

                switch (block.UInt32(4))
                {
                    case TypeDescriptor:
                        foreach (var tag in ReadTags(block, features, blockSize))
                        {
                            current.Add((tag.Target, Next(), tag.IsEscaped));
                            steps++;
                        }

                        break;
                    case TypeRevoke:
                        currentRevoked.AddRange(ReadRevoked(block, features, blockSize));
                        break;
                    case TypeCommit:
                        transactions.Add((sequence, current));
                        foreach (var target in currentRevoked)
                        {
                            revoked[target] = sequence;
                        }

                        (current, currentRevoked) = ([], []);
                        sequence++;
                        break;
                }
            }
        }
        catch (IOException)
        {
            // a defect in the journal: what was read up to there counts
        }

        foreach (var (number, list) in transactions)
        {
            foreach (var (target, source, isEscaped) in list)
            {
                // a block that was given free later must not come back: something else may lie there now
                if (!revoked.TryGetValue(target, out var until) || number > until)
                {
                    journal._newer[target] = (source, isEscaped);
                }
                else
                {
                    journal._newer.Remove(target);
                }
            }
        }

        return journal;
    }

    /// <summary>Puts the newer version of a block in place of the one that was read.</summary>
    public void Replace(long block, Span<byte> data)
    {
        if (!_newer.TryGetValue(block, out var newer))
        {
            return;
        }

        _readBlock(newer.Block).AsSpan(0, data.Length).CopyTo(data);
        if (newer.IsEscaped)
        {
            // the block itself began with the magic number of the journal
            data[0] = 0xC0;
            data[1] = 0x3B;
            data[2] = 0x39;
            data[3] = 0x98;
        }
    }

    /// <summary>Where the transactions end: the last blocks may be kept for fast commits.</summary>
    internal static long EndOf(Fields super, long blocks)
    {
        var features = super.UInt32(4) == 4 ? super.UInt32(40) : 0;
        var end = Math.Min(blocks, super.UInt32(16));
        return (features & FeatureFastCommit) == 0 ? end : end - (super.UInt32(84) is var fast and > 0 ? fast : 256);
    }

    internal static IEnumerable<Tag> ReadTags(Fields block, uint features, int blockSize)
    {
        var isVersion3 = (features & FeatureChecksum3) != 0;
        var is64Bit = (features & Feature64Bit) != 0;
        var size = isVersion3 ? 16 : 8 + ((features & FeatureChecksum2) != 0 ? 2 : 0) + (is64Bit ? 4 : 0);
        var end = blockSize - ((features & (FeatureChecksum2 | FeatureChecksum3)) != 0 ? 4 : 0);
        for (var position = 12; position + size <= end;)
        {
            var flags = isVersion3 ? block.UInt32(position + 4) : block.UInt16(position + 6);
            yield return new Tag(block.UInt32(position) | (is64Bit ? (long)block.UInt32(position + 8) << 32 : 0), (flags & TagEscaped) != 0, isVersion3 ? block.UInt32(position + 12) : 0);
            if ((flags & TagLast) != 0)
            {
                yield break;
            }

            position += size + ((flags & TagSameId) != 0 ? 0 : 16);
        }
    }

    private static IEnumerable<long> ReadRevoked(Fields block, uint features, int blockSize)
    {
        var size = (features & Feature64Bit) != 0 ? 8 : 4;
        var end = Math.Min(block.UInt32(12), (uint)blockSize);
        for (var position = 16; position + size <= end; position += size)
        {
            yield return size == 8 ? (long)block.UInt64(position) : block.UInt32(position);
        }
    }
}
