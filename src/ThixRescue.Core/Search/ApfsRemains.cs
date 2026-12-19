using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Search;

/// <summary>
/// Old blocks of the trees of APFS. Nothing is changed in place, so every change leaves an old version behind, until its block is used again. Each has a checksum and the number of the change
/// that wrote it.
/// </summary>
internal sealed class ApfsRemains
{
    public const int BlockSize = 4096;

    private const int MaximumNodes = 2_000_000;
    private const int MaximumDepth = 128;

    private readonly List<long> _places = [];

    /// <param name="Content">The number under which its content is kept.</param>
    private sealed record Found(ulong Number, ulong Change, ulong Parent, string Name, ulong Content, FileKind Kind, long Size, bool IsPacked, DateTimeOffset? Modified);

    public int Count => _places.Count;

    /// <summary>Looks at a block: the last level of a tree of files.</summary>
    public bool Add(long place, ReadOnlySpan<byte> block)
    {
        if (block.Length < BlockSize || block[24] is not (2 or 3) || block[25] != 0 || block[28] != 14 || block[34] != 0 || block[35] != 0 || _places.Count >= MaximumNodes || !ApfsContainer.IsWhole(block[..BlockSize]))
        {
            return false;
        }

        _places.Add(place);
        return true;
    }

    /// <param name="present">The files that are still there; null when nothing is.</param>
    /// <param name="starts">Where the container may begin.</param>
    public IReadOnlyList<DeletedFile> Files(RemainsContext context, ApfsTree? present, IReadOnlyList<long> starts)
    {
        var files = new Dictionary<(ulong Number, ulong Parent, string Name), Found>();
        var extents = new Dictionary<ulong, Dictionary<ulong, (ulong Change, long Length, long Block)>>();
        var packed = new Dictionary<(ulong Number, string Name), (ulong Change, byte[]? Inside, ulong Content, long Size)>();
        foreach (var place in _places.Order())
        {
            var node = new Fields(context.Read(place, BlockSize));
            if (node.Length == BlockSize)
            {
                Collect(node, files, extents, packed);
            }
        }

        // the newest version of every file that has gone – from this volume, and not only from it because it belongs to another one of the container
        var others = present is null ? [] : OtherVolumes(present);
        var gone = files.Values.Where(file => present is null || Inode(present, file) is null && !others.Exists(other => Inode(other, file)?.Name == file.Name)).ToList();
        var folders = files.Values.Where(file => file.Kind == FileKind.Folder).GroupBy(file => file.Number).ToDictionary(group => group.Key, group => group.MaxBy(file => file.Change)!);
        var clues = gone.Where(file => file is { Kind: FileKind.File, IsPacked: false, Size: > 0 } && extents.GetValueOrDefault(file.Content)?.TryGetValue(0, out var first) == true && first.Block > 0)
            .Select(file => new GeometryFinder.Clue(file.Name, file.Size, extents[file.Content][0].Block)).ToList();
        var geometry = present is not null ? new OldGeometry(0, BlockSize, IsSure: true) : GeometryFinder.Find(context, clues, [.. starts.Select(start => (start, BlockSize))]) ?? new OldGeometry(0, BlockSize, IsSure: false);
        var source = new ShiftedSource(context.Source, geometry.Start);

        var found = new List<DeletedFile>();
        foreach (var file in gone.Where(file => file.Kind == FileKind.File).OrderByDescending(file => file.Change))
        {
            List<(long Start, long Length)>? Runs(ulong content, long size) => RunsOf(extents.GetValueOrDefault(content), size);
            Func<Stream>? open = null;
            var condition = FileCondition.NameOnly;
            List<(long Start, long Length)> runs = [];
            if (file.IsPacked)
            {
                if (packed.TryGetValue((file.Number, ApplePacked.Attribute), out var head) && head.Inside is { } attribute)
                {
                    var hasFork = packed.TryGetValue((file.Number, ApplePacked.ResourceFork), out var fork);
                    var forkRuns = hasFork && fork.Inside is null ? Runs(fork.Content, fork.Size) : null;
                    open = () => new ApplePacked(attribute, !hasFork ? null : fork.Inside is { } inside ? new MemoryStream(inside) : forkRuns is null ? null : ClusterStream.Open(source, forkRuns, fork.Size, fork.Size)).Open();
                    condition = hasFork && fork.Inside is null && forkRuns is null ? FileCondition.PartlyOverwritten : FileCondition.Deleted;
                }
            }
            else if (file.Size == 0)
            {
                (open, condition) = (() => new MemoryStream([], writable: false), FileCondition.Deleted);
            }
            else if (Runs(file.Content, file.Size) is { } own)
            {
                runs = own;
                open = () => ClusterStream.Open(source, own, file.Size, file.Size);
                condition = context.ConditionOf(file.Name, [.. own.Select(run => (run.Start < 0 ? -1 : run.Start + geometry.Start, run.Length))], geometry.IsSure);
            }

            found.Add(new DeletedFile(file.Name, PathOf(file.Parent, 0), file.Size, file.Modified, condition, open) { Start = runs.Count > 0 && runs[0].Start >= 0 ? runs[0].Start + geometry.Start : -1 });
        }

        return found;

        string PathOf(ulong number, int depth)
        {
            if (number <= ApfsRecords.RootFolder || depth > MaximumDepth)
            {
                return "";
            }

            if (!folders.TryGetValue(number, out var folder))
            {
                return present is not null && PresentPath(present.Records, number, 0) is { } path ? path : F("Ordner {0}", "Folder {0}", number);
            }

            var above = PathOf(folder.Parent, depth + 1);
            return above.Length == 0 ? folder.Name : $"{above}/{folder.Name}";
        }
    }

