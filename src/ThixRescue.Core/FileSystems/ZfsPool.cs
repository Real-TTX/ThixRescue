using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>A pointer to a block of ZFS: up to three places, how it is packed, its checksum. A very small block stands in the pointer itself.</summary>
internal readonly struct ZfsPointer(Fields fields)
{
    public const int Size = 128;

    private const ulong GangBit = 1UL << 63;

    private ulong Properties => fields.UInt64(48);

    public bool IsEmbedded => (Properties >> 39 & 1) != 0;

    public bool IsHole => !IsEmbedded && fields.UInt64(0) == 0 && fields.UInt64(8) == 0;

    /// <summary>The length of the block as the file system knows it.</summary>
    public int Length => IsEmbedded ? (int)(Properties & 0x1FFFFFF) + 1 : ((int)(Properties & 0xFFFF) + 1) * 512;

    /// <summary>Its length on the disk.</summary>
    public int PackedLength => IsEmbedded ? (int)(Properties >> 25 & 0x7F) + 1 : ((int)(Properties >> 16 & 0xFFFF) + 1) * 512;

    public int Packing => (int)(Properties >> 32 & 0x7F);

    public int Checksum => (int)(Properties >> 40 & 0xFF);

    public int Level => (int)(Properties >> 56 & 0x1F);

    /// <summary>Its content is encrypted, or at least sealed by the key of an encrypted dataset.</summary>
    public bool IsProtected => !IsEmbedded && (Properties >> 61 & 1) != 0;

    public bool IsLittleEndian => Properties >> 63 != 0;

    /// <summary>The change (transaction group) that wrote it there.</summary>
    public ulong Birth => fields.UInt64(72) is > 0 and var physical ? physical : fields.UInt64(80);

    public ulong[] Sum => [fields.UInt64(96), fields.UInt64(104), fields.UInt64(112), fields.UInt64(120)];

    /// <summary>The place number <paramref name="copy"/>: the vdev and the bytes behind its labels; null when there is none.</summary>
    public (int Vdev, long Offset, bool IsGang)? PlaceOf(int copy)
    {
        var (first, second) = (fields.UInt64(copy * 16), fields.UInt64(copy * 16 + 8));
        return first == 0 && second == 0 ? null : ((int)(first >> 32 & 0xFFFFFF), (long)Math.Min(second & ~GangBit, 1UL << 50) * 512, (second & GangBit) != 0);
    }

    /// <summary>The content of an embedded block: all words but the properties and the birth.</summary>
    public byte[] Embedded()
    {
        byte[] all = [.. fields.Slice(0, 48), .. fields.Slice(56, 24), .. fields.Slice(88, 40)];
        return PackedLength <= all.Length ? all.AsSpan(0, PackedLength).ToArray() : throw new IOException("A block pointer is damaged.");
    }
}

/// <summary>The disks of a pool and what lies on them: finds a block by its pointer, on mirrors, on RAID-Z with missing or outdated disks, and checks it.</summary>
internal sealed class ZfsPool
{
    public const int LabelSize = 256 * 1024;

    /// <summary>The first two labels and the space for a boot loader: the places of blocks count from behind them.</summary>
    private const long DataStart = 4 * 1024 * 1024;

    private const int RingOffset = 128 * 1024;
    private const int RingSize = 128 * 1024;
    private const ulong UberblockMagic = 0x00BAB10C;
    private const ulong ChecksumMagic = 0x0210DA7AB10C7A11;
    private const int GangSize = 512;
    private const int MaximumGangs = 5;
    private const long CacheSize = 96L << 20;

    private readonly Dictionary<int, Vdev> _vdevs = [];
    private readonly BlockCache<(int Vdev, long Offset)> _cache = new(CacheSize);

    /// <summary>A part of the pool: a disk, a mirror or a RAID-Z.</summary>
    internal sealed class Vdev
    {
        public string Kind { get; init; } = "";

        public int Parity { get; init; }

        /// <summary>The power of two its sectors have.</summary>
        public int Shift { get; init; }

