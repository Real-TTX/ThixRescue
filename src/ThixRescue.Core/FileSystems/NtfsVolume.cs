using System.Text;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>One stream of a file: its content, the list of its records, an index. A long list of blocks is spread over several records.</summary>
internal sealed class NtfsStream
{
    public long Size { get; set; }

    /// <summary>Behind this nothing was ever written.</summary>
    public long Valid { get; set; }

    public ushort Flags { get; set; }

    /// <summary>A small content stands in the record itself.</summary>
    public byte[]? Resident { get; set; }

    /// <summary>The parts with the cluster each begins with, and their runs (cluster, count; -1 for a hole).</summary>
    public List<(long First, List<(long Cluster, long Count)> Runs)> Parts { get; } = [];

    /// <summary>The first part, which says the sizes, is known.</summary>
    public bool HasStart { get; set; }

    public bool IsCompressed => (Flags & 0xFF) != 0;

    public bool IsEncrypted => (Flags & 0x4000) != 0;

    public long Clusters => Parts.Sum(part => part.Runs.Sum(run => run.Count));

    public void Add(NtfsStream other)
    {
        Parts.AddRange(other.Parts);
        if (other.HasStart)
        {
            (Size, Valid, Flags, HasStart) = (other.Size, other.Valid, other.Flags, true);
            Resident ??= other.Resident;
        }
    }
}

/// <summary>What the records of the MFT say about a file or folder.</summary>
internal sealed class NtfsFile(long number, ushort sequence, ushort flags)
{
    private int _nameRank = -1;

    public long Number => number;

    /// <summary>Counts how often the record was given to another file.</summary>
    public ushort Sequence => sequence;

    public bool IsInUse => (flags & 1) != 0;

    public bool IsFolder => (flags & 2) != 0;

    /// <summary>The long name; a file can have several.</summary>
    public string Name { get; private set; } = "";

    public long Parent { get; private set; }

    public ushort ParentSequence { get; private set; }

    public DateTimeOffset? Modified { get; set; }

    /// <summary>The unnamed stream.</summary>
    public NtfsStream? Data => Streams.GetValueOrDefault((NtfsVolume.AttributeData, ""));

    public Dictionary<(uint Type, string Name), NtfsStream> Streams { get; } = [];

    /// <param name="rank">What kind of name it is: the long one counts before the short one of DOS.</param>
    public void SetName(string name, int rank, long parent, ushort parentSequence)
    {
        if (rank > _nameRank)
        {
            (_nameRank, Name, Parent, ParentSequence) = (rank, name, parent, parentSequence);
        }
    }

    /// <summary>Adds what another record says about the same file.</summary>
    public void Add(NtfsFile piece)
    {
        SetName(piece.Name, piece._nameRank, piece.Parent, piece.ParentSequence);
        foreach (var (key, stream) in piece.Streams)
        {
            if (Streams.TryGetValue(key, out var known))
            {
                known.Add(stream);
            }
            else
            {
                Streams[key] = stream;
            }
        }
    }
}

/// <summary>
/// The structures of NTFS: the MFT with its records, the runs of the files, packed contents. Own code: the library can run in circles on damaged records, and knows nothing of
/// deleted files.
/// </summary>
internal sealed class NtfsVolume
{
    public const long RootRecord = 5;
    public const uint AttributeData = 0x80;
    public const uint AttributeIndexRoot = 0x90;
    public const uint AttributeIndex = 0xA0;
    public const uint AttributeBitmap = 0xB0;
    public const uint AttributeReparse = 0xC0;

    private const uint AttributeStandard = 0x10;
    private const uint AttributeList = 0x20;
    private const uint AttributeName = 0x30;
    private const long BitmapRecord = 6;
    private const ushort FlagSparse = 0x8000;
    private const int PageSize = 65536;
    private const int KeptPages = 1024;
    private const int MaximumPieces = 10_000;

