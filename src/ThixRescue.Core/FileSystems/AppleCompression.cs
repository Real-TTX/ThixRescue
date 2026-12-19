using System.Buffers.Binary;
using System.Numerics;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// Files macOS has packed: the content lies in an attribute, or in blocks of 64 KiB in the resource fork, packed with zlib, LZVN or LZFSE. A block that does not get smaller stays as it is.
/// </summary>
internal sealed class ApplePacked
{
    public const string Attribute = "com.apple.decmpfs";
    public const string ResourceFork = "com.apple.ResourceFork";

    private const int BlockSize = 65536;
    private const uint Magic = 0x636D7066;
    private const int HeadSize = 16;
    private const int MaximumBlocks = 1 << 26;

    private readonly uint _kind;
    private readonly byte[] _inside;
    private readonly Stream? _fork;
    private readonly List<(long Start, int Length)> _blocks = [];
    private readonly object _gate = new();
    private long _known = -1;
    private byte[] _content = [];

    /// <param name="attribute">The attribute that says how the file is packed.</param>
    /// <param name="fork">The resource fork; null when there is none.</param>
    public ApplePacked(byte[] attribute, Stream? fork)
    {
        var head = new Fields(attribute);
        if (head.UInt32(0) != Magic)
        {
            throw new IOException("The description of the packed file is damaged.");
        }

        (_kind, Size) = (head.UInt32(4), (long)Math.Min(head.UInt64(8), 1UL << 60));
        _inside = attribute[HeadSize..];
        if (_kind is 4 or 8 or 12 or 10)
        {
            _fork = fork ?? throw new IOException("The packed content of the file is missing.");
            ReadTable();
        }
        else if (Size > BlockSize * 4)
        {
            throw new IOException("The description of the packed file is damaged.");
        }
    }

    /// <summary>The size of the file as a person knows it.</summary>
    public long Size { get; }

    public static long? SizeOf(byte[] attribute) => new Fields(attribute) is var head && head.UInt32(0) == Magic ? (long)Math.Min(head.UInt64(8), 1UL << 60) : null;

    public Stream Open() => new ContentStream(Size, Read);

    private void ReadTable()
    {
        var count = (Size + BlockSize - 1) / BlockSize;
        if (count > MaximumBlocks)
        {
            throw new IOException("The description of the packed file is damaged.");
        }

        if (_kind == 4)
        {
            // the fork has a head of its own; the table counts from the number of blocks
            var head = new Fields(ReadFork(0, 16), isBigEndian: true);
            var start = head.UInt32(0) + 4L;
            var stored = new Fields(ReadFork(start, 4)).UInt32(0);
            var table = new Fields(ReadFork(start + 4, (int)Math.Min(stored, count) * 8));
            for (var index = 0; index < Math.Min(stored, count); index++)
            {
                _blocks.Add((start + table.UInt32(index * 8), (int)Math.Min(table.UInt32(index * 8 + 4), 2 * BlockSize)));
            }

            return;
        }

        // the places of the blocks, one more than there are blocks
        var places = new Fields(ReadFork(0, (int)(count + 1) * 4));
        for (var index = 0; index < count; index++)
        {
            _blocks.Add((places.UInt32(index * 4), (int)Math.Clamp((long)places.UInt32(index * 4 + 4) - places.UInt32(index * 4), 0, 2 * BlockSize)));
        }
    }

    private byte[] ReadFork(long offset, int count)
    {
        var data = new byte[count];
        try
        {
            _fork!.Position = offset;
            _fork.ReadExactly(data);
        }
        catch (EndOfStreamException exception)
        {
            throw new IOException("The packed content of the file is damaged.", exception);
        }

        return data;
    }

    private void Read(long offset, Span<byte> buffer)
    {
        lock (_gate)
        {
            for (var done = 0; done < buffer.Length;)
            {
                var (number, within) = _fork is null ? (0, offset + done) : Math.DivRem(offset + done, BlockSize);
                if (number != _known)
                {
                    _known = -1;
                    _content = _fork is null ? Unpack(_inside, (int)Size)
                        : number < _blocks.Count ? Unpack(ReadFork(_blocks[(int)number].Start, _blocks[(int)number].Length), (int)Math.Min(BlockSize, Size - number * BlockSize)) : throw new IOException("The packed content of the file is damaged.");
                    _known = number;
                }

                var count = (int)Math.Min(_content.Length - within, buffer.Length - done);
                _content.AsSpan((int)within, count).CopyTo(buffer[done..]);
                done += count;
            }
        }
    }

