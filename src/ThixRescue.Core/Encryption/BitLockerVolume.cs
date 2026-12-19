using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Encryption;

/// <summary>
/// BitLocker of Windows 7 and later, also "To Go". Three copies of the description lie on the volume. The key of the data is encrypted with a master key, and that one once for every way to open
/// the volume: password, recovery key, a file on a stick, the chip of the computer.
/// </summary>
internal sealed class BitLockerVolume : VolumeLock
{
    private const int DescriptionSize = 65536;
    private const int HeadSize = 64;
    private const int EntriesAt = 112;
    private const int Rounds = 0x100000;

    private const ushort EntryMaster = 2;
    private const ushort EntryData = 3;
    private const ushort ValueKey = 1;
    private const ushort ValueStretched = 3;
    private const ushort ValueEncrypted = 5;
    private const ushort ValueMaster = 8;
    private const ushort ValueExternal = 9;

    private const ushort ProtectedByNothing = 0;
    private const ushort ProtectedByFile = 0x0200;
    private const ushort ProtectedByRecovery = 0x0800;
    private const ushort ProtectedByPassword = 0x2000;

    private readonly IBlockSource _source;
    private readonly int _sector;
    private readonly long[] _descriptions;
    private const int Encrypted = 4;

    private readonly long _encryptedSize;
    private readonly bool _isComplete;
    private readonly bool _isOnWrite;
    private readonly IReadOnlyList<(long Start, long End)>? _encryptedAreas;
    private readonly long _beginning;
    private readonly long _beginningSize;
    private readonly ushort _method;
    private readonly List<Protector> _protectors = [];
    private readonly Fields? _dataKey;

    /// <summary>One way to the master key.</summary>
    private sealed record Protector(Guid Id, ushort Kind, IReadOnlyList<Entry> Parts);

    private readonly record struct Entry(ushort Kind, ushort Value, Fields Data);

    private BitLockerVolume(IBlockSource source, int sector, Fields description, bool isOnWrite, IReadOnlyList<(long Start, long End)>? encryptedAreas)
    {
        (_source, _sector, _isOnWrite, _encryptedAreas) = (source, sector, isOnWrite, encryptedAreas);
        _encryptedSize = (long)Math.Min(description.UInt64(16), 1UL << 60);
        _isComplete = description.UInt16(12) == Encrypted && description.UInt16(14) == Encrypted;
        _descriptions = [.. Enumerable.Range(0, 3).Select(index => (long)Math.Min(description.UInt64(32 + index * 8), 1UL << 60))];
        (_beginning, _beginningSize) = ((long)Math.Min(description.UInt64(56), 1UL << 60), Math.Min(description.UInt32(28), 65536) * (long)sector);
        _method = description.UInt16(HeadSize + 36);
        var end = (int)Math.Min(HeadSize + description.UInt32(HeadSize), description.Length);
        foreach (var entry in Entries(description, EntriesAt, end))
        {
            if (entry is { Kind: EntryMaster, Value: ValueMaster })
            {
                _protectors.Add(new Protector(entry.Data.Guid(0, isBigEndian: false), entry.Data.UInt16(26), [.. Entries(entry.Data, 28, entry.Data.Length)]));
            }
            else if (entry is { Kind: EntryData, Value: ValueEncrypted })
            {
                _dataKey = entry.Data;
            }
        }
    }

    public override ContentKind Kind => ContentKind.BitLocker;

    /// <summary>While Windows was still encrypting, the description only knows how far it has come.</summary>
    public override long Size => _isComplete ? _encryptedSize : 0;

    public override string Cipher => _method switch { 0x8000 or 0x8002 => "AES-CBC 128", 0x8001 or 0x8003 => "AES-CBC 256", 0x8004 => "AES-XTS 128", 0x8005 => "AES-XTS 256", _ => $"0x{_method:X4}" };

    public override IReadOnlyList<LockKey> Keys => [.. _protectors.Select(protector => new LockKey(protector.Kind switch
    {
        ProtectedByPassword => LockKeyKind.Password, ProtectedByRecovery => LockKeyKind.RecoveryKey, ProtectedByFile => LockKeyKind.KeyFile, >= 0x0100 and < 0x0800 => LockKeyKind.Computer, _ => LockKeyKind.Other,
    }, protector.Id.ToString().ToUpperInvariant()))];