        public IReadOnlyList<Vdev> Children { get; init; } = [];

        /// <summary>The disk, null when it is not here.</summary>
        public IBlockSource? Source { get; init; }

        /// <summary>The pool went on without this disk: its content is only used when nothing else helps.</summary>
        public bool IsOutdated { get; init; }

        /// <summary>When disks were added to a RAID-Z: blocks older than this still have the stripes of fewer disks.</summary>
        public IReadOnlyList<ulong> Expansions { get; init; } = [];

        public IEnumerable<Vdev> Leaves => Children.Count == 0 ? [this] : Children.SelectMany(child => child.Leaves);

        /// <summary>A disk, or the first of several equal ones that has the right content. The current ones go first.</summary>
        public byte[] Read(long offset, int length, Func<byte[], bool> isRight)
        {
            IOException? failure = null;
            foreach (var leaf in Leaves.Where(leaf => leaf.Source is not null).OrderBy(leaf => leaf.IsOutdated))
            {
                try
                {
                    var data = leaf.Source!.ReadExactly(DataStart + offset, length);
                    if (isRight(data))
                    {
                        return data;
                    }

                    failure = new IOException("A block of the pool is damaged.");
                }
                catch (IOException exception) when (exception is not SourceLostException)
                {
                    failure = exception;
                }
            }

            throw failure ?? new IOException("The disk with this block is not here.");
        }
    }

    private sealed record Label(XdrList Configuration, IBlockSource Source)
    {
        public ulong Transaction { get; } = Configuration.Number("txg");
    }

    private ZfsPool(List<Label> labels)
    {
        var newest = labels.MaxBy(label => label.Transaction)!;
        Name = newest.Configuration.Text("name");
        Places = (int)Math.Min(newest.Configuration.Number("vdev_children"), 4096);
        var sources = labels.GroupBy(label => label.Configuration.Number("guid")).ToDictionary(group => group.Key, group => group.MaxBy(label => label.Transaction)!);

        // every disk describes the part of the pool it is in
        foreach (var group in labels.GroupBy(label => label.Configuration.Number("top_guid")))
        {
            var last = group.Max(label => label.Transaction);
            if (group.First(label => label.Transaction == last).Configuration.List("vdev_tree") is { } top)
            {
                _vdevs.TryAdd((int)Math.Min(top.Number("id"), int.MaxValue), Build(top, sources, last, (int)Math.Min(top.Number("ashift"), 16), 0));
            }
        }
    }

    public string Name { get; }

    /// <summary>The secret number some checksums are mixed with. It stands in the pool itself, whose own blocks do without it.</summary>
    public byte[]? Salt { get; set; }

    /// <summary>How many parts the pool is made of.</summary>
    public int Places { get; }

    /// <summary>All parts of the pool as it describes itself; null when that cannot be read. A label only knows the part its own disk is in.</summary>
    public XdrList? Description { get; set; }

    /// <summary>The parts without any disk here on which files lie (numbers from 0).</summary>
    public IReadOnlyList<int> Missing => [.. Absent.Where(part => PartOf(part) is not { } known || known.Text("type") != "hole" && known.Number("is_log") == 0)];

    /// <summary>The parts without any disk here that only hold the log of the last seconds.</summary>
    public IReadOnlyList<int> MissingLogs => [.. Absent.Where(part => PartOf(part) is { } known && known.Text("type") != "hole" && known.Number("is_log") != 0)];

    private IEnumerable<int> Absent => Enumerable.Range(0, Places).Where(part => !_vdevs.ContainsKey(part));

    private XdrList? PartOf(int number) => Description?.Lists("children").FirstOrDefault(part => part.Number("id") == (ulong)number);

    /// <summary>The states of the pool, the newest first: the pointers to its root, and when they were written.</summary>
    public IReadOnlyList<(ZfsPointer Root, ulong Transaction, DateTimeOffset? Time)> States { get; private set; } = [];

