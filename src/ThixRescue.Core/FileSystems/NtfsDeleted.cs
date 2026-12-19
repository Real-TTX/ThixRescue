using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// Deleted files of NTFS: deleting only marks the record of the MFT as free, its name, folder, times and the places of its content stay until a new file takes the record. Reads
/// the whole MFT; the bitmap of the volume tells which of the places are in use again.
/// </summary>
internal sealed class NtfsDeleted(IBlockSource source, CancellationToken cancellationToken)
{
    private const int ReadSize = 1024 * 1024;
    private const int MaximumDepth = 128;
    private const int FirstOwnRecord = 24;

    private readonly NtfsVolume _volume = new(source);
    private readonly Dictionary<long, Folder> _folders = new() { [NtfsVolume.RootRecord] = new Folder("", NtfsVolume.RootRecord, 5, 5, true) };
    private readonly Dictionary<long, string?> _paths = [];
    private readonly Dictionary<long, List<NtfsFile>> _pieces = [];
    private readonly List<NtfsFile> _files = [];
    private BitMap? _bitmap;

    private sealed record Folder(string Name, long Parent, ushort ParentSequence, ushort Sequence, bool IsInUse);

    public IReadOnlyList<DeletedFile> Find(Action<double>? report)
    {
        var size = _volume.RecordSize;
        _bitmap = _volume.ReadBitMap();
        for (long offset = 0; offset < _volume.TableSize; offset += ReadSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = _volume.ReadTable(offset, ReadSize);
            for (var at = 0; at + size <= block.Length; at += size)
            {
                Examine(block.AsSpan(at, size).ToArray(), (offset + at) / size);
            }

            report?.Invoke((double)offset / _volume.TableSize);
        }

        var found = new List<DeletedFile>();
        foreach (var file in _files)
        {
            // the content of a file in many pieces is described by further records, which were freed with it
            foreach (var piece in _pieces.GetValueOrDefault(file.Number) ?? [])
            {
                file.Add(piece);
            }

            if (Describe(file) is { } deleted)
            {
                found.Add(deleted);
            }
        }

        return found;
    }

    private void Examine(byte[] record, long number)
    {
        if (_volume.Parse(record, number, out var owner) is not { } file || file.IsInUse && !file.IsFolder)
        {
            return;
        }

        if (owner is { } first)
        {
            if (!file.IsInUse)
            {
                if (!_pieces.TryGetValue(first, out var list))
                {
                    _pieces[first] = list = [];
                }

                list.Add(file);
            }

            return;
        }

        if (file.IsFolder && number != NtfsVolume.RootRecord && file.Name.Length > 0)
        {
            _folders[number] = new Folder(file.Name, file.Parent, file.ParentSequence, file.Sequence, file.IsInUse);
        }

        if (!file.IsInUse && number >= FirstOwnRecord && _files.Count < DeletedFiles.Maximum)
        {
            _files.Add(file);
        }
    }

    /// <summary>
    /// The folder a file was in. The number of a record is given to a new folder some day; a counter in it tells whether it is still the one the file means. Deleting raises it by one.
    /// </summary>
    private string? PathOf(long number, ushort sequence, int depth)
    {
        if (number == NtfsVolume.RootRecord)
        {
            return "";
        }

        if (depth > MaximumDepth || !_folders.TryGetValue(number, out var folder) || folder.Sequence != sequence && (folder.IsInUse || folder.Sequence != (ushort)(sequence + 1)))
        {
            return null;
        }

        if (!_paths.TryGetValue(number, out var path))
        {
            _paths[number] = null; // a folder that contains itself ends here
            var parent = PathOf(folder.Parent, folder.ParentSequence, depth + 1);
            _paths[number] = path = parent is null ? null : parent.Length == 0 ? folder.Name : $"{parent}/{folder.Name}";
        }

        return path;
    }