    private static readonly (uint Type, string Name) ListKey = (AttributeList, "");

    private readonly IBlockSource _source;
    private readonly Dictionary<long, byte[]> _pages = [];
    private readonly ContentStream.Reader _table;
    private readonly long _clusters;

    /// <exception cref="IOException">The boot sector or the MFT makes no sense.</exception>
    public NtfsVolume(IBlockSource source)
    {
        _source = source;
        var boot = new Fields(source.ReadExactly(0, 512));
        var perCluster = boot.UInt8(13) is var value && value > 128 ? 1 << Math.Min(256 - value, 12) : value;
        Cluster = boot.UInt16(11) * perCluster;
        RecordSize = (sbyte)boot.UInt8(64) is var size && size < 0 ? 1 << Math.Min(-size, 16) : size * Cluster;
        if (!boot.Slice(3, 8).SequenceEqual("NTFS    "u8) || Cluster is < 512 or > 2 * 1024 * 1024 || RecordSize is < 512 or > 65536)
        {
            throw new IOException("The boot sector of NTFS is damaged.");
        }

        _clusters = source.Length / Cluster + 1;

        // the first four records have a copy elsewhere
        var mft = OpenTable(boot.UInt64(48)) ?? OpenTable(boot.UInt64(56)) ?? throw new IOException("The first record of the MFT is damaged.");
        TableSize = Math.Min(Math.Min(mft.Size, mft.Clusters * Cluster), source.Length);
        _table = ReaderOf(mft);
    }

    /// <summary>A file system of which only records are left: where it began and how large its clusters were was found out otherwise.</summary>
    /// <param name="source">From its beginning on.</param>
    public NtfsVolume(IBlockSource source, int cluster, int recordSize)
    {
        (_source, Cluster, RecordSize) = (source, cluster, recordSize);
        _clusters = source.Length / cluster + 1;
        _table = (_, _) => throw new IOException("The MFT is gone.");
    }

    public int Cluster { get; }

    public int RecordSize { get; }

    /// <summary>The length of the MFT.</summary>
    public long TableSize { get; }

    // ---- The MFT -------------------------------------------------------------------------------------------------------------------------

    /// <summary>The MFT as a stream: its first record describes it, when it is in many pieces with the help of others.</summary>
    private NtfsStream? OpenTable(ulong cluster)
    {
        if (cluster is 0 or > 1UL << 45)
        {
            return null;
        }

        NtfsFile? first = null;
        try
        {
            first = Parse(_source.ReadExactly((long)cluster * Cluster, RecordSize), 0, out _);
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            // the copy is tried
        }

        if (first?.Data is not { Parts.Count: > 0, HasStart: true, IsEncrypted: false } table)
        {
            return null;
        }

        if (first.Streams.ContainsKey(ListKey))
        {
            // the records of the other parts lie in the part that is known already, near the beginning
            var known = ReaderOf(table);
            var length = Math.Min(table.Parts[0].Runs.Sum(run => run.Count) * Cluster, 64L << 20);
            for (long number = 1; (number + 1) * RecordSize <= length && table.Parts.Count < MaximumPieces; number++)
            {
                var record = new byte[RecordSize];
                try
                {
                    known(number * RecordSize, record);
                }
                catch (IOException exception) when (exception is not SourceLostException)
                {
                    continue;
                }

                if (Parse(record, number, out var owner) is { IsInUse: true, Data: { } more } && owner == 0)
                {
                    table.Add(more);
                }
            }
        }

        return table;
    }

    /// <summary>A file with everything its record and the further ones say; null when the record is damaged or none.</summary>
    public NtfsFile? ReadFile(long number)
    {
        var file = ReadRecord(number, out var owner);
        if (file is null || owner is not null)
        {
            return null;
        }

        if (file.Streams.TryGetValue(ListKey, out var list))
        {
            foreach (var piece in PiecesOf(list, number))
            {
                if (ReadRecord(piece, out var first) is { } more && first == number)
                {
                    file.Add(more);
                }
            }
        }

        return file;
    }

