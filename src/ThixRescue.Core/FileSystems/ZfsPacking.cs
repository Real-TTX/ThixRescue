using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ThixRescue.Core.FileSystems;

/// <summary>How ZFS packs its blocks, and the checksums it keeps of them. Damaged input ends in an <see cref="IOException"/>.</summary>
internal static class ZfsPacking
{
    private const int Off = 2;
    private const int Lzjb = 3;
    private const int Empty = 4;
    private const int FirstGzip = 5;
    private const int LastGzip = 13;
    private const int Zle = 14;
    private const int Lz4 = 15;
    private const int Zstd = 16;

    private const int SumFletcher2 = 6;
    private const int SumFletcher4 = 7;
    private const int SumSha256 = 8;
    private const int SumSha512 = 11;
    private const int SumSkein = 12;
    private const int SumBlake3 = 14;

    /// <param name="size">The length of the unpacked block.</param>
    public static byte[] Unpack(int kind, byte[] packed, int size)
    {
        try
        {
            switch (kind)
            {
                case Off:
                    return packed.Length == size ? packed : packed.AsSpan(0, size).ToArray();
                case Empty:
                    return new byte[size];
                case >= FirstGzip and <= LastGzip:
                    return Compression.Zlib(packed, size);
                case Zstd:
                    // the length, the level, then a frame whose magic number was left out
                    var length = BinaryPrimitives.ReadInt32BigEndian(packed);
                    return Compression.Zstd([0x28, 0xB5, 0x2F, 0xFD, .. packed.AsSpan(8, length)], size);
            }

            var result = new byte[size];
            var written = kind switch
            {
                Lzjb => ReadLzjb(packed, result),
                Zle => ReadZle(packed, result),
                Lz4 => ReadLz4(packed.AsSpan(4, BinaryPrimitives.ReadInt32BigEndian(packed)), result),
                _ => throw new IOException("The block is packed in a way that is not known."),
            };
            return written == size ? result : throw new IOException("The packed content is damaged.");
        }
        catch (Exception exception) when (exception is ArgumentException or IndexOutOfRangeException or InvalidDataException or ZstdSharp.ZstdException)
        {
            throw new IOException("The packed content is damaged.", exception);
        }
    }

    /// <summary>A byte of eight marks, each for a literal or a copy of what was written before.</summary>
    private static int ReadLzjb(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var (read, written) = (0, 0);
        while (written < output.Length)
        {
            var marks = input[read++];
            for (var bit = 0; bit < 8 && written < output.Length; bit++)
            {
                if ((marks >> bit & 1) == 0)
                {
                    output[written++] = input[read++];
                    continue;
                }

                var length = (input[read] >> 2) + 3;
                var distance = (input[read] << 8 | input[read + 1]) & 0x3FF;
                read += 2;
                Copy(output, ref written, distance, Math.Min(length, output.Length - written));
            }
        }

        return written;
    }

    /// <summary>Only runs of zeros are shortened.</summary>
    private static int ReadZle(ReadOnlySpan<byte> input, Span<byte> output)
    {
        const int Literals = 64;
        var (read, written) = (0, 0);
        while (read < input.Length && written < output.Length)
        {
            var length = 1 + input[read++];
            if (length <= Literals)
            {
                length = Math.Min(length, output.Length - written);
                input.Slice(read, length).CopyTo(output[written..]);
                read += length;
                written += length;
            }
            else
            {
                written += Math.Min(length - Literals, output.Length - written); // the buffer is empty already
            }
        }

        return written;
    }

    public static int ReadLz4(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var (read, written) = (0, 0);
        while (read < input.Length)
        {
            var token = input[read++];
            var length = Length(input, ref read, token >> 4);
            input.Slice(read, length).CopyTo(output[written..]);
            read += length;
            written += length;
            if (read >= input.Length)
            {
                break; // the last part has literals only
            }

            var distance = input[read] | input[read + 1] << 8;
            read += 2;
            Copy(output, ref written, distance, Length(input, ref read, token & 15) + 4);
        }

        return written;

        static int Length(ReadOnlySpan<byte> input, ref int read, int start)
        {
            if (start < 15)
            {
                return start;
            }

            byte more;
            do
            {
                more = input[read++];
                start += more;
            }
            while (more == 255);
            return start;
        }
    }

    internal static void Copy(Span<byte> output, ref int written, int distance, int length)
    {
        if (distance <= 0 || distance > written || length > output.Length - written)
        {
            throw new IOException("The packed content is damaged.");
        }

        for (var index = 0; index < length; index++, written++)
        {
            output[written] = output[written - distance]; // byte by byte: source and target may overlap
        }
    }

    // ---- Checksums ------------------------------------------------------------------------------------------------------------------------

    /// <summary>Whether a block is what its pointer says; null when the kind of checksum is not one ThixRescue computes.</summary>
    /// <param name="salt">The secret number of the pool, which some checksums are mixed with; null when it is not known (yet).</param>
    /// <param name="words">How many of the four numbers count: an encrypted dataset keeps something else in the last two.</param>
    public static bool? IsRight(int kind, ReadOnlySpan<byte> data, ReadOnlySpan<ulong> expected, byte[]? salt, int words = 4)
    {
        Span<ulong> sum = stackalloc ulong[4];
        switch (kind)
        {
            case SumFletcher4:
                Fletcher4(data, sum);
                break;
            case SumFletcher2:
                Fletcher2(data, sum);
                break;
            case SumSha256:
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(data, hash);
                for (var word = 0; word < 4; word++)
                {
                    sum[word] = BinaryPrimitives.ReadUInt64BigEndian(hash[(word * 8)..]);
                }

                break;
            case SumSha512:
                ZfsHashes.Sha512Of256(data, sum);
                break;
            case SumSkein when salt is not null:
                ZfsHashes.Skein(data, salt, sum);
                break;
            case SumBlake3 when salt is not null:
                ZfsHashes.Blake3(data, salt, sum);
                break;
            default:
                return null;
        }

        return sum[..words].SequenceEqual(expected[..words]);
    }

    private static void Fletcher4(ReadOnlySpan<byte> data, Span<ulong> sum)
    {
        ulong a = 0, b = 0, c = 0, d = 0;
        foreach (var word in MemoryMarshal.Cast<byte, uint>(data))
        {
            a += word;
            b += a;
            c += b;
            d += c;
        }

        (sum[0], sum[1], sum[2], sum[3]) = (a, b, c, d);
    }

    private static void Fletcher2(ReadOnlySpan<byte> data, Span<ulong> sum)
    {
        ulong a = 0, b = 0, c = 0, d = 0;
        var words = MemoryMarshal.Cast<byte, ulong>(data);
        for (var index = 0; index + 1 < words.Length; index += 2)
        {
            a += words[index];
            b += words[index + 1];
            c += a;
            d += b;
        }

        (sum[0], sum[1], sum[2], sum[3]) = (a, b, c, d);
    }
}