    /// <param name="members">The parts of disks that carry the labels.</param>
    /// <exception cref="IOException">No label and no state of the pool can be read.</exception>
    public static ZfsPool Open(IReadOnlyList<IBlockSource> members)
    {
        var labels = members.Select(member => ZfsDetector.ReadConfiguration(member) is { } configuration && configuration.Number("top_guid") != 0 ? new Label(configuration, member) : null).OfType<Label>().ToList();
        if (labels.Count == 0)
        {
            throw new IOException("No label of the pool can be read.");
        }

        var pool = new ZfsPool(labels) { States = [.. labels.SelectMany(ReadStates).OrderByDescending(state => state.Transaction).DistinctBy(state => state.Transaction)] };
        return pool.States.Count > 0 ? pool : throw new IOException("No state of the pool can be read.");
    }

    private static Vdev Build(XdrList description, Dictionary<ulong, Label> sources, ulong newest, int shift, int depth)
    {
        var label = sources.GetValueOrDefault(description.Number("guid"));
        return new Vdev
        {
            Kind = description.Text("type"), Parity = (int)Math.Min(3, Math.Max(1, description.Number("nparity"))), Shift = Math.Max(9, shift),
            Children = depth > 4 ? [] : [.. description.Lists("children").Select(child => Build(child, sources, newest, shift, depth + 1))],
            Source = label?.Source, IsOutdated = label is not null && label.Transaction < newest, Expansions = description.Numbers("raidz_expand_txgs"),
        };
    }

    /// <summary>The ring of states at the end of each label. They are written in turns, so an interrupted one never harms the last good one.</summary>
    private static IEnumerable<(ZfsPointer Root, ulong Transaction, DateTimeOffset? Time)> ReadStates(Label label)
    {
        var size = label.Source.Length / LabelSize * LabelSize;
        var slot = 1 << Math.Clamp((int)Math.Min(label.Configuration.List("vdev_tree")?.Number("ashift") ?? 0, 16), 10, 13);
        foreach (var offset in new[] { 0L, LabelSize, size - 2 * LabelSize, size - LabelSize })
        {
            byte[] ring;
            try
            {
                ring = label.Source.ReadExactly(offset + RingOffset, RingSize);
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                continue;
            }

            for (var at = 0; at < RingSize; at += slot)
            {
                var state = ring.AsSpan(at, slot).ToArray();
                var fields = new Fields(state);
                if (fields.UInt64(0) == UberblockMagic && ZfsDetector.IsChecksumRight((byte[])state.Clone(), offset + RingOffset + at))
                {
                    yield return (new ZfsPointer(fields.At(40)), fields.UInt64(16), Units.FromUnixSeconds(fields.UInt64(32)));
                }
            }
        }
    }

    // ---- Blocks ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>The unpacked block a pointer leads to.</summary>
    /// <exception cref="IOException">None of its copies is whole.</exception>
    public byte[] Read(ZfsPointer pointer)
    {
        if (pointer.IsEmbedded)
        {
            return ZfsPacking.Unpack(pointer.Packing, pointer.Embedded(), pointer.Length);
        }

        if (pointer.PlaceOf(0) is not { } first)
        {
            return new byte[pointer.Length];
        }

        var key = (first.Vdev, first.Offset);
        if (_cache.Find(key) is { } known && known.Length == pointer.Length)
        {
            return known;
        }

        if (!pointer.IsLittleEndian)
        {
            throw new IOException("The pool was written by a computer with another order of bytes.");
        }

        var data = ReadCopies(pointer, 0);
        _cache.Keep(key, data);
        return data;
    }

