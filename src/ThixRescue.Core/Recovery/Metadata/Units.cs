using System.Globalization;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>Numbers from a disk as sizes and times; what makes no sense becomes 0 or null ("not known").</summary>
internal static class Units
{
    private const long MaximumChunk = 1024L * 1024 * 1024;

    /// <summary>Blocks as bytes.</summary>
    public static long Bytes(ulong blocks, int blockSize = MetadataArea.Sector) => blocks > (ulong)(long.MaxValue / blockSize) ? 0 : (long)blocks * blockSize;

    /// <summary>The bytes of a chunk of so many blocks.</summary>
    public static int Chunk(ulong blocks, int blockSize = MetadataArea.Sector) => Bytes(blocks, blockSize) is > 0 and <= MaximumChunk and var bytes ? (int)bytes : 0;

    /// <summary>The bytes of a chunk stored as a power of two.</summary>
    public static int ShiftedChunk(int blockSize, int shift) => shift is >= 0 and < 31 ? Chunk(1UL << shift, blockSize) : 0;

    /// <summary>A size times a number of disks (the size of an array).</summary>
    public static long Times(long size, long count) => size <= 0 || count <= 0 || size > long.MaxValue / count ? 0 : size * count;

    /// <summary>The sum of two sizes; 0 when it makes no sense.</summary>
    public static long Plus(long first, long second) => first < 0 || second < 0 || first > long.MaxValue - second ? 0 : first + second;

    public static DateTimeOffset? FromUnixSeconds(ulong seconds) =>
        seconds is 0 or > 253_402_300_799 ? null : DateTimeOffset.FromUnixTimeSeconds((long)seconds);

    /// <summary>A counter of 64 bits as the app keeps it.</summary>
    public static long Counter(ulong value) => value > long.MaxValue ? 0 : (long)value;

    public static string Invariant(ulong value) => value.ToString(CultureInfo.InvariantCulture);
}
