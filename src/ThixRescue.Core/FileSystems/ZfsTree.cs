using System.Text;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>The disk of a virtual machine that lies in a pool.</summary>
internal sealed record ZfsDisk(string Name, IBlockSource Source);

/// <summary>What a file descriptor of a dataset says. Newer datasets keep freely arranged attributes, older ones a fixed structure.</summary>
internal sealed class ZfsFile
{
    private const byte BonusFixed = 17;
    private const int FixedSize = 264;

    public ZfsFile(ZfsObject found, ZfsLayouts layouts)
    {
        var bonus = found.Bonus;
        if (found.BonusKind == BonusFixed)
        {
            (Mode, Size, Modified) = (bonus.UInt64(72), bonus.UInt64(80), FileTrees.Time((long)bonus.UInt64(16), (uint)bonus.UInt64(24)));
            Target = IsLink ? Size <= (ulong)Math.Max(0, found.BonusLength - FixedSize) ? Encoding.UTF8.GetString(bonus.Slice(FixedSize, (int)Size)) : LongTarget(found) : "";
            return;
        }

        var attributes = layouts.Read(found);
        Mode = attributes.GetValueOrDefault("ZPL_MODE").UInt64(0);
        Size = attributes.GetValueOrDefault("ZPL_SIZE").UInt64(0);
        Modified = attributes.TryGetValue("ZPL_MTIME", out var time) ? FileTrees.Time((long)time.UInt64(0), (uint)time.UInt64(8)) : null;
        Target = IsLink ? attributes.TryGetValue("ZPL_SYMLINK", out var target) ? Encoding.UTF8.GetString(target.Slice(0, (int)Math.Min(Size, (ulong)target.Length))) : LongTarget(found) : "";
    }

    private ulong Mode { get; }

    public ulong Size { get; }

    public DateTimeOffset? Modified { get; }

    public string Target { get; }

    public bool IsLink => (Mode & 0xF000) == 0xA000;

    public FileKind Kind => (Mode & 0xF000) switch { 0x4000 => FileKind.Folder, 0x8000 => FileKind.File, 0xA000 => FileKind.Link, _ => FileKind.Special };

    private string LongTarget(ZfsObject found)
    {
        var content = new byte[Math.Min(Size, 4096)];
        found.Read(0, content);
        return Encoding.UTF8.GetString(content);
    }
}

/// <summary>How a dataset arranges the attributes of its files: numbers for their names, and lists in which order they stand.</summary>
internal sealed class ZfsLayouts
{
    private const uint Magic = 0x2F505A;

    private readonly Dictionary<ushort, (string Name, int Length)> _names = [];
    private readonly Dictionary<int, ushort[]> _orders = [];
    private readonly ZfsPool _pool;

    /// <param name="number">The object that leads to both lists; 0 for an old dataset without them.</param>
    public ZfsLayouts(ZfsPool pool, ZfsObjects objects, ulong number)
    {
        _pool = pool;
        if (number == 0)
        {
            return;
        }

        var lists = objects.ReadList(number);
        foreach (var value in lists.FirstOrDefault(list => list.Name == "REGISTRY") is { } names ? objects.ReadList(names.Number) : [])
        {
            _names[(ushort)value.Number] = (value.Name, (int)(value.Number >> 24 & 0xFFFF));
        }

        foreach (var value in lists.FirstOrDefault(list => list.Name == "LAYOUTS") is { } orders ? objects.ReadList(orders.Number) : [])
        {
            if (int.TryParse(value.Name, out var order))
            {
                _orders[order] = value.Shorts;
            }
        }
    }

    /// <summary>The attributes of a file by their names, from its descriptor and the block for what did not fit.</summary>
    public Dictionary<string, Fields> Read(ZfsObject found)
    {
        var attributes = new Dictionary<string, Fields>();
        Read(new Fields(found.Bonus.Slice(0, found.BonusLength).ToArray()), attributes);
        if (found.Spill is { IsHole: false } spill)
        {
            Read(new Fields(_pool.Read(spill)), attributes);
        }

        return attributes.Count > 0 ? attributes : throw new IOException("The description of the file is damaged.");
    }

