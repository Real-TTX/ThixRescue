using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Search;

/// <summary>Files of an old file system that counted in clusters and said no more than where a file began: what it took to say where the rest is.</summary>
internal sealed class ClusterFiles(RemainsContext context, OldGeometry geometry)
{
    private readonly Dictionary<uint, long> _others = [];

    public OldGeometry Geometry => geometry;

    /// <summary>Something that begins at a cluster: nothing else goes through it.</summary>
    public void Take(uint cluster, long count)
    {
        if (count > 0 && count > _others.GetValueOrDefault(cluster))
        {
            _others[cluster] = count;
        }
    }

    public long ClustersOf(long size) => (size + geometry.Cluster - 1) / geometry.Cluster;

    /// <summary>
    /// The folder a part without a head belongs to: one that was not at its end, whose last file is named like the first one of the part ("IMG_0042" and "IMG_0043"). -1 for none.
    /// </summary>
    public static int FolderFor(IReadOnlyList<string> lastNames, string firstName)
    {
        var (best, length) = (-1, 2);
        for (var index = 0; index < lastNames.Count; index++)
        {
            var common = 0;
            while (common < Math.Min(lastNames[index].Length, firstName.Length) && char.ToUpperInvariant(lastNames[index][common]) == char.ToUpperInvariant(firstName[common]))
            {
                common++;
            }

            (best, length) = common > length || common == length && best >= 0 ? (index, common) : (best, length);
        }

        return best;
    }

    public DeletedFile? Describe(string folder, string name, uint start, long size, long valid, DateTimeOffset? modified, bool isInOnePiece)
    {
        var place = geometry.PlaceOf(start);
        if (size == 0)
        {
            return new DeletedFile(name, folder, 0, modified, FileCondition.Deleted, () => new MemoryStream([], writable: false));
        }

        if (start < 2 || place < 0 || place >= context.Source.Length)
        {
            return null;
        }

        var count = ClustersOf(size);
        var isWhole = isInOnePiece || context.LengthAt(place) == size;
        List<(long Start, long Length)> runs = [(place, count * geometry.Cluster)];
        if (!isWhole)
        {
            runs = Around(start, count);
            isWhole = runs.Count == 1 && !_others.Keys.Any(other => other > start && other < start + count) && count == 1;
        }

        var condition = context.ConditionOf(name, runs, geometry.IsSure && isWhole);
        return new DeletedFile(name, folder, size, modified, condition, () => ClusterStream.Open(context.Source, runs, size, Math.Min(valid, size))) { Start = place };
    }

    /// <summary>The next clusters, but not those in which something else began.</summary>
    private List<(long Start, long Length)> Around(uint start, long count)
    {
        var runs = new List<(long Start, long Length)>();
        for (long cluster = start; count > 0 && geometry.PlaceOf(cluster) < context.Source.Length;)
        {
            if (cluster != start && _others.TryGetValue((uint)cluster, out var taken))
            {
                cluster += taken;
                continue;
            }

            var place = geometry.PlaceOf(cluster);
            if (runs.Count > 0 && runs[^1].Start + runs[^1].Length == place)
            {
                runs[^1] = (runs[^1].Start, runs[^1].Length + geometry.Cluster);
            }
            else
            {
                runs.Add((place, geometry.Cluster));
            }

            cluster++;
            count--;
        }

        return runs;
    }
}

/// <summary>
/// The folders of a FAT that was formatted over: only the table and the first folder are cleared then. Every other folder begins with its own number and that of the folder above, which
/// tells how the old file system counted.
/// </summary>
internal sealed class FatRemains
{
    private const int EntrySize = FatVolume.EntrySize;
    private const int MaximumFolders = 500_000;
    private const int MaximumGeometries = 4;
    private const int MaximumDepth = 128;

    private static readonly int[] Clusters = [512, 1024, 2048, 4096, 8192, 16384, 32768, 65536, 131072, 262144];

    private readonly List<(long Place, uint Own, uint Parent)> _folders = [];
    private readonly HashSet<long> _parts = [];

    public int Count => _folders.Count;