    /// <summary>The records in the list of a file, besides its own.</summary>
    private HashSet<long> PiecesOf(NtfsStream list, long number)
    {
        var pieces = new HashSet<long>();
        var content = new byte[Math.Min(list.Size, 1 << 20)];
        try
        {
            ReaderOf(list)(0, content);
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return pieces;
        }

        var fields = new Fields(content);
        for (var at = 0; at + 26 <= content.Length && pieces.Count < MaximumPieces; at += Math.Max((int)fields.UInt16(at + 4), 8))
        {
            var piece = (long)(fields.UInt64(at + 16) & 0xFFFF_FFFF_FFFF);
            if (piece != number && fields.UInt32(at) != 0)
            {
                pieces.Add(piece);
            }
        }

        return pieces;
    }

    /// <param name="owner">The file whose further record this is, null for the first record of a file.</param>
    private NtfsFile? ReadRecord(long number, out long? owner)
    {
        owner = null;
        if (number < 0 || number >= TableSize / RecordSize)
        {
            return null;
        }

        var offset = number * RecordSize;
        var record = new byte[RecordSize];
        for (var done = 0; done < record.Length;)
        {
            var within = (int)((offset + done) % PageSize);
            var count = Math.Min(PageSize - within, record.Length - done);
            Page((offset + done) / PageSize).AsSpan(within, count).CopyTo(record.AsSpan(done));
            done += count;
        }

        return Parse(record, number, out owner);
    }

    private byte[] Page(long number)
    {
        lock (_pages)
        {
            if (_pages.TryGetValue(number, out var known))
            {
                return known;
            }

            var page = ReadTable(number * PageSize, PageSize);
            Array.Resize(ref page, PageSize);
            if (_pages.Count >= KeptPages)
            {
                _pages.Clear();
            }

            return _pages[number] = page;
        }
    }

    /// <summary>A part of the MFT; what cannot be read of it is empty.</summary>
    public byte[] ReadTable(long offset, int count)
    {
        var data = new byte[(int)Math.Clamp(TableSize - offset, 0, count)];
        try
        {
            _table(offset, data);
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return data.Length <= 4096 ? new byte[data.Length] : [.. ReadTable(offset, data.Length / 2), .. ReadTable(offset + data.Length / 2, data.Length - data.Length / 2)];
        }

        return data;
    }

    /// <summary>Which clusters are in use; null when that cannot be read.</summary>
    public BitMap? ReadBitMap()
    {
        try
        {
            return ReadFile(BitmapRecord)?.Data is { HasStart: true } data ? new BitMap(Open(data)) : null;
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }
    }

    // ---- Records -------------------------------------------------------------------------------------------------------------------------

    /// <summary>What a record says; null when it is none, or torn.</summary>
    public NtfsFile? Parse(byte[] record, long number, out long? owner)
    {
        owner = null;
        if (!PutSectorsBack(record, "FILE"u8))
        {
            return null;
        }

        var fields = new Fields(record);
        owner = fields.UInt64(32) == 0 ? null : (long)(fields.UInt64(32) & 0xFFFF_FFFF_FFFF);
        var file = new NtfsFile(number, fields.UInt16(16), fields.UInt16(22));
        for (int position = fields.UInt16(20); position + 16 <= record.Length;)
        {
            var type = fields.UInt32(position);
            var length = fields.UInt32(position + 4);
            if (type == 0xFFFFFFFF || length is < 24 or > 65536 || position + length > record.Length)
            {
                break;
            }

            ReadAttribute(type, fields.At(position), file);
            position += (int)length;
        }

        return file;
    }

