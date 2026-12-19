using System.Buffers.Binary;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.FileSystems;

/// <summary>Blocks of an ext file system that count instead of those at their places: what the journal holds.</summary>
internal interface IExtOverlay
{
    /// <summary>Puts the version that counts in place of the block that was read.</summary>
    void Replace(long block, Span<byte> data);
}

/// <summary>
/// Everything the journal of ext3 or ext4 still holds, also from transactions that were finished long ago: the area is written round and round, so the last minutes or hours of
/// changes to the structures are there – in versions from before a file was deleted. <see cref="At"/> shows the file system as it was then.
/// </summary>
internal sealed class ExtHistory
{
    private const uint Magic = 0xC03B3998;
    private const uint FeatureChecksum3 = 0x10;
    private const int ReadSize = 1024 * 1024;

    private readonly Dictionary<long, List<Version>> _versions = [];
    private readonly Func<long, int, byte[]> _read;
    private readonly int _blockSize;

    /// <summary>One version of a block: the transaction that wrote it, and where it lies in the journal.</summary>
    internal readonly record struct Version(uint Sequence, long Position, bool IsEscaped);

    private ExtHistory(Func<long, int, byte[]> read, int blockSize) => (_read, _blockSize) = (read, blockSize);

    /// <summary>The blocks of which older versions are there.</summary>
    public IEnumerable<long> Blocks => _versions.Keys;

    /// <summary>The versions of a block, the newest first.</summary>
    public IReadOnlyList<Version> VersionsOf(long block) => _versions.GetValueOrDefault(block) ?? [];

    /// <param name="read">Reads bytes of the journal as a file.</param>
    public static ExtHistory? Read(Func<long, int, byte[]> read, long size, int blockSize, Action<double>? report, CancellationToken cancellationToken)
    {
        var super = new Fields(read(0, blockSize), isBigEndian: true);
        if (super.UInt32(0) != Magic || super.UInt32(12) != blockSize || super.UInt32(20) is 0)
        {
            return null;
        }

        var features = super.UInt32(4) == 4 ? super.UInt32(40) : 0;
        var end = ExtJournal.EndOf(super, size / blockSize);
        long first = super.UInt32(20);
        var history = new ExtHistory(read, blockSize);
        var descriptors = new List<(uint Sequence, long Position, List<ExtJournal.Tag> Tags)>();
        var claimed = new HashSet<long>(); // places that belong to something newer
        for (var position = first; position < end;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = (int)Math.Min(ReadSize / blockSize, end - position);
            byte[] data;
            try
            {
                data = read(position * blockSize, count * blockSize);
            }
            catch (IOException exception) when (exception is not Volumes.SourceLostException)
            {
                position += count;
                continue;
            }

            for (var index = 0; index < count; index++)
            {
                if (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(index * blockSize)) != Magic)
                {
                    continue;
                }

                claimed.Add(position + index);
                var block = new Fields(data.AsSpan(index * blockSize, blockSize).ToArray(), isBigEndian: true);
                if (block.UInt32(4) == 1)
                {
                    descriptors.Add((block.UInt32(8), position + index, [.. ExtJournal.ReadTags(block, features, blockSize)]));
                }
            }

            position += count;
            report?.Invoke((double)position / end);
        }

        var seed = Checksums.Crc32C(0xFFFFFFFF, super.Slice(48, 16));
        foreach (var (sequence, position, tags) in descriptors.OrderByDescending(item => item.Sequence).ThenBy(item => item.Position))
        {
            var place = position;
            foreach (var tag in tags)
            {
                place = place + 1 >= end ? first : place + 1;
                if (claimed.Add(place) && ((features & FeatureChecksum3) == 0 || history.IsWhole(place, sequence, seed, tag.Checksum)))
                {
                    if (!history._versions.TryGetValue(tag.Target, out var versions))
                    {
                        history._versions[tag.Target] = versions = [];
                    }

                    versions.Add(new Version(sequence, place, tag.IsEscaped));
                }
            }
        }

