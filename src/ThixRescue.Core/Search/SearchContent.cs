using System.Buffers.Binary;
using System.Text;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Search;

/// <summary>
/// The places a search reads, one behind the other as if nothing lay between them: the free space of a file system, or everything. A file that was written around others is in one piece
/// there.
/// </summary>
internal sealed class SearchSpace : IBlockSource
{
    private readonly IBlockSource _source;
    private readonly List<(long Start, long Length)> _ranges;
    private readonly long[] _ends;

    /// <param name="ranges">In their order, without overlaps.</param>
    public SearchSpace(IBlockSource source, IEnumerable<(long Start, long Length)> ranges)
    {
        _source = source;
        _ranges = [];
        foreach (var (start, length) in ranges.Where(range => range.Length > 0))
        {
            if (_ranges.Count > 0 && _ranges[^1] is var last && last.Start + last.Length == start)
            {
                _ranges[^1] = (last.Start, last.Length + length);
            }
            else
            {
                _ranges.Add((start, length));
            }
        }

        _ends = new long[_ranges.Count];
        for (var index = 0; index < _ends.Length; index++)
        {
            _ends[index] = Length += _ranges[index].Length;
        }
    }

    public long Length { get; }

    public int SectorSize => _source.SectorSize;

    /// <summary>The place on the source.</summary>
    public long ToSource(long position)
    {
        var range = RangeOf(position);
        return range >= _ends.Length ? _source.Length : _ranges[range].Start + position - (_ends[range] - _ranges[range].Length);
    }

    /// <summary>The place here of one on the source; -1 when it is left out.</summary>
    public long ToSpace(long place)
    {
        var range = IndexFrom(place);
        return range < _ranges.Count && _ranges[range].Start <= place ? _ends[range] - _ranges[range].Length + place - _ranges[range].Start : -1;
    }

    /// <summary>Where a part lies on the source.</summary>
    public List<(long Start, long Length)> RunsOf(long position, long length)
    {
        var runs = new List<(long, long)>();
        for (var range = RangeOf(position); range < _ends.Length && length > 0; range++)
        {
            var count = Math.Min(length, _ends[range] - position);
            runs.Add((_ranges[range].Start + position - (_ends[range] - _ranges[range].Length), count));
            position += count;
            length -= count;
        }

        return runs;
    }

    /// <summary>How many bytes of a part of the source belong to this space.</summary>
    public long OverlapWith(long start, long length)
    {
        long found = 0;
        for (var range = IndexFrom(start); range < _ranges.Count && _ranges[range].Start < start + length; range++)
        {
            found += Math.Min(start + length, _ranges[range].Start + _ranges[range].Length) - Math.Max(start, _ranges[range].Start);
        }

        return found;
    }

    /// <summary>The first range that ends behind a place on the source.</summary>
    private int IndexFrom(long place)
    {
        var (low, high) = (0, _ranges.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            (low, high) = _ranges[middle].Start + _ranges[middle].Length <= place ? (middle + 1, high) : (low, middle);
        }

        return low;
    }

    private int RangeOf(long position)
    {
        var range = Array.BinarySearch(_ends, position + 1);
        return range < 0 ? ~range : range;
    }

    public byte[] Read(long offset, int count)
    {
        if (offset < 0 || offset >= Length || count <= 0)
        {
            return [];
        }

        if (RunsOf(offset, Math.Min(count, Length - offset)) is [var only])
        {
            return _source.Read(only.Start, (int)only.Length);
        }

        var data = new byte[Math.Min(count, Length - offset)];
        var done = 0;
        foreach (var (start, length) in RunsOf(offset, data.Length))
        {
            _source.ReadExactly(start, (int)length).CopyTo(data, done);
            done += (int)length;
        }

        return data;
    }
}

/// <summary>
/// Reads a source in large blocks and keeps the last ones: the search goes through it once, and every find is followed to its end from there. The next blocks are read ahead. What cannot be
/// read is zeros.
/// </summary>
internal sealed class SearchContent(IBlockSource source)
{
    public const int BlockSize = 2 * 1024 * 1024;

    private const int KeptBlocks = 40;
    private const int BlocksAhead = 4;
    private const int SmallPart = 64 * 1024;
    private const int SmallestPart = 4096;

    private readonly Dictionary<long, Task<byte[]>> _blocks = [];
    private readonly Queue<long> _order = new();
    private long _unreadable;

