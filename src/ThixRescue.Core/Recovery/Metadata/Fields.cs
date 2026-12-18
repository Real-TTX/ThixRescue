using System.Buffers.Binary;
using System.Text;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// The numbers and texts of a structure on a disk by their offsets. A field outside of the bytes reads as zero (a text as empty): a damaged length or
/// count can never end in an exception.
/// </summary>
internal readonly struct Fields(byte[] data, bool isBigEndian = false, int start = 0)
{
    private readonly byte[]? _data = data;

    /// <summary>The bytes from the start of this structure to the end of what was read.</summary>
    public ReadOnlySpan<byte> Bytes => _data.AsSpan(Math.Min(start, _data?.Length ?? 0));

    public int Length => Bytes.Length;

    /// <summary>A structure inside of this one.</summary>
    public Fields At(int offset) => new(_data ?? [], isBigEndian, (int)Math.Min((long)start + Math.Max(0, offset), _data?.Length ?? 0));

    public byte UInt8(int offset) => Slice(offset, 1) is [var value] ? value : (byte)0;

    public ushort UInt16(int offset) => Slice(offset, 2) is not { Length: 2 } bytes ? (ushort)0
        : isBigEndian ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : BinaryPrimitives.ReadUInt16LittleEndian(bytes);

    public uint UInt32(int offset) => Slice(offset, 4) is not { Length: 4 } bytes ? 0
        : isBigEndian ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);

    public ulong UInt64(int offset) => Slice(offset, 8) is not { Length: 8 } bytes ? 0
        : isBigEndian ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : BinaryPrimitives.ReadUInt64LittleEndian(bytes);

    /// <summary>A GUID; UUIDs of Linux are stored big endian, whatever the rest of the structure is.</summary>
    public Guid Guid(int offset, bool isBigEndian) => Slice(offset, 16) is { Length: 16 } bytes ? new Guid(bytes, isBigEndian) : System.Guid.Empty;

    /// <summary>The bytes of a field; empty when they were not all read.</summary>
    public ReadOnlySpan<byte> Slice(int offset, int length)
    {
        var bytes = Bytes;
        return offset >= 0 && length >= 0 && offset <= bytes.Length - length ? bytes.Slice(offset, length) : [];
    }

    public bool StartsWith(ReadOnlySpan<byte> signature) => Bytes.StartsWith(signature);

    /// <summary>A text of a fixed width: up to the first NUL, without the padding and without control characters.</summary>
    public string Text(int offset, int length) => Clean(Slice(offset, length));

    /// <summary>The bytes as hex digits (lower case), in groups of <paramref name="groupSize"/> bytes with a colon between them.</summary>
    public string Hex(int offset, int length, int groupSize = 0)
    {
        var digits = Convert.ToHexStringLower(Slice(offset, length));
        return groupSize == 0 ? digits : string.Join(':', digits.Chunk(groupSize * 2).Select(group => new string(group)));
    }

    public static string Clean(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        var text = Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
        return string.Concat(text.Where(character => !char.IsControl(character))).Trim();
    }
}