    private void Read(Fields data, Dictionary<string, Fields> attributes)
    {
        int info = data.UInt16(4);
        if (data.UInt32(0) != Magic || !_orders.TryGetValue(info & 0x3FF, out var order))
        {
            return;
        }

        var position = (info >> 10) * 8;
        var variable = 0;
        foreach (var number in order)
        {
            if (!_names.TryGetValue(number, out var attribute))
            {
                return;
            }

            // the lengths that differ from file to file stand in the head
            var length = attribute.Length > 0 ? attribute.Length : data.UInt16(6 + 2 * variable++);
            attributes[attribute.Name] = new Fields(data.Slice(position, length).ToArray());
            position += (length + 7) / 8 * 8;
        }
    }
}

/// <summary>A dataset: a file system of the pool, or the state of one in a snapshot.</summary>
internal sealed class ZfsDataset(ZfsPool pool, string name, ZfsPointer pointer, IReadOnlyList<ZfsDataset> children, IReadOnlyList<ZfsSnapshot> snapshots)
{
    private readonly Lazy<(ZfsObjects Objects, ZfsLayouts Layouts, ulong Root)> _files = new(() =>
    {
        var objects = new ZfsObjects(pool, pointer);
        var master = objects.ReadList(1);
        ulong Number(string entry) => master.FirstOrDefault(value => value.Name == entry)?.Number ?? 0;
        return (objects, new ZfsLayouts(pool, objects, Number("SA_ATTRS")), Number("ROOT"));
    }, LazyThreadSafetyMode.PublicationOnly);

    public string Name => name;

    public IReadOnlyList<ZfsDataset> Children => children;

    public IReadOnlyList<ZfsSnapshot> Snapshots => snapshots;

    public ulong Root => _files.Value.Root;

    public ZfsObject Read(ulong number) => _files.Value.Objects.Read(number);

    public ZfsFile Describe(ZfsObject found) => new(found, _files.Value.Layouts);
}

internal sealed record ZfsSnapshot(string Name, DateTimeOffset? Created, ZfsDataset Files);

/// <summary>
/// The files of a pool: every dataset is a folder in the one above, as it is when the pool is in use. Its snapshots stand in a folder of their own, which is left out when everything
/// is saved.
/// </summary>
internal sealed class ZfsTree : IFileTree
{
    private const int MaximumDatasets = 100_000;
    private const int MaximumDepth = 64;
    private const int MaximumStates = 8;

    /// <summary>A file may be larger than the pool, as long as it is mostly empty; but not like this.</summary>
    private const ulong LargestFile = 1UL << 56;

    private const ulong LargestDescription = 16UL << 20;

    private readonly ZfsPool _pool;
    private readonly List<ZfsDisk> _disks = [];
    private ZfsObjects _objects = null!;
    private int _count;

    /// <summary>A folder or file of a dataset, or the folder of its snapshots.</summary>
    private sealed record Place(ZfsDataset Dataset, ulong Number, Place? Parent)
    {
        /// <summary>The first folder of a dataset. Which number it has is read when somebody looks into it.</summary>
        public const ulong Start = ulong.MaxValue;

        public const ulong Snapshots = ulong.MaxValue - 1;