    private static string? PresentPath(ApfsRecords records, ulong number, int depth)
    {
        if (number <= ApfsRecords.RootFolder)
        {
            return "";
        }

        try
        {
            return depth > MaximumDepth || records.ReadInode(number) is not { Name.Length: > 0 } folder || PresentPath(records, folder.Parent, depth + 1) is not { } above ? null : above.Length == 0 ? folder.Name : $"{above}/{folder.Name}";
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }
    }

    private static ApfsInode? Inode(ApfsTree tree, Found file)
    {
        try
        {
            return tree.Records.ReadInode(file.Number);
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }
    }

    /// <summary>All volumes share the blocks of the container, and an old block does not say whose it was.</summary>
    private static List<ApfsTree> OtherVolumes(ApfsTree present)
    {
        var others = new List<ApfsTree>();
        foreach (var volume in ApfsTree.Volumes(present.Container).Where(volume => volume.Number != present.Volume && volume.Problem == Models.OpenProblem.None))
        {
            try
            {
                others.Add(ApfsTree.Open(present.Container, volume.Number));
            }
            catch (IOException exception) when (exception is not SourceLostException)
            {
                // it cannot say anything
            }
        }

        return others;
    }

    private static void Collect(Fields node, Dictionary<(ulong, ulong, string), Found> files, Dictionary<ulong, Dictionary<ulong, (ulong Change, long, long)>> extents, Dictionary<(ulong, string), (ulong Change, byte[]?, ulong, long)> packed)
    {
        var change = node.UInt64(16);
        foreach (var (key, value) in ApfsNodes.Entries(node))
        {
            var (number, type) = ApfsRecords.KeyOf(key);
            switch (type)
            {
                case ApfsRecords.TypeInode:
                    var inode = ApfsRecords.Describe(number, value);
                    if (inode.Name.Length > 0 && inode.Kind is FileKind.File or FileKind.Folder && (!files.TryGetValue((number, inode.Parent, inode.Name), out var known) || known.Change < change))
                    {
                        files[(number, inode.Parent, inode.Name)] = new Found(number, change, inode.Parent, inode.Name, inode.Content, inode.Kind, inode.Size, inode.IsPacked, inode.Modified);
                    }

                    break;
                case ApfsRecords.TypeExtent:
                    if (!extents.TryGetValue(number, out var parts))
                    {
                        extents[number] = parts = [];
                    }

                    var position = key.UInt64(8);
                    if (!parts.TryGetValue(position, out var part) || part.Change < change)
                    {
                        parts[position] = (change, (long)(value.UInt64(0) & (1UL << 56) - 1), (long)Math.Min(value.UInt64(8), 1UL << 50));
                    }

                    break;
                case ApfsRecords.TypeAttribute:
                    var name = key.Text(10, key.UInt16(8));
                    if (name is ApplePacked.Attribute or ApplePacked.ResourceFork && (!packed.TryGetValue((number, name), out var old) || old.Change < change))
                    {
                        packed[(number, name)] = (value.UInt16(0) & 2) != 0 ? (change, value.Slice(4, value.UInt16(2)).ToArray(), 0, 0) : (change, null, value.UInt64(4), (long)Math.Min(value.UInt64(12), 1UL << 50));
                    }

                    break;
            }
        }
    }

    /// <summary>Where a content lies; null when a piece is missing.</summary>
    private static List<(long Start, long Length)>? RunsOf(Dictionary<ulong, (ulong Change, long Length, long Block)>? parts, long size)
    {
        var runs = new List<(long Start, long Length)>();
        long end = 0;
        foreach (var (position, part) in (parts ?? []).OrderBy(part => part.Key))
        {
            if ((long)position != end)
            {
                return end >= size ? runs : null;
            }

            runs.Add((part.Block == 0 ? -1 : part.Block * BlockSize, part.Length));
            end += part.Length;
        }

        return end >= size ? runs : null;
    }
}