    /// <summary>The last two bytes of every sector were exchanged for a number that shows whether all sectors were written; puts them back.</summary>
    public static bool PutSectorsBack(byte[] record, ReadOnlySpan<byte> signature)
    {
        var fields = new Fields(record);
        if (!fields.StartsWith(signature))
        {
            return false;
        }

        int position = fields.UInt16(4);
        var number = fields.UInt16(position);
        for (var sector = 1; sector < fields.UInt16(6) && sector * 512 <= record.Length; sector++)
        {
            if (fields.UInt16(sector * 512 - 2) != number || position + sector * 2 + 2 > record.Length)
            {
                return false;
            }

            record.AsSpan(position + sector * 2, 2).CopyTo(record.AsSpan(sector * 512 - 2));
        }

        return true;
    }

    private void ReadAttribute(uint type, Fields attribute, NtfsFile file)
    {
        var isResident = attribute.UInt8(8) == 0;
        var content = attribute.At(attribute.UInt16(20));
        switch (type)
        {
            case AttributeStandard when isResident:
                file.Modified = TimeOf(content.UInt64(8));
                break;
            case AttributeName when isResident:
                if (NameOf(content) is { Length: > 0 } name)
                {
                    file.SetName(name, RankOf(content.UInt8(65)), (long)(content.UInt64(0) & 0xFFFF_FFFF_FFFF), content.UInt16(6));
                }

                break;
            case AttributeList or AttributeData or AttributeIndexRoot or AttributeIndex or AttributeBitmap or AttributeReparse:
                var key = (type, type == AttributeList ? "" : Encoding.Unicode.GetString(attribute.Slice(attribute.UInt16(10), attribute.UInt8(9) * 2)));
                var stream = ReadStream(attribute, isResident);
                if (file.Streams.TryGetValue(key, out var known))
                {
                    known.Add(stream);
                }
                else
                {
                    file.Streams[key] = stream;
                }

                break;
        }
    }

    /// <summary>3 for a long name, 1 for a short one of DOS.</summary>
    public static int RankOf(byte kind) => kind switch { 1 or 3 => 3, 0 => 2, _ => 1 };

    /// <summary>The name in an attribute or an entry of an index; empty when it cannot be one.</summary>
    public static string NameOf(Fields content)
    {
        var name = Encoding.Unicode.GetString(content.Slice(66, content.UInt8(64) * 2));
        return name.Contains('/') || name.Contains('\0') ? "" : name;
    }

    private NtfsStream ReadStream(Fields attribute, bool isResident)
    {
        var stream = new NtfsStream();
        if (isResident)
        {
            stream.Resident = attribute.Slice(attribute.UInt16(20), (int)Math.Min(attribute.UInt32(16), 65536)).ToArray();
            (stream.Size, stream.Valid, stream.Flags, stream.HasStart) = (stream.Resident.Length, stream.Resident.Length, attribute.UInt16(12), true);
            return stream;
        }

        var first = attribute.UInt64(16);
        if (first == 0) // only the first part says the sizes
        {
            (stream.Size, stream.Valid) = ((long)Math.Min(attribute.UInt64(48), 1UL << 60), (long)Math.Min(attribute.UInt64(56), 1UL << 60));
            (stream.Flags, stream.HasStart) = (attribute.UInt16(12), true);
        }

        stream.Parts.Add(((long)Math.Min(first, 1UL << 50), ReadRuns(attribute)));
        if ((stream.Flags & (FlagSparse | 0xFF)) == 0 && stream.Size > _clusters * Cluster)
        {
            stream.Size = stream.Clusters * Cluster; // larger than the volume, and without holes: the number is damaged
        }

        return stream;
    }