        return history;
    }

    /// <summary>The content of a version; null when it cannot be read.</summary>
    public byte[]? ContentOf(Version version)
    {
        try
        {
            var data = _read(version.Position * _blockSize, _blockSize);
            if (version.IsEscaped)
            {
                BinaryPrimitives.WriteUInt32BigEndian(data, Magic);
            }

            return data;
        }
        catch (IOException exception) when (exception is not Volumes.SourceLostException)
        {
            return null;
        }
    }

    /// <summary>The blocks as they were after a transaction, as far as the journal knows them.</summary>
    public IExtOverlay At(uint sequence) => new View(this, sequence);

    private bool IsWhole(long position, uint sequence, uint seed, uint checksum)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, sequence);
        return ContentOf(new Version(sequence, position, false)) is { } data && Checksums.Crc32C(Checksums.Crc32C(seed, number), data) == checksum;
    }

    private sealed class View(ExtHistory history, uint sequence) : IExtOverlay
    {
        public void Replace(long block, Span<byte> data)
        {
            foreach (var version in history.VersionsOf(block))
            {
                if (version.Sequence <= sequence)
                {
                    history.ContentOf(version)?.AsSpan(0, data.Length).CopyTo(data);
                    return;
                }
            }
        }
    }
}

/// <summary>
/// Deleted files of ext3 and ext4. Linux clears the list of blocks in the inode of a deleted file, so only the journal can help: it may hold the inode and the folder from before.
/// That works for what was deleted last, as long as not much was written since.
/// </summary>
internal static class ExtDeleted
{
    private const uint Root = 2;
    private const int MaximumDepth = 128;
    private const int MaximumFolderBlocks = 65536;

    /// <summary>A file or folder that is gone, as the newest version of its inode from before describes it.</summary>
    private sealed record Candidate(ExtTree.Inode Inode, uint Sequence);

    private sealed record Name(string Text, uint Folder, uint Sequence);

