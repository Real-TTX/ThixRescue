using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Search;

/// <summary>A file that was found by what it is. Tells where an old file system began and how large its clusters were.</summary>
/// <param name="Place">On the source.</param>
internal sealed record Landmark(long Place, long Length, string Ending, bool IsCut = false);

/// <summary>What an old file system must have looked like: the place from which its clusters count, and their size.</summary>
internal sealed record OldGeometry(long Start, int Cluster, bool IsSure)
{
    public long PlaceOf(long cluster) => Start + cluster * Cluster;
}

/// <summary>What the parts of the deep search that know old file systems have in common. Reads in large blocks: what they ask for lies close together.</summary>
/// <param name="wasRead">Whether the search has come to a place.</param>
/// <param name="usedShare">How much of a place is in use now; null when nobody knows.</param>
internal sealed class RemainsContext(IBlockSource source, IReadOnlyList<Landmark> landmarks, Func<long, bool> wasRead, Func<long, long, double>? usedShare)
{
    private readonly SearchContent _content = new(source);
    private readonly Dictionary<long, Landmark> _landmarks = landmarks.GroupBy(landmark => landmark.Place).ToDictionary(group => group.Key, group => group.First());

    public IBlockSource Source => source;

    public IEnumerable<Landmark> Whole => _landmarks.Values.Where(landmark => !landmark.IsCut);

    /// <summary>Bytes of the source; zeros for what cannot be read, fewer at its end.</summary>
    public byte[] Read(long place, int count) => place < 0 ? [] : _content.Read(place, count);

    /// <summary>The length of the whole file that begins there, 0 for none.</summary>
    public long LengthAt(long place) => _landmarks.TryGetValue(place, out var landmark) && !landmark.IsCut ? landmark.Length : 0;

    /// <summary>Whether at a place begins what a name promises; null when that cannot be told by the content, or the search has not come there.</summary>
    public bool? FitsAt(string name, long place)
    {
        var family = FileFamily.Of(Path.GetExtension(name));
        return !FileFamily.IsTelling(family) || !wasRead(place) ? null : _landmarks.TryGetValue(place, out var landmark) && FileFamily.Of(landmark.Ending) == family;
    }

    /// <summary>What has become of a file: other files may lie in its place, or its beginning is not what its name says.</summary>
    public FileCondition ConditionOf(string name, IReadOnlyList<(long Start, long Length)> runs, bool isSure)
    {
        var all = runs.Where(run => run.Start >= 0).ToList();
        if (all.Count == 0)
        {
            return FileCondition.Deleted;
        }

        var total = all.Sum(run => run.Length);
        var used = usedShare is null ? 0 : all.Sum(run => usedShare(run.Start, run.Length) * run.Length);
        if (used >= total * 0.999 || FitsAt(name, all[0].Start) == false)
        {
            return FileCondition.Overwritten;
        }

        return used > 0 ? FileCondition.PartlyOverwritten : isSure ? FileCondition.Deleted : FileCondition.Uncertain;
    }
}

/// <summary>Endings that begin the same way: a search by content cannot always tell them apart, and people rename files.</summary>
internal static class FileFamily
{
    private static readonly Dictionary<string, string> Families = new(StringComparer.OrdinalIgnoreCase);

    static FileFamily()
    {
        foreach (var family in new[]
        {
            ".jpg .jpeg .jpe .jfif", ".png", ".gif", ".tif .tiff .cr2 .nef .arw .dng .pef .srw .orf", ".raf", ".psd .psb", ".webp .wav .avi", ".mp4 .mov .m4v .m4a .m4b .3gp .3g2 .heic .heif .avif .cr3 .qt", ".jp2", ".mkv .webm .mka",
            ".mts .m2ts .ts", ".mpg .mpeg .vob", ".wmv .wma .asf", ".flv", ".mp3 .mp2", ".flac", ".ogg .oga .ogv .opus", ".aif .aiff", ".mid .midi", ".pdf .ai", ".doc .xls .ppt .msg .vsd .dot .xlt .pps",
            ".zip .docx .xlsx .pptx .docm .xlsm .odt .ods .odp .odg .epub .jar .apk .pages .numbers .key", ".7z", ".rar", ".gz .tgz", ".xz", ".bz2", ".zst", ".tar", ".sqlite .sqlite3 .lrcat", ".pst .ost", ".rtf",
        })
        {
            var endings = family.Split(' ');
            foreach (var ending in endings)
            {
                Families[ending] = endings[0];
            }
        }
    }

