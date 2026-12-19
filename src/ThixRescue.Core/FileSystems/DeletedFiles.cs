using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>What is left of a file.</summary>
public enum FileCondition
{
    /// <summary>An ordinary file of the file system.</summary>
    Present = 0,

    /// <summary>In the recycle bin, under its old name.</summary>
    InBin = 1,

    /// <summary>Deleted, and nothing else uses its place.</summary>
    Deleted = 2,

    /// <summary>Deleted, and the file system no longer says where all of it lay: the place is the most likely one.</summary>
    Uncertain = 3,

    /// <summary>Deleted, and other files use a part of its place now.</summary>
    PartlyOverwritten = 4,

    /// <summary>Deleted, and its whole place is in use.</summary>
    Overwritten = 5,

    /// <summary>Only the name is left: the file system has forgotten where the content was.</summary>
    NameOnly = 6,

    /// <summary>Found by its content, without a name; its structure is whole.</summary>
    ByContent = 7,

    /// <summary>Found by its content, and its structure breaks off.</summary>
    Cut = 8,
}

/// <summary>A deleted file or folder that was found.</summary>
/// <param name="Folder">Its folder ("Fotos/2019"), null when that cannot be told any more.</param>
/// <param name="Open">The content; null for a folder, or when nothing of it is left.</param>
internal sealed record DeletedFile(string Name, string? Folder, long Size, DateTimeOffset? Modified, FileCondition Condition, Func<Stream>? Open)
{
    public bool IsFolder { get; init; }

    /// <summary>Where its content begins on the source, -1 when that says nothing (a small one inside of a record).</summary>
    public long Start { get; init; } = -1;

    /// <summary>A folder of the recycle bin: what is in it is still listed by the file system.</summary>
    public FileEntry? Present { get; init; }
}

/// <summary>Finds what was deleted from a file system.</summary>
internal static class DeletedFiles
{
    public const int Maximum = 2_000_000;

    /// <summary>The kinds whose deleted files can be found.</summary>
    public static bool CanFind(ContentKind kind) => kind is ContentKind.Ntfs or ContentKind.Fat or ContentKind.ExFat or ContentKind.Ext or ContentKind.Apfs;

    /// <summary>A name for a file that has lost its own: its number, and the ending its first bytes tell.</summary>
    public static string NameFor(long number, Func<Stream> open)
    {
        var ending = "";
        try
        {
            using var content = open();
            var start = new byte[Math.Min(content.Length, 512)];
            content.ReadExactly(start);
            ending = FileSignature.EndingOf(start);
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            // the name does without
        }

        return F("Datei {0}", "File {0}", number) + ending;
    }

    /// <exception cref="IOException">The structures of the file system cannot be read.</exception>
    public static IReadOnlyList<DeletedFile> Find(ContentKind kind, IBlockSource source, IFileTree tree, Action<double>? report, CancellationToken cancellationToken)
    {
        IReadOnlyList<DeletedFile> found = kind switch
        {
            ContentKind.Ntfs => new NtfsDeleted(source, cancellationToken).Find(report),
            ContentKind.Fat => new FatDeleted(source, cancellationToken).Find(report),
            ContentKind.ExFat => new ExFatDeleted(source, cancellationToken).Find(report),
            ContentKind.Ext => ExtDeleted.Find(source, report, cancellationToken),
            ContentKind.Apfs => new ApfsDeleted((ApfsTree)tree, cancellationToken).Find(report),
            _ => [],
        };
        return kind is ContentKind.Ntfs or ContentKind.ExFat or ContentKind.Fat ? [.. RecycleBin.Find(tree, cancellationToken), .. found] : found;
    }
}

