using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// Deleted files of exFAT (memory cards, sticks): deleting only clears one bit of their entries, so name, size, first cluster and whether the content lay in one piece stay. A bitmap tells
/// what is in use; the chain of a file in several pieces often stays in the table, too.
/// </summary>
internal sealed class ExFatDeleted(IBlockSource source, CancellationToken cancellationToken)
{
    private const int MaximumFolders = 500_000;

    private readonly List<DeletedFile> _found = [];
    private readonly HashSet<uint> _visited = [];
    private readonly ExFatVolume _volume = new(source);
    private BitMap? _bitmap;

    public IReadOnlyList<DeletedFile> Find(Action<double>? report)
    {
        var root = _volume.ReadRoot();
        _bitmap = _volume.ReadBitMap(root);
        var open = new Queue<(byte[] Content, string Path, bool IsDeleted)>([(root, "", false)]);
        for (long count = 0; open.TryDequeue(out var folder) && count < MaximumFolders; count++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            report?.Invoke((double)count / (count + 1 + open.Count));
            foreach (var entry in ExFatVolume.ReadEntries(folder.Content))
            {
                var isDeleted = entry.IsDeleted || folder.IsDeleted;
                if (!entry.IsFolder)
                {
                    if (isDeleted && _found.Count < DeletedFiles.Maximum)
                    {
                        _found.Add(Describe(entry, folder.Path));
                    }

                    continue;
                }

                var content = entry.Start >= 2 && _visited.Add(entry.Start) ? _volume.ReadFolder(entry.Start, entry.Size, entry.IsInOnePiece, isDeleted ? IsFree : null) : [];
                if (isDeleted)
                {
                    _found.Add(new DeletedFile(entry.Name, folder.Path, 0, entry.Modified, content.Length > 0 ? FileCondition.Deleted : FileCondition.NameOnly, null) { IsFolder = true });
                }

                if (content.Length > 0)
                {
                    open.Enqueue((content, folder.Path.Length == 0 ? entry.Name : $"{folder.Path}/{entry.Name}", isDeleted));
                }
            }
        }

        return _found;
    }

    private bool IsFree(uint cluster) => _bitmap?.IsUsed(cluster - 2L) != true;

    private DeletedFile Describe(ExFatEntry entry, string folder)
    {
        if (entry.Size == 0)
        {
            return new DeletedFile(entry.Name, folder, 0, entry.Modified, FileCondition.Deleted, () => new MemoryStream([], writable: false));
        }

        if (!_volume.IsValid(entry.Start))
        {
            return new DeletedFile(entry.Name, folder, entry.Size, entry.Modified, FileCondition.NameOnly, null);
        }

        var count = (entry.Size + _volume.Cluster - 1) / _volume.Cluster;
        List<(long Start, long Length)> runs;
        long used = 0;
        var isGuess = false;
        if (entry.IsInOnePiece)
        {
            count = Math.Min(count, _volume.ClustersFrom(entry.Start));
            runs = [(_volume.PlaceOf(entry.Start), count * _volume.Cluster)];
            used = _bitmap?.CountUsed(entry.Start - 2L, count) ?? 0;
        }
        else
        {
            runs = _volume.ChainOf(entry.Start, count);
            if (runs.Sum(run => run.Length) < count * _volume.Cluster)
            {
                // the chain was cleared: the next free clusters, as on FAT
                runs = [];
                isGuess = true;
                var missing = count;
                for (var cluster = entry.Start; missing > 0 && _volume.IsValid(cluster); cluster++)
                {
                    if (IsFree(cluster))
                    {
                        _volume.Append(runs, cluster);
                        missing--;
                    }
                }
            }

            used = isGuess ? !IsFree(entry.Start) ? count : 0 : runs.Sum(run => _bitmap?.CountUsed(_volume.IndexOf(run.Start), run.Length / _volume.Cluster) ?? 0);
        }

        var condition = used >= count ? FileCondition.Overwritten : used > 0 ? FileCondition.PartlyOverwritten : isGuess ? FileCondition.Uncertain : FileCondition.Deleted;
        return new DeletedFile(entry.Name, folder, entry.Size, entry.Modified, condition, () => ClusterStream.Open(source, runs, entry.Size, Math.Min(entry.Valid, entry.Size))) { Start = _volume.PlaceOf(entry.Start) };
    }
}