    public static IReadOnlyList<DeletedFile> Find(IBlockSource source, Action<double>? report, CancellationToken cancellationToken)
    {
        var tree = ExtTree.Open(source);
        if (tree.ReadHistory(value => report?.Invoke(value * 0.5), cancellationToken) is not { } history)
        {
            return [];
        }

        var candidates = new Dictionary<uint, Candidate>();
        var folders = new Dictionary<uint, List<uint>>(); // folders with the transactions that changed their inode
        foreach (var (block, first) in tree.InodeBlocks(history.Blocks))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var version in history.VersionsOf(block))
            {
                if (history.ContentOf(version) is not { } content)
                {
                    continue;
                }

                foreach (var inode in tree.ReadInodes(content, first).Where(inode => inode.IsInUse))
                {
                    if (inode.Kind == FileKind.Folder)
                    {
                        if (!folders.TryGetValue(inode.Number, out var sequences))
                        {
                            folders[inode.Number] = sequences = [];
                        }

                        sequences.Add(version.Sequence);
                    }

                    if (inode.Kind is FileKind.File or FileKind.Folder && !candidates.ContainsKey(inode.Number) && tree.IsGone(inode))
                    {
                        candidates[inode.Number] = new Candidate(inode, version.Sequence);
                    }
                }
            }
        }

        report?.Invoke(0.7);
        var names = new Dictionary<uint, Name>();
        foreach (var (folder, sequences) in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var block in BlocksOf(tree, history, folder, sequences))
            {
                foreach (var version in history.VersionsOf(block))
                {
                    if (history.ContentOf(version) is { } content)
                    {
                        Collect(content, folder, version.Sequence);
                    }
                }

                // the block as it is now: older kernels leave the name of a deleted file in the space behind its neighbour
                try
                {
                    Collect(tree.ReadBlocks(block, 1), folder, 0);
                }
                catch (IOException exception) when (exception is not Volumes.SourceLostException)
                {
                }
            }
        }

        void Collect(byte[] content, uint folder, uint sequence)
        {
            foreach (var (inode, text) in ExtTree.ReadNames(content, 0, withRests: true))
            {
                if (!names.TryGetValue(inode, out var known) || known.Sequence < sequence)
                {
                    names[inode] = new Name(text, folder, sequence);
                }
            }
        }

        report?.Invoke(0.85);
        var paths = new Dictionary<uint, string?> { [Root] = "" };
        var views = new Dictionary<uint, ExtTree>();
        var found = new List<DeletedFile>();
        foreach (var (number, candidate) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = names.GetValueOrDefault(number);
            var folder = name is null ? null : PathOf(tree, name.Folder, names, paths, 0);
            if (candidate.Inode.Kind == FileKind.Folder)
            {
                if (name is not null)
                {
                    found.Add(new DeletedFile(name.Text, folder, 0, candidate.Inode.Modified, FileCondition.Deleted, null) { IsFolder = true });
                }

                continue;
            }

            if (!views.TryGetValue(candidate.Sequence, out var view))
            {
                views[candidate.Sequence] = view = tree.At(history.At(candidate.Sequence));
            }

            found.Add(Describe(tree, view, candidate.Inode, name?.Text, folder));
        }

        return found;
    }

    private static DeletedFile Describe(ExtTree now, ExtTree before, ExtTree.Inode inode, string? known, string? folder)
    {
        var name = known ?? DeletedFiles.NameFor(inode.Number, () => before.Open(inode));
        if (inode.Size == 0)
        {
            return new DeletedFile(name, folder, 0, inode.Modified, FileCondition.Deleted, () => new MemoryStream([], writable: false));
        }

        long used = 0, total = 0, place = -1;
        try
        {
            foreach (var (block, count) in before.RunsOf(inode))
            {
                place = place < 0 ? block * before.BlockSize : place;
                total += count;
                used += now.CountUsed(block, count);
            }
        }
        catch (IOException exception) when (exception is not Volumes.SourceLostException)
        {
            used = total = Math.Max(1, total); // the list of blocks itself was overwritten
        }

        var condition = total == 0 && !inode.IsInline ? FileCondition.NameOnly : used == 0 ? FileCondition.Deleted : used >= total ? FileCondition.Overwritten : FileCondition.PartlyOverwritten;
        return new DeletedFile(name, folder, inode.Size, inode.Modified, condition, condition == FileCondition.NameOnly ? null : () => before.Open(inode)) { Start = place };
    }

    /// <summary>The blocks a folder has or had.</summary>
    private static HashSet<long> BlocksOf(ExtTree tree, ExtHistory history, uint folder, List<uint> sequences)
    {
        var blocks = new HashSet<long>();
        foreach (var view in sequences.Distinct().Take(16).Select(sequence => tree.At(history.At(sequence))).Append(tree))
        {
            try
            {
                var inode = view.ReadInode(folder);
                if (inode.Kind != FileKind.Folder)
                {
                    continue;
                }

                foreach (var (block, count) in view.RunsOf(inode))
                {
                    for (var index = 0L; index < count && blocks.Count < MaximumFolderBlocks; index++)
                    {
                        blocks.Add(block + index);
                    }
                }
            }
            catch (IOException exception) when (exception is not Volumes.SourceLostException)
            {
                // another version may be whole
            }
        }

        return blocks;
    }

    private static string? PathOf(ExtTree tree, uint folder, Dictionary<uint, Name> names, Dictionary<uint, string?> paths, int depth)
    {
        if (paths.TryGetValue(folder, out var known))
        {
            return known;
        }

        paths[folder] = null; // a folder that contains itself ends here
        if (depth > MaximumDepth)
        {
            return null;
        }

        // a folder that was not changed lately has its name only where it stands now
        var name = names.GetValueOrDefault(folder) ?? NameOf(tree, folder);
        var parent = name is null ? null : PathOf(tree, name.Folder, names, paths, depth + 1);
        return paths[folder] = parent is null ? null : parent.Length == 0 ? name!.Text : $"{parent}/{name!.Text}";
    }

    private static Name? NameOf(ExtTree tree, uint folder)
    {
        try
        {
            if (tree.ParentOf(folder) is { } parent && tree.Entries(parent).FirstOrDefault(entry => entry.Inode == folder) is { Name.Length: > 0 } entry)
            {
                return new Name(entry.Name, parent, 0);
            }
        }
        catch (IOException exception) when (exception is not Volumes.SourceLostException)
        {
            // the folder stays unknown
        }

        return null;
    }
}