/// <summary>
/// The files of a volume together with what was deleted from it: every deleted file stands in the folder it was in, with its condition. What has no known folder any more is
/// gathered in one of its own.
/// </summary>
internal sealed class CombinedTree : IFileTree
{
    private readonly IFileTree _present;
    private readonly Dictionary<string, List<FileEntry>> _deleted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);

    public CombinedTree(IFileTree present, IReadOnlyList<DeletedFile> deleted)
    {
        _present = present;
        Lost = T("Ohne bekannten Ordner", "Without a known folder");
        foreach (var file in deleted)
        {
            Add(file);
        }

        All = [.. _deleted.Values.SelectMany(entries => entries).Where(entry => !entry.IsFolder)];
    }

    public FileEntry Root => _present.Root;

    /// <summary>The files without the deleted ones.</summary>
    public IFileTree Present => _present;

    /// <summary>The name of the folder for files whose own is not known.</summary>
    public string Lost { get; }

    /// <summary>All deleted files, wherever they were.</summary>
    public IReadOnlyList<FileEntry> All { get; }

    public IReadOnlyList<FileEntry> List(FileEntry folder)
    {
        IReadOnlyList<FileEntry> present = folder.Handle is DeletedFile deleted ? deleted.Present is { } inBin ? Moved(folder, _present.List(inBin)) : [] : _present.List(folder);
        if (!_deleted.TryGetValue(folder.Path, out var added))
        {
            return present;
        }

        // a folder that exists is not listed a second time because something in it was deleted
        var names = present.Where(entry => entry.IsFolder).Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        return FileTrees.Sorted([.. present, .. added.Where(entry => !entry.IsFolder || !names.Contains(entry.Name))]);
    }

    public Stream Open(FileEntry file) => file.Handle is DeletedFile deleted ? deleted.Open?.Invoke() ?? throw new IOException("Nothing is left of the content.") : _present.Open(file);

    public void Dispose() => _present.Dispose();

    private void Add(DeletedFile file)
    {
        var folder = file.Folder ?? Lost;
        EnsureFolder(folder);
        var path = folder.Length == 0 ? file.Name : $"{folder}/{file.Name}";
        if (file.IsFolder && !_folders.Add(path))
        {
            return;
        }

        AddEntry(folder, new FileEntry { Name = file.Name, Path = path, Kind = file.IsFolder ? FileKind.Folder : FileKind.File, Size = file.Size, Modified = file.Modified, Condition = file.Condition, Handle = file });
    }

    /// <summary>The folders above, as far as they are not there any more.</summary>
    private void EnsureFolder(string path)
    {
        if (path.Length == 0 || !_folders.Add(path))
        {
            return;
        }

        var slash = path.LastIndexOf('/');
        var (parent, name) = (slash < 0 ? "" : path[..slash], path[(slash + 1)..]);
        EnsureFolder(parent);
        AddEntry(parent, new FileEntry { Name = name, Path = path, Kind = FileKind.Folder, Condition = FileCondition.Deleted, Handle = new DeletedFile(name, parent, 0, null, FileCondition.Deleted, null) { IsFolder = true } });
    }

    private void AddEntry(string folder, FileEntry entry)
    {
        if (!_deleted.TryGetValue(folder, out var entries))
        {
            _deleted[folder] = entries = [];
        }

        entries.Add(entry);
    }

    private static IReadOnlyList<FileEntry> Moved(FileEntry folder, IReadOnlyList<FileEntry> entries) =>
        [.. entries.Select(entry => new FileEntry { Name = entry.Name, Path = folder.PathOf(entry.Name), Kind = entry.Kind, Size = entry.Size, Modified = entry.Modified, Target = entry.Target, Condition = FileCondition.InBin, Handle = entry.Handle })];
}

/// <summary>
/// The recycle bin of Windows: a file gets a new name there ("$R1A2B3C.jpg"), and a small one beside it ("$I1A2B3C.jpg") keeps the old name and folder.
/// </summary>
internal static class RecycleBin
{
    private const int MaximumSize = 4096;