    private byte[] Unpack(byte[] packed, int size)
    {
        try
        {
            return _kind switch
            {
                1 or 9 or 10 => Plain(0),
                3 or 4 => (packed[0] & 0x0F) == 0x0F ? Plain(1) : Compression.Zlib(packed, size),
                7 or 8 => packed[0] == 0x06 ? Plain(1) : Filled(result => Lzvn.Unpack(packed, result)),
                11 or 12 => packed[0] == 0xFF ? Plain(1) : Filled(result => Lzfse.Unpack(packed, result)),
                _ => throw new IOException("The file is packed in a way that is not known."),
            };
        }
        catch (Exception exception) when (exception is ArgumentException or IndexOutOfRangeException or InvalidDataException)
        {
            throw new IOException("The packed content is damaged.", exception);
        }

        byte[] Plain(int start) => packed.AsSpan(start, size).ToArray();

        byte[] Filled(Func<byte[], int> unpack)
        {
            var result = new byte[size];
            return unpack(result) == size ? result : throw new IOException("The packed content is damaged.");
        }
    }
}

/// <summary>LZVN: literals and copies, the length and distance in one to three bytes.</summary>
internal static class Lzvn
{
    /// <returns>The bytes written. The output may be longer than what was packed, never shorter.</returns>
    public static int Unpack(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var (read, written, distance) = (0, 0, 0);
        while (read < input.Length && written < output.Length)
        {
            int code = input[read];
            int literals, length;
            switch (code)
            {
                case 0x06:
                    return written;
                case 0x0E or 0x16:
                    read++;
                    continue;
                case >= 0xF0:
                    (literals, length) = (0, code == 0xF0 ? input[read + 1] + 16 : code & 15);
                    read += code == 0xF0 ? 2 : 1;
                    break;
                case >= 0xE0:
                    (literals, length) = (code == 0xE0 ? input[read + 1] + 16 : code & 15, 0);
                    read += code == 0xE0 ? 2 : 1;
                    break;
                case >= 0xD0 or (>= 0x70 and < 0x80):
                    throw new IOException("The packed content is damaged.");
                case >= 0xA0 and < 0xC0:
                    var pair = input[read + 1] | input[read + 2] << 8;
                    (literals, length, distance) = (code >> 3 & 3, ((code & 7) << 2 | pair & 3) + 3, pair >> 2);
                    read += 3;
                    break;
                default:
                    (literals, length) = (code >> 6, (code >> 3 & 7) + 3);
                    switch (code & 7)
                    {
                        case 7:
                            distance = input[read + 1] | input[read + 2] << 8;
                            read += 3;
                            break;
                        case 6 when code < 0x40:
                            throw new IOException("The packed content is damaged.");
                        case 6:
                            read++; // the distance of the copy before
                            break;
                        default:
                            distance = (code & 7) << 8 | input[read + 1];
                            read += 2;
                            break;
                    }

                    break;
            }

            literals = Math.Min(literals, output.Length - written);
            input.Slice(read, literals).CopyTo(output[written..]);
            read += literals;
            written += literals;
            if (length > 0)
            {
                ZfsPacking.Copy(output, ref written, distance, Math.Min(length, output.Length - written));
            }
        }

        return written;
    }
}

/// <summary>LZFSE: blocks whose literals, lengths and distances are packed with finite state entropy, or with LZVN when they are short.</summary>
internal static class Lzfse
{
    private const uint Plain = 0x2D787662;
    private const uint Packed = 0x32787662;
    private const uint Short = 0x6E787662;
    private const uint End = 0x24787662;

    private const int LengthSymbols = 20;
    private const int DistanceSymbols = 64;
    private const int LiteralSymbols = 256;

