using System.Buffers.Binary;
using System.Numerics;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>The checksums with which the formats protect their metadata.</summary>
internal static class Checksums
{
    private const uint Polynomial = 0xEDB88320;

    private static readonly uint[] Table = BuildTable();

    /// <summary>The CRC-32 of ZIP files, but from any start value and without the final inversion: the formats differ in both.</summary>
    public static uint Crc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
        {
            crc = Table[(byte)(crc ^ value)] ^ (crc >> 8);
        }

        return crc;
    }

    /// <summary>The CRC-32 as ZIP files, PNG pictures and others have it.</summary>
    public static uint Crc32(ReadOnlySpan<byte> data) => ~Crc32(0xFFFFFFFF, data);

    /// <summary>The same for a structure that carries the checksum itself: the four bytes of its field count as <paramref name="placeholder"/>.</summary>
    public static uint Crc32(uint crc, ReadOnlySpan<byte> structure, int field, byte placeholder)
    {
        if (structure.Length < field + 4)
        {
            return 0;
        }

        crc = Crc32(crc, structure[..field]);
        crc = Crc32(crc, [placeholder, placeholder, placeholder, placeholder]);
        return Crc32(crc, structure[(field + 4)..]);
    }

    /// <summary>CRC-32C (Btrfs).</summary>
    public static uint Crc32C(ReadOnlySpan<byte> data) => ~Crc32C(0xFFFFFFFF, data);

    /// <summary>The same from any start value and without the final inversion.</summary>
    public static uint Crc32C(uint crc, ReadOnlySpan<byte> data)
    {
        for (; data.Length >= 8; data = data[8..])
        {
            crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
        }

        foreach (var value in data)
        {
            crc = BitOperations.Crc32C(crc, value);
        }

        return crc;
    }

    /// <summary>The sum of all whole little-endian words of 16 bits.</summary>
    public static ushort Sum16(ReadOnlySpan<byte> data)
    {
        ushort sum = 0;
        for (; data.Length >= 2; data = data[2..])
        {
            sum += BinaryPrimitives.ReadUInt16LittleEndian(data);
        }

        return sum;
    }

    /// <summary>The sum of all whole little-endian words of 32 bits.</summary>
    public static uint Sum32(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (; data.Length >= 4; data = data[4..])
        {
            sum += BinaryPrimitives.ReadUInt32LittleEndian(data);
        }

        return sum;
    }

    public static byte Sum8(ReadOnlySpan<byte> data)
    {
        byte sum = 0;
        foreach (var value in data)
        {
            sum += value;
        }

        return sum;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint index = 0; index < table.Length; index++)
        {
            var value = index;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? (value >> 1) ^ Polynomial : value >> 1;
            }

            table[index] = value;
        }

        return table;
    }
}