    public static IReadOnlyList<DeletedFile> Find(IFileTree tree, CancellationToken cancellationToken)
    {
        var found = new List<DeletedFile>();
        foreach (var bin in Try(() => tree.List(tree.Root)).Where(entry => entry.IsFolder && entry.Name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)))
        {
            // a folder per person on the disk; on a stick the files may lie in the bin itself
            foreach (var folder in Try(() => tree.List(bin)).Where(entry => entry.IsFolder).Append(bin))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entries = Try(() => tree.List(folder));
                var contents = entries.Where(entry => entry.Name.StartsWith("$R", StringComparison.OrdinalIgnoreCase)).ToDictionary(entry => entry.Name[2..], StringComparer.OrdinalIgnoreCase);
                foreach (var info in entries.Where(entry => entry.Kind == FileKind.File && entry.Name.StartsWith("$I", StringComparison.OrdinalIgnoreCase) && entry.Size is > 24 and <= MaximumSize))
                {
                    if (contents.TryGetValue(info.Name[2..], out var content) && ReadPath(tree, info) is { } path)
                    {
                        var slash = path.LastIndexOf('/');
                        found.Add(new DeletedFile(path[(slash + 1)..], slash < 0 ? "" : path[..slash], content.Size, content.Modified, FileCondition.InBin, content.IsFolder ? null : () => tree.Open(content))
                        {
                            IsFolder = content.IsFolder, Present = content.IsFolder ? content : null,
                        });
                    }
                }
            }
        }

        return found;
    }

    /// <summary>The old path below the drive: version 1 has a fixed field of 260 characters, version 2 says the length.</summary>
    internal static string? ReadPath(byte[] info)
    {
        var fields = new Recovery.Metadata.Fields(info);
        var version = fields.UInt64(0);
        var (start, length) = version == 1 ? (24, 520) : version == 2 ? (28, (int)Math.Min(fields.UInt32(24), 2000) * 2) : (0, 0);
        if (length == 0)
        {
            return null;
        }

        var text = System.Text.Encoding.Unicode.GetString(info.AsSpan(Math.Min(start, info.Length), Math.Clamp(info.Length - start, 0, length) & ~1));
        var end = text.IndexOf('\0');
        text = (end < 0 ? text : text[..end]).Replace('\\', '/');
        text = text.Length > 2 && text[1] == ':' ? text[2..] : text;
        return text.Trim('/') is { Length: > 0 } path ? path : null;
    }

    private static string? ReadPath(IFileTree tree, FileEntry info)
    {
        try
        {
            using var content = tree.Open(info);
            var data = new byte[info.Size];
            content.ReadExactly(data);
            return ReadPath(data);
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }
    }

    private static IReadOnlyList<FileEntry> Try(Func<IReadOnlyList<FileEntry>> list)
    {
        try
        {
            return list();
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return [];
        }
    }
}

/// <summary>A file of clusters that lie anywhere: reads them in their order.</summary>
internal static class ClusterStream
{
    /// <param name="runs">Where the content lies (bytes), -1 for a hole that reads as zeros.</param>
    /// <param name="valid">Behind this nothing was ever written: zeros.</param>
    public static Stream Open(IBlockSource source, IReadOnlyList<(long Start, long Length)> runs, long size, long valid) => new ContentStream(size, ReaderOf(source, runs, valid));

    public static ContentStream.Reader ReaderOf(IBlockSource source, IReadOnlyList<(long Start, long Length)> runs, long valid)
    {
        var ends = new long[runs.Count];
        long length = 0;
        for (var index = 0; index < ends.Length; index++)
        {
            ends[index] = length += runs[index].Length;
        }

        return (offset, buffer) =>
        {
            var run = Array.BinarySearch(ends, offset + 1);
            run = run < 0 ? ~run : run;
            for (var done = 0; done < buffer.Length;)
            {
                var position = offset + done;
                if (position >= valid)
                {
                    buffer[done..].Clear();
                    return;
                }

                if (run >= ends.Length)
                {
                    throw new IOException("This part of the file is not known any more.");
                }

                var count = (int)Math.Min(Math.Min(ends[run], valid) - position, buffer.Length - done);
                if (runs[run].Start < 0)
                {
                    buffer.Slice(done, count).Clear();
                }
                else
                {
                    source.ReadExactly(runs[run].Start + position - (ends[run] - runs[run].Length), count).CopyTo(buffer[done..]);
                }

                done += count;
                run += position + count == ends[run] ? 1 : 0;
            }
        };
    }
}
