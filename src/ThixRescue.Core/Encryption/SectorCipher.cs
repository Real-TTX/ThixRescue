using System.Buffers.Binary;
using System.Security.Cryptography;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Encryption;

/// <summary>How the sectors of an encrypted volume become readable. Each sector is encrypted by itself, with its number mixed in. Safe for several threads.</summary>
internal abstract class SectorCipher
{
    /// <summary>The bytes that are encrypted together.</summary>
    public abstract int SectorSize { get; }

    /// <param name="data">Whole sectors, one behind the other.</param>
    /// <param name="position">Where the first one lies (bytes), as the encryption counts.</param>
    public abstract void Decrypt(Span<byte> data, long position);

    protected static Aes CreateAes(ReadOnlySpan<byte> key)
    {
        var aes = Aes.Create();
        aes.Key = key.ToArray();
        return aes;
    }
}

/// <summary>AES-XTS: half of the key encrypts, the other half the number of the sector.</summary>
internal sealed class XtsCipher : SectorCipher
{
    private const int Block = 16;

    private readonly Aes _data;
    private readonly Aes _tweak;
    private readonly int _unit;

    /// <param name="unit">What the number of a sector counts: the 512 bytes of Linux, also where a sector has 4096, or whole sectors.</param>
    public XtsCipher(ReadOnlySpan<byte> key, int sectorSize, int unit)
    {
        (SectorSize, _unit) = (sectorSize, unit);
        (_data, _tweak) = (CreateAes(key[..(key.Length / 2)]), CreateAes(key[(key.Length / 2)..]));
    }

    public override int SectorSize { get; }

    public override void Decrypt(Span<byte> data, long position)
    {
        // all tweaks first, then everything goes through the hardware at once
        var sectors = data.Length / SectorSize;
        var numbers = new byte[sectors * Block];
        for (var sector = 0; sector < sectors; sector++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(numbers.AsSpan(sector * Block), (position + (long)sector * SectorSize) / _unit);
        }

        _tweak.EncryptEcb(numbers, numbers, PaddingMode.None);
        var mask = new byte[data.Length];
        for (var sector = 0; sector < sectors; sector++)
        {
            var low = BinaryPrimitives.ReadUInt64LittleEndian(numbers.AsSpan(sector * Block));
            var high = BinaryPrimitives.ReadUInt64LittleEndian(numbers.AsSpan(sector * Block + 8));
            for (var at = sector * SectorSize; at < (sector + 1) * SectorSize; at += Block)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(mask.AsSpan(at), low);
                BinaryPrimitives.WriteUInt64LittleEndian(mask.AsSpan(at + 8), high);
                var carry = high >> 63;
                high = high << 1 | low >> 63;
                low = low << 1 ^ carry * 0x87;
            }
        }

        Volumes.ParityMath.Xor(data, mask);
        _data.DecryptEcb(data, data, PaddingMode.None);
        Volumes.ParityMath.Xor(data, mask);
    }
}

/// <summary>AES-CBC: every sector is a chain of its own that begins with a value made of its number.</summary>
internal sealed class CbcCipher(byte[] key, int sectorSize, Func<long, byte[]> start) : SectorCipher
{
    private readonly Aes _aes = CreateAes(key);

    public override int SectorSize => sectorSize;

    public override void Decrypt(Span<byte> data, long position)
    {
        for (var at = 0; at < data.Length; at += sectorSize)
        {
            var sector = data.Slice(at, sectorSize);
            _aes.DecryptCbc(sector, start(position + at), sector, PaddingMode.None);
        }
    }
}

/// <summary>A volume with its sectors decrypted as they are read. What is encrypted stays as it is on the disk.</summary>
internal sealed class DecryptedSource : IBlockSource
{
    private readonly IBlockSource _source;
    private readonly SectorCipher _cipher;
    private readonly List<Part> _parts;

    /// <summary>A stretch of the readable volume and where it comes from.</summary>
    /// <param name="Place">On the encrypted volume; -1: there is nothing for the person, it reads as zeros.</param>
    /// <param name="Number">What the encryption takes as the position of the first byte.</param>
    /// <param name="IsPlain">It was never encrypted.</param>
    internal sealed record Part(long Start, long Length, long Place, long Number, bool IsPlain = false)
    {
        public long End => Start + Length;
    }

    /// <param name="parts">In their order, without gaps.</param>
    public DecryptedSource(IBlockSource source, SectorCipher cipher, IEnumerable<Part> parts)
    {
        (_source, _cipher) = (source, cipher);
        _parts = [.. parts.Where(part => part.Length > 0)];
        Length = _parts.Count == 0 ? 0 : _parts[^1].End;
    }

    public long Length { get; }

    public int SectorSize => Math.Max(_source.SectorSize, _cipher.SectorSize);

    public byte[] Read(long offset, int count)
    {
        if (offset < 0 || offset >= Length || count <= 0)
        {
            return [];
        }

        var result = new byte[Math.Min(count, Length - offset)];
        var index = IndexOf(offset);
        for (var done = 0; done < result.Length; index++)
        {
            var part = _parts[index];
            var within = offset + done - part.Start;
            var length = (int)Math.Min(part.Length - within, result.Length - done);
            Fill(result.AsSpan(done, length), part, within);
            done += length;
        }

        return result;
    }

    /// <summary>The stretch a place lies in: there may be many, when a volume is encrypted only here and there.</summary>
    private int IndexOf(long offset)
    {
        var (low, high) = (0, _parts.Count - 1);
        while (low < high)
        {
            var middle = (low + high) / 2;
            (low, high) = offset < _parts[middle].End ? (low, middle) : (middle + 1, high);
        }

        return low;
    }

    private void Fill(Span<byte> target, Part part, long within)
    {
        if (part.Place < 0)
        {
            return;
        }

        if (part.IsPlain)
        {
            _source.ReadExactly(part.Place + within, target.Length).CopyTo(target);
            return;
        }

        // only whole sectors can be decrypted
        var sector = _cipher.SectorSize;
        var first = within / sector * sector;
        var last = Math.Min((within + target.Length + sector - 1) / sector * sector, part.Length);
        var data = _source.ReadExactly(part.Place + first, (int)(last - first));
        var whole = data.Length / sector * sector;
        _cipher.Decrypt(data.AsSpan(0, whole), part.Number + first);
        data.AsSpan((int)(within - first), target.Length).CopyTo(target);
    }
}
