using System.Buffers.Binary;

namespace ThixRescue.Core.Recovery;

/// <summary>
/// The fingerprint of a disk: 256 bits for each of a few thousand samples of 4 KiB that lie at the same places on every disk. The hash is linear over XOR:
/// hash(a ^ b) = hash(a) ^ hash(b). So whatever XOR relation the samples of several disks have (a mirror, the parity of RAID 5 or 6), their hashes have it
/// too – also when the disks were never connected at the same time. About 140 KB per disk, and the contents cannot be read back from it.
/// </summary>
public sealed class Fingerprint
{
    public const int SampleSize = 4096;

    /// <summary>64-bit words per sample.</summary>
    public const int Words = 4;

    private const int SmallestOctave = 20;
    private const int LargestOctave = 47;

    // CRC-64 with four polynomials (ECMA-182, ISO 3309, Jones, NVMe), start value 0 and no final XOR: that makes them linear
    private static readonly ulong[][] Tables = [.. new[] { 0x42F0E1EBA9EA3693UL, 0x000000000000001BUL, 0xAD93D23594C935A9UL, 0x9A6C9329AC4BC9B5UL }.Select(CreateTable)];

    private static readonly long[] AllOffsets = CreateOffsets();

    private readonly ulong[] _hashes;

    private Fingerprint(ulong[] hashes) => _hashes = hashes;

    public static Fingerprint Empty { get; } = new([]);

    public int Count => _hashes.Length / Words;

    /// <summary>
    /// Where the samples of a disk of this size lie, in ascending order. The places of a smaller disk are the first ones of a larger disk: two disks are
    /// compared sample by sample. 120 per doubling in the first 8 GB – a hardly used
    /// array has its data there –, then 300, spread evenly.
    /// </summary>
    public static ReadOnlySpan<long> OffsetsFor(long size)
    {
        var count = Array.BinarySearch(AllOffsets, size - SampleSize);
        return AllOffsets.AsSpan(0, count >= 0 ? count + 1 : ~count);
    }

    /// <summary>The hash of a sample. Nothing (zeros) for a sample that says nothing: empty, or one byte over and over.</summary>
    public ReadOnlySpan<ulong> this[int index] => _hashes.AsSpan(index * Words, Words);

    public bool IsBlank(int index) => index >= Count || this[index].IndexOfAnyExcept(0UL) < 0;

    /// <summary>The place could not be read: nobody knows what is there.</summary>
    public bool IsUnknown(int index) => index < Count && this[index].IndexOfAnyExcept(ulong.MaxValue) < 0;

    public static void MarkUnknown(Span<ulong> hash) => hash.Fill(ulong.MaxValue);

    public static void Hash(ReadOnlySpan<byte> sample, Span<ulong> hash)
    {
        hash.Clear();
        if (sample.Length != SampleSize || sample.IndexOfAnyExcept(sample[0]) < 0)
        {
            return;
        }

        for (var word = 0; word < Words; word++)
        {
            var table = Tables[word];
            ulong crc = 0;
            foreach (var value in sample)
            {
                crc = table[(byte)(crc >> 56) ^ value] ^ (crc << 8);
            }

            hash[word] = crc;
        }
    }

    public static Fingerprint FromHashes(ulong[] hashes) => new(hashes);

    /// <summary>The places that are unknown here and known in an earlier fingerprint of the same disk are taken from there.</summary>
    public Fingerprint FilledFrom(Fingerprint earlier)
    {
        var hashes = _hashes.ToArray();
        for (var index = 0; index < Math.Min(Count, earlier.Count); index++)
        {
            if (IsUnknown(index))
            {
                earlier[index].CopyTo(hashes.AsSpan(index * Words));
            }
        }

        return new Fingerprint(hashes);
    }

    public byte[] ToBytes()
    {
        var bytes = new byte[_hashes.Length * sizeof(ulong)];
        for (var index = 0; index < _hashes.Length; index++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(index * sizeof(ulong)), _hashes[index]);
        }

        return bytes;
    }

    public static Fingerprint FromBytes(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0 || bytes.Length % (Words * sizeof(ulong)) != 0)
        {
            return Empty;
        }

        var hashes = new ulong[bytes.Length / sizeof(ulong)];
        for (var index = 0; index < hashes.Length; index++)
        {
            hashes[index] = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(index * sizeof(ulong)));
        }

        return new Fingerprint(hashes);
    }

    /// <summary>The part of the samples (of those that say something on either disk) that are equal: 0 … 1; null when there are too few to tell.</summary>
    public double? SimilarityTo(Fingerprint other)
    {
        int compared = 0, equal = 0;
        for (var index = 0; index < Math.Min(Count, other.Count); index++)
        {
            if ((IsBlank(index) && other.IsBlank(index)) || IsUnknown(index) || other.IsUnknown(index))
            {
                continue;
            }

            compared++;
            equal += this[index].SequenceEqual(other[index]) ? 1 : 0;
        }

        return compared < 8 ? null : (double)equal / compared;
    }

    private static long[] CreateOffsets()
    {
        var offsets = new List<long>();
        // a generator of our own (SplitMix64): the places must be the same in every version, or stored fingerprints would be worthless
        ulong state = 0x7468697872657363;
        ulong Next()
        {
            var value = state += 0x9E3779B97F4A7C15;
            value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9;
            value = (value ^ (value >> 27)) * 0x94D049BB133111EB;
            return value ^ (value >> 31);
        }

        void Spread(long start, long length, int count)
        {
            var part = length / count / SampleSize;
            for (var index = 0; index < count; index++)
            {
                offsets.Add(start + (index * part + (long)(Next() % (ulong)part)) * SampleSize);
            }
        }

        Spread(0, 1L << SmallestOctave, 16);
        for (var octave = SmallestOctave; octave < LargestOctave; octave++)
        {
            Spread(1L << octave, 1L << octave, octave < 33 ? 120 : 300);
        }

        return [.. offsets];
    }

    private static ulong[] CreateTable(ulong polynomial)
    {
        var table = new ulong[256];
        for (var value = 0; value < table.Length; value++)
        {
            var crc = (ulong)value << 56;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000000000000000) != 0 ? (crc << 1) ^ polynomial : crc << 1;
            }

            table[value] = crc;
        }

        return table;
    }
}