    private List<(long Cluster, long Count)> ReadRuns(Fields attribute)
    {
        var runs = new List<(long, long)>();
        long cluster = 0;
        for (int at = attribute.UInt16(32); attribute.UInt8(at) is > 0 and var header;)
        {
            var (sizes, offsets) = (header & 15, header >> 4);
            if (sizes is 0 or > 8 || offsets > 8 || at + 1 + sizes + offsets > attribute.Length)
            {
                break;
            }

            long count = 0, delta = 0;
            for (var index = sizes - 1; index >= 0; index--)
            {
                count = count << 8 | attribute.UInt8(at + 1 + index);
            }

            for (var index = offsets - 1; index >= 0; index--)
            {
                var part = attribute.UInt8(at + 1 + sizes + index);
                delta = index == offsets - 1 ? (sbyte)part : delta << 8 | part;
            }

            cluster += delta;
            if (count is <= 0 or > 1L << 44 || offsets > 0 && (cluster < 0 || count > _clusters || cluster + count > _clusters))
            {
                break;
            }

            runs.Add((offsets == 0 ? -1 : cluster, count));
            at += 1 + sizes + offsets;
        }

        return runs;
    }

    /// <summary>The entries in a block of the index of a folder; none when it is damaged.</summary>
    public static IReadOnlyList<Fields> ReadIndexBlock(byte[] block) => PutSectorsBack(block, "INDX"u8) ? NtfsTree.ReadEntries(new Fields(block).At(24)) : [];

    public static DateTimeOffset? TimeOf(ulong time) => time is 0 or > 2_650_467_743_999_999_999 ? null : DateTimeOffset.FromFileTime((long)time).ToUniversalTime();

    // ---- Contents ------------------------------------------------------------------------------------------------------------------------

    /// <summary>The content of a file as a person knows it, also when Windows has packed it ("compact /exe").</summary>
    /// <exception cref="IOException">The content is not here, or cannot be read.</exception>
    public Stream OpenContent(NtfsFile file)
    {
        if (file.Data is not { HasStart: true } data)
        {
            throw new IOException("The file has no content.");
        }

        var point = ReparseOf(file);
        var tag = point is null ? 0 : new Fields(point).UInt32(0);
        if (tag == NtfsReparse.SystemPacked && file.Streams.TryGetValue((AttributeData, NtfsReparse.PackedStream), out var packed))
        {
            return new SystemPacked(Open(packed), new Fields(point!).UInt32(20), data.Size).Open();
        }

        if (tag == NtfsReparse.Deduplicated)
        {
            throw new IOException("The content is deduplicated: it lies in the chunk store of Windows Server.");
        }

        if (NtfsReparse.IsCloud(tag) && data.Size > 0 && data.Resident is null && data.Parts.All(part => part.Runs.All(run => run.Cluster < 0)))
        {
            throw new IOException("The content is only in the cloud.");
        }

        return Open(data);
    }

    public byte[]? ReparseOf(NtfsFile file)
    {
        if (!file.Streams.TryGetValue((AttributeReparse, ""), out var point) || point.Size is < 8 or > 65536)
        {
            return null;
        }

        try
        {
            var content = new byte[point.Size];
            ReaderOf(point)(0, content);
            return content;
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }
    }

    private Stream Open(NtfsStream stream) => new ContentStream(stream.Size, ReaderOf(stream));

    public ContentStream.Reader ReaderOf(NtfsStream stream)
    {
        if (stream.Resident is { } content)
        {
            return (offset, buffer) =>
            {
                if (offset + buffer.Length > content.Length)
                {
                    throw new IOException("This part of the file is not known any more.");
                }

                content.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
            };
        }

        if (stream.IsEncrypted)
        {
            throw new IOException("The file is encrypted.");
        }

        var runs = new List<(long Start, long Length)>();
        long next = 0;
        foreach (var (first, part) in stream.Parts.OrderBy(part => part.First).DistinctBy(part => part.First))
        {
            if (first != next)
            {
                break; // a piece in between is missing: the content ends before it
            }

            runs.AddRange(part.Select(run => (run.Cluster < 0 ? -1 : run.Cluster * Cluster, run.Count * Cluster)));
            next += part.Sum(run => run.Count);
        }

        return stream.IsCompressed ? new NtfsCompression(_source, runs, Cluster).ReaderOf(stream.Valid) : ClusterStream.ReaderOf(_source, runs, stream.Valid);
    }
}

