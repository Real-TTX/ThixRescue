using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Encryption;

/// <summary>What opens an encrypted volume.</summary>
public enum LockKeyKind
{
    /// <summary>A password or passphrase (LUKS takes any text or file).</summary>
    Password = 0,

    /// <summary>The 48 digits of BitLocker.</summary>
    RecoveryKey = 1,

    /// <summary>A file on a USB stick.</summary>
    KeyFile = 2,

    /// <summary>The chip of the computer the disk was in: it helps nowhere else.</summary>
    Computer = 3,

    Other = 4,
}

/// <summary>One of the keys a volume takes.</summary>
/// <param name="Id">What tells it from others: the number Windows shows with a recovery key. May be empty.</param>
public sealed record LockKey(LockKeyKind Kind, string Id = "");

/// <summary>The key is right, but this kind of encryption cannot be read.</summary>
internal sealed class UnknownEncryptionException(string what) : IOException(what);

/// <summary>An encrypted volume whose description is whole: with the right key it opens. A key is tried, never guessed, and never written anywhere.</summary>
internal abstract class VolumeLock
{
    public abstract ContentKind Kind { get; }

    /// <summary>"AES-XTS 256".</summary>
    public abstract string Cipher { get; }

    public abstract IReadOnlyList<LockKey> Keys { get; }

    /// <summary>The size of the encrypted volume (bytes); 0: its description does not say, it goes to the end.</summary>
    public virtual long Size => 0;

    /// <summary>The volume, when its key lies open on the disk itself (BitLocker was suspended); else null.</summary>
    public virtual IBlockSource? OpenWithoutKey() => null;

    /// <summary>The readable volume; null when the key is not the right one.</summary>
    public abstract IBlockSource? Open(string key);

    /// <summary>The same with the content of a key file.</summary>
    public abstract IBlockSource? Open(byte[] file);

    /// <summary>The lock of an encrypted volume; null when there is none, or its description is damaged.</summary>
    public static VolumeLock? Read(ContentKind kind, IBlockSource source)
    {
        try
        {
            return kind switch { ContentKind.BitLocker => BitLockerVolume.Read(source), ContentKind.Luks => LuksVolume.Read(source), _ => null };
        }
        catch (Exception exception) when (exception is IOException and not SourceLostException or ArgumentException or InvalidOperationException or FormatException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
