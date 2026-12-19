using System.Buffers.Binary;
using System.Numerics;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// The stronger checksums a dataset of ZFS can have, which .NET does not bring along: SHA-512/256, BLAKE3 and Skein-512. The last two are mixed with a secret number of the pool. Edon-R is
/// the only one that is not checked.
/// </summary>
internal static class ZfsHashes
{
    // ---- SHA-512, cut to 256 bits ---------------------------------------------------------------------------------------------------------------

    private static readonly int[] Primes = [.. Enumerable.Range(2, 408).Where(number => Enumerable.Range(2, number - 2).All(divisor => number % divisor != 0)).Take(80)];
    private static readonly ulong[] Rounds = [.. Primes.Select(prime => (ulong)(Root((BigInteger)prime << 192, 3) & ulong.MaxValue))];
    private static readonly ulong[] Start = Sha512("SHA-512/256"u8, [.. Primes.Take(8).Select(prime => (ulong)(Root((BigInteger)prime << 128, 2) & ulong.MaxValue) ^ 0xA5A5A5A5A5A5A5A5)]);

    public static void Sha512Of256(ReadOnlySpan<byte> data, Span<ulong> sum)
    {
        var state = Sha512(data, Start);
        for (var word = 0; word < 4; word++)
        {
            sum[word] = BinaryPrimitives.ReverseEndianness(state[word]);
        }
    }

    /// <summary>The whole number below the root: the constants of SHA-2 are the first bits behind the point.</summary>
    private static BigInteger Root(BigInteger value, int degree)
    {
        var root = BigInteger.One << (int)(value.GetBitLength() / degree + 1);
        while (true)
        {
            var next = ((degree - 1) * root + value / BigInteger.Pow(root, degree - 1)) / degree;
            if (next >= root)
            {
                return root;
            }

            root = next;
        }
    }

    private static ulong[] Sha512(ReadOnlySpan<byte> data, ReadOnlySpan<ulong> start)
    {
        ulong[] state = [.. start];
        var whole = data.Length / 128 * 128;
        for (var at = 0; at < whole; at += 128)
        {
            Sha512Block(state, data.Slice(at, 128));
        }

        // the end: a mark, zeros, the length in bits
        var rest = new byte[data.Length - whole + 17 <= 128 ? 128 : 256];
        data[whole..].CopyTo(rest);
        rest[data.Length - whole] = 0x80;
        BinaryPrimitives.WriteInt64BigEndian(rest.AsSpan(rest.Length - 8), data.Length * 8L);
        for (var at = 0; at < rest.Length; at += 128)
        {
            Sha512Block(state, rest.AsSpan(at, 128));
        }

        return state;
    }

    private static void Sha512Block(ulong[] state, ReadOnlySpan<byte> block)
    {
        Span<ulong> words = stackalloc ulong[80];
        for (var index = 0; index < 16; index++)
        {
            words[index] = BinaryPrimitives.ReadUInt64BigEndian(block[(index * 8)..]);
        }

        for (var index = 16; index < 80; index++)
        {
            var (x, y) = (words[index - 15], words[index - 2]);
            words[index] = words[index - 16] + (BitOperations.RotateRight(x, 1) ^ BitOperations.RotateRight(x, 8) ^ x >> 7) + words[index - 7] + (BitOperations.RotateRight(y, 19) ^ BitOperations.RotateRight(y, 61) ^ y >> 6);
        }

        var (a, b, c, d, e, f, g, h) = (state[0], state[1], state[2], state[3], state[4], state[5], state[6], state[7]);
        for (var index = 0; index < 80; index++)
        {
            var first = h + (BitOperations.RotateRight(e, 14) ^ BitOperations.RotateRight(e, 18) ^ BitOperations.RotateRight(e, 41)) + (e & f ^ ~e & g) + Rounds[index] + words[index];
            var second = (BitOperations.RotateRight(a, 28) ^ BitOperations.RotateRight(a, 34) ^ BitOperations.RotateRight(a, 39)) + (a & b ^ a & c ^ b & c);
            (h, g, f, e, d, c, b, a) = (g, f, e, d + first, c, b, a, first + second);
        }

        state[0] += a;
        state[1] += b;
        state[2] += c;
        state[3] += d;
        state[4] += e;
        state[5] += f;
        state[6] += g;
        state[7] += h;
    }

    // ---- BLAKE3 with a key ------------------------------------------------------------------------------------------------------------------------

