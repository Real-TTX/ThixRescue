using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// Deleted files of FAT12, FAT16 and FAT32. Deleting overwrites the first letter of the entry and clears the chain of clusters: what stays is where the file began and how long it
/// was. Its other clusters are taken to be the next ones that are free – right for every file that was written in one go or around files that are still there.
/// </summary>
internal sealed class FatDeleted(IBlockSource source, CancellationToken cancellationToken)
{
    private const int EntrySize = FatVolume.EntrySize;
    private const byte DeletedMark = FatVolume.DeletedMark;
    private const int MaximumFolders = 500_000;

    private readonly List<DeletedFile> _found = [];
    private readonly HashSet<uint> _visited = [];
    private readonly FatVolume _volume = new(source);
    private long _folders;

    public IReadOnlyList<DeletedFile> Find(Action<double>? report)
    {
        var open = new Queue<(byte[] Content, string? Path, uint Start)>([(_volume.ReadRoot(), "", _volume.RootCluster)]);
        while (open.TryDequeue(out var folder) && _folders++ < MaximumFolders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            report?.Invoke((double)_folders / (_folders + open.Count));
            foreach (var entry in FatVolume.ReadFolder(folder.Content))
            {
                var path = string.IsNullOrEmpty(folder.Path) ? entry.Name : $"{folder.Path}/{entry.Name}";
                if (!entry.IsFolder)
                {
                    if (entry.IsDeleted && _found.Count < DeletedFiles.Maximum)
                    {
                        _found.Add(Describe(entry, folder.Path, folder.Start));
                    }

                    continue;
                }

                if (!entry.IsDeleted)
                {
                    if (entry.Start >= 2 && _visited.Add(entry.Start))
                    {
                        open.Enqueue((_volume.ReadChain(entry.Start), path, entry.Start));
                    }

                    continue;
                }

                var start = StartOf(entry, folder.Start, out _);
                var content = ReadDeletedFolder(start);
                _found.Add(new DeletedFile(entry.Name, folder.Path, 0, entry.Modified, content.Length > 0 ? FileCondition.Deleted : FileCondition.NameOnly, null) { IsFolder = true });
                if (content.Length > 0 && _visited.Add(start))
                {
                    open.Enqueue((MarkDeleted(content), path, start));
                }
            }
        }

        return _found;
    }

    // ---- Entries ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>What is in a deleted folder was deleted with it, also where its entries do not say so.</summary>
    private static byte[] MarkDeleted(byte[] content)
    {
        for (var at = 2 * EntrySize; at + EntrySize <= content.Length && content[at] != 0; at += EntrySize)
        {
            if (content[at] != DeletedMark && content[at + 11] != FatVolume.LongName)
            {
                content[at + 12] |= 0x80; // a bit no system uses: deleted, but with its first letter
            }
        }

        return content;
    }

    // ---- Clusters --------------------------------------------------------------------------------------------------------------------------

    /// <summary>A deleted folder begins with "." and its own number; as many free clusters as look like entries follow.</summary>
    private byte[] ReadDeletedFolder(uint start)
    {
        if (!_volume.IsFree(start))
        {
            return [];
        }

        var content = new MemoryStream();
        for (var cluster = start; _volume.IsFree(cluster) && content.Length < FatVolume.MaximumFolder; cluster++)
        {
            byte[] block;
            try
            {
                block = source.ReadExactly(_volume.PlaceOf(cluster), _volume.Cluster);
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                break;
            }

            var isFirst = cluster == start;
            if (isFirst ? !(block[0] is (byte)'.' or DeletedMark && block[1] == ' ' && (block[11] & FatVolume.FolderFlag) != 0) : !LooksLikeEntries(block))
            {
                break;
            }

            content.Write(block);
            if (block[^EntrySize] == 0)
            {
                break; // the end of the folder lies in this cluster
            }
        }

        return content.ToArray();
    }

    private static bool LooksLikeEntries(byte[] block)
    {
        for (var at = 0; at + EntrySize <= Math.Min(block.Length, 8 * EntrySize) && block[at] != 0; at += EntrySize)
        {
            if ((block[at + 11] & 0xC0) != 0 || block[at + 11] != FatVolume.LongName && block[at] < 0x20 && block[at] != 0x05)
            {
                return false;
            }
        }

        return block[0] != 0;
    }

    /// <summary>
    /// Windows clears the upper half of the first cluster when it deletes from a FAT32. Then the place of the folder and the kind of the file tell which one it was.
    /// </summary>
    /// <param name="isGuess">Several places were possible, and the content did not tell.</param>
    private uint StartOf(FatEntry entry, uint folder, out bool isGuess)
    {
        isGuess = false;
        if (_volume.Bits != 32 || entry.Start > 0xFFFF || _volume.Clusters < 0x10000 || entry.Start == 0)
        {
            return entry.Start;
        }

        var candidates = Enumerable.Range(0, (int)(_volume.Clusters >> 16) + 1).Select(upper => (uint)upper << 16 | entry.Start).Where(_volume.IsFree).ToList();
        foreach (var candidate in candidates)
        {
            if (entry.IsFolder ? ReadDeletedFolder(candidate).Length > 0 : FileSignature.Fits(entry.Name, () => source.ReadExactly(_volume.PlaceOf(candidate), 512)) == true)
            {
                return candidate;
            }
        }

        // files mostly lie near their folder, and hardly one begins with nothing
        isGuess = candidates.Count > 1;
        var near = folder & 0xFFFF0000 | entry.Start;
        return candidates.OrderByDescending(BeginsWithSomething).ThenByDescending(candidate => candidate == near).FirstOrDefault(entry.Start);
    }

    private bool BeginsWithSomething(uint cluster)
    {
        try
        {
            return source.ReadExactly(_volume.PlaceOf(cluster), 512).AsSpan().ContainsAnyExcept((byte)0);
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return false;
        }
    }

    private DeletedFile Describe(FatEntry entry, string? folder, uint folderStart)
    {
        if (entry.Size == 0)
        {
            return new DeletedFile(entry.Name, folder, 0, entry.Modified, FileCondition.Deleted, () => new MemoryStream([], writable: false));
        }

        var start = StartOf(entry, folderStart, out var isGuess);
        if (!_volume.IsValid(start))
        {
            return new DeletedFile(entry.Name, folder, entry.Size, entry.Modified, FileCondition.NameOnly, null);
        }

        var count = (entry.Size + (long)_volume.Cluster - 1) / _volume.Cluster;
        if (!_volume.IsFree(start))
        {
            return new DeletedFile(entry.Name, folder, entry.Size, entry.Modified, FileCondition.Overwritten, () => ClusterStream.Open(source, [(_volume.PlaceOf(start), count * _volume.Cluster)], entry.Size, entry.Size)) { Start = _volume.PlaceOf(start) };
        }

        // the next free clusters: those in between belong to files that were there before this one
        var runs = new List<(long Start, long Length)>();
        for (var cluster = start; count > 0 && _volume.IsValid(cluster); cluster++)
        {
            if (!_volume.IsFree(cluster))
            {
                isGuess = true;
                continue;
            }

            _volume.Append(runs, cluster);
            count--;
        }

        return new DeletedFile(entry.Name, folder, entry.Size, entry.Modified, count > 0 ? FileCondition.PartlyOverwritten : isGuess ? FileCondition.Uncertain : FileCondition.Deleted, () => ClusterStream.Open(source, runs, entry.Size, entry.Size)) { Start = _volume.PlaceOf(start) };
    }
}