    private static readonly (int[] Bits, int[] Base) Literals = Steps([.. Enumerable.Repeat(0, 16), 2, 3, 5, 8]);
    private static readonly (int[] Bits, int[] Base) Matches = Steps([.. Enumerable.Repeat(0, 16), 3, 5, 8, 11]);
    private static readonly (int[] Bits, int[] Base) Distances = Steps([.. Enumerable.Range(0, DistanceSymbols).Select(symbol => symbol / 4)]);

    private static readonly byte[] FrequencyBits = [2, 3, 2, 5, 2, 3, 2, 8, 2, 3, 2, 5, 2, 3, 2, 14, 2, 3, 2, 5, 2, 3, 2, 8, 2, 3, 2, 5, 2, 3, 2, 14];
    private static readonly sbyte[] FrequencyValues = [0, 2, 1, 4, 0, 3, 1, -1, 0, 2, 1, 5, 0, 3, 1, -1, 0, 2, 1, 6, 0, 3, 1, -1, 0, 2, 1, 7, 0, 3, 1, -1];

    /// <summary>What a state stands for: the bits to read for the next one, those that belong to the value, and the number the value begins with.</summary>
    private readonly record struct State(int Bits, int ValueBits, int Next, int Value);

    private static (int[], int[]) Steps(int[] bits)
    {
        var start = new int[bits.Length];
        for (var symbol = 1; symbol < bits.Length; symbol++)
        {
            start[symbol] = start[symbol - 1] + (1 << bits[symbol - 1]);
        }

        return (bits, start);
    }

    public static int Unpack(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var (read, written) = (0, 0);
        while (read + 4 <= input.Length && written < output.Length)
        {
            var block = input[read..];
            var size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(block) == End ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(block[4..]), (uint)(output.Length - written));
            switch (BinaryPrimitives.ReadUInt32LittleEndian(block))
            {
                case End:
                    return written;
                case Plain:
                    block.Slice(8, size).CopyTo(output[written..]);
                    (read, written) = (read + 8 + size, written + size);
                    break;
                case Short:
                    var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(block[8..]);
                    if (Lzvn.Unpack(block.Slice(12, length), output.Slice(written, size)) != size)
                    {
                        throw new IOException("The packed content is damaged.");
                    }

                    (read, written) = (read + 12 + length, written + size);
                    break;
                case Packed:
                    read += UnpackBlock(block, output[..(written + size)], ref written);
                    break;
                default:
                    throw new IOException("The packed content is damaged.");
            }
        }

