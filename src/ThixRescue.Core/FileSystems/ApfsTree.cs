using System.Text;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>A volume of a container as it is listed, before its files are opened.</summary>
internal sealed record ApfsVolumeInfo(ulong Number, string Name, long Size, OpenProblem Problem);

/// <summary>What the record of a file or folder says.</summary>
/// <param name="Content">The number under which its content is kept.</param>
/// <param name="Name">One of its names: the record repeats what the folder says.</param>
internal sealed record ApfsInode(ulong Number, ulong Parent, ulong Content, FileKind Kind, long Size, bool IsPacked, DateTimeOffset? Modified, string Name);

/// <summary>The records of one state of a volume: folders, files and where their contents lie.</summary>
internal sealed class ApfsRecords
{
    public const ulong RootFolder = 2;
    public const int TypeInode = 3;
    public const int TypeAttribute = 4;
    public const int TypeExtent = 8;
    public const int TypeEntry = 9;

    private const ulong NumberMask = (1UL << 60) - 1;
    private const uint PackedFlag = 0x20;
    private const ulong HasSizeFlag = 0x40000;
    private const byte FieldName = 4;
    private const byte FieldStream = 8;

    private readonly ApfsContainer _container;
    private readonly bool _isHashed;

    /// <param name="super">The superblock of the volume.</param>
    /// <param name="state">Records that were written later do not count.</param>
    public ApfsRecords(ApfsContainer container, Fields super, ulong state)
    {
        _container = container;
        const ulong CaseInsensitive = 1;
        const ulong NormalizationInsensitive = 8;
        _isHashed = (super.UInt64(56) & (CaseInsensitive | NormalizationInsensitive)) != 0;
        var map = super.UInt64(128);
        var root = container.Find(map, super.UInt64(136), state) ?? throw new IOException("The files of the volume are not known any more.");
        Nodes = new ApfsNodes(container, root, number => container.Find(map, number, state));
    }

    public ApfsNodes Nodes { get; }

    public static (ulong Number, int Type) KeyOf(Fields key) => (key.UInt64(0) & NumberMask, (int)(key.UInt64(0) >> 60));

    public IEnumerable<(Fields Key, Fields Value)> Find(ulong number, int type) => Nodes.Range(key =>
    {
        var (own, kind) = KeyOf(key);
        return own != number ? own.CompareTo(number) : kind.CompareTo(type);
    });

    /// <summary>The name and number in the entry of a folder; an empty name when it makes no sense.</summary>
    public (string Name, ulong Number, int Kind) ReadEntry(Fields key, Fields value)
    {
        var (length, start) = _isHashed ? ((int)(key.UInt32(8) & 0x3FF), 12) : (key.UInt16(8), 10);
        var name = Encoding.UTF8.GetString(key.Slice(start, Math.Max(0, length - 1)));
        return (name.Contains('/') || name.Contains('\0') ? "" : name, value.UInt64(0), value.UInt16(16) & 15);
    }

    public ApfsInode? ReadInode(ulong number) => Find(number, TypeInode).Select(record => ReadInode(number, record.Value)).FirstOrDefault();

    private ApfsInode ReadInode(ulong number, Fields value) => Describe(number, value) is { IsPacked: true, Size: 0 } packed
        ? packed with { Size = ReadAttribute(number, ApplePacked.Attribute) is { } head ? ApplePacked.SizeOf(head) ?? 0 : 0 } : Describe(number, value);

