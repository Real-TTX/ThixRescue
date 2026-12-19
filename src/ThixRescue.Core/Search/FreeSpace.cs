using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Search;

/// <summary>Which parts of a volume its file system does not use: only there deleted files and what was before the last format can still lie.</summary>
internal static class FreeSpace
{
    /// <returns>The free parts in their order; null when the file system does not say, or ThixRescue cannot read it.</returns>
    public static IReadOnlyList<(long Start, long Length)>? Find(ContentKind kind, IBlockSource source, CancellationToken cancellationToken)
    {
        try
        {
            return kind switch
            {
                ContentKind.Ntfs => Ntfs(source),
                ContentKind.Fat => Fat(source, cancellationToken),
                ContentKind.ExFat => ExFat(source),
                ContentKind.Ext => ExtTree.Open(source).FreeRuns(cancellationToken),
                ContentKind.Apfs => Apfs(source, cancellationToken),
                _ => null,
            };
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }
    }

    private static IReadOnlyList<(long, long)>? Ntfs(IBlockSource source)
    {
        var volume = new NtfsVolume(source);
        return volume.ReadBitMap() is { } bitmap ? InBytes(bitmap.FreeRuns(source.Length / volume.Cluster), 0, volume.Cluster, source.Length) : null;
    }

    private static IReadOnlyList<(long, long)> Fat(IBlockSource source, CancellationToken cancellationToken)
    {
        var volume = new FatVolume(source);
        return InBytes(Runs(volume.Clusters, cluster => volume.IsFree((uint)cluster + 2), cancellationToken), volume.PlaceOf(2), volume.Cluster, source.Length);
    }

    private static IReadOnlyList<(long, long)>? ExFat(IBlockSource source)
    {
        var volume = new ExFatVolume(source);
        return volume.ReadBitMap(volume.ReadRoot()) is { } bitmap ? InBytes(bitmap.FreeRuns(volume.ClustersFrom(2)), volume.PlaceOf(2), volume.Cluster, source.Length) : null;
    }

    private static IReadOnlyList<(long, long)>? Apfs(IBlockSource source, CancellationToken cancellationToken)
    {
        var container = new ApfsContainer(source);
        return container.ReadUsed() is { } isUsed ? InBytes(Runs(source.Length / container.BlockSize, block => !isUsed(block), cancellationToken), 0, container.BlockSize, source.Length) : null;
    }

    private static IEnumerable<(long First, long Count)> Runs(long count, Func<long, bool> isFree, CancellationToken cancellationToken)
    {
        long first = -1;
        for (long number = 0; number < count; number++)
        {
            if (number % 65536 == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (isFree(number))
            {
                first = first < 0 ? number : first;
            }
            else if (first >= 0)
            {
                yield return (first, number - first);
                first = -1;
            }
        }

        if (first >= 0)
        {
            yield return (first, count - first);
        }
    }

    /// <summary>The runs as bytes, and what lies behind the last cluster.</summary>
    private static List<(long, long)> InBytes(IEnumerable<(long First, long Count)> runs, long start, int size, long length)
    {
        var found = new List<(long Start, long Length)>();
        foreach (var (first, count) in runs)
        {
            var place = start + first * size;
            if (place < length)
            {
                found.Add((place, Math.Min(count * size, length - place)));
            }
        }

        return found;
    }
}