    private DeletedFile? Describe(NtfsFile file)
    {
        var folder = file.Name.Length == 0 ? null : PathOf(file.Parent, file.ParentSequence, 0);
        if (file.IsFolder)
        {
            return file.Name.Length == 0 ? null : new DeletedFile(file.Name, folder, 0, file.Modified, FileCondition.Deleted, null) { IsFolder = true };
        }

        if (file.Data is not { HasStart: true } data)
        {
            return file.Name.Length == 0 ? null : new DeletedFile(file.Name, folder, 0, file.Modified, FileCondition.NameOnly, null);
        }

        if (NtfsReparse.IsLink(_volume.ReparseOf(file)) || file.Name.Length == 0 && data.Size == 0)
        {
            return null;
        }

        // some systems take the name out of the record: the content is still there
        var name = file.Name.Length > 0 ? file.Name : DeletedFiles.NameFor(file.Number, () => _volume.OpenContent(file));
        return new DeletedFile(name, folder, data.Size, file.Modified, ConditionOf(file, data), () => _volume.OpenContent(file))
        {
            Start = data.Resident is null && data.Parts.SelectMany(part => part.Runs).FirstOrDefault(run => run.Cluster >= 0, (Cluster: -1, Count: 0)).Cluster is >= 0 and var first ? first * _volume.Cluster : -1,
        };
    }

    private FileCondition ConditionOf(NtfsFile file, NtfsStream data)
    {
        if (data.Resident is not null || data.Size == 0)
        {
            return FileCondition.Deleted;
        }

        long used = 0, total = 0;
        foreach (var (cluster, count) in file.Streams.Where(stream => stream.Key.Type == NtfsVolume.AttributeData).SelectMany(stream => stream.Value.Parts).SelectMany(part => part.Runs).Where(run => run.Cluster >= 0))
        {
            total += count;
            used += _bitmap?.CountUsed(cluster, count) ?? 0;
        }

        return total > 0 && used >= total ? FileCondition.Overwritten : used > 0 || data.Clusters < (data.Size + _volume.Cluster - 1) / _volume.Cluster ? FileCondition.PartlyOverwritten : FileCondition.Deleted;
    }
}

/// <summary>The bitmap of a volume: which clusters are in use. Large ones are read in parts when they are asked for.</summary>
internal sealed class BitMap(Stream content)
{
    private const int PageSize = 65536;
    private const int KeptPages = 512;

    private readonly Dictionary<long, byte[]> _pages = [];

    public bool IsUsed(long number)
    {
        var position = number / 8;
        return number >= 0 && position < content.Length && (Page(position / PageSize)[position % PageSize] >> (int)(number % 8) & 1) != 0;
    }

    /// <summary>The clusters that are not in use, in runs.</summary>
    public IEnumerable<(long First, long Count)> FreeRuns(long total)
    {
        long first = -1;
        for (long number = 0; number < total;)
        {
            var value = number / 8 < content.Length ? Page(number / 8 / PageSize)[number / 8 % PageSize] : (byte)0;
            if (value is 0 or 0xFF && number % 8 == 0)
            {
                // whole bytes at once: the bitmap of a large disk has billions of bits
                if (value == 0)
                {
                    first = first < 0 ? number : first;
                }
                else if (first >= 0)
                {
                    yield return (first, number - first);
                    first = -1;
                }

                number += 8;
                continue;
            }

            if ((value >> (int)(number % 8) & 1) == 0)
            {
                first = first < 0 ? number : first;
            }
            else if (first >= 0)
            {
                yield return (first, number - first);
                first = -1;
            }

            number++;
        }

        if (first >= 0)
        {
            yield return (first, total - first);
        }
    }

    public long CountUsed(long first, long count)
    {
        long used = 0;
        for (var number = first; number < first + count; number++)
        {
            if (number % 8 == 0 && number + 8 <= first + count && number / 8 < content.Length)
            {
                used += System.Numerics.BitOperations.PopCount(Page(number / 8 / PageSize)[number / 8 % PageSize]);
                number += 7;
            }
            else if (IsUsed(number))
            {
                used++;
            }
        }

        return used;
    }

    private byte[] Page(long number)
    {
        if (_pages.TryGetValue(number, out var known))
        {
            return known;
        }

        var page = new byte[PageSize];
        try
        {
            content.Position = number * PageSize;
            content.ReadExactly(page.AsSpan(0, (int)Math.Min(PageSize, content.Length - number * PageSize)));
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            // unreadable: nothing is known of these clusters, they count as free
            page = new byte[PageSize];
        }

        if (_pages.Count >= KeptPages)
        {
            _pages.Clear();
        }

        return _pages[number] = page;
    }
}