    /// <summary>What the record alone says: the size of a packed file may stand elsewhere, it is 0 then.</summary>
    public static ApfsInode Describe(ulong number, Fields value)
    {
        var mode = value.UInt16(80) & 0xF000;
        var kind = mode switch { 0x4000 => FileKind.Folder, 0x8000 => FileKind.File, 0xA000 => FileKind.Link, _ => FileKind.Special };
        var isPacked = (value.UInt32(68) & PackedFlag) != 0 && kind == FileKind.File;
        long size = 0;
        var name = "";

        // further fields behind the fixed ones: first what they are, then their contents
        var count = value.UInt16(92);
        var position = 96 + count * 4;
        for (var index = 0; index < count && position < value.Length; index++)
        {
            var field = value.At(96 + index * 4);
            if (field.UInt8(0) == FieldStream)
            {
                size = (long)Math.Min(value.UInt64(position), 1UL << 60);
            }
            else if (field.UInt8(0) == FieldName)
            {
                name = value.Text(position, field.UInt16(2));
            }

            position += (field.UInt16(2) + 7) / 8 * 8;
        }

        if (isPacked)
        {
            size = (value.UInt64(48) & HasSizeFlag) != 0 ? (long)Math.Min(value.UInt64(84), 1UL << 60) : 0;
        }

        var time = value.UInt64(24);
        return new ApfsInode(number, value.UInt64(0), value.UInt64(8), kind, kind == FileKind.File ? size : 0, isPacked, FileTrees.Time((long)(time / 1_000_000_000), (uint)(time % 1_000_000_000)), name.Contains('/') ? "" : name);
    }

    /// <summary>A small attribute, or one that is kept like a file (up to 16 MB).</summary>
    public byte[]? ReadAttribute(ulong number, string name)
    {
        if (FindAttribute(number, name) is not { } value)
        {
            return null;
        }

        if (value.IsInside)
        {
            return value.Data.Slice(4, value.Data.UInt16(2)).ToArray();
        }

        var stream = OpenStream(value.Data.UInt64(4), (long)Math.Min(value.Data.UInt64(12), 16 << 20));
        var content = new byte[stream.Length];
        stream.ReadExactly(content);
        return content;
    }

    private (Fields Data, bool IsInside)? FindAttribute(ulong number, string name)
    {
        foreach (var (key, value) in Find(number, TypeAttribute))
        {
            if (key.Text(10, key.UInt16(8)) == name)
            {
                const int Inside = 2;
                return (value, (value.UInt16(0) & Inside) != 0);
            }
        }

        return null;
    }

    public string ReadLink(ulong number) => ReadAttribute(number, "com.apple.fs.symlink") is { } target ? Encoding.UTF8.GetString(target).TrimEnd('\0') : "";

    /// <summary>The content of a file as a person knows it.</summary>
    public Stream Open(ApfsInode file)
    {
        if (!file.IsPacked)
        {
            return OpenStream(file.Content, file.Size);
        }

        var head = ReadAttribute(file.Number, ApplePacked.Attribute) ?? throw new IOException("The description of the packed file is missing.");
        var fork = FindAttribute(file.Number, ApplePacked.ResourceFork) switch
        {
            { IsInside: true } inside => new MemoryStream(inside.Data.Slice(4, inside.Data.UInt16(2)).ToArray()),
            { } outside => OpenStream(outside.Data.UInt64(4), (long)Math.Min(outside.Data.UInt64(12), 1UL << 60)),
            _ => null,
        };
        return new ApplePacked(head, fork).Open();
    }

    private Stream OpenStream(ulong number, long size)
    {
        var runs = RunsOf(number, size);
        return ClusterStream.Open(_container.Source, runs, size, size);
    }

    /// <summary>Where a content lies (bytes); -1 for a hole.</summary>
    public List<(long Start, long Length)> RunsOf(ulong number, long size)
    {
        var runs = new List<(long Start, long Length)>();
        long end = 0;
        foreach (var (key, value) in Find(number, TypeExtent))
        {
            var (position, length, block) = ((long)Math.Min(key.UInt64(8), 1UL << 60), (long)(value.UInt64(0) & (1UL << 56) - 1), (long)Math.Min(value.UInt64(8), 1UL << 50));
            if (position < end || length == 0)
            {
                continue;
            }

            if (position > end)
            {
                runs.Add((-1, position - end));
            }

            runs.Add((block == 0 ? -1 : block * _container.BlockSize, length));
            end = position + length;
        }

        if (end < size && !Nodes.IsDamaged)
        {
            runs.Add((-1, size - end)); // a file may end with a hole
        }

        return runs;
    }
}

