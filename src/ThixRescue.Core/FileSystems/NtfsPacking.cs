using System.Buffers.Binary;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// Files NTFS has packed: units of 16 clusters. One that takes all its clusters is not packed, one that takes none is empty, the others are packed in pieces of 4 KiB (LZNT1).
/// </summary>
internal sealed class NtfsCompression
{
    private const int Piece = 4096;

    private readonly IBlockSource _source;
    private readonly IReadOnlyList<(long Start, long Length)> _runs;
    private readonly long[] _ends;
    private readonly int _unit;
    private (long Number, byte[] Data)? _last;

    public NtfsCompression(IBlockSource source, IReadOnlyList<(long Start, long Length)> runs, int cluster)
    {
        (_source, _runs, _ends, _unit) = (source, runs, new long[runs.Count], cluster * 16);
        long length = 0;
        for (var index = 0; index < _ends.Length; index++)
        {
            _ends[index] = length += runs[index].Length;
        }
    }

    /// <param name="valid">Behind this nothing was ever written.</param>
    public ContentStream.Reader ReaderOf(long valid) => (offset, buffer) =>
    {
        for (var done = 0; done < buffer.Length;)
        {
            var position = offset + done;
            if (position >= valid)
            {
                buffer[done..].Clear();
                return;
            }

            var (number, within) = Math.DivRem(position, _unit);
            if (_last is not { } unit || unit.Number != number)
            {
                _last = unit = (number, ReadUnit(number));
            }

            var count = (int)Math.Min(Math.Min(_unit - within, buffer.Length - done), valid - position);
            unit.Data.AsSpan((int)within, count).CopyTo(buffer[done..]);
            done += count;
        }
    };

    private byte[] ReadUnit(long number)
    {
        // the clusters of the unit that are there; a hole ends the packed data
        var packed = new MemoryStream();
        var (position, end) = (number * _unit, (number + 1) * _unit);
        var index = Array.BinarySearch(_ends, position + 1);
        index = index < 0 ? ~index : index;
        if (index >= _ends.Length)
        {
            throw new IOException("This part of the file is not known any more.");
        }

        for (; index < _ends.Length && position < end; index++)
        {
            var (start, length) = _runs[index];
            var count = (int)(Math.Min(end, _ends[index]) - position);
            if (start >= 0)
            {
                packed.Write(_source.ReadExactly(start + position - (_ends[index] - length), count));
            }

            position += count;
        }

        var data = packed.ToArray();
        return data.Length == 0 ? new byte[_unit] : data.Length == _unit ? data : Unpack(data, _unit);
    }

    internal static byte[] Unpack(byte[] packed, int size)
    {
        var result = new byte[size];
        var (read, written) = (0, 0);
        while (read + 2 <= packed.Length && written < size)
        {
            var header = BinaryPrimitives.ReadUInt16LittleEndian(packed.AsSpan(read));
            if (header == 0)
            {
                break;
            }

            var length = (header & 0xFFF) + 1;
            read += 2;
            if (read + length > packed.Length)
            {
                throw Damaged();
            }

            var target = result.AsSpan(written, Math.Min(Piece, size - written));
            if ((header & 0x8000) == 0)
            {
                packed.AsSpan(read, Math.Min(length, target.Length)).CopyTo(target);
            }
            else
            {
                UnpackPiece(packed.AsSpan(read, length), target);
            }

            read += length;
            written += target.Length;
        }

        return result;
    }

    private static void UnpackPiece(ReadOnlySpan<byte> packed, Span<byte> target)
    {
        var (read, written) = (0, 0);
        while (read < packed.Length && written < target.Length)
        {
            int flags = packed[read++];
            for (var bit = 0; bit < 8 && read < packed.Length && written < target.Length; bit++)
            {
                if ((flags >> bit & 1) == 0)
                {
                    target[written++] = packed[read++];
                    continue;
                }

                if (read + 2 > packed.Length || written == 0)
                {
                    throw Damaged();
                }

                // the further into the piece, the more bits tell the distance and the fewer the length
                var token = BinaryPrimitives.ReadUInt16LittleEndian(packed[read..]);
                read += 2;
                var bits = 4;
                while (1 << bits < written)
                {
                    bits++;
                }

                var distance = (token >> (16 - bits)) + 1;
                var length = (token & (0xFFFF >> bits)) + 3;
                if (distance > written)
                {
                    throw Damaged();
                }

                for (; length > 0 && written < target.Length; length--, written++)
                {
                    target[written] = target[written - distance];
                }
            }
        }
    }

    private static IOException Damaged() => new("The packed content is damaged.");
}

/// <summary>
/// Files Windows itself has packed ("CompactOS", "compact /exe"): chunks of a fixed size, each packed alone (XPRESS or LZX), behind a table of where they end. They lie in a stream of
/// their own, the ordinary content is empty.
/// </summary>
internal sealed class SystemPacked(Stream packed, uint algorithm, long size)
{
    private const uint Lzx = 1;
    private const int LzxWindowBits = 15;

    private readonly int _chunk = algorithm switch { 0 => 4096, Lzx => 32768, 2 => 8192, 3 => 16384, _ => throw new IOException("The file is packed in a way that is not known here.") };
    private (long Number, byte[] Data)? _last;

    public Stream Open() => new ContentStream(size, (offset, buffer) =>
    {
        for (var done = 0; done < buffer.Length;)
        {
            var (number, within) = Math.DivRem(offset + done, _chunk);
            if (_last is not { } chunk || chunk.Number != number)
            {
                _last = chunk = (number, ReadChunk(number));
            }

            var count = (int)Math.Min(_chunk - within, buffer.Length - done);
            chunk.Data.AsSpan((int)within, count).CopyTo(buffer[done..]);
            done += count;
        }
    });

    private byte[] ReadChunk(long number)
    {
        var chunks = (size + _chunk - 1) / _chunk;
        var width = size > uint.MaxValue ? 8 : 4;
        var table = (chunks - 1) * width;
        var start = number == 0 ? 0 : ReadEnd(number - 1, width);
        var end = number == chunks - 1 ? packed.Length - table : ReadEnd(number, width);
        var length = (int)Math.Min(_chunk, size - number * _chunk);
        if (start < 0 || end <= start || end - start > length || table + end > packed.Length)
        {
            throw Damaged();
        }

        var content = new byte[end - start];
        packed.Position = table + start;
        packed.ReadExactly(content);
        var data = new byte[_chunk];
        if (content.Length == length)
        {
            content.CopyTo(data, 0); // it did not get smaller
        }
        else if (!Unpack(content, data.AsSpan(0, length)))
        {
            throw Damaged();
        }

        return data;
    }

    private long ReadEnd(long number, int width)
    {
        Span<byte> value = stackalloc byte[8];
        value.Clear();
        packed.Position = number * width;
        packed.ReadExactly(value[..width]);
        return BinaryPrimitives.ReadInt64LittleEndian(value);
    }

    private bool Unpack(byte[] content, Span<byte> target)
    {
        try
        {
            int written;
            if (algorithm == Lzx)
            {
                using var lzx = new DiscUtils.Compression.Lzx(LzxWindowBits);
                return lzx.TryDecompress(content, target, out _, out written) && written == target.Length;
            }

            return DiscUtils.Compression.XpressHuffman.TryDecompress(content, target, out _, out written) && written == target.Length;
        }
        catch (Exception exception) when (exception is not (IOException or OutOfMemoryException))
        {
            return false;
        }
    }

    private static IOException Damaged() => new("The packed content is damaged.");
}