    private const int ChunkSize = 1024;
    private const uint ChunkStart = 1;
    private const uint ChunkEnd = 2;
    private const uint Parent = 4;
    private const uint LastNode = 8;
    private const uint Keyed = 16;

    private static readonly uint[] Blake3Start = [0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19];
    private static readonly int[] Blake3Order = [2, 6, 3, 10, 7, 0, 4, 13, 1, 11, 12, 5, 9, 14, 15, 8];

    public static void Blake3(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key, Span<ulong> sum)
    {
        var own = new uint[8];
        for (var word = 0; word < 8; word++)
        {
            own[word] = BinaryPrimitives.ReadUInt32LittleEndian(key[(word * 4)..]);
        }

        // equal trees are joined as soon as they are there: a one in the number of chunks is a tree that waits
        var waiting = new Stack<uint[]>();
        var chunks = Math.Max(1, (data.Length + ChunkSize - 1) / ChunkSize);
        var last = new uint[16];
        for (var chunk = 0; chunk < chunks; chunk++)
        {
            var part = data.Slice(chunk * ChunkSize, Math.Min(ChunkSize, data.Length - chunk * ChunkSize));
            var isLast = chunk == chunks - 1;
            var value = Blake3Chunk(part, own, (ulong)chunk, isLast && waiting.Count == 0);
            for (var total = chunk + 1; !isLast && (total & 1) == 0; total >>= 1)
            {
                value = Blake3Join(waiting.Pop(), value, own, isLast: false);
            }

            if (isLast)
            {
                while (waiting.TryPop(out var left))
                {
                    value = Blake3Join(left, value, own, waiting.Count == 0);
                }

                last = value;
            }
            else
            {
                waiting.Push(value);
            }
        }

        for (var word = 0; word < 4; word++)
        {
            sum[word] = last[word * 2] | (ulong)last[word * 2 + 1] << 32;
        }
    }

    private static uint[] Blake3Chunk(ReadOnlySpan<byte> part, uint[] key, ulong number, bool isRoot)
    {
        var value = key;
        var blocks = Math.Max(1, (part.Length + 63) / 64);
        Span<byte> block = stackalloc byte[64];
        Span<uint> words = stackalloc uint[16];
        for (var index = 0; index < blocks; index++)
        {
            var content = part[(index * 64)..];
            content = content[..Math.Min(64, content.Length)];
            block.Clear();
            content.CopyTo(block);
            for (var word = 0; word < 16; word++)
            {
                words[word] = BinaryPrimitives.ReadUInt32LittleEndian(block[(word * 4)..]);
            }

            value = Blake3Mix(value, words, number, (uint)content.Length, Keyed | (index == 0 ? ChunkStart : 0) | (index == blocks - 1 ? ChunkEnd | (isRoot ? LastNode : 0) : 0));
        }

        return value;
    }

    private static uint[] Blake3Join(uint[] left, uint[] right, uint[] key, bool isLast)
    {
        Span<uint> words = [.. left, .. right];
        return Blake3Mix(key, words, 0, 64, Keyed | Parent | (isLast ? LastNode : 0));
    }

    private static uint[] Blake3Mix(uint[] value, ReadOnlySpan<uint> words, ulong number, uint length, uint flags)
    {
        Span<uint> state = [.. value, Blake3Start[0], Blake3Start[1], Blake3Start[2], Blake3Start[3], (uint)number, (uint)(number >> 32), length, flags];
        Span<uint> message = [.. words];
        Span<uint> next = stackalloc uint[16];
        for (var round = 0; round < 7; round++)
        {
            Quarter(state, 0, 4, 8, 12, message[0], message[1]);
            Quarter(state, 1, 5, 9, 13, message[2], message[3]);
            Quarter(state, 2, 6, 10, 14, message[4], message[5]);
            Quarter(state, 3, 7, 11, 15, message[6], message[7]);
            Quarter(state, 0, 5, 10, 15, message[8], message[9]);
            Quarter(state, 1, 6, 11, 12, message[10], message[11]);
            Quarter(state, 2, 7, 8, 13, message[12], message[13]);
            Quarter(state, 3, 4, 9, 14, message[14], message[15]);
            for (var word = 0; word < 16; word++)
            {
                next[word] = message[Blake3Order[word]];
            }

            next.CopyTo(message);
        }

        var result = new uint[8];
        for (var word = 0; word < 8; word++)
        {
            result[word] = state[word] ^ state[word + 8];
        }

        return result;

        static void Quarter(Span<uint> state, int a, int b, int c, int d, uint x, uint y)
        {
            state[a] += state[b] + x;
            state[d] = BitOperations.RotateRight(state[d] ^ state[a], 16);
            state[c] += state[d];
            state[b] = BitOperations.RotateRight(state[b] ^ state[c], 12);
            state[a] += state[b] + y;
            state[d] = BitOperations.RotateRight(state[d] ^ state[a], 8);
            state[c] += state[d];
            state[b] = BitOperations.RotateRight(state[b] ^ state[c], 7);
        }
    }