    public long Length => source.Length;

    public long Unreadable => Interlocked.Read(ref _unreadable);

    /// <summary>The bytes from a place to the end of its block; empty at the end of the source.</summary>
    public ReadOnlySpan<byte> From(long position)
    {
        if (position < 0 || position >= source.Length)
        {
            return [];
        }

        return BlockOf(position / BlockSize).AsSpan((int)(position % BlockSize));
    }

    /// <summary>So many bytes, fewer at the end.</summary>
    public byte[] Read(long position, int count)
    {
        var data = new byte[(int)Math.Clamp(source.Length - position, 0, count)];
        for (var done = 0; done < data.Length;)
        {
            var part = From(position + done);
            var length = Math.Min(part.Length, data.Length - done);
            part[..length].CopyTo(data.AsSpan(done));
            done += length;
        }

        return data;
    }

    public Fields Fields(long position, int count, bool isBigEndian = false) => new(Read(position, count), isBigEndian);

    public uint UInt32(long position, bool isBigEndian = false) => Fields(position, 4, isBigEndian).UInt32(0);

    public string Text(long position, int count) => Encoding.Latin1.GetString(Read(position, count));

    public bool HasAt(long position, ReadOnlySpan<byte> signature)
    {
        var part = From(position);
        return part.Length >= signature.Length ? part.StartsWith(signature) : Read(position, signature.Length).AsSpan().SequenceEqual(signature);
    }

    /// <summary>The next place of some bytes, -1 when they do not come before the limit.</summary>
    public long Find(long position, long limit, ReadOnlySpan<byte> bytes)
    {
        limit = Math.Min(limit, source.Length);
        while (position < limit)
        {
            var part = From(position);
            var found = part.IndexOf(bytes);
            if (found >= 0)
            {
                return position + found < limit ? position + found : -1;
            }

            // it may lie across the end of the block
            var tail = Math.Min(bytes.Length - 1, part.Length);
            var edge = Read(position + part.Length - tail, tail + bytes.Length - 1);
            found = edge.AsSpan().IndexOf(bytes);
            if (found >= 0)
            {
                return position + part.Length - tail + found < limit ? position + part.Length - tail + found : -1;
            }

            position += part.Length;
        }

        return -1;
    }

    /// <summary>The search will come here next.</summary>
    public void ReadAhead(long position)
    {
        for (var block = position / BlockSize; block < position / BlockSize + BlocksAhead && block * BlockSize < source.Length; block++)
        {
            Start(block);
        }
    }

    private byte[] BlockOf(long number) => Start(number).GetAwaiter().GetResult();

    private Task<byte[]> Start(long number)
    {
        if (_blocks.TryGetValue(number, out var known))
        {
            return known;
        }

        // one after the other: a disk does not get faster when it is asked for several places at once
        var before = _last;
        _last = Task.Run(async () =>
        {
            try
            {
                await before;
            }
            catch (IOException)
            {
                // said to the one who asked for it
            }

            return Load(number * BlockSize, (int)Math.Min(BlockSize, source.Length - number * BlockSize));
        });
        if (_order.Count >= KeptBlocks)
        {
            _blocks.Remove(_order.Dequeue());
        }

        _order.Enqueue(number);
        return _blocks[number] = _last;
    }

    private Task<byte[]> _last = Task.FromResult<byte[]>([]);

    private byte[] Load(long position, int count)
    {
        try
        {
            var data = source.Read(position, count);
            if (data.Length == count)
            {
                return data;
            }

            Array.Resize(ref data, count);
            return data;
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            if (count <= SmallestPart)
            {
                Interlocked.Add(ref _unreadable, count);
                return new byte[count];
            }
        }

        // around a defect in smaller parts
        var result = new byte[count];
        var size = count > SmallPart ? SmallPart : SmallestPart;
        for (var done = 0; done < count; done += size)
        {
            Load(position + done, Math.Min(size, count - done)).CopyTo(result, done);
        }

        return result;
    }
}

/// <summary>Whole numbers in the order of a bytes, for formats that mix both.</summary>
internal static class Numbers
{
    public static int BigInt24(ReadOnlySpan<byte> bytes) => bytes[0] << 16 | bytes[1] << 8 | bytes[2];

    public static ushort BigUInt16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16BigEndian(bytes);
}
