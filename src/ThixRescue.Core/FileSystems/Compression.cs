using System.Buffers.Binary;
using System.IO.Compression;

namespace ThixRescue.Core.FileSystems;

/// <summary>Unpacks the extents of Btrfs. Broken input ends in an exception, never in a read or write outside of the buffers.</summary>
internal static class Compression
{
    private const int Page = 4096;

    public static byte[] Zlib(byte[] packed, int size)
    {
        using var stream = new ZLibStream(new MemoryStream(packed), CompressionMode.Decompress);
        return Fill(stream, size);
    }

    public static byte[] Zstd(byte[] packed, int size)
    {
        using var stream = new ZstdSharp.DecompressionStream(new MemoryStream(packed));
        return Fill(stream, size);
    }

    /// <summary>
    /// Btrfs packs every page by itself: the length of everything, then per page its length and data. A length never lies across the end of a page of the packed data.
    /// </summary>
    public static byte[] BtrfsLzo(byte[] packed, int size)
    {
        var result = new byte[size];
        var page = new byte[65536]; // a small file is packed with the rest of its page
        var end = Math.Min(packed.Length, BinaryPrimitives.ReadInt32LittleEndian(packed));
        var (position, done) = (4, 0);
        while (position + 4 <= end && done < size)
        {
            if (Page - position % Page < 4)
            {
                position += Page - position % Page;
                continue;
            }

            var length = BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(position));
            position += 4;
            if (length <= 0 || position + length > packed.Length)
            {
                throw new IOException("The packed content is damaged.");
            }

            var count = Math.Min(Lzo(packed.AsSpan(position, length), page), size - done);
            page.AsSpan(0, count).CopyTo(result.AsSpan(done));
            done += count;
            position += length;
        }

        return done == size ? result : throw new IOException("The packed content is damaged.");
    }

    /// <summary>LZO1X: literals and copies of what was written before; returns the bytes written.</summary>
    internal static int Lzo(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var (read, written) = (0, 0);
        var state = 0; // how many literals the last instruction brought with it: they decide what a small number means next
        if (input[0] > 17)
        {
            var count = input[read++] - 17;
            Literals(input, output, count);
            state = count < 4 ? count : 4;
        }

        while (true)
        {
            int instruction = input[read++];
            int length, distance;
            if (instruction < 16)
            {
                if (state == 0)
                {
                    var count = instruction == 0 ? Long(input, 15) + 3 : instruction + 3;
                    Literals(input, output, count);
                    state = 4;
                    continue;
                }

                // behind literals: a short copy from nearby, or from a fixed distance after a long run of them
                distance = (input[read++] << 2) + (instruction >> 2) + (state == 4 ? 2049 : 1);
                length = state == 4 ? 3 : 2;
                state = instruction & 3;
            }
            else if (instruction >= 64)
            {
                distance = (input[read++] << 3) + ((instruction >> 2) & 7) + 1;
                length = (instruction >> 5) + 1;
                state = instruction & 3;
            }
            else
            {
                if (instruction >= 32)
                {
                    length = (instruction & 31) is var small and > 0 ? small + 2 : Long(input, 31) + 2;
                    distance = 1;
                }
                else
                {
                    length = (instruction & 7) is var small and > 0 ? small + 2 : Long(input, 7) + 2;
                    distance = 16384 + ((instruction & 8) << 11);
                }

                int tail = BinaryPrimitives.ReadUInt16LittleEndian(input[read..]);
                read += 2;
                distance += tail >> 2;
                state = tail & 3;
                if (instruction < 32 && distance == 16384)
                {
                    return written; // the end
                }
            }

            if (distance > written || written + length > output.Length)
            {
                throw new IOException("The packed content is damaged.");
            }

            for (var index = 0; index < length; index++, written++)
            {
                output[written] = output[written - distance]; // byte by byte: source and target may overlap
            }

            if (state > 0)
            {
                Literals(input, output, state);
            }
        }

        void Literals(ReadOnlySpan<byte> from, Span<byte> to, int count)
        {
            from.Slice(read, count).CopyTo(to[written..]);
            read += count;
            written += count;
        }

        int Long(ReadOnlySpan<byte> from, int start)
        {
            var value = start;
            while (from[read] == 0)
            {
                value += 255;
                read++;
            }

            return value + from[read++];
        }
    }

    private static byte[] Fill(Stream stream, int size)
    {
        var result = new byte[size];
        var done = 0;
        while (done < size && stream.Read(result, done, size - done) is var count and > 0)
        {
            done += count;
        }

        return done == size ? result : throw new IOException("The packed content is damaged.");
    }
}
