using ThixRescue.Core.FileSystems;

namespace ThixRescue.Core.Search;

/// <summary>
/// The folders of an exFAT that was formatted over: the bitmap and the first folder are cleared, all others stay. Their entries carry a checksum, name every file with its length and first
/// cluster, and mostly say that it lies in one piece.
/// </summary>
internal sealed class ExFatRemains
{
    private const int MaximumParts = 1_000_000;
    private const int MaximumDepth = 128;

    private static readonly int[] Clusters = [4096, 32768, 65536, 131072, 262144, 512, 1024, 2048, 8192, 16384, 524288, 1048576, 2097152, 4194304];

    private readonly SortedSet<long> _parts = [];

    public int Count => _parts.Count;

    /// <summary>Looks at a sector that may be a part of a folder.</summary>
    public bool Add(long place, ReadOnlySpan<byte> sector)
    {
        if (_parts.Count >= MaximumParts || sector.Length < 512 || (sector[0] & 0x7F) is not (0x05 or 0x40 or 0x41) || !ExFatVolume.ReadEntries(sector[..512].ToArray()).Any())
        {
            return false;
        }

        _parts.Add(place);
        return true;
    }

    /// <param name="present">How the file system that is there now counts, when it is an exFAT.</param>
    public IReadOnlyList<DeletedFile> Files(RemainsContext context, OldGeometry? present)
    {
        if (_parts.Count == 0)
        {
            return [];
        }

        var all = _parts.Take(20_000).SelectMany(place => ExFatVolume.ReadEntries(context.Read(place, 1024))).ToList();
        var clues = all.Where(entry => !entry.IsFolder && entry.Size > 0).Select(entry => new GeometryFinder.Clue(entry.Name, entry.Size, entry.Start)).ToList();
        IEnumerable<(long, int)> likely = present is null ? [] : [(present.Start, present.Cluster)];
        var geometry = GeometryFinder.Find(context, clues, [.. likely, .. ByFolders([.. all.Where(entry => entry is { IsFolder: true, Start: >= 2 }).Select(entry => entry.Start).Distinct()])]);
        return geometry is null ? [] : FilesOf(context, geometry);
    }

    /// <summary>A folder is named with its first cluster, and at that cluster a part of a folder must lie.</summary>
    private IEnumerable<(long Start, int Cluster)> ByFolders(List<uint> folders)
    {
        var begins = _parts.Where(place => !_parts.Contains(place - 512)).Take(2000).ToList();
        var votes = new Dictionary<(long, int), int>();
        foreach (var place in begins)
        {
            foreach (var folder in folders.Take(200))
            {
                foreach (var cluster in Clusters)
                {
                    var key = (place - folder * (long)cluster, cluster);
                    votes[key] = votes.GetValueOrDefault(key) + 1;
                }
            }
        }

        return votes.Where(vote => vote.Value >= 2).OrderByDescending(vote => vote.Value).Take(8).Select(vote => vote.Key);
    }

    private List<DeletedFile> FilesOf(RemainsContext context, OldGeometry geometry)
    {
        // every cluster with parts of a folder
        var contents = _parts.Where(place => place >= geometry.PlaceOf(2)).Select(place => (uint)((place - geometry.Start) / geometry.Cluster)).Distinct()
            .ToDictionary(cluster => cluster, cluster => ExFatVolume.ReadEntries(context.Read(geometry.PlaceOf(cluster), geometry.Cluster)).ToList());
        var files = new ClusterFiles(context, geometry);
        var folders = new Dictionary<uint, (string Name, uint Above)>();
        var begins = new Dictionary<uint, uint>(); // the first cluster of the folder a cluster belongs to
        foreach (var (cluster, entries) in contents)
        {
            files.Take(cluster, 1);
            foreach (var entry in entries.Where(entry => entry.Start >= 2))
            {
                if (!entry.IsFolder)
                {
                    files.Take(entry.Start, entry.IsDeleted ? 0 : files.ClustersOf(entry.Size));
                    continue;
                }

                folders.TryAdd(entry.Start, (entry.Name, cluster));
                for (uint part = 0; part < Math.Max(1, files.ClustersOf(entry.Size)) && contents.ContainsKey(entry.Start + part); part++)
                {
                    begins.TryAdd(entry.Start + part, entry.Start);
                }
            }
        }

        // nobody names the outermost folders any more, and nobody says where the further parts of one in several pieces lie: the names of the files tell what goes together
        var unfinished = new List<(uint Folder, string LastName)>();
        foreach (var (cluster, entries) in contents.Where(content => content.Value.Count > 0).OrderBy(content => content.Key))
        {
            if (!begins.TryGetValue(cluster, out var first))
            {
                var index = ClusterFiles.FolderFor([.. unfinished.Select(folder => folder.LastName)], entries[0].Name);
                begins[cluster] = first = index < 0 ? cluster : unfinished[index].Folder;
            }

            unfinished.RemoveAll(folder => folder.Folder == first);
            var end = context.Read(geometry.PlaceOf(cluster + 1) - 32, 1);
            if (end.Length == 1 && end[0] != 0)
            {
                unfinished.Add((first, entries[^1].Name));
            }
        }

        var found = new List<DeletedFile>();
        foreach (var folder in contents.Keys.Where(begins.ContainsKey).GroupBy(cluster => begins[cluster]))
        {
            // an entry may lie across the end of a cluster: the parts are read as one
            var entries = ExFatVolume.ReadEntries([.. folder.Order().SelectMany(cluster => context.Read(geometry.PlaceOf(cluster), geometry.Cluster))]).ToList();
            var path = PathOf(folder.Key, 0);
            found.AddRange(entries.Where(entry => !entry.IsFolder).Select(entry => files.Describe(path, entry.Name, entry.Start, entry.Size, entry.Valid, entry.Modified, entry.IsInOnePiece)).OfType<DeletedFile>());
        }

        return found;

        string PathOf(uint cluster, int depth)
        {
            var first = begins.GetValueOrDefault(cluster, cluster);
            if (depth > MaximumDepth || !folders.TryGetValue(first, out var folder))
            {
                return F("Ordner {0}", "Folder {0}", first);
            }

            return $"{PathOf(folder.Above, depth + 1)}/{folder.Name}";
        }
    }
}