    private byte[] ReadCopies(ZfsPointer pointer, int depth)
    {
        IOException? failure = null;
        var sum = pointer.Sum;
        for (var copy = 0; copy < 3; copy++)
        {
            if (pointer.PlaceOf(copy) is not { } place)
            {
                continue;
            }

            byte[]? unpacked = null;
            bool IsRight(byte[] data)
            {
                if (ZfsPacking.IsRight(pointer.Checksum, data, sum, Salt, pointer.IsProtected ? 2 : 4) == false)
                {
                    return false;
                }

                try
                {
                    unpacked = ZfsPacking.Unpack(pointer.Packing, data, pointer.Length);
                    return true;
                }
                catch (IOException)
                {
                    return false;
                }
            }

            try
            {
                if (!place.IsGang)
                {
                    ReadPlace(place.Vdev, place.Offset, pointer.PackedLength, pointer.Birth, IsRight);
                    return unpacked!;
                }

                failure = IsRight(ReadGang(place.Vdev, place.Offset, pointer.Birth, depth)) ? null : new IOException("A block of the pool is damaged.");
                if (failure is null)
                {
                    return unpacked!;
                }
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                failure = exception;
            }
        }

        throw failure ?? new IOException("A block pointer is damaged.");
    }

    /// <summary>A block for which no single place was large enough: a small one with up to three pointers to its parts.</summary>
    private byte[] ReadGang(int vdev, long offset, ulong birth, int depth)
    {
        if (depth >= MaximumGangs)
        {
            throw new IOException("A block of the pool is damaged.");
        }

        var head = ReadPlace(vdev, offset, GangSize, birth, data => new Fields(data).UInt64(GangSize - 40) == ChecksumMagic);
        var content = new MemoryStream();
        for (var part = 0; part < 3; part++)
        {
            var pointer = new ZfsPointer(new Fields(head).At(part * ZfsPointer.Size));
            if (!pointer.IsHole)
            {
                content.Write(pointer.PlaceOf(0) is { IsGang: true } place ? ReadGang(place.Vdev, place.Offset, birth, depth + 1) : ReadCopies(pointer, depth + 1));
            }
        }

        return content.ToArray();
    }

    private byte[] ReadPlace(int number, long offset, int length, ulong birth, Func<byte[], bool> isRight)
    {
        var vdev = _vdevs.GetValueOrDefault(number) ?? throw new IOException("A part of the pool is not here.");
        return vdev.Kind switch
        {
            "raidz" => new RaidZBlock(vdev, offset, length, birth).Read(isRight),
            "disk" or "file" or "mirror" or "replacing" or "spare" => vdev.Read(offset, length, isRight),
            "indirect" => throw new IOException("A disk was removed from the pool: where its blocks went is not known here."),
            _ => throw new IOException($"The pool has a part of the kind {vdev.Kind}, which cannot be read yet."),
        };
    }
}

/// <summary>
/// One block on a RAID-Z: it has a stripe of its own, the parity sectors first, then the data column by column. A short stripe covers fewer disks.
/// </summary>
internal sealed class RaidZBlock
{
    private const int MaximumTries = 60;

    private readonly ZfsPool.Vdev _vdev;
    private readonly int _length;
    private readonly int _parity;
    private readonly int _sector;
    private readonly List<IReadOnlyList<Column>> _rows = [];

    /// <param name="Offset">Where the column lies on its disk.</param>
    /// <param name="Target">Where its data goes in the block; -1 for parity.</param>
    private sealed record Column(int Disk, long Offset, int Size, int Target);

