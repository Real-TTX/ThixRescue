using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

public enum FileKind
{
    File = 0,
    Folder = 1,

    /// <summary>A symbolic link: shown with its target, never followed.</summary>
    Link = 2,

    /// <summary>A device, pipe or socket: nothing that could be saved.</summary>
    Special = 3,
}

/// <summary>A file or folder of an opened file system.</summary>
public sealed class FileEntry
{
    public required string Name { get; init; }

    /// <summary>The way from the root, with "/" between the names ("Fotos/2019/a.jpg"); empty for the root.</summary>
    public string Path { get; init; } = "";

    public FileKind Kind { get; init; }

    /// <summary>Whether it is an ordinary file or a deleted one, and what is left of it.</summary>
    public FileCondition Condition { get; init; }

    public long Size { get; init; }

    public DateTimeOffset? Modified { get; init; }

    /// <summary>The target of a link.</summary>
    public string Target { get; init; } = "";

    /// <summary>An older state beside the files (snapshots): left out when everything is saved, because it is mostly the same again.</summary>
    public bool IsAside { get; init; }

    /// <summary>What the file system knows it by.</summary>
    internal object? Handle { get; init; }

    public bool IsFolder => Kind == FileKind.Folder;

    /// <summary>The path of something in this folder.</summary>
    internal string PathOf(string name) => Path.Length == 0 ? name : $"{Path}/{name}";
}

/// <summary>
/// The files of one file system, only for reading. What cannot be read is an <see cref="IOException"/> – of the folder or file it concerns, not of the whole –, also
/// when the structures on the disk make no sense. Safe for several threads.
/// </summary>
public interface IFileTree : IDisposable
{
    FileEntry Root { get; }

    /// <summary>The content of a folder, folders first, by name.</summary>
    IReadOnlyList<FileEntry> List(FileEntry folder);

    /// <summary>The content of a file. A read that fails leaves the position where it was, so the reader can step over the place.</summary>
    Stream Open(FileEntry file);
}

/// <summary>Opens the file system of a volume.</summary>
internal static class FileTrees
{
    /// <summary>The kinds of content whose files can be shown.</summary>
    public static bool CanOpen(ContentKind kind) =>
        kind is ContentKind.Ext or ContentKind.Btrfs or ContentKind.Ntfs or ContentKind.Fat or ContentKind.ExFat or ContentKind.Xfs or ContentKind.HfsPlus or ContentKind.ReFs or ContentKind.Zfs or ContentKind.Apfs;

    /// <exception cref="IOException">The file system cannot be read.</exception>
    public static IFileTree Open(ContentKind kind, IBlockSource source) => kind switch
    {
        ContentKind.Ext => ExtTree.Open(source),
        ContentKind.Btrfs => BtrfsTree.Open([source]),
        ContentKind.Xfs => XfsTree.Open(source),
        ContentKind.Fat => FatTree.Open(source),
        ContentKind.Ntfs => NtfsTree.Open(source),
        ContentKind.ExFat => ExFatTree.Open(source),
        ContentKind.Apfs => ApfsTree.Open(source),
        _ when kind != ContentKind.Zfs && CanOpen(kind) => LibraryTree.Open(kind, source),
        _ => throw new IOException($"{kind} has no files to show."),
    };

    public static IReadOnlyList<FileEntry> Sorted(IEnumerable<FileEntry> entries) =>
        [.. entries.OrderBy(entry => entry.Kind != FileKind.Folder).ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)];

    public static DateTimeOffset? Time(long seconds, uint nanoseconds = 0) =>
        seconds is 0 or < -62_135_596_800 or > 253_402_300_799 ? null : DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(Math.Min(nanoseconds, 999_999_999) / 100);
}

/// <summary>The content of a file as a stream over a function that reads a range of it.</summary>
internal sealed class ContentStream(long length, ContentStream.Reader read) : Stream
{
    /// <summary>Fills the whole buffer from the offset or throws an <see cref="IOException"/>.</summary>
    public delegate void Reader(long offset, Span<byte> buffer);

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position { get; set; }

    public override int Read(Span<byte> buffer)
    {
        var count = (int)Math.Min(buffer.Length, Math.Max(0, length - Position));
        if (count > 0)
        {
            read(Position, buffer[..count]);
            Position += count;
        }

        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override long Seek(long offset, SeekOrigin origin) => Position = offset + origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => Position, _ => length };

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Reading a source exactly, as the file systems need it.</summary>
internal static class SourceReading
{
    /// <summary>Exactly so many bytes, else an <see cref="IOException"/>.</summary>
    public static byte[] ReadExactly(this IBlockSource source, long offset, int count)
    {
        if (count == 0)
        {
            return [];
        }

        var data = source.Read(offset, count);
        return data.Length == count ? data : throw new IOException("This place lies outside of the volume.");
    }

    public static Stream AsStream(this IBlockSource source) => new ContentStream(source.Length, (offset, buffer) => source.ReadExactly(offset, buffer.Length).CopyTo(buffer));
}