        return written;
    }

    /// <returns>The length of the block.</returns>
    private static int UnpackBlock(ReadOnlySpan<byte> block, Span<byte> output, ref int written)
    {
        var first = BinaryPrimitives.ReadUInt64LittleEndian(block[8..]);
        var second = BinaryPrimitives.ReadUInt64LittleEndian(block[16..]);
        var third = BinaryPrimitives.ReadUInt64LittleEndian(block[24..]);
        static int Part(ulong word, int start, int bits) => (int)(word >> start & (1UL << bits) - 1);
        var (literalCount, literalBytes, matches) = (Part(first, 0, 20), Part(first, 20, 20), Part(first, 40, 20));
        var matchBytes = Part(second, 40, 20);
        var head = Part(third, 0, 31);

        var frequencies = ReadFrequencies(block[32..head]);
        var literalTable = Table(1024, frequencies.AsSpan(2 * LengthSymbols + DistanceSymbols, LiteralSymbols), new int[LiteralSymbols], [.. Enumerable.Range(0, LiteralSymbols)]);
        var lengthTable = Table(64, frequencies.AsSpan(0, LengthSymbols), Literals.Bits, Literals.Base);
        var matchTable = Table(64, frequencies.AsSpan(LengthSymbols, LengthSymbols), Matches.Bits, Matches.Base);
        var distanceTable = Table(256, frequencies.AsSpan(2 * LengthSymbols, DistanceSymbols), Distances.Bits, Distances.Base);

        // both parts are read backwards from their end
        var bits = new BackwardBits(block.Slice(head, literalBytes), Part(first, 60, 3) - 7);
        var literals = new byte[literalCount];
        Span<int> states = [Part(second, 0, 10), Part(second, 10, 10), Part(second, 20, 10), Part(second, 30, 10)];
        for (var index = 0; index < literalCount; index++)
        {
            literals[index] = (byte)Next(literalTable, ref states[index & 3], ref bits);
        }

        bits = new BackwardBits(block.Slice(head + literalBytes, matchBytes), Part(second, 60, 3) - 7);
        var (lengthState, matchState, distanceState) = (Part(third, 32, 10), Part(third, 42, 10), Part(third, 52, 10));
        var (used, distance) = (0, 0);
        for (var index = 0; index < matches && written < output.Length; index++)
        {
            var length = Next(lengthTable, ref lengthState, ref bits);
            var match = Next(matchTable, ref matchState, ref bits);
            var next = Next(distanceTable, ref distanceState, ref bits);
            distance = next == 0 ? distance : next;
            length = Math.Min(length, output.Length - written);
            literals.AsSpan(used, length).CopyTo(output[written..]);
            used += length;
            written += length;
            if (match > 0)
            {
                ZfsPacking.Copy(output, ref written, distance, Math.Min(match, output.Length - written));
            }
        }

        return written == output.Length ? head + literalBytes + matchBytes : throw new IOException("The packed content is damaged.");
    }

    private static int[] ReadFrequencies(ReadOnlySpan<byte> packed)
    {
        var frequencies = new int[2 * LengthSymbols + DistanceSymbols + LiteralSymbols];
        ulong waiting = 0;
        var (count, read) = (0, 0);
        for (var index = 0; index < frequencies.Length; index++)
        {
            while (count <= 32 && read < packed.Length)
            {
                waiting |= (ulong)packed[read++] << count;
                count += 8;
            }

            var code = (int)(waiting & 31);
            var length = FrequencyBits[code];
            frequencies[index] = length switch { 8 => 8 + (int)(waiting >> 4 & 15), 14 => 24 + (int)(waiting >> 4 & 0x3FF), _ => FrequencyValues[code] };
            waiting >>= length;
            count -= length;
            if (count < 0)
            {
                throw new IOException("The packed content is damaged.");
            }
        }

        return frequencies;
    }

    private static State[] Table(int size, ReadOnlySpan<int> frequencies, int[] valueBits, int[] valueBase)
    {
        var table = new State[size];
        var place = 0;
        for (var symbol = 0; symbol < frequencies.Length; symbol++)
        {
            var frequency = frequencies[symbol];
            if (frequency == 0)
            {
                continue;
            }

            if (place + frequency > size)
            {
                throw new IOException("The packed content is damaged.");
            }

            var shift = BitOperations.LeadingZeroCount((uint)frequency) - BitOperations.LeadingZeroCount((uint)size);
            var wide = (2 * size >> shift) - frequency;
            for (var index = 0; index < frequency; index++)
            {
                table[place++] = index < wide ? new State(shift + valueBits[symbol], valueBits[symbol], (frequency + index << shift) - size, valueBase[symbol])
                    : new State(shift - 1 + valueBits[symbol], valueBits[symbol], index - wide << shift - 1, valueBase[symbol]);
            }
        }

        return table;
    }

    private static int Next(State[] table, ref int state, ref BackwardBits bits)
    {
        var entry = table[state];
        var read = bits.Read(entry.Bits);
        state = entry.Next + (read >> entry.ValueBits);
        return entry.Value + (read & (1 << entry.ValueBits) - 1);
    }

    /// <summary>Bits from the end of the data to its beginning.</summary>
    private ref struct BackwardBits(ReadOnlySpan<byte> data, int unused)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position = data.Length * 8 + unused;

        public int Read(int count)
        {
            _position -= count;
            if (_position < 0)
            {
                throw new IOException("The packed content is damaged.");
            }

            uint value = 0;
            var (first, within) = (_position >> 3, _position & 7);
            for (var index = 0; index < 4 && first + index < _data.Length; index++)
            {
                value |= (uint)_data[first + index] << (index * 8);
            }

            return (int)(value >> within & (1u << count) - 1);
        }
    }
}
