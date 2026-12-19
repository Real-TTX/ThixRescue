using DiscUtils;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// NTFS, FAT, exFAT, HFS+ and ReFS, read by DiscUtils. Whatever the library throws at damaged structures becomes an <see cref="IOException"/> here. It is not made for
/// several threads, so one works at a time.
/// </summary>
internal sealed class LibraryTree : IFileTree
{
    /// <summary>Links are followed by the library. A folder that contains itself would never end: deeper than this it is cut off.</summary>
    private const int MaximumDepth = 100;

    private readonly object _gate = new();
    private readonly DiscFileSystem _files;
    private readonly IUnixFileSystem? _unix;

    private LibraryTree(DiscFileSystem files)
    {
        _files = files;
        _unix = files as IUnixFileSystem;
        Root = new FileEntry { Name = "", Kind = FileKind.Folder, Handle = new Place("", 0, null, 0) };
    }

    /// <summary>The path for the library, and the numbers of the folders above: a link back to one of them is recognised by it.</summary>
    private sealed record Place(string Path, long Number, Place? Parent, int Depth)
    {
        public bool IsBelow(long number)
        {
            for (var place = this; place is not null; place = place.Parent)
            {
                if (place.Number == number)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public FileEntry Root { get; }

    public static LibraryTree Open(ContentKind kind, IBlockSource source) => Guard(() =>
    {
        var stream = source.AsStream();
        DiscFileSystem files = kind switch
        {
            ContentKind.Ntfs => new DiscUtils.Ntfs.NtfsFileSystem(stream),
            ContentKind.Fat => new DiscUtils.Fat.FatFileSystem(stream),
            ContentKind.ExFat => new DiscUtils.ExFat.ExFatFileSystem(stream),
            ContentKind.HfsPlus => new DiscUtils.HfsPlus.HfsPlusFileSystem(stream),
            ContentKind.ReFs => new DiscUtils.ReFs.ReFsFileSystem(stream),
            _ => throw new IOException($"{kind} is not known here."),
        };
        if (files is DiscUtils.Ntfs.NtfsFileSystem ntfs)
        {
            ntfs.NtfsOptions.HideHiddenFiles = false;
            ntfs.NtfsOptions.HideSystemFiles = false;
            ntfs.NtfsOptions.HideMetafiles = true;
        }

        var tree = new LibraryTree(files);
        tree.List(tree.Root); // shows at once whether it can be read
        return tree;
    });

    public void Dispose() => _files.Dispose();

    public IReadOnlyList<FileEntry> List(FileEntry folder)
    {
        var place = (Place)folder.Handle!;
        if (place.Depth > MaximumDepth)
        {
            return [];
        }

        lock (_gate)
        {
            return Guard(() =>
            {
                var entries = new List<FileEntry>();
                foreach (var path in _files.GetFileSystemEntries(place.Path))
                {
                    if (Describe(folder, place, path) is { } entry)
                    {
                        entries.Add(entry);
                    }
                }

                return FileTrees.Sorted(entries);
            });
        }
    }

    public Stream Open(FileEntry file)
    {
        var path = ((Place)file.Handle!).Path;
        Stream content;
        lock (_gate)
        {
            content = Guard(() => _files.OpenFile(path, FileMode.Open, FileAccess.Read));
        }

        return new ContentStream(file.Size, (offset, buffer) =>
        {
            var data = new byte[buffer.Length];
            lock (_gate)
            {
                Guard(() =>
                {
                    content.Position = offset;
                    content.ReadExactly(data);
                    return 0;
                });
            }

            data.CopyTo(buffer);
        });
    }

    /// <summary>An entry with its values; one that cannot be read is left out, the rest of the folder stays.</summary>
    private FileEntry? Describe(FileEntry folder, Place parent, string path)
    {
        try
        {
            var name = path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
            var number = _unix?.GetUnixFileInfo(path).Inode ?? 0;
            var attributes = _files.GetAttributes(path);
            var isFolder = (attributes & FileAttributes.Directory) != 0;
            var isLink = (attributes & FileAttributes.ReparsePoint) != 0 && _unix is null && IsLink(path);
            if (isFolder && number != 0 && parent.IsBelow(number))
            {
                isLink = true;
            }

            return new FileEntry
            {
                Name = name, Path = folder.PathOf(name), Kind = isLink ? FileKind.Link : isFolder ? FileKind.Folder : FileKind.File, Size = isFolder || isLink ? 0 : _files.GetFileLength(path),
                Modified = TimeOf(path), Handle = new Place(path, number, parent, parent.Depth + 1),
            };
        }
        catch (SourceLostException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>A junction or symbolic link of NTFS; other reparse points (OneDrive, deduplication, compression by the system) are files with a content.</summary>
    private bool IsLink(string path) => _files is DiscUtils.Ntfs.NtfsFileSystem ntfs && ntfs.GetReparsePoint(path) is { } point && (uint)point.Tag is 0xA0000003 or 0xA000000C;

    private DateTimeOffset? TimeOf(string path)
    {
        var time = _files.GetLastWriteTimeUtc(path);
        return time.Year is < 1970 or > 9998 ? null : new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc));
    }

    private static T Guard<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception exception) when (exception is not (IOException or OutOfMemoryException) || exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new IOException($"The file system is damaged here ({exception.Message}).", exception);
        }
    }
}