    public static string Of(string ending) => Families.GetValueOrDefault(ending.StartsWith(".tar.", StringComparison.OrdinalIgnoreCase) || ending.LastIndexOf('.') > 0 ? ending[ending.LastIndexOf('.')..] : ending, ending.ToLowerInvariant());

    public static bool IsTelling(string family) => Families.ContainsKey(family);
}

/// <summary>Finds out how an old file system counted: files of which name, length and first cluster are known are looked for among those that were found by their content.</summary>
internal static class GeometryFinder
{
    private const int MaximumPairs = 20_000;
    private const int MaximumChecks = 2000;

    private static readonly int[] Clusters = [512, 1024, 2048, 4096, 8192, 16384, 32768, 65536, 131072, 262144, 524288, 1048576, 2097152];

    /// <param name="Cluster">The number of the first cluster, as the file system counted.</param>
    public readonly record struct Clue(string Name, long Size, long Cluster);

    /// <param name="likely">Geometries worth a try without any file of known length: that of the file system that is there now.</param>
    public static OldGeometry? Find(RemainsContext context, IReadOnlyList<Clue> clues, IReadOnlyList<(long Start, int Cluster)> likely)
    {
        return ByLength(context, clues) ?? ByBeginning(context, clues, likely);
    }

    /// <summary>The same ending and the same length on both sides, and only once on each: that is the same file.</summary>
    private static OldGeometry? ByLength(RemainsContext context, IReadOnlyList<Clue> clues)
    {
        var found = context.Whole.GroupBy(landmark => (FileFamily.Of(landmark.Ending), landmark.Length)).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.First().Place);
        var pairs = clues.DistinctBy(clue => (clue.Name, clue.Size, clue.Cluster)).GroupBy(clue => (FileFamily.Of(Path.GetExtension(clue.Name)), clue.Size)).Where(group => group.Count() == 1 && found.ContainsKey(group.Key))
            .Select(group => (Place: found[group.Key], group.First().Cluster)).Take(MaximumPairs).ToList();
        var votes = new Dictionary<(long Start, int Cluster), int>();
        foreach (var (place, cluster) in pairs)
        {
            foreach (var size in Clusters)
            {
                var key = (place - cluster * size, size);
                votes[key] = votes.GetValueOrDefault(key) + 1;
            }
        }

        // two files that agree are enough, when nothing else has as many; a single one only when there is nothing more
        var best = votes.OrderByDescending(vote => vote.Value).ThenBy(vote => vote.Key.Start % 512 != 0).Take(2).ToList();
        return best.Count > 0 && best[0].Value >= 2 && (best.Count == 1 || best[0].Value > best[1].Value) ? new OldGeometry(best[0].Key.Start, best[0].Key.Cluster, IsSure: true) : null;
    }

    private static OldGeometry? ByBeginning(RemainsContext context, IReadOnlyList<Clue> clues, IReadOnlyList<(long Start, int Cluster)> likely)
    {
        var telling = clues.Where(clue => clue.Size >= 512 && FileFamily.IsTelling(FileFamily.Of(Path.GetExtension(clue.Name)))).DistinctBy(clue => clue.Cluster).Take(MaximumChecks).ToList();
        (OldGeometry Geometry, int Hits)? best = null;
        foreach (var (start, cluster) in likely.Distinct())
        {
            var hits = telling.Count(clue => start + clue.Cluster * cluster is >= 0 and var place && context.FitsAt(clue.Name, place) == true);
            if (hits > (best?.Hits ?? 0))
            {
                best = (new OldGeometry(start, cluster, IsSure: hits >= 3 && hits >= telling.Count / 4), hits);
            }
        }

        return best?.Geometry ?? (likely.Count > 0 ? new OldGeometry(likely[0].Start, likely[0].Cluster, IsSure: false) : null);
    }
}
