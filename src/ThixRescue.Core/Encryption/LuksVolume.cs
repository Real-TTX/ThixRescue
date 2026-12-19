using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Encryption;

/// <summary>
/// LUKS 1 and 2 (Linux, and the encrypted volumes of many NAS). The key of the volume lies in several slots, each encrypted with another passphrase or key file and spread over 4000 copies of its
/// size. LUKS 2 keeps its description twice.
/// </summary>
internal sealed class LuksVolume : VolumeLock
{
    private const int MaximumKey = 1024;
    private const int MaximumStripes = 100_000;
    private const int MaximumRounds = 200_000_000;
    private const int AreaSector = 512;

    private readonly IBlockSource _source;
    private readonly List<Slot> _slots = [];
    private readonly List<Digest> _digests = [];
    private readonly List<Segment> _segments = [];
    private string _problem = "";

    /// <summary>A place for the key, and how it is made of a passphrase.</summary>
    private sealed record Slot(string Id, int KeySize, long Offset, string Encryption, int AreaKeySize, string SpreadHash, int Stripes, Func<byte[], byte[]> Derive);

    /// <summary>Tells the right key from a wrong one.</summary>
    private sealed record Digest(string Hash, byte[] Salt, int Rounds, byte[] Value, IReadOnlyList<string> Slots);

    private sealed record Segment(long Offset, long Size, long FirstNumber, string Encryption, int SectorSize, bool IsPlain);

    private LuksVolume(IBlockSource source) => _source = source;

    public override ContentKind Kind => ContentKind.Luks;

    public int Version { get; private init; }

    public override string Cipher => _segments.Find(segment => !segment.IsPlain)?.Encryption ?? "";

    public override IReadOnlyList<LockKey> Keys => [.. _slots.Select(_ => new LockKey(LockKeyKind.Password))];

    public static LuksVolume? Read(IBlockSource source)
    {
        ReadOnlySpan<byte> magic = [0x4C, 0x55, 0x4B, 0x53, 0xBA, 0xBE];
        var head = new Fields(source.ReadExactly(0, 4096), isBigEndian: true);
        if (head.StartsWith(magic) && head.UInt16(6) == 1)
        {
            return ReadFirst(source, head);
        }

        return ReadSecond(source);
    }

    // ---- Version 1 ------------------------------------------------------------------------------------------------------------------------------

    private static LuksVolume ReadFirst(IBlockSource source, Fields head)
    {
        var volume = new LuksVolume(source) { Version = 1 };
        var encryption = $"{head.Text(8, 32)}-{head.Text(40, 32)}";
        var (hash, keySize) = (head.Text(72, 32), (int)Math.Min(head.UInt32(108), MaximumKey));
        volume._segments.Add(new Segment(head.UInt32(104) * (long)AreaSector, 0, 0, encryption, AreaSector, IsPlain: false));
        var ids = new List<string>();
        for (var index = 0; index < 8; index++)
        {
            var slot = head.At(208 + index * 48);
            if (slot.UInt32(0) != 0x00AC71F3)
            {
                continue;
            }

            var (rounds, salt) = (Rounds(slot.UInt32(4)), slot.Slice(8, 32).ToArray());
            ids.Add($"{index}");
            volume._slots.Add(new Slot($"{index}", keySize, slot.UInt32(40) * (long)AreaSector, encryption, keySize, hash, (int)Math.Min(slot.UInt32(44), MaximumStripes), passphrase => Stretch(passphrase, salt, rounds, hash, keySize)));
        }

        volume._digests.Add(new Digest(hash, head.Slice(132, 32).ToArray(), Rounds(head.UInt32(164)), head.Slice(112, 20).ToArray(), ids));
        return volume;
    }

    // ---- Version 2 ------------------------------------------------------------------------------------------------------------------------------