    /// <summary>Looks at a sector: the beginning of a folder, or a further part of one.</summary>
    public bool Add(long place, ReadOnlySpan<byte> sector)
    {
        if (_folders.Count >= MaximumFolders || sector.Length < 512)
        {
            return false;
        }

        if (sector[0] == '.')
        {
            var fields = new Fields(sector[..64].ToArray());
            if (!fields.Slice(0, 11).SequenceEqual(".          "u8) || !fields.Slice(32, 11).SequenceEqual("..         "u8) || (fields.UInt8(11) & 0xD8) != 0x10 || (fields.UInt8(43) & 0xD8) != 0x10)
            {
                return false;
            }

            _folders.Add((place, StartOf(fields), StartOf(fields.At(32))));
            return true;
        }

        if (_parts.Count < MaximumFolders && IsPart(sector))
        {
            _parts.Add(place);
        }

        return false;
    }

    private static uint StartOf(Fields entry) => entry.UInt16(26) | (uint)entry.UInt16(20) << 16;

    /// <summary>All sixteen entries of a sector are possible ones: attributes, times and names of something else hardly ever are.</summary>
    private static bool IsPart(ReadOnlySpan<byte> sector)
    {
        for (var at = 0; at < 512; at += EntrySize)
        {
            var entry = sector.Slice(at, EntrySize);
            if (entry[0] == 0)
            {
                return at >= 2 * EntrySize && !sector[at..512].ContainsAnyExcept((byte)0);
            }

            if (entry[11] == FatVolume.LongName)
            {
                if (entry[12] != 0 || entry[26] != 0 || entry[27] != 0 || entry[0] != FatVolume.DeletedMark && (entry[0] & 0x3F) is 0 or > 20)
                {
                    return false;
                }
            }
            else if ((entry[11] & 0xC8) != 0 || entry[12] is not (0 or 8 or 16 or 24) || entry[0] < 0x20 && entry[0] != 5 || entry[1..11].IndexOfAnyInRange((byte)0, (byte)0x1F) >= 0
                     || FatVolume.TimeOf(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(entry[24..]), 0) is null)
            {
                return false;
            }
        }

        return true;
    }

    /// <param name="present">How the file system that is there now counts, when it is a FAT.</param>
    public IReadOnlyList<DeletedFile> Files(RemainsContext context, OldGeometry? present)
    {
        var found = new List<DeletedFile>();
        var open = _folders.ToList();
        for (var round = 0; open.Count > 0 && round < MaximumGeometries; round++)
        {
            var geometry = FindGeometry(context, open, present);
            if (geometry is null)
            {
                break;
            }

            var own = open.Where(folder => geometry.PlaceOf(folder.Own) == folder.Place).ToList();
            found.AddRange(FilesOf(context, geometry, own));
            open = [.. open.Except(own)];
        }

        return found;
    }

    /// <summary>Two folders whose numbers and places go together give the size of the clusters and where they begin.</summary>
    private OldGeometry? FindGeometry(RemainsContext context, List<(long Place, uint Own, uint Parent)> folders, OldGeometry? present)
    {
        var votes = new Dictionary<(long, int), int>();
        foreach (var folder in folders.Where(folder => folder.Own >= 2).Take(5000))
        {
            foreach (var cluster in Clusters)
            {
                var key = (folder.Place - folder.Own * (long)cluster, cluster);
                votes[key] = votes.GetValueOrDefault(key) + 1;
            }
        }

        if (votes.Count == 0)
        {
            return null;
        }

        var most = votes.Values.Max();
        if (most >= 2)
        {
            var best = votes.Where(vote => vote.Value == most).OrderByDescending(vote => vote.Key.Item2).First().Key;
            return new OldGeometry(best.Item1, best.Item2, IsSure: true);
        }

        // a single folder: the file system that is there now may count the same way, else its files must tell
        if (present is not null && votes.ContainsKey((present.Start, present.Cluster)))
        {
            return present with { IsSure = true };
        }

        var clues = folders.SelectMany(folder => FatVolume.ReadFolder(context.Read(folder.Place, 4096))).Where(entry => !entry.IsFolder && entry.Size > 0).Select(entry => new GeometryFinder.Clue(entry.Name, entry.Size, entry.Start)).ToList();
        return GeometryFinder.Find(context, clues, [.. votes.Keys]);
    }