    // ---- Skein-512 with a key ------------------------------------------------------------------------------------------------------------------------

    private const ulong TypeKey = 0;
    private const ulong TypeConfiguration = 4;
    private const ulong TypeMessage = 48;
    private const ulong TypeOutput = 63;

    private static readonly int[][] Rotations =
    [
        [46, 36, 19, 37], [33, 27, 14, 42], [17, 49, 36, 39], [44, 9, 54, 56], [39, 30, 34, 24], [13, 50, 10, 17], [25, 29, 39, 43], [8, 35, 56, 22],
    ];

    public static void Skein(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key, Span<ulong> sum)
    {
        var state = SkeinStep(new ulong[8], key, TypeKey);
        Span<byte> configuration = stackalloc byte[32];
        "SHA3\u0001\0"u8.CopyTo(configuration);
        BinaryPrimitives.WriteInt64LittleEndian(configuration[8..], 256);
        state = SkeinStep(state, configuration, TypeConfiguration);
        state = SkeinStep(state, data, TypeMessage);
        state = SkeinStep(state, stackalloc byte[8], TypeOutput);
        state.AsSpan(0, 4).CopyTo(sum);
    }

    /// <summary>One part of the input after the other goes through the cipher Threefish, with the state as its key.</summary>
    private static ulong[] SkeinStep(ulong[] state, ReadOnlySpan<byte> data, ulong type)
    {
        Span<byte> block = stackalloc byte[64];
        var blocks = Math.Max(1, (data.Length + 63) / 64);
        for (var index = 0; index < blocks; index++)
        {
            var content = data[(index * 64)..];
            content = content[..Math.Min(64, content.Length)];
            block.Clear();
            content.CopyTo(block);
            var place = (ulong)(index * 64L + content.Length);
            state = Threefish(state, block, place, type << 56 | (index == 0 ? 1UL << 62 : 0) | (index == blocks - 1 ? 1UL << 63 : 0));
        }

        return state;
    }

    private static ulong[] Threefish(ulong[] key, ReadOnlySpan<byte> block, ulong place, ulong flags)
    {
        Span<ulong> keys = stackalloc ulong[9];
        keys[8] = 0x1BD11BDAA9FC1A22;
        for (var word = 0; word < 8; word++)
        {
            keys[word] = key[word];
            keys[8] ^= key[word];
        }

        Span<ulong> tweak = [place, flags, place ^ flags];
        Span<ulong> state = stackalloc ulong[8];
        Span<ulong> input = stackalloc ulong[8];
        for (var word = 0; word < 8; word++)
        {
            input[word] = state[word] = BinaryPrimitives.ReadUInt64LittleEndian(block[(word * 8)..]);
        }

        for (var round = 0; round < 72; round++)
        {
            if (round % 4 == 0)
            {
                AddKey(state, keys, tweak, round / 4);
            }

            var turns = Rotations[round % 8];
            for (var pair = 0; pair < 4; pair++)
            {
                state[pair * 2] += state[pair * 2 + 1];
                state[pair * 2 + 1] = BitOperations.RotateLeft(state[pair * 2 + 1], turns[pair]) ^ state[pair * 2];
            }

            (state[0], state[1], state[2], state[3], state[4], state[5], state[6], state[7]) = (state[2], state[1], state[4], state[7], state[6], state[5], state[0], state[3]);
        }

        AddKey(state, keys, tweak, 18);
        var result = new ulong[8];
        for (var word = 0; word < 8; word++)
        {
            result[word] = state[word] ^ input[word];
        }

        return result;

        static void AddKey(Span<ulong> state, ReadOnlySpan<ulong> keys, ReadOnlySpan<ulong> tweak, int step)
        {
            for (var word = 0; word < 8; word++)
            {
                state[word] += keys[(step + word) % 9];
            }

            state[5] += tweak[step % 3];
            state[6] += tweak[(step + 1) % 3];
            state[7] += (ulong)step;
        }
    }
}
