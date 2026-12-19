using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>
/// Deleted files of APFS. Nothing is changed in place, so older states of the container stay readable until their blocks are used again: what they list and the present state does not was
/// deleted. Only the blocks that differ between two states are read.
/// </summary>
internal sealed class ApfsDeleted(ApfsTree present, CancellationToken cancellationToken)
{
    private const int MaximumDepth = 128;

    private readonly Dictionary<(ApfsRecords, ulong), string?> _paths = [];
    private readonly HashSet<(ulong Folder, string Name)> _seen = [];
    private readonly List<DeletedFile> _found = [];
    private Func<long, bool>? _isUsed;

    public IReadOnlyList<DeletedFile> Find(Action<double>? report)
    {
        var container = present.Container;
        _isUsed = container.ReadUsed();
        var known = present.Records.Nodes.Places(cancellationToken);
        var older = container.States.Skip(1).ToList();
        for (var index = 0; index < older.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ApfsTree.TryOpen(container, present.Volume, older[index]) is { } tree)
            {
                Compare(tree.Records, known);
            }

            report?.Invoke((index + 1.0) / older.Count);
        }

        return _found;
    }

    private void Compare(ApfsRecords old, HashSet<long> known)
    {
        foreach (var (key, value) in old.Nodes.New(known))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (folder, type) = ApfsRecords.KeyOf(key);
            if (type != ApfsRecords.TypeEntry || _found.Count >= DeletedFiles.Maximum || old.ReadEntry(key, value) is not { Name.Length: > 0 } entry || !_seen.Add((folder, entry.Name)) || IsPresent(folder, entry.Name, entry.Number))
            {
                continue;
            }

            try
            {
                if (old.ReadInode(entry.Number) is { } inode && Describe(old, inode, entry.Name, PathOf(old, folder, 0)) is { } deleted)
                {
                    _found.Add(deleted);
                }
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                // its description was overwritten
            }
        }
    }

    /// <summary>It is still there: in the same folder, or it was only moved or renamed.</summary>
    private bool IsPresent(ulong folder, string name, ulong number)
    {
        var records = present.Records;
        return records.Find(folder, ApfsRecords.TypeEntry).Any(record => records.ReadEntry(record.Key, record.Value).Name == name) || records.ReadInode(number) is not null;
    }

    private DeletedFile? Describe(ApfsRecords old, ApfsInode inode, string name, string? folder)
    {
        if (inode.Kind == FileKind.Folder)
        {
            return new DeletedFile(name, folder, 0, inode.Modified, FileCondition.Deleted, null) { IsFolder = true };
        }

        if (inode.Kind != FileKind.File)
        {
            return null;
        }

        long used = 0, total = 0, place = -1;
        foreach (var (start, length) in inode.IsPacked ? [] : old.RunsOf(inode.Content, inode.Size).Where(run => run.Start >= 0))
        {
            var (first, count) = (start / present.Container.BlockSize, length / present.Container.BlockSize);
            place = place < 0 ? start : place;
            total += count;
            for (var block = first; block < first + Math.Min(count, 1 << 20); block++)
            {
                used += _isUsed?.Invoke(block) == true ? 1 : 0;
            }
        }

        var condition = used == 0 ? FileCondition.Deleted : used >= total ? FileCondition.Overwritten : FileCondition.PartlyOverwritten;
        return new DeletedFile(name, folder, inode.Size, inode.Modified, condition, () => old.Open(inode)) { Start = place };
    }

    /// <summary>The path of a folder, as far as the old state knows it.</summary>
    private string? PathOf(ApfsRecords old, ulong number, int depth)
    {
        if (number == ApfsRecords.RootFolder)
        {
            return "";
        }

        if (depth > MaximumDepth)
        {
            return null;
        }

        if (_paths.TryGetValue((old, number), out var path))
        {
            return path;
        }

        _paths[(old, number)] = null; // a folder that contains itself ends here
        if (old.ReadInode(number) is not { } inode)
        {
            return null;
        }

        var name = old.Find(inode.Parent, ApfsRecords.TypeEntry).Select(record => old.ReadEntry(record.Key, record.Value)).FirstOrDefault(entry => entry.Number == number).Name;
        var parent = string.IsNullOrEmpty(name) ? null : PathOf(old, inode.Parent, depth + 1);
        return _paths[(old, number)] = parent is null ? null : parent.Length == 0 ? name : $"{parent}/{name}";
    }
}
