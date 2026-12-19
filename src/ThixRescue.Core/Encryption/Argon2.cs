using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ThixRescue.Core.Encryption;

/// <summary>Argon2 (RFC 9106), with which LUKS 2 makes a key of a passphrase: slow on purpose, and it needs a lot of memory. .NET does not bring it along.</summary>
internal static class Argon2
{
    private const int BlockWords = 128;
    private const int Slices = 4;
    private const int Version = 0x13;

    /// <summary>More is not asked for by any program: the header is damaged.</summary>
    private const int MaximumMemory = 8 * 1024 * 1024;

    /// <param name="kind">1: Argon2i, 2: Argon2id.</param>
    /// <param name="memory">In KiB.</param>
    /// <exception cref="IOException">The numbers make no sense, or the computer does not have so much memory.</exception>
    public static byte[] Derive(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, int kind, int passes, int memory, int lanes, int length, ReadOnlySpan<byte> secret = default, ReadOnlySpan<byte> extra = default)
    {
        if (passes is < 1 or > 100_000 || lanes is < 1 or > 255 || memory < 8 * lanes || memory > MaximumMemory || length is < 4 or > 1024)
        {
            throw new IOException("The description of the key is damaged.");
        }

        var first = Begin(password, salt, kind, passes, memory, lanes, length, secret, extra);
        var segment = memory / (Slices * lanes);
        var lane = segment * Slices;
        ulong[] blocks;
        try
        {
            blocks = GC.AllocateUninitializedArray<ulong>(checked(lane * lanes * BlockWords));
        }
        catch (Exception exception) when (exception is OutOfMemoryException or OverflowException)
        {
            throw new IOException("There is not enough memory to make the key of the passphrase.", exception);
        }

        Span<byte> seed = stackalloc byte[72];
        first.CopyTo(seed);
        for (var index = 0; index < lanes; index++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(seed[68..], index);
            for (var block = 0; block < 2; block++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(seed[64..], block);
                Long(seed, 1024).CopyTo(MemoryMarshal.AsBytes(blocks.AsSpan((index * lane + block) * BlockWords, BlockWords)));
            }
        }

        for (var pass = 0; pass < passes; pass++)
        {
            for (var slice = 0; slice < Slices; slice++)
            {
                var (currentPass, currentSlice) = (pass, slice);
                Parallel.For(0, lanes, index => FillSegment(blocks, currentPass, currentSlice, index, lanes, segment, kind, passes));
            }
        }

        var last = blocks.AsSpan((lane - 1) * BlockWords, BlockWords);
        for (var index = 1; index < lanes; index++)
        {
            Xor(last, blocks.AsSpan((index * lane + lane - 1) * BlockWords, BlockWords));
        }

        return Long(MemoryMarshal.AsBytes(last), length);
    }

    private static byte[] Begin(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, int kind, int passes, int memory, int lanes, int length, ReadOnlySpan<byte> secret, ReadOnlySpan<byte> extra)
    {
        var input = new MemoryStream();
        void Number(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            input.Write(bytes);
        }

        foreach (var value in new[] { lanes, length, memory, passes, Version, kind })
        {
            Number(value);
        }

        Number(password.Length);
        input.Write(password);
        Number(salt.Length);
        input.Write(salt);
        Number(secret.Length);
        input.Write(secret);
        Number(extra.Length);
        input.Write(extra);
        return Blake2b.Hash(input.ToArray(), 64);
    }

