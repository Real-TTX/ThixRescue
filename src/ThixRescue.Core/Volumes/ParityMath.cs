using System.Numerics;
using System.Runtime.InteropServices;

namespace ThixRescue.Core.Volumes;

/// <summary>
/// The arithmetic of RAID 5 and 6: P is the XOR of the data, Q the sum of the data times powers of two in GF(2^8) with the polynomial 0x11D. With P, Q or both up to
/// two missing chunks of a row are computed from the others.
/// </summary>
internal static class ParityMath
{
    private static readonly byte[] Powers = new byte[510];
    private static readonly byte[] Logarithms = new byte[256];

    static ParityMath()
    {
        var value = 1;
        for (var power = 0; power < 255; power++)
        {
            Powers[power] = Powers[power + 255] = (byte)value;
            Logarithms[value] = (byte)power;
            value = (value << 1) ^ ((value & 0x80) != 0 ? 0x11D : 0);
        }
    }

    /// <summary>2 to the power, in GF(2^8).</summary>
    public static byte PowerOfTwo(int power) => Powers[power % 255];

    public static byte Divide(byte value, byte by) => value == 0 ? (byte)0 : Powers[Logarithms[value] + 255 - Logarithms[by]];

    public static void Xor(Span<byte> target, ReadOnlySpan<byte> source)
    {
        var targets = MemoryMarshal.Cast<byte, Vector<byte>>(target);
        var sources = MemoryMarshal.Cast<byte, Vector<byte>>(source);
        for (var index = 0; index < targets.Length; index++)
        {
            targets[index] ^= sources[index];
        }

        for (var index = targets.Length * Vector<byte>.Count; index < target.Length; index++)
        {
            target[index] ^= source[index];
        }
    }

    /// <summary>target ^= source * factor</summary>
    public static void AddProduct(Span<byte> target, ReadOnlySpan<byte> source, byte factor)
    {
        if (factor == 1)
        {
            Xor(target, source);
            return;
        }

        if (factor == 0)
        {
            return;
        }

        Span<byte> table = stackalloc byte[256];
        FillProducts(table, factor);
        for (var index = 0; index < target.Length; index++)
        {
            target[index] ^= table[source[index]];
        }
    }

    public static void Multiply(Span<byte> data, byte factor)
    {
        Span<byte> table = stackalloc byte[256];
        FillProducts(table, factor);
        for (var index = 0; index < data.Length; index++)
        {
            data[index] = table[data[index]];
        }
    }

    private static void FillProducts(Span<byte> table, byte factor)
    {
        table.Clear();
        for (var value = 1; factor != 0 && value < 256; value++)
        {
            table[value] = Powers[Logarithms[value] + Logarithms[factor]];
        }
    }

    /// <summary>
    /// Two missing data chunks x and y: <paramref name="p"/> and <paramref name="q"/> already have the known chunks taken out, so p = x + y and
    /// q = 2^a·x + 2^b·y. Afterwards p holds x.
    /// </summary>
    public static void SolveTwo(Span<byte> p, ReadOnlySpan<byte> q, int powerOfX, int powerOfY)
    {
        var (a, b) = (PowerOfTwo(powerOfX), PowerOfTwo(powerOfY));
        Multiply(p, b); // 2^b·x + 2^b·y
        Xor(p, q); // (2^a + 2^b)·x
        Multiply(p, Divide(1, (byte)(a ^ b)));
    }
}