/// <summary>The tags of reparse points: files and folders that are something else than they look like.</summary>
internal static class NtfsReparse
{
    public const uint SystemPacked = 0x80000017;
    public const uint Deduplicated = 0x80000013;

    /// <summary>The stream with the packed content.</summary>
    public const string PackedStream = "WofCompressedData";

    private const uint Junction = 0xA0000003;
    private const uint SymbolicLink = 0xA000000C;

    public static bool IsLink(byte[]? point) => point is not null && new Fields(point).UInt32(0) is Junction or SymbolicLink;

    /// <summary>OneDrive and the like: the file may only be a place for what lies in the cloud.</summary>
    public static bool IsCloud(uint tag) => (tag & 0xFFFF0FFF) == 0x9000001A;

    /// <summary>Where a link leads to: the name for people, else the real one.</summary>
    public static string TargetOf(byte[] point)
    {
        var fields = new Fields(point);
        var names = fields.UInt32(0) == SymbolicLink ? 20 : 16;
        var text = Encoding.Unicode.GetString(fields.Slice(names + fields.UInt16(12), fields.UInt16(14)));
        text = text.Length > 0 ? text : Encoding.Unicode.GetString(fields.Slice(names + fields.UInt16(8), fields.UInt16(10)));
        return text.StartsWith(@"\??\", StringComparison.Ordinal) ? text[4..] : text;
    }
}

/// <summary>The files of NTFS. Every folder is read from its index, and every file from its record.</summary>
internal sealed class NtfsTree : IFileTree
{
    private const int MaximumDepth = 255;
    private const int FirstOwnRecord = 24;
    private const int MaximumIndex = 1 << 30;
    private const string FolderIndex = "$I30";

    private readonly NtfsVolume _volume;

    private sealed record Place(long Number, ushort Sequence, int Depth);

    private NtfsTree(IBlockSource source)
    {
        _volume = new NtfsVolume(source);
        Root = new FileEntry { Name = "", Kind = FileKind.Folder, Handle = new Place(NtfsVolume.RootRecord, 0, 0) };
    }

    public FileEntry Root { get; }

    public static NtfsTree Open(IBlockSource source)
    {
        var tree = new NtfsTree(source);
        tree.List(tree.Root); // shows at once whether it can be read
        return tree;
    }

    public IReadOnlyList<FileEntry> List(FileEntry folder)
    {
        var place = (Place)folder.Handle!;
        if (place.Depth > MaximumDepth)
        {
            return [];
        }

        var entries = new Dictionary<(long, string), FileEntry>();
        foreach (var entry in ReadIndex(ReadFile(place)))
        {
            var reference = entry.UInt64(0);
            var number = (long)(reference & 0xFFFF_FFFF_FFFF);
            var name = entry.At(16);
            if (number >= FirstOwnRecord && NtfsVolume.RankOf(name.UInt8(65)) > 1 && NtfsVolume.NameOf(name) is { Length: > 0 } text && !entries.ContainsKey((number, text)))
            {
                entries[(number, text)] = Describe(folder, new Place(number, (ushort)(reference >> 48), place.Depth + 1), text, name);
            }
        }

        return FileTrees.Sorted(entries.Values);
    }

    public Stream Open(FileEntry file) => _volume.OpenContent(ReadFile((Place)file.Handle!));

    public void Dispose()
    {
    }

    private NtfsFile ReadFile(Place place) => TryReadFile(place) ?? throw new IOException("The record of the file is damaged.");

    private NtfsFile? TryReadFile(Place place) => _volume.ReadFile(place.Number) is { IsInUse: true } file && (place.Sequence == 0 || file.Sequence == place.Sequence) ? file : null;