    public RaidZBlock(ZfsPool.Vdev vdev, long offset, int length, ulong birth)
    {
        (_vdev, _length, _parity, _sector) = (vdev, length, vdev.Parity, 1 << vdev.Shift);
        var sectors = (length + _sector - 1) / _sector;
        var disks = vdev.Children.Count;
        var stripe = disks - vdev.Expansions.Count(transaction => birth < transaction);
        if (stripe <= _parity || disks > 255)
        {
            throw new IOException("The description of the pool is damaged.");
        }

        var start = offset >> vdev.Shift;
        var (full, rest) = Math.DivRem(sectors, stripe - _parity);
        var wide = rest == 0 ? 0 : rest + _parity; // so many columns have one sector more
        if (vdev.Expansions.Count == 0)
        {
            var columns = new List<Column>();
            var target = 0;
            for (var column = 0; column < (full == 0 ? wide : stripe); column++)
            {
                var size = (column < wide ? full + 1 : full) * _sector;
                columns.Add(new Column((int)((start + column) % disks), (start + column) / disks * _sector, size, column < _parity ? -1 : target));
                target += column < _parity ? 0 : size;
            }

            AddRow(columns, offset);
            return;
        }

        // after disks were added the sectors lie one behind the other over all of them, whatever stripe they were written with
        var rows = full + (wide > 0 ? 1 : 0);
        for (var row = 0; row < rows; row++)
        {
            var columns = new List<Column>();
            for (var column = 0; column < stripe && (row < full || column < wide); column++)
            {
                var place = start + (long)row * stripe + column;
                var number = column - _parity;
                var target = rest == 0 || number < rest ? number * rows + row : rest * rows + (number - rest) * (rows - 1) + row;
                columns.Add(new Column((int)(place % disks), place / disks * _sector, _sector, column < _parity ? -1 : target * _sector));
            }

            AddRow(columns, offset);
        }
    }

    /// <summary>With a single parity it changes its place with the first column every other megabyte.</summary>
    private void AddRow(List<Column> columns, long offset)
    {
        if (_parity == 1 && (offset & 1 << 20) != 0 && columns.Count > 1)
        {
            var (first, second) = (columns[0], columns[1]);
            columns[0] = first with { Disk = second.Disk, Offset = second.Offset };
            columns[1] = second with { Disk = first.Disk, Offset = first.Offset };
        }

        _rows.Add(columns);
    }

    /// <summary>Disks that are away, and those the pool had left behind, are computed; when that does not give the right content, others are suspected.</summary>
    public byte[] Read(Func<byte[], bool> isRight)
    {
        var missing = Enumerable.Range(0, _vdev.Children.Count).Where(disk => _vdev.Children[disk].Leaves.All(leaf => leaf.Source is null)).ToHashSet();
        var outdated = Enumerable.Range(0, _vdev.Children.Count).Where(disk => !missing.Contains(disk) && _vdev.Children[disk].Leaves.All(leaf => leaf.Source is null || leaf.IsOutdated)).ToList();
        var parts = new Dictionary<(int, long), byte[]?>();
        foreach (var suspects in Guesses(missing, outdated).Take(MaximumTries))
        {
            if (Assemble([.. missing, .. suspects], parts) is { } data && isRight(data))
            {
                return data;
            }
        }

        throw new IOException(missing.Count > _parity ? "Too many disks of the pool are missing." : "A block of the pool is damaged.");
    }

    /// <summary>Which disks may be wrong: first those that fell behind, then none, then each, then pairs.</summary>
    private IEnumerable<IReadOnlyList<int>> Guesses(HashSet<int> missing, List<int> outdated)
    {
        var spare = _parity - missing.Count;
        if (outdated.Count > 0 && outdated.Count <= spare)
        {
            yield return outdated;
        }

        yield return [];
        var others = Enumerable.Range(0, _vdev.Children.Count).Where(disk => !missing.Contains(disk)).OrderByDescending(outdated.Contains).ToList();
        for (var first = 0; spare >= 1 && first < others.Count; first++)
        {
            yield return [others[first]];
        }

        for (var first = 0; spare >= 2 && first < others.Count; first++)
        {
            for (var second = first + 1; second < others.Count; second++)
            {
                yield return [others[first], others[second]];
            }
        }
    }