    /// <summary>A hash of any length.</summary>
    private static byte[] Long(ReadOnlySpan<byte> input, int length)
    {
        var seeded = new byte[input.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(seeded, length);
        input.CopyTo(seeded.AsSpan(4));
        if (length <= 64)
        {
            return Blake2b.Hash(seeded, length);
        }

        var result = new byte[length];
        var part = Blake2b.Hash(seeded, 64);
        var done = 0;
        for (; length - done > 64; done += 32)
        {
            part.AsSpan(0, 32).CopyTo(result.AsSpan(done));
            part = Blake2b.Hash(part, length - done - 32 > 64 ? 64 : length - done - 32);
        }

        part.AsSpan(0, length - done).CopyTo(result.AsSpan(done));
        return result;
    }

    private static void FillSegment(ulong[] blocks, int pass, int slice, int lane, int lanes, int segment, int kind, int passes)
    {
        var length = segment * Slices;
        var isIndependent = kind == 1 || kind == 2 && pass == 0 && slice < 2;
        Span<ulong> input = stackalloc ulong[BlockWords];
        Span<ulong> addresses = stackalloc ulong[BlockWords];
        if (isIndependent)
        {
            input.Clear();
            (input[0], input[1], input[2], input[3], input[4], input[5]) = ((ulong)pass, (ulong)lane, (ulong)slice, (ulong)(length * lanes), (ulong)passes, (ulong)kind);
        }

        for (var index = pass == 0 && slice == 0 ? 2 : 0; index < segment; index++)
        {
            var current = lane * length + slice * segment + index;
            var previous = current % length == 0 ? current + length - 1 : current - 1;
            if (isIndependent && (index % BlockWords == 0 || pass == 0 && slice == 0 && index == 2))
            {
                input[6]++;
                Mix(addresses, [], input, isXored: false);
                Mix(addresses, [], addresses, isXored: false);
            }

            var random = isIndependent ? addresses[index % BlockWords] : blocks[previous * BlockWords];
            var other = pass == 0 && slice == 0 ? lane : (int)((random >> 32) % (ulong)lanes);

            // any block that is finished: the whole lane but the segment that is just filled, in the own lane also what came before in it
            var finished = (pass == 0 ? slice * segment : length - segment) + (other == lane ? index - 1 : index == 0 ? -1 : 0);
            var position = (random & 0xFFFFFFFF) * (random & 0xFFFFFFFF) >> 32;
            var relative = finished - 1 - (long)((ulong)finished * position >> 32);
            var start = pass == 0 || slice == Slices - 1 ? 0 : (slice + 1) * segment;
            var reference = other * length + (int)((start + relative) % length);
            Mix(blocks.AsSpan(current * BlockWords, BlockWords), blocks.AsSpan(previous * BlockWords, BlockWords), blocks.AsSpan(reference * BlockWords, BlockWords), isXored: pass > 0);
        }
    }

    /// <param name="left">Empty for zeros.</param>
    /// <param name="isXored">The target keeps what it had and takes the result on top.</param>
    private static void Mix(Span<ulong> target, ReadOnlySpan<ulong> left, ReadOnlySpan<ulong> right, bool isXored)
    {
        Span<ulong> before = stackalloc ulong[BlockWords];
        Span<ulong> work = stackalloc ulong[BlockWords];
        right.CopyTo(before);
        if (!left.IsEmpty)
        {
            Xor(before, left);
        }

        before.CopyTo(work);
        for (var row = 0; row < BlockWords; row += 16)
        {
            Round(work, row, 1, row + 1);
        }

        for (var column = 0; column < 16; column += 2)
        {
            Round(work, column, 16, column + 1);
        }

        Xor(work, before);
        if (isXored)
        {
            Xor(target, work);
        }
        else
        {
            work.CopyTo(target);
        }
    }

    /// <summary>Sixteen words: in a row one behind the other, in a column two and two.</summary>
    private static void Round(Span<ulong> words, int start, int step, int second)
    {
        // the places of the sixteen words
        Span<int> at = stackalloc int[16];
        for (var index = 0; index < 16; index++)
        {
            at[index] = step == 1 ? start + index : (index % 2 == 0 ? start : second) + index / 2 * step;
        }

        ref var first = ref MemoryMarshal.GetReference(words);
        Quarter(ref first, at[0], at[4], at[8], at[12]);
        Quarter(ref first, at[1], at[5], at[9], at[13]);
        Quarter(ref first, at[2], at[6], at[10], at[14]);
        Quarter(ref first, at[3], at[7], at[11], at[15]);
        Quarter(ref first, at[0], at[5], at[10], at[15]);
        Quarter(ref first, at[1], at[6], at[11], at[12]);
        Quarter(ref first, at[2], at[7], at[8], at[13]);
        Quarter(ref first, at[3], at[4], at[9], at[14]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Quarter(ref ulong words, int atA, int atB, int atC, int atD)
    {
        ref var a = ref Unsafe.Add(ref words, atA);
        ref var b = ref Unsafe.Add(ref words, atB);
        ref var c = ref Unsafe.Add(ref words, atC);
        ref var d = ref Unsafe.Add(ref words, atD);
        a += b + 2 * (ulong)(uint)a * (uint)b;
        d = BitOperations.RotateRight(d ^ a, 32);
        c += d + 2 * (ulong)(uint)c * (uint)d;
        b = BitOperations.RotateRight(b ^ c, 24);
        a += b + 2 * (ulong)(uint)a * (uint)b;
        d = BitOperations.RotateRight(d ^ a, 16);
        c += d + 2 * (ulong)(uint)c * (uint)d;
        b = BitOperations.RotateRight(b ^ c, 63);
    }

    private static void Xor(Span<ulong> target, ReadOnlySpan<ulong> other) => Volumes.ParityMath.Xor(MemoryMarshal.AsBytes(target), MemoryMarshal.AsBytes(other));
}

/// <summary>BLAKE2b (RFC 7693) without a key.</summary>
internal static class Blake2b
{
    private static readonly ulong[] Start =
    [
        0x6A09E667F3BCC908, 0xBB67AE8584CAA73B, 0x3C6EF372FE94F82B, 0xA54FF53A5F1D36F1, 0x510E527FADE682D1, 0x9B05688C2B3E6C1F, 0x1F83D9ABFB41BD6B, 0x5BE0CD19137E2179,
    ];

    private static readonly byte[][] Orders =
    [
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15], [14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3], [11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4],
        [7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8], [9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13], [2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9],
        [12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11], [13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10], [6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5],
        [10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0],
    ];

    public static byte[] Hash(ReadOnlySpan<byte> data, int length)
    {
        ulong[] state = [.. Start];
        state[0] ^= 0x01010000UL ^ (ulong)length;
        Span<byte> block = stackalloc byte[128];
        var done = 0;
        for (; data.Length - done > 128; done += 128)
        {
            Compress(state, data.Slice(done, 128), done + 128, isLast: false);
        }

        block.Clear();
        data[done..].CopyTo(block);
        Compress(state, block, data.Length, isLast: true);
        return MemoryMarshal.AsBytes<ulong>(state)[..length].ToArray();
    }

    private static void Compress(ulong[] state, ReadOnlySpan<byte> block, long total, bool isLast)
    {
        Span<ulong> message = stackalloc ulong[16];
        for (var index = 0; index < 16; index++)
        {
            message[index] = BinaryPrimitives.ReadUInt64LittleEndian(block[(index * 8)..]);
        }

        Span<ulong> work = [.. state, .. Start];
        work[12] ^= (ulong)total;
        work[14] ^= isLast ? ulong.MaxValue : 0;
        for (var round = 0; round < 12; round++)
        {
            var order = Orders[round % 10];
            Quarter(work, 0, 4, 8, 12, message[order[0]], message[order[1]]);
            Quarter(work, 1, 5, 9, 13, message[order[2]], message[order[3]]);
            Quarter(work, 2, 6, 10, 14, message[order[4]], message[order[5]]);
            Quarter(work, 3, 7, 11, 15, message[order[6]], message[order[7]]);
            Quarter(work, 0, 5, 10, 15, message[order[8]], message[order[9]]);
            Quarter(work, 1, 6, 11, 12, message[order[10]], message[order[11]]);
            Quarter(work, 2, 7, 8, 13, message[order[12]], message[order[13]]);
            Quarter(work, 3, 4, 9, 14, message[order[14]], message[order[15]]);
        }

        for (var index = 0; index < 8; index++)
        {
            state[index] ^= work[index] ^ work[index + 8];
        }

        static void Quarter(Span<ulong> work, int a, int b, int c, int d, ulong x, ulong y)
        {
            work[a] += work[b] + x;
            work[d] = BitOperations.RotateRight(work[d] ^ work[a], 32);
            work[c] += work[d];
            work[b] = BitOperations.RotateRight(work[b] ^ work[c], 24);
            work[a] += work[b] + y;
            work[d] = BitOperations.RotateRight(work[d] ^ work[a], 16);
            work[c] += work[d];
            work[b] = BitOperations.RotateRight(work[b] ^ work[c], 63);
        }
    }
}