    private List<DeletedFile> FilesOf(RemainsContext context, OldGeometry geometry, List<(long Place, uint Own, uint Parent)> folders)
    {
        var starts = folders.Select(folder => folder.Own).ToHashSet();
        var blocks = new Dictionary<uint, MemoryStream>();
        var lastNames = new Dictionary<uint, string>();
        var names = new Dictionary<uint, (string Name, uint Folder)>();
        var files = new ClusterFiles(context, geometry);
        var taken = new HashSet<long>();
        var unfinished = new List<uint>();
        foreach (var (_, own, _) in folders)
        {
            var content = new MemoryStream();
            var isFinished = false;
            uint count = 0;
            for (var cluster = own; !isFinished && count < FatVolume.MaximumFolder / geometry.Cluster; cluster++)
            {
                var block = cluster != own && (starts.Contains(cluster) || !_parts.Contains(geometry.PlaceOf(cluster))) ? [] : context.Read(geometry.PlaceOf(cluster), geometry.Cluster);
                if (block.Length < geometry.Cluster)
                {
                    break;
                }

                taken.Add(geometry.PlaceOf(cluster));
                content.Write(block);
                isFinished = block[^EntrySize] == 0;
                count++;
            }

            if (!isFinished)
            {
                unfinished.Add(own);
            }

            files.Take(own, count);
            blocks[own] = content;
            lastNames[own] = FatVolume.ReadFolder(content.ToArray()).LastOrDefault()?.Name ?? "";
        }

        // parts of folders that lie elsewhere
        var rest = new List<FatEntry>();
        foreach (var place in _parts.Where(place => place >= geometry.PlaceOf(2) && (place - geometry.Start) % geometry.Cluster == 0 && !taken.Contains(place)).Order())
        {
            files.Take((uint)((place - geometry.Start) / geometry.Cluster), 1);
            var block = context.Read(place, geometry.Cluster);
            var entries = FatVolume.ReadFolder(block);
            if (block.Length < geometry.Cluster || entries.Count == 0)
            {
                continue;
            }

            var index = unfinished.Count == 1 ? 0 : ClusterFiles.FolderFor([.. unfinished.Select(folder => lastNames[folder])], entries[0].Name);
            if (index < 0)
            {
                rest.AddRange(entries);
                continue;
            }

            blocks[unfinished[index]].Write(block);
            lastNames[unfinished[index]] = entries[^1].Name;
            if (block[^EntrySize] == 0)
            {
                unfinished.RemoveAt(index);
            }
        }

        // an entry may lie across the end of a part: only now they are read
        var contents = blocks.ToDictionary(folder => folder.Key, folder => FatVolume.ReadFolder(folder.Value.ToArray()));

        foreach (var (own, entries) in contents)
        {
            foreach (var entry in entries)
            {
                if (entry.IsFolder)
                {
                    names.TryAdd(entry.Start, (entry.Name, own));
                }
                else if (!entry.IsDeleted)
                {
                    files.Take(entry.Start, files.ClustersOf(entry.Size));
                }
            }
        }

        var parents = folders.DistinctBy(folder => folder.Own).ToDictionary(folder => folder.Own, folder => folder.Parent);
        var found = new List<DeletedFile>();
        foreach (var (own, entries) in contents)
        {
            found.AddRange(entries.Where(entry => !entry.IsFolder).Select(entry => files.Describe(PathOf(own, 0), entry.Name, entry.Start, entry.Size, entry.Size, entry.Modified, isInOnePiece: false)).OfType<DeletedFile>());
        }

        found.AddRange(rest.Where(entry => !entry.IsFolder).Select(entry => files.Describe(T("Ohne bekannten Ordner", "Without a known folder"), entry.Name, entry.Start, entry.Size, entry.Size, entry.Modified, isInOnePiece: false)).OfType<DeletedFile>());
        return found;

        // the names of the outermost folders went with the first folder
        string PathOf(uint cluster, int depth)
        {
            if (cluster < 2 || depth > MaximumDepth)
            {
                return "";
            }

            var (name, above) = names.TryGetValue(cluster, out var known) ? known : (F("Ordner {0}", "Folder {0}", cluster), parents.GetValueOrDefault(cluster));
            var path = PathOf(above, depth + 1);
            return path.Length == 0 ? name : $"{path}/{name}";
        }
    }
}