    /// <summary>The block without the disks that are left out; null when too much is missing.</summary>
    private byte[]? Assemble(HashSet<int> without, Dictionary<(int, long), byte[]?> parts)
    {
        var data = new byte[(_length + _sector - 1) / _sector * _sector];
        foreach (var row in _rows)
        {
            var columns = row.Skip(_parity).ToList();
            Load(columns, without, parts);
            var lost = new List<int>();
            for (var index = 0; index < columns.Count; index++)
            {
                if (PartOf(columns[index]) is { } part)
                {
                    part.CopyTo(data, columns[index].Target);
                }
                else
                {
                    lost.Add(index);
                }
            }

            if (lost.Count == 0)
            {
                continue;
            }

            var parity = row.Take(_parity).ToList();
            Load(parity, without, parts);
            var known = Enumerable.Range(0, parity.Count).Where(index => PartOf(parity[index]) is not null).Take(lost.Count).Select(index => (index, PartOf(parity[index])!)).ToList();
            if (known.Count < lost.Count)
            {
                return null;
            }

            Solve(columns, lost, known, PartOf, data);
        }

        return data.Length == _length ? data : data.AsSpan(0, _length).ToArray();

        byte[]? PartOf(Column column) => without.Contains(column.Disk) ? null : parts.GetValueOrDefault((column.Disk, column.Offset));
    }

    private void Load(IReadOnlyList<Column> columns, HashSet<int> without, Dictionary<(int, long), byte[]?> parts)
    {
        var open = columns.Where(column => !without.Contains(column.Disk) && !parts.ContainsKey((column.Disk, column.Offset))).ToList();
        var read = new byte[]?[open.Count];
        var isLost = false;
        Parallel.For(0, open.Count, index =>
        {
            try
            {
                read[index] = _vdev.Children[open[index].Disk].Read(open[index].Offset, open[index].Size, _ => true);
            }
            catch (SourceLostException)
            {
                isLost = true;
            }
            catch (IOException)
            {
                // computed from the others
            }
        });
        if (isLost)
        {
            throw new SourceLostException("A disk of the pool does not answer any more.");
        }

        for (var index = 0; index < open.Count; index++)
        {
            parts[(open[index].Disk, open[index].Offset)] = read[index];
        }
    }

    /// <summary>
    /// Every parity is the sum of the data columns times 1, 2 or 4 to the power of the columns behind them. As many of them as columns are lost make a system of linear equations.
    /// </summary>
    private static void Solve(List<Column> columns, List<int> lost, List<(int Parity, byte[] Data)> known, Func<Column, byte[]?> partOf, byte[] target)
    {
        byte Factor(int parity, int column) => ParityMath.PowerOfTwo(parity * (columns.Count - 1 - column));
        var sums = new List<byte[]>();
        var matrix = new byte[lost.Count][];
        for (var line = 0; line < lost.Count; line++)
        {
            var sum = (byte[])known[line].Data.Clone();
            foreach (var (part, column) in columns.Select((column, index) => (partOf(column), index)))
            {
                if (part is not null)
                {
                    ParityMath.AddProduct(sum.AsSpan(0, part.Length), part, Factor(known[line].Parity, column));
                }
            }

            sums.Add(sum);
            matrix[line] = [.. lost.Select(column => Factor(known[line].Parity, column))];
        }

        for (var pivot = 0; pivot < lost.Count; pivot++)
        {
            var line = Enumerable.Range(pivot, lost.Count - pivot).FirstOrDefault(candidate => matrix[candidate][pivot] != 0, -1);
            if (line < 0)
            {
                throw new IOException("The parity does not tell what is missing.");
            }

            (matrix[pivot], matrix[line]) = (matrix[line], matrix[pivot]);
            (sums[pivot], sums[line]) = (sums[line], sums[pivot]);
            var inverse = ParityMath.Divide(1, matrix[pivot][pivot]);
            ParityMath.Multiply(matrix[pivot], inverse);
            ParityMath.Multiply(sums[pivot], inverse);
            for (var other = 0; other < lost.Count; other++)
            {
                if (other != pivot && matrix[other][pivot] is not 0 and var factor)
                {
                    ParityMath.AddProduct(matrix[other], matrix[pivot], factor);
                    ParityMath.AddProduct(sums[other], sums[pivot], factor);
                }
            }
        }

        for (var index = 0; index < lost.Count; index++)
        {
            var column = columns[lost[index]];
            sums[index].AsSpan(0, column.Size).CopyTo(target.AsSpan(column.Target));
        }
    }
}