    /// <summary>The newer of the two descriptions that are whole. The second one lies behind the first, whose size is one of a few.</summary>
    private static LuksVolume? ReadSecond(IBlockSource source)
    {
        (ulong Change, JsonDocument Description)? best = null;
        foreach (var offset in new[] { 0L, 0x4000, 0x8000, 0x10000, 0x20000, 0x40000, 0x80000, 0x100000, 0x200000, 0x400000 })
        {
            try
            {
                if (ReadDescription(source, offset) is { } found && (best is null || found.Change > best.Value.Change))
                {
                    best = found;
                }
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                // the other one may be readable
            }
        }

        if (best is null)
        {
            return null;
        }

        using var description = best.Value.Description;
        var volume = new LuksVolume(source) { Version = 2 };
        volume.Understand(description.RootElement);
        return volume;
    }

    private static (ulong Change, JsonDocument Description)? ReadDescription(IBlockSource source, long offset)
    {
        var head = new Fields(source.ReadExactly(offset, 4096), isBigEndian: true);
        ReadOnlySpan<byte> first = [0x4C, 0x55, 0x4B, 0x53, 0xBA, 0xBE], second = [0x53, 0x4B, 0x55, 0x4C, 0xBA, 0xBE];
        var size = head.UInt64(8);
        if (!head.StartsWith(offset == 0 ? first : second) || head.UInt16(6) != 2 || size is < 0x4000 or > 0x400000 || head.UInt64(256) != (ulong)offset || head.Text(72, 32) != "sha256")
        {
            return null;
        }

        var data = source.ReadExactly(offset, (int)size);
        var sum = data.AsSpan(448, 64).ToArray();
        data.AsSpan(448, 64).Clear();
        if (!SHA256.HashData(data).AsSpan().SequenceEqual(sum.AsSpan(0, 32)))
        {
            return null;
        }

        var text = data.AsSpan(4096);
        var end = text.IndexOf((byte)0);
        return (head.UInt64(16), JsonDocument.Parse(data.AsMemory(4096, end < 0 ? text.Length : end)));
    }

    private void Understand(JsonElement description)
    {
        foreach (var slot in description.GetProperty("keyslots").EnumerateObject())
        {
            if (Text(slot.Value, "type") != "luks2" || !slot.Value.TryGetProperty("area", out var area) || !slot.Value.TryGetProperty("kdf", out var kdf) || !slot.Value.TryGetProperty("af", out var spread))
            {
                continue;
            }

            var (keySize, areaKeySize) = ((int)Math.Clamp(Number(slot.Value, "key_size"), 0, MaximumKey), (int)Math.Clamp(Number(area, "key_size"), 0, MaximumKey));
            _slots.Add(new Slot(slot.Name, keySize, Number(area, "offset"), Text(area, "encryption"), areaKeySize, Text(spread, "hash"), (int)Math.Clamp(Number(spread, "stripes"), 1, MaximumStripes), DeriverOf(kdf, areaKeySize)));
        }

        foreach (var digest in description.GetProperty("digests").EnumerateObject().Select(digest => digest.Value).Where(digest => Text(digest, "type") == "pbkdf2"))
        {
            _digests.Add(new Digest(Text(digest, "hash"), Convert.FromBase64String(Text(digest, "salt")), Rounds((ulong)Math.Max(0, Number(digest, "iterations"))), Convert.FromBase64String(Text(digest, "digest")),
                [.. digest.GetProperty("keyslots").EnumerateArray().Select(id => id.GetString() ?? "")]));
        }

        foreach (var segment in description.GetProperty("segments").EnumerateObject().Select(segment => segment.Value).Where(segment => !segment.TryGetProperty("flags", out _)).OrderBy(segment => Number(segment, "offset")))
        {
            var sectorSize = (int)Math.Clamp(Number(segment, "sector_size"), 512, 4096);
            _segments.Add(new Segment(Number(segment, "offset"), Text(segment, "size") == "dynamic" ? 0 : Number(segment, "size"), Number(segment, "iv_tweak"), Text(segment, "encryption"), sectorSize, Text(segment, "type") == "linear"));
            _problem = segment.TryGetProperty("integrity", out _) ? "The volume has checksums in between (dm-integrity)." : _problem;
        }

        if (_segments.Count == 0)
        {
            throw new IOException("The description of the encrypted volume is damaged.");
        }
    }