    /// <summary>
    /// A volume whose beginning is overwritten: one of its three descriptions stands here and knows where the others are. The beginning says nothing else that is needed, so a new one is made up.
    /// </summary>
    /// <returns>Where the volume begins, and its first sector; null when this is no description, or no other one stands where it should.</returns>
    public static (long Start, byte[] Boot)? Beginning(IBlockSource source, long position, Fields description)
    {
        if (!description.StartsWith("-FVE-FS-"u8) || description.UInt16(10) != 2)
        {
            return null;
        }

        var places = Enumerable.Range(0, 3).Select(index => (long)Math.Min(description.UInt64(32 + index * 8), 1UL << 60)).ToList();
        bool IsThere(long place) => place + 512 <= source.Length && source.Read(place, 512).AsSpan().StartsWith("-FVE-FS-"u8);

        // they often stand at equal distances: which of the three this one is says where most of them are
        var (count, start) = places.Where(place => place <= position).Select(place => (places.Count(other => IsThere(position - place + other)), position - place)).DefaultIfEmpty().MaxBy(candidate => candidate.Item1);
        if (count < 2)
        {
            return null;
        }

        var boot = new byte[512];
        "-FVE-FS-"u8.CopyTo(boot.AsSpan(3));
        for (var copy = 0; copy < places.Count; copy++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(boot.AsSpan(176 + copy * 8), places[copy]);
        }

        (boot[12], boot[510], boot[511]) = (2, 0x55, 0xAA); // 512 bytes per sector
        return (start, boot);
    }

    public static BitLockerVolume? Read(IBlockSource source)
    {
        var boot = new Fields(source.ReadExactly(0, 512));
        // the boot sector of an exFAT does not say it there
        int sector = boot.UInt16(11) is > 0 and var said ? said : Math.Max(512, source.SectorSize);
        // a stick that Windows XP could read begins like a FAT
        var offsets = boot.Slice(3, 8).SequenceEqual("-FVE-FS-"u8) ? 176 : 440;
        if (sector is not (512 or 1024 or 2048 or 4096))
        {
            return null;
        }

        // "encrypt on write": Windows has not finished yet, or stopped in the middle. What was written since is encrypted as well, and a map says where that is
        var isOnWrite = boot.Slice(160, 16).SequenceEqual((ReadOnlySpan<byte>)[0x3B, 0x4D, 0xA8, 0x92, 0x80, 0xDD, 0x0E, 0x4D, 0x9E, 0x4E, 0xB1, 0xE3, 0x28, 0x4E, 0xAE, 0xD8]);
        var encryptedAreas = isOnWrite ? ReadMap(source, (long)Math.Min(boot.UInt64(200), long.MaxValue)) ?? ReadMap(source, (long)Math.Min(boot.UInt64(208), long.MaxValue)) : null;
        for (var copy = 0; copy < 3; copy++)
        {
            var offset = boot.UInt64(offsets + copy * 8);
            if (offset is 0 or > 1UL << 60)
            {
                continue;
            }

            try
            {
                var description = new Fields(source.ReadExactly((long)offset, DescriptionSize));
                if (description.StartsWith("-FVE-FS-"u8) && description.UInt16(10) == 2 && description.UInt32(HeadSize + 4) == 1 && new BitLockerVolume(source, sector, description, isOnWrite, encryptedAreas) is { _dataKey: not null, _protectors.Count: > 0 } volume)
                {
                    return volume;
                }
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                // one of the copies may be readable
            }
        }

        return null;
    }