/// <summary>
/// The files of one volume of APFS. Its snapshots stand in a folder of their own, which is left out when everything is saved.
/// </summary>
internal sealed class ApfsTree : IFileTree
{
    public const uint Magic = 0x42535041;

    private const ulong RingSearchLimit = 1UL << 62;
    private const ulong Unencrypted = 1;
    private const ulong Sealed = 0x20;
    private const int MaximumDepth = 255;
    private const int TypeSnapshot = 1;

    private readonly ApfsContainer _container;
    private readonly Fields _super;

    /// <summary>A folder or file in the volume or one of its snapshots; without records the folder of the snapshots.</summary>
    private sealed record Place(ApfsRecords? Records, ulong Number, Place? Parent, int Depth)
    {
        public bool IsBelow(ulong number)
        {
            for (var place = this; place is not null && place.Records == Records; place = place.Parent)
            {
                if (place.Number == number)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private ApfsTree(ApfsContainer container, ulong volume, ApfsContainer.State state)
    {
        _container = container;
        _super = container.ReadVolume(state, volume);
        Volume = volume;
        Records = new ApfsRecords(container, _super, state.Number);
        Root = new FileEntry { Name = "", Kind = FileKind.Folder, Handle = new Place(Records, ApfsRecords.RootFolder, null, 0) };
        List(Root); // shows at once whether it can be read
    }

    public FileEntry Root { get; }

    public ulong Volume { get; }

    public ApfsContainer Container => _container;

    internal ApfsRecords Records { get; }

    /// <summary>The volumes of a container at its newest readable state.</summary>
    public static IReadOnlyList<ApfsVolumeInfo> Volumes(ApfsContainer container)
    {
        foreach (var state in container.States)
        {
            var found = new List<ApfsVolumeInfo>();
            foreach (var number in state.Volumes)
            {
                try
                {
                    var super = container.ReadVolume(state, number);
                    var problem = (super.UInt64(264) & Unencrypted) == 0 ? OpenProblem.Encrypted : (super.UInt64(56) & Sealed) != 0 ? OpenProblem.Unsupported : OpenProblem.None;
                    found.Add(new ApfsVolumeInfo(number, super.Text(704, 256), (long)Math.Min(super.UInt64(88), 1UL << 40) * container.BlockSize, problem));
                }
                catch (IOException exception) when (exception is not SourceLostException)
                {
                    // an older state may know it
                }
            }

            if (found.Count > 0)
            {
                return found;
            }
        }

        return [];
    }

    /// <summary>The volume at the newest state in which its first folder can be read.</summary>
    public static ApfsTree Open(ApfsContainer container, ulong volume)
    {
        IOException? failure = null;
        foreach (var state in container.States)
        {
            try
            {
                return new ApfsTree(container, volume, state);
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                failure ??= exception;
            }
        }

        throw failure ?? new IOException("No state of the volume can be read.");
    }

    /// <summary>The only volume, or the largest one with files.</summary>
    public static ApfsTree Open(IBlockSource source)
    {
        var container = new ApfsContainer(source);
        var volume = Volumes(container).Where(volume => volume.Problem == OpenProblem.None).MaxBy(volume => volume.Size) ?? throw new IOException("The container has no volume that can be read.");
        return Open(container, volume.Number);
    }

    /// <summary>The volume as it was at an older state of the container; null when that is no longer whole.</summary>
    public static ApfsTree? TryOpen(ApfsContainer container, ulong volume, ApfsContainer.State state)
    {
        try
        {
            return new ApfsTree(container, volume, state);
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }
    }

    public void Dispose()
    {
    }

    public IReadOnlyList<FileEntry> List(FileEntry folder)
    {
        var place = (Place)folder.Handle!;
        if (place.Depth > MaximumDepth)
        {
            return [];
        }

        if (place.Records is not { } records)
        {
            return Snapshots(folder, place);
        }

        var entries = new List<FileEntry>();
        foreach (var (key, value) in records.Find(place.Number, ApfsRecords.TypeEntry))
        {
            var (name, number, kind) = records.ReadEntry(key, value);
            if (name.Length > 0 && !(place.Number == ApfsRecords.RootFolder && name == "private-dir") && !place.IsBelow(number))
            {
                entries.Add(Describe(folder, place, records, name, number, kind));
            }
        }

        if (place.Number == ApfsRecords.RootFolder && place.Parent is null && records == Records && _super.UInt64(216) > 0)
        {
            var name = T("Schnappschüsse", "Snapshots");
            entries.Add(new FileEntry { Name = name, Path = folder.PathOf(name), Kind = FileKind.Folder, IsAside = true, Handle = new Place(null, 0, place, 1) });
        }

        return entries.Count == 0 && records.Nodes.IsDamaged ? throw new IOException("The entries of the folder are damaged.") : FileTrees.Sorted(entries);
    }

    private static FileEntry Describe(FileEntry folder, Place parent, ApfsRecords records, string name, ulong number, int kind)
    {
        var handle = new Place(records, number, parent, parent.Depth + 1);
        try
        {
            if (records.ReadInode(number) is { } inode)
            {
                return new FileEntry { Name = name, Path = folder.PathOf(name), Kind = inode.Kind, Size = inode.Size, Modified = inode.Modified, Target = inode.Kind == FileKind.Link ? records.ReadLink(number) : "", Handle = handle };
            }
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            // the entry of the folder stands alone
        }

        return new FileEntry { Name = name, Path = folder.PathOf(name), Kind = kind switch { 4 => FileKind.Folder, 8 => FileKind.File, 10 => FileKind.Link, _ => FileKind.Special }, Handle = handle };
    }

    /// <summary>Every snapshot has a superblock of its own; the numbers of its blocks are looked up as they were then.</summary>
    private IReadOnlyList<FileEntry> Snapshots(FileEntry folder, Place place)
    {
        var entries = new List<FileEntry>();
        var tree = new ApfsNodes(_container, (long)Math.Min(_super.UInt64(152), RingSearchLimit), child => (long)Math.Min(child, RingSearchLimit));
        foreach (var (key, value) in tree.Range(key => ApfsRecords.KeyOf(key).Type.CompareTo(TypeSnapshot) is var order && order == 0 ? 0 : order))
        {
            var number = ApfsRecords.KeyOf(key).Number;
            var name = value.Text(50, value.UInt16(48));
            try
            {
                var super = new Fields(_container.Read((long)Math.Min(value.UInt64(8), RingSearchLimit)));
                var time = value.UInt64(16);
                entries.Add(new FileEntry
                {
                    Name = name, Path = folder.PathOf(name), Kind = FileKind.Folder, Modified = FileTrees.Time((long)(time / 1_000_000_000)),
                    Handle = new Place(new ApfsRecords(_container, WithMap(super), number), ApfsRecords.RootFolder, place, 2),
                });
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                // this one is not whole
            }
        }

        return [.. entries.OrderByDescending(entry => entry.Modified)];
    }

    /// <summary>The superblock of a snapshot may leave out where numbers are looked up: the one of the volume knows them all.</summary>
    private Fields WithMap(Fields super)
    {
        if (super.UInt64(128) != 0)
        {
            return super;
        }

        var copy = super.Bytes.ToArray();
        _super.Slice(128, 8).CopyTo(copy.AsSpan(128));
        return new Fields(copy);
    }

    public Stream Open(FileEntry file)
    {
        var place = (Place)file.Handle!;
        return place.Records!.Open(place.Records.ReadInode(place.Number) ?? throw new IOException("The description of the file is missing."));
    }
}