    private static Func<byte[], byte[]> DeriverOf(JsonElement kdf, int length)
    {
        var (kind, salt) = (Text(kdf, "type"), Convert.FromBase64String(Text(kdf, "salt")));
        if (kind == "pbkdf2")
        {
            var (hash, rounds) = (Text(kdf, "hash"), Rounds((ulong)Math.Max(0, Number(kdf, "iterations"))));
            return passphrase => Stretch(passphrase, salt, rounds, hash, length);
        }

        var (passes, memory, lanes) = ((int)Math.Clamp(Number(kdf, "time"), 0, int.MaxValue), (int)Math.Clamp(Number(kdf, "memory"), 0, int.MaxValue), (int)Math.Clamp(Number(kdf, "cpus"), 0, int.MaxValue));
        return kind is "argon2i" or "argon2id" ? passphrase => Argon2.Derive(passphrase, salt, kind == "argon2i" ? 1 : 2, passes, memory, lanes, length) : _ => throw new UnknownEncryptionException(kind);
    }

    private static string Text(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    /// <summary>Large numbers stand there as texts.</summary>
    private static long Number(JsonElement element, string name) => !element.TryGetProperty(name, out var value) ? 0
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) || value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out number) ? Math.Clamp(number, 0, 1L << 60) : 0;

    // ---- Opening --------------------------------------------------------------------------------------------------------------------------------

    public override IBlockSource? Open(string key) => OpenWith(Encoding.UTF8.GetBytes(key));

    /// <summary>A key file counts as it is; a passphrase that somebody has put into a text file often got the end of a line.</summary>
    public override IBlockSource? Open(byte[] file)
    {
        var end = file.AsSpan().TrimEnd("\r\n"u8).Length;
        return OpenWith(file) ?? (end < file.Length && end > 0 ? OpenWith(file[..end]) : null);
    }

    private IBlockSource? OpenWith(byte[] passphrase)
    {
        UnknownEncryptionException? unknown = null;
        foreach (var slot in _slots)
        {
            try
            {
                var key = KeyFrom(slot, passphrase);
                if (_digests.Exists(digest => digest.Slots.Contains(slot.Id) && Stretch(key, digest.Salt, digest.Rounds, digest.Hash, digest.Value.Length).AsSpan().SequenceEqual(digest.Value)))
                {
                    return OpenSegments(key);
                }
            }
            catch (UnknownEncryptionException exception)
            {
                unknown = exception;
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                // this slot is damaged, another one may take the same passphrase
            }
        }

        return unknown is null ? null : throw unknown;
    }

    private byte[] KeyFrom(Slot slot, byte[] passphrase)
    {
        if (slot.KeySize == 0 || slot.AreaKeySize == 0)
        {
            throw new IOException("A slot for a key is damaged.");
        }

        var cipher = CipherOf(slot.Encryption, slot.Derive(passphrase), AreaSector);
        var size = slot.KeySize * slot.Stripes;
        var area = _source.ReadExactly(slot.Offset, (size + AreaSector - 1) / AreaSector * AreaSector);
        cipher.Decrypt(area, 0);
        return Gather(area.AsSpan(0, size), slot.KeySize, slot.Stripes, slot.SpreadHash);
    }

    /// <summary>The key was spread over many parts, so that destroying any of them destroys it: each goes through the hash and onto the next.</summary>
    private static byte[] Gather(ReadOnlySpan<byte> area, int size, int stripes, string hash)
    {
        var key = new byte[size];
        for (var stripe = 0; stripe < stripes; stripe++)
        {
            ParityMath.Xor(key, area.Slice(stripe * size, size));
            if (stripe == stripes - 1)
            {
                break;
            }

            var name = HashOf(hash);
            var part = CryptographicOperations.HashData(name, []).Length;
            var mixed = new byte[size];
            for (var at = 0; at < size; at += part)
            {
                var block = new byte[4 + Math.Min(part, size - at)];
                BinaryPrimitives.WriteInt32BigEndian(block, at / part);
                key.AsSpan(at, block.Length - 4).CopyTo(block.AsSpan(4));
                CryptographicOperations.HashData(name, block).AsSpan(0, block.Length - 4).CopyTo(mixed.AsSpan(at));
            }

            key = mixed;
        }

        return key;
    }

    private DecryptedSource OpenSegments(byte[] key)
    {
        if (_problem.Length > 0)
        {
            throw new UnknownEncryptionException(_problem);
        }

        var encrypted = _segments.Where(segment => !segment.IsPlain).ToList();
        if (encrypted.Count == 0 || encrypted.Select(segment => (segment.Encryption, segment.SectorSize)).Distinct().Count() > 1)
        {
            throw new UnknownEncryptionException("The volume was just being encrypted anew.");
        }

        var parts = new List<DecryptedSource.Part>();
        long start = 0;
        foreach (var segment in _segments)
        {
            var length = segment.Size > 0 ? Math.Min(segment.Size, _source.Length - segment.Offset) : _source.Length - segment.Offset;
            length = length / segment.SectorSize * segment.SectorSize;
            parts.Add(new DecryptedSource.Part(start, length, segment.Offset, segment.FirstNumber * AreaSector, segment.IsPlain));
            start += Math.Max(0, length);
        }

        return new DecryptedSource(_source, CipherOf(encrypted[0].Encryption, key, encrypted[0].SectorSize), parts);
    }

    // ---- Names of Linux -------------------------------------------------------------------------------------------------------------------------------

    /// <summary>"aes-xts-plain64", "aes-cbc-essiv:sha256" …</summary>
    private static SectorCipher CipherOf(string encryption, byte[] key, int sectorSize)
    {
        var parts = encryption.Split('-', 3);
        if (parts is not ["aes", _, _] || key.Length is not (16 or 24 or 32 or 48 or 64))
        {
            throw new UnknownEncryptionException(encryption);
        }

        switch (parts[1], parts[2])
        {
            case ("xts", "plain64" or "plain") when key.Length is 32 or 64:
                return new XtsCipher(key, sectorSize, AreaSector);
            case ("cbc", "plain64" or "plain"):
                return new CbcCipher(key, sectorSize, position =>
                {
                    var start = new byte[16];
                    BinaryPrimitives.WriteInt64LittleEndian(start, parts[2] == "plain" ? (uint)(position / AreaSector) : position / AreaSector);
                    return start;
                });
            case ("cbc", "essiv:sha256"):
                var aes = Aes.Create();
                aes.Key = SHA256.HashData(key);
                return new CbcCipher(key, sectorSize, position =>
                {
                    var start = new byte[16];
                    BinaryPrimitives.WriteInt64LittleEndian(start, position / AreaSector);
                    return aes.EncryptEcb(start, PaddingMode.None);
                });
            default:
                throw new UnknownEncryptionException(encryption);
        }
    }

    private static HashAlgorithmName HashOf(string name) => name.ToLowerInvariant() switch
    {
        "sha1" => HashAlgorithmName.SHA1, "sha256" => HashAlgorithmName.SHA256, "sha384" => HashAlgorithmName.SHA384, "sha512" => HashAlgorithmName.SHA512, _ => throw new UnknownEncryptionException(name),
    };

    private static byte[] Stretch(byte[] passphrase, byte[] salt, int rounds, string hash, int length) => Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, rounds, HashOf(hash), length);

    private static int Rounds(ulong value) => (int)Math.Clamp(value, 1, MaximumRounds);
}