    /// <summary>The record says what a file is; where it is damaged, the entry of the index stands alone.</summary>
    private FileEntry Describe(FileEntry folder, Place place, string name, Fields entry)
    {
        const uint FolderFlag = 0x10000000;
        var (kind, size, modified, target) = ((entry.UInt32(56) & FolderFlag) != 0 ? FileKind.Folder : FileKind.File, (long)Math.Min(entry.UInt64(48), 1UL << 60), NtfsVolume.TimeOf(entry.UInt64(16)), "");
        if (TryReadFile(place) is { } file)
        {
            var point = _volume.ReparseOf(file);
            (kind, size, modified) = (NtfsReparse.IsLink(point) ? FileKind.Link : file.IsFolder ? FileKind.Folder : FileKind.File, file.Data?.Size ?? 0, file.Modified ?? modified);
            target = kind == FileKind.Link ? NtfsReparse.TargetOf(point!) : "";
        }

        return new FileEntry { Name = name, Path = folder.PathOf(name), Kind = kind, Size = kind == FileKind.File ? size : 0, Modified = modified, Target = target, Handle = place };
    }

    /// <summary>The entries of a folder: from its record, and from every block of the index that is in use. A damaged block only takes its own with it.</summary>
    private IEnumerable<Fields> ReadIndex(NtfsFile folder)
    {
        if (!folder.IsFolder || !folder.Streams.TryGetValue((NtfsVolume.AttributeIndexRoot, FolderIndex), out var root) || root.Resident is not { } first)
        {
            throw new IOException("The index of the folder is damaged.");
        }

        var head = new Fields(first);
        foreach (var entry in ReadEntries(head.At(16)))
        {
            yield return entry;
        }

        if (!folder.Streams.TryGetValue((NtfsVolume.AttributeIndex, FolderIndex), out var index))
        {
            yield break;
        }

        var size = (int)Math.Clamp(head.UInt32(8), 512, 65536);
        var (read, used) = (_volume.ReaderOf(index), UsedBlocks(folder));
        var (good, damaged) = (0, 0);
        var blocks = Math.Min(Math.Min(index.Size, index.Clusters * _volume.Cluster), MaximumIndex) / size;
        for (long number = 0; number < blocks; number++)
        {
            if (used is not null && (number / 8 >= used.Length || (used[number / 8] >> (int)(number % 8) & 1) == 0))
            {
                continue;
            }

            var block = new byte[size];
            if (!TryRead(read, number * size, block) || !NtfsVolume.PutSectorsBack(block, "INDX"u8))
            {
                damaged++;
                continue;
            }

            good++;
            foreach (var entry in ReadEntries(new Fields(block).At(24)))
            {
                yield return entry;
            }
        }

        if (damaged > 0 && good == 0)
        {
            throw new IOException("The index of the folder is damaged.");
        }
    }

    private byte[]? UsedBlocks(NtfsFile folder)
    {
        if (!folder.Streams.TryGetValue((NtfsVolume.AttributeBitmap, FolderIndex), out var stream) || stream.Size > 1 << 20)
        {
            return null;
        }

        var bitmap = new byte[stream.Size];
        return TryRead(_volume.ReaderOf(stream), 0, bitmap) ? bitmap : null;
    }

    private static bool TryRead(ContentStream.Reader read, long offset, byte[] data)
    {
        try
        {
            read(offset, data);
            return true;
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return false;
        }
    }

    internal static List<Fields> ReadEntries(Fields node)
    {
        const ushort Last = 2;
        const int ShortestKey = 68;
        var entries = new List<Fields>();
        var end = (int)Math.Min(node.UInt32(4), (uint)node.Length);
        for (var at = (int)Math.Min(node.UInt32(0), (uint)end); at + 16 <= end;)
        {
            var length = node.UInt16(at + 8);
            if (length < 16 || at + length > end || (node.UInt16(at + 12) & Last) != 0)
            {
                break;
            }

            if (node.UInt16(at + 10) >= ShortestKey)
            {
                entries.Add(node.At(at));
            }

            at += length;
        }

        return entries;
    }
}
