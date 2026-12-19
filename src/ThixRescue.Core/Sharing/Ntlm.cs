using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Sharing;

/// <summary>
/// The server's side of NTLMv2, for one user that only exists here: a name and a password that are made anew every time. It has nothing to do with the accounts of the computer, and never asks
/// them.
/// </summary>
internal sealed class Ntlm(string user, string password)
{
    private const uint FlagKeyExchange = 0x40000000;

    private static readonly byte[] Signature = "NTLMSSP\0"u8.ToArray();

    private readonly byte[] _challenge = RandomNumberGenerator.GetBytes(8);

    /// <summary>The message inside of what a client sends, whatever is wrapped around it.</summary>
    public static byte[]? MessageIn(ReadOnlySpan<byte> wrapped) => wrapped.IndexOf(Signature) is >= 0 and var start ? wrapped[start..].ToArray() : null;

    public static uint KindOf(byte[] message) => new Fields(message).UInt32(8);

    /// <summary>The answer to the first message: a number to be mixed into the password.</summary>
    public byte[] Challenge(byte[] negotiate)
    {
        const uint Always = 0x00000001 | 0x00000004 | 0x00000010 | 0x00000200 | 0x00008000 | 0x00020000 | 0x00080000 | 0x00800000 | 0x02000000; // Unicode, target, signing, NTLM, extended security, information
        const uint Optional = 0x20000000 | FlagKeyExchange | 0x80000000;
        var name = Encoding.Unicode.GetBytes("THIXRESCUE");
        byte[] information =
        [
            .. Pair(2, name), .. Pair(1, name), .. Pair(4, name), .. Pair(3, name), .. Pair(7, BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc())), .. Pair(0, []),
        ];
        var message = new byte[56 + name.Length + information.Length];
        Signature.CopyTo(message, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(8), 2);
        Place(message, 12, 56, name.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(20), Always | new Fields(negotiate).UInt32(12) & Optional);
        _challenge.CopyTo(message, 24);
        Place(message, 40, 56 + name.Length, information.Length);
        (message[48], message[50], message[55]) = (10, 0, 15); // a version, which nobody looks at
        name.CopyTo(message, 56);
        information.CopyTo(message, 56 + name.Length);
        return message;

        static byte[] Pair(ushort id, byte[] value) => [.. BitConverter.GetBytes(id), .. BitConverter.GetBytes((ushort)value.Length), .. value];

        static void Place(byte[] message, int at, int offset, int length)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(at), (ushort)length);
            BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(at + 2), (ushort)length);
            BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(at + 4), offset);
        }
    }

    /// <summary>The key of the session when the last message proves the password; else null.</summary>
    public byte[]? Verify(byte[] authenticate)
    {
        var fields = new Fields(authenticate);
        byte[] Part(int at) => fields.Slice((int)Math.Min(fields.UInt32(at + 4), int.MaxValue), fields.UInt16(at)).ToArray();
        var (answer, domain, name, wrappedKey) = (Part(20), Part(28), Encoding.Unicode.GetString(Part(36)), Part(52));
        if (answer.Length < 24 || !name.Equals(user, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var key = HMACMD5.HashData(Md4.Hash(Encoding.Unicode.GetBytes(password)), (byte[])[.. Encoding.Unicode.GetBytes(name.ToUpperInvariant()), .. domain]);
        var proof = HMACMD5.HashData(key, (byte[])[.. _challenge, .. answer[16..]]);
        if (!CryptographicOperations.FixedTimeEquals(proof, answer.AsSpan(0, 16)))
        {
            return null;
        }

        var session = HMACMD5.HashData(key, proof);
        return (fields.UInt32(60) & FlagKeyExchange) != 0 && wrappedKey.Length == 16 ? Rc4(session, wrappedKey) : session;
    }

    internal static byte[] Rc4(byte[] key, byte[] data)
    {
        byte[] state = [.. Enumerable.Range(0, 256).Select(value => (byte)value)];
        for (int index = 0, other = 0; index < 256; index++)
        {
            other = (other + state[index] + key[index % key.Length]) & 0xFF;
            (state[index], state[other]) = (state[other], state[index]);
        }

        var result = new byte[data.Length];
        for (int at = 0, index = 0, other = 0; at < data.Length; at++)
        {
            index = (index + 1) & 0xFF;
            other = (other + state[index]) & 0xFF;
            (state[index], state[other]) = (state[other], state[index]);
            result[at] = (byte)(data[at] ^ state[(state[index] + state[other]) & 0xFF]);
        }

        return result;
    }
}

/// <summary>MD4 (RFC 1320): long broken, but NTLM makes the key of a password with it.</summary>
internal static class Md4
{
    public static byte[] Hash(ReadOnlySpan<byte> data)
    {
        var padded = new byte[(data.Length + 8) / 64 * 64 + 64];
        data.CopyTo(padded);
        padded[data.Length] = 0x80;
        BinaryPrimitives.WriteInt64LittleEndian(padded.AsSpan(padded.Length - 8), data.Length * 8L);
        uint a = 0x67452301, b = 0xEFCDAB89, c = 0x98BADCFE, d = 0x10325476;
        var words = new uint[16];
        for (var block = 0; block < padded.Length; block += 64)
        {
            for (var index = 0; index < 16; index++)
            {
                words[index] = BinaryPrimitives.ReadUInt32LittleEndian(padded.AsSpan(block + index * 4));
            }

            var (oldA, oldB, oldC, oldD) = (a, b, c, d);
            for (var step = 0; step < 48; step++)
            {
                var (mixed, word, turn) = (step / 16) switch
                {
                    0 => (b & c | ~b & d, step, (step % 4) switch { 0 => 3, 1 => 7, 2 => 11, _ => 19 }),
                    1 => ((b & c | b & d | c & d) + 0x5A827999, step % 4 * 4 + step % 16 / 4, (step % 4) switch { 0 => 3, 1 => 5, 2 => 9, _ => 13 }),
                    _ => ((b ^ c ^ d) + 0x6ED9EBA1, Third[step % 16], (step % 4) switch { 0 => 3, 1 => 9, 2 => 11, _ => 15 }),
                };
                (a, d, c, b) = (d, c, b, BitOperations.RotateLeft(a + mixed + words[word], turn));
            }

            (a, b, c, d) = (a + oldA, b + oldB, c + oldC, d + oldD);
        }

        var hash = new byte[16];
        foreach (var (value, index) in new[] { a, b, c, d }.Select((value, index) => (value, index)))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(hash.AsSpan(index * 4), value);
        }

        return hash;
    }

    private static readonly int[] Third = [0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15];
}