    /// <summary>
    /// The map of a volume that is encrypted only in parts: the volume is cut into regions, each with two records that are written in turn – the one with the higher number counts – and a bit for every
    /// chunk of 4 MiB. Found out on volumes of Windows 11 that were paused in the middle.
    /// </summary>
    /// <returns>The encrypted stretches in their order; null when the map is not whole.</returns>
    private static List<(long Start, long End)>? ReadMap(IBlockSource source, long place)
    {
        const int Largest = 1024 * 1024;
        try
        {
            if (place <= 0 || place >= source.Length)
            {
                return null;
            }

            var head = new Fields(source.ReadExactly(place, 64));
            var (at, size, chunk, count) = (head.UInt16(8), head.UInt16(10), (long)head.UInt32(20), head.UInt32(32));
            if (!head.StartsWith("FVE-EOW\0"u8) || chunk is < 4096 or > 1 << 30 || chunk % 512 != 0 || count == 0 || at + count * 8L > size)
            {
                return null;
            }

            var regions = new Fields(source.ReadExactly(place, size));
            var areas = new List<(long Start, long End)>();
            for (var region = 0; region < count; region++)
            {
                var bitmap = (long)Math.Min(regions.UInt64(at + region * 8), long.MaxValue);
                var about = new Fields(source.ReadExactly(bitmap, 64));
                var whole = about.UInt32(12);
                if (!about.StartsWith("FVE-EOWBM\0"u8) || whole is < 64 or > Largest)
                {
                    return null;
                }

                var (start, length) = ((long)Math.Min(about.UInt64(20), 1UL << 60), (long)Math.Min(about.UInt64(28), 1UL << 60));
                var data = new Fields(source.ReadExactly(bitmap, (int)whole));
                var records = new[] { about.UInt32(48), about.UInt32(52) }.Where(offset => offset < whole).Select(offset => data.At((int)offset)).Where(record => record.StartsWith("FVE-EOWBR\0"u8)).ToList();
                if (records.Count == 0)
                {
                    return null;
                }

                var newest = records.MaxBy(record => record.UInt32(20));
                var bits = newest.Slice(newest.UInt16(10), (int)Math.Min((newest.UInt32(16) + 7) / 8, Largest));
                for (var bit = 0L; bit < newest.UInt32(16); bit++)
                {
                    if (bit / 8 >= bits.Length)
                    {
                        return null;
                    }

                    var (from, to) = (start + bit * chunk, Math.Min(start + (bit + 1) * chunk, start + length));
                    if ((bits[(int)(bit / 8)] >> (int)(bit % 8) & 1) == 0 || to <= from)
                    {
                        continue;
                    }

                    if (areas.Count > 0 && areas[^1].End == from)
                    {
                        areas[^1] = (areas[^1].Start, to);
                    }
                    else
                    {
                        areas.Add((from, to));
                    }
                }
            }

            return [.. areas.OrderBy(area => area.Start)];
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }
    }

    private static IEnumerable<Entry> Entries(Fields data, int start, int end)
    {
        for (var at = start; at + 8 <= end;)
        {
            var size = data.UInt16(at);
            if (size < 8 || at + size > end)
            {
                yield break;
            }

            yield return new Entry(data.UInt16(at + 2), data.UInt16(at + 4), new Fields(data.Slice(at + 8, size - 8).ToArray()));
            at += size;
        }
    }

    // ---- Keys -----------------------------------------------------------------------------------------------------------------------------------------

    public override IBlockSource? OpenWithoutKey()
    {
        foreach (var protector in _protectors.Where(protector => protector.Kind == ProtectedByNothing))
        {
            if (protector.Parts.FirstOrDefault(part => part.Value == ValueKey) is { Value: ValueKey } key && Open(protector, key.Data.Slice(4, 32).ToArray()) is { } opened)
            {
                return opened;
            }
        }

        return null;
    }

    /// <summary>The digits of a recovery key, or a password.</summary>
    public override IBlockSource? Open(string key)
    {
        var isRecovery = IsRecoveryKey(key);
        var first = isRecovery ? SHA256.HashData(NumbersOf(key) ?? throw new FormatException("This is no recovery key.")) : SHA256.HashData(SHA256.HashData(Encoding.Unicode.GetBytes(key)));
        foreach (var protector in _protectors.Where(protector => protector.Kind == (isRecovery ? ProtectedByRecovery : ProtectedByPassword)))
        {
            if (protector.Parts.FirstOrDefault(part => part.Value == ValueStretched) is { Value: ValueStretched } stretched && Open(protector, Stretch(first, stretched.Data.Slice(4, 16))) is { } opened)
            {
                return opened;
            }
        }

        return null;
    }