        public bool IsBelow(ulong number)
        {
            for (var place = this; place is not null && place.Dataset == Dataset; place = place.Parent)
            {
                if (place.Number == number || place.Number == Start && Dataset.Root == number)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private ZfsTree(ZfsPool pool)
    {
        _pool = pool;
        IOException? failure = null;
        foreach (var (state, _, time) in pool.States.Take(MaximumStates))
        {
            try
            {
                _objects = new ZfsObjects(pool, state);
                var directory = _objects.ReadList(1);
                pool.Salt = directory.FirstOrDefault(value => value is { Name: "org.illumos:checksum_salt", Data.Length: 32 })?.Data;
                pool.Description = TryRead(() => ReadDescription(directory.FirstOrDefault(value => value.Name == "config")?.Number ?? 0));
                var root = ReadDataset(directory.FirstOrDefault(value => value.Name == "root_dataset")?.Number ?? 0, pool.Name, 0) ?? throw new IOException("The pool has no dataset.");
                Root = new FileEntry { Name = "", Kind = FileKind.Folder, Handle = new Place(root, Place.Start, null) };
                List(Root); // shows at once whether it can be read
                Time = time;
                return;
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                // the state before it may be whole
                failure ??= exception;
                _disks.Clear();
                _count = 0;
            }
        }

        throw failure ?? new IOException("No state of the pool can be read.");
    }

    public FileEntry Root { get; } = null!;

    /// <summary>The disks of virtual machines in the pool.</summary>
    public IReadOnlyList<ZfsDisk> Disks => _disks;

    /// <summary>When the state that is shown was written.</summary>
    public DateTimeOffset? Time { get; }

    /// <exception cref="IOException">The pool cannot be read.</exception>
    public static ZfsTree Open(ZfsPool pool) => new(pool);

    public void Dispose()
    {
    }

    // ---- Datasets -------------------------------------------------------------------------------------------------------------------------

    /// <summary>How the pool is put together: the same kind of list as in a label, with all its parts.</summary>
    private XdrList? ReadDescription(ulong number)
    {
        if (number == 0 || _objects.Read(number) is not { } content || content.Bonus.UInt64(0) is not (> 0 and <= LargestDescription and var size))
        {
            return null;
        }

        var data = new byte[size];
        content.Read(0, data);
        return XdrList.Parse(data)?.List("vdev_tree");
    }

    /// <param name="number">The object that describes the dataset and what lies below it.</param>
    private ZfsDataset? ReadDataset(ulong number, string path, int depth)
    {
        if (depth > MaximumDepth || _count++ > MaximumDatasets)
        {
            return null;
        }

        var description = _objects.Read(number).Bonus;
        var children = new List<ZfsDataset>();
        foreach (var child in description.UInt64(32) is > 0 and var list ? TryList(list) : [])
        {
            // "$ORIGIN" and the like belong to the pool itself, "%recv" is a copy that was never finished
            if (child.Name.Length > 0 && child.Name[0] is not ('$' or '%') && TryRead(() => ReadDataset(child.Number, $"{path}/{child.Name}", depth + 1)) is { } found)
            {
                children.Add(found);
            }
        }

        var name = path[(path.LastIndexOf('/') + 1)..];
        var current = description.UInt64(8);
        if (current == 0)
        {
            return null;
        }

        var dataset = _objects.Read(current).Bonus;
        var pointer = new ZfsPointer(dataset.At(128));
        var kind = TryRead(() => pointer.IsHole ? null : new ZfsObjects(_pool, pointer));
        if (kind is { IsDisk: true })
        {
            if (TryRead(() => OpenDisk(path, kind)) is { } disk)
            {
                _disks.Add(disk);
            }

            return children.Count == 0 ? null : new ZfsDataset(_pool, name, pointer, children, []);
        }

        var snapshots = new List<ZfsSnapshot>();
        foreach (var snapshot in dataset.UInt64(32) is > 0 and var names ? TryList(names) : [])
        {
            if (TryRead(() => _objects.Read(snapshot.Number)) is { } state && new ZfsPointer(state.Bonus.At(128)) is { IsHole: false } old)
            {
                snapshots.Add(new ZfsSnapshot(snapshot.Name, FileTrees.Time((long)Math.Min(state.Bonus.UInt64(48), long.MaxValue)), new ZfsDataset(_pool, snapshot.Name, old, [], [])));
            }
        }

        return new ZfsDataset(_pool, name, pointer, children, snapshots);
    }

    private static ZfsDisk? OpenDisk(string path, ZfsObjects objects)
    {
        var size = objects.ReadList(2).FirstOrDefault(value => value.Name == "size")?.Number ?? 0;
        var content = objects.Read(1);
        return size is 0 or > 1UL << 60 || content.BlockSize == 0 ? null : new ZfsDisk(path, new ObjectSource(content, (long)size));
    }

    private IReadOnlyList<ZfsValue> TryList(ulong number) => TryRead(() => _objects.ReadList(number)) ?? [];

    private static T? TryRead<T>(Func<T?> read)
        where T : class
    {
        try
        {
            return read();
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null; // a damaged dataset does not hide the others
        }
    }

    /// <summary>An object as a disk.</summary>
    private sealed class ObjectSource(ZfsObject content, long length) : IBlockSource
    {
        public long Length => length;

        public int SectorSize => 512;

        public byte[] Read(long offset, int count)
        {
            if (offset < 0 || offset >= length || count <= 0)
            {
                return [];
            }

            var data = new byte[Math.Min(count, length - offset)];
            content.Read(offset, data);
            return data;
        }
    }

    // ---- Files ----------------------------------------------------------------------------------------------------------------------------

    public IReadOnlyList<FileEntry> List(FileEntry folder)
    {
        var place = (Place)folder.Handle!;
        var dataset = place.Dataset;
        if (place.Number == Place.Snapshots)
        {
            return [.. dataset.Snapshots.OrderByDescending(snapshot => snapshot.Created).Select(snapshot => new FileEntry
            {
                Name = snapshot.Name, Path = folder.PathOf(snapshot.Name), Kind = FileKind.Folder, Modified = snapshot.Created, Handle = new Place(snapshot.Files, Place.Start, place),
            })];
        }

        var isRoot = place.Number == Place.Start;
        var entries = new List<FileEntry>();
        var datasets = isRoot ? dataset.Children.ToDictionary(child => child.Name) : [];
        foreach (var value in ZfsObjects.ReadList(dataset.Read(isRoot ? dataset.Root : place.Number)))
        {
            const ulong NumberMask = (1UL << 48) - 1;
            var number = value.Number & NumberMask;
            if (value.Name.Length > 0 && !value.Name.Contains('/') && Describe(folder, place, value.Name, number, (int)(value.Number >> 60)) is { } entry && !(datasets.ContainsKey(value.Name) && entry.IsFolder && IsEmpty(entry)))
            {
                entries.Add(entry);
            }
        }

        foreach (var child in datasets.Values)
        {
            // it covers the folder it is mounted at; when something lies in that one, both are shown
            var name = entries.Exists(entry => entry.Name == child.Name) ? $"{child.Name} (ZFS)" : child.Name;
            entries.Add(new FileEntry { Name = name, Path = folder.PathOf(name), Kind = FileKind.Folder, Handle = new Place(child, Place.Start, place) });
        }

        if (isRoot && dataset.Snapshots.Count > 0)
        {
            var name = T("Schnappschüsse", "Snapshots");
            entries.Add(new FileEntry { Name = name, Path = folder.PathOf(name), Kind = FileKind.Folder, IsAside = true, Handle = new Place(dataset, Place.Snapshots, place) });
        }

        return FileTrees.Sorted(entries);
    }

    private bool IsEmpty(FileEntry folder)
    {
        try
        {
            return List(folder).Count == 0;
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return false;
        }
    }

    private static FileEntry? Describe(FileEntry folder, Place parent, string name, ulong number, int kind)
    {
        if (parent.IsBelow(number))
        {
            return null;
        }

        const int KindFolder = 4;
        const int KindLink = 10;
        const int KindFile = 8;
        try
        {
            var content = parent.Dataset.Read(number);
            var file = parent.Dataset.Describe(content);
            return new FileEntry
            {
                Name = name, Path = folder.PathOf(name), Kind = file.Kind, Size = file.Kind != FileKind.File ? 0 : file.Size > LargestFile ? content.Length : (long)file.Size, Modified = file.Modified, Target = file.Target,
                Handle = new Place(parent.Dataset, number, parent),
            };
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            // the entry of the folder stands alone
            return new FileEntry { Name = name, Path = folder.PathOf(name), Kind = kind switch { KindFolder => FileKind.Folder, KindLink => FileKind.Link, KindFile => FileKind.File, _ => FileKind.Special }, Handle = new Place(parent.Dataset, number, parent) };
        }
    }

    public Stream Open(FileEntry file)
    {
        var place = (Place)file.Handle!;
        var content = place.Dataset.Read(place.Number);
        return new ContentStream(file.Size, content.Read);
    }
}