    /// <summary>The file Windows calls startup key (.BEK).</summary>
    public override IBlockSource? Open(byte[] file)
    {
        var head = new Fields(file);
        foreach (var external in Entries(head, 48, (int)Math.Min(head.UInt32(0), file.Length)).Where(entry => entry.Value == ValueExternal))
        {
            var id = external.Data.Guid(0, isBigEndian: false);
            if (Entries(external.Data, 24, external.Data.Length).FirstOrDefault(entry => entry.Value == ValueKey) is { Value: ValueKey } key)
            {
                foreach (var protector in _protectors.Where(protector => protector.Kind == ProtectedByFile).OrderByDescending(protector => protector.Id == id))
                {
                    if (Open(protector, key.Data.Slice(4, 32).ToArray()) is { } opened)
                    {
                        return opened;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>Eight groups of digits: that is how it looks, not whether it is right.</summary>
    public static bool IsRecoveryKey(string text) => Groups(text) is { Length: 8 } groups && groups.All(group => group.Length == 6);

    /// <summary>The group with a typing error, counted from 1 (every group is a multiple of 11); 0: none.</summary>
    public static int WrongGroup(string text) => Array.FindIndex(Groups(text) ?? [], group => !IsGroup(group)) + 1;

    private static string[]? Groups(string text)
    {
        var digits = string.Concat(text.Where(character => !char.IsWhiteSpace(character) && character is not ('-' or '–')));
        return digits.Length == 48 && digits.All(char.IsAsciiDigit) ? [.. digits.Chunk(6).Select(group => new string(group))] : null;
    }

    private static bool IsGroup(string group) => int.Parse(group, CultureInfo.InvariantCulture) is var value && value % 11 == 0 && value / 11 <= ushort.MaxValue;

    private static byte[]? NumbersOf(string text)
    {
        if (Groups(text) is not { } groups || !groups.All(IsGroup))
        {
            return null;
        }

        var numbers = new byte[16];
        for (var index = 0; index < 8; index++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(numbers.AsSpan(index * 2), (ushort)(int.Parse(groups[index], CultureInfo.InvariantCulture) / 11));
        }

        return numbers;
    }

    /// <summary>A million rounds, so that guessing takes long.</summary>
    private static byte[] Stretch(byte[] first, ReadOnlySpan<byte> salt)
    {
        var state = new byte[88];
        first.CopyTo(state, 32);
        salt.CopyTo(state.AsSpan(64));
        for (long round = 0; round < Rounds; round++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(state.AsSpan(80), round);
            SHA256.HashData(state, state.AsSpan(0, 32));
        }

        return state[..32];
    }

    /// <summary>The volume when this key opens the master key, else null: the seal tells.</summary>
    private DecryptedSource? Open(Protector protector, byte[] key)
    {
        foreach (var part in protector.Parts.Where(part => part.Value == ValueEncrypted))
        {
            if (Unseal(key, part.Data) is { Length: >= 44 } master && Unseal(master[12..44], _dataKey!.Value) is { Length: >= 28 } data)
            {
                // without the map nobody can say what is encrypted, and half of the files would be wrong
                return _isOnWrite && _encryptedAreas is null ? throw new UnknownEncryptionException("Encrypt on Write") : new DecryptedSource(_source, CipherOf(data[12..]), Parts());
            }
        }

        return null;
    }

    /// <summary>AES-CCM: what is sealed was changed by nobody, and the key is the right one. Written here, because macOS does not bring it along.</summary>
    internal static byte[]? Unseal(byte[] key, Fields sealedData)
    {
        var nonce = sealedData.Slice(0, 12);
        var seal = sealedData.Slice(12, 16);
        var content = sealedData.Slice(28, sealedData.Length - 28);
        if (seal.Length < 16 || content.Length is 0 or > 4096)
        {
            return null;
        }

        using var aes = Aes.Create();
        aes.Key = key;
        var counters = new byte[(content.Length + 15) / 16 * 16 + 16];
        for (var block = 0; block < counters.Length / 16; block++)
        {
            counters[block * 16] = 2; // three bytes count the blocks
            nonce.CopyTo(counters.AsSpan(block * 16 + 1));
            BinaryPrimitives.WriteUInt16BigEndian(counters.AsSpan(block * 16 + 14), (ushort)block);
        }

        var stream = aes.EncryptEcb(counters, PaddingMode.None);
        var plain = content.ToArray();
        ParityMath.Xor(plain, stream.AsSpan(16, plain.Length));

        var check = new byte[16 + (plain.Length + 15) / 16 * 16];
        check[0] = 7 << 3 | 2; // a seal of 16 bytes
        nonce.CopyTo(check.AsSpan(1));
        BinaryPrimitives.WriteUInt16BigEndian(check.AsSpan(14), (ushort)plain.Length);
        plain.CopyTo(check, 16);
        var sum = aes.EncryptCbc(check, new byte[16], PaddingMode.None).AsSpan(check.Length - 16).ToArray();
        ParityMath.Xor(sum, stream.AsSpan(0, 16));
        return CryptographicOperations.FixedTimeEquals(sum, seal) ? plain : null;
    }

    // ---- Sectors ------------------------------------------------------------------------------------------------------------------------------------------

    private SectorCipher CipherOf(byte[] key)
    {
        var size = _method is 0x8001 or 0x8003 or 0x8005 ? 32 : 16;
        return _method switch
        {
            0x8000 or 0x8001 when key.Length >= 64 => new DiffusedCipher(key[..size], key[32..(32 + size)], _sector),
            0x8002 or 0x8003 when key.Length >= size => new CbcCipher(key[..size], _sector, StartOf(key[..size])),
            0x8004 or 0x8005 when key.Length >= 2 * size => new XtsCipher(key.AsSpan(0, 2 * size), _sector, _sector),
            _ => throw new UnknownEncryptionException(Cipher),
        };
    }

    internal static Func<long, byte[]> StartOf(byte[] key)
    {
        var aes = Aes.Create();
        aes.Key = key;
        return position =>
        {
            var start = new byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(start, position);
            return aes.EncryptEcb(start, PaddingMode.None);
        };
    }

    /// <summary>The beginning of the volume lies elsewhere, because the sectors there belong to BitLocker. Its descriptions are empty for the file system. The rest is encrypted, or not yet.</summary>
    private IEnumerable<DecryptedSource.Part> Parts()
    {
        var length = _source.Length / _sector * _sector;
        var encrypted = _encryptedAreas ?? [(0, _encryptedSize > 0 ? Math.Min(_encryptedSize, length) : length)];
        var empty = _descriptions.Select(start => (Start: start, End: start + DescriptionSize)).Append((Start: _beginning, End: _beginning + _beginningSize)).Where(range => range.Start >= _beginningSize && range.Start < length).OrderBy(range => range.Start).ToList();
        yield return new DecryptedSource.Part(0, _beginningSize, _beginning, _beginning, !encrypted.Any(area => _beginning >= area.Start && _beginning < area.End));
        var (position, nextArea, nextEmpty) = (_beginningSize, 0, 0);
        while (position < length)
        {
            while (nextArea < encrypted.Count && encrypted[nextArea].End <= position)
            {
                nextArea++;
            }

            while (nextEmpty < empty.Count && empty[nextEmpty].End <= position)
            {
                nextEmpty++;
            }

            var (area, hole) = (nextArea < encrypted.Count ? encrypted[nextArea] : (Start: length, End: length), nextEmpty < empty.Count ? empty[nextEmpty] : (Start: length, End: length));
            var (isHole, isPlain) = (hole.Start <= position, area.Start > position);
            var end = Math.Min(length, isHole ? hole.End : Math.Min(hole.Start, isPlain ? area.Start : area.End));
            yield return isHole ? new DecryptedSource.Part(position, end - position, -1, 0) : new DecryptedSource.Part(position, end - position, position, position, isPlain);
            position = end;
        }
    }
}

/// <summary>AES-CBC with the "elephant" diffuser of Windows Vista and 7: the bytes of a sector are mixed with each other in addition.</summary>
internal sealed class DiffusedCipher(byte[] key, byte[] mixKey, int sectorSize) : SectorCipher
{
    private readonly CbcCipher _cbc = new(key, sectorSize, BitLockerVolume.StartOf(key));
    private readonly Aes _mix = CreateAes(mixKey);

    public override int SectorSize => sectorSize;

    public override void Decrypt(Span<byte> data, long position)
    {
        _cbc.Decrypt(data, position);
        var words = new uint[sectorSize / 4];
        Span<byte> number = stackalloc byte[32];
        for (var at = 0; at < data.Length; at += sectorSize)
        {
            var sector = data.Slice(at, sectorSize);
            for (var index = 0; index < words.Length; index++)
            {
                words[index] = BinaryPrimitives.ReadUInt32LittleEndian(sector[(index * 4)..]);
            }

            Undo(words, 3, 2, 5, [0, 10, 0, 25]);
            Undo(words, 5, -2, -5, [9, 0, 13, 0]);
            number.Clear();
            BinaryPrimitives.WriteInt64LittleEndian(number, position + at);
            BinaryPrimitives.WriteInt64LittleEndian(number[16..], position + at);
            number[31] = 0x80;
            var mask = _mix.EncryptEcb(number, PaddingMode.None);
            for (var index = 0; index < words.Length; index++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(sector[(index * 4)..], words[index] ^ BinaryPrimitives.ReadUInt32LittleEndian(mask.AsSpan(index * 4 % 32)));
            }
        }
    }

    private static void Undo(uint[] words, int cycles, int first, int second, ReadOnlySpan<int> turns)
    {
        var size = words.Length;
        for (var cycle = 0; cycle < cycles; cycle++)
        {
            for (var index = 0; index < size; index++)
            {
                words[index] += words[(index + first + size) % size] ^ BitOperations.RotateLeft(words[(index + second + size) % size], turns[index % 4]);
            }
        }
    }
}
