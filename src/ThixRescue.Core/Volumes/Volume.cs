using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Volumes;

/// <summary>Something with files – or a part that has none: a partition, a logical volume, a whole array or disk.</summary>
public sealed class Volume
{
    private readonly object _gate = new();
    private IFileTree? _tree;

    /// <summary>The name of the partition or logical volume; empty when it has none.</summary>
    public string Name { get; init; } = "";

    /// <summary>What it lies on: the volume group, the array, the disk.</summary>
    public string Location { get; init; } = "";

    /// <summary>The number of the partition, 0 for none.</summary>
    public int Partition { get; init; }

    public ContentKind Kind { get; init; }

    /// <summary>The name the file system gives itself.</summary>
    public string Label { get; init; } = "";

    public long Size { get; init; }

    public OpenProblem Problem { get; init; }

    /// <summary>The kind of what cannot be opened ("ZFS", "tier-thin-pool"), or empty.</summary>
    public string Detail { get; init; } = "";

    /// <summary>The disk is missing; it is computed from the others (Unraid).</summary>
    public bool IsComputed { get; init; }

    public bool HasFiles => Problem == OpenProblem.None && (Devices.Count > 0 || _tree is not null) && FileTrees.CanOpen(Kind);

    /// <summary>Where it is read from: one source, or the devices of a Btrfs.</summary>
    internal IReadOnlyList<IBlockSource> Devices { get; init; } = [];

    /// <summary>The files; opened when they are asked for the first time.</summary>
    /// <exception cref="IOException">The file system cannot be read.</exception>
    public IFileTree Files
    {
        get
        {
            lock (_gate)
            {
                return _tree ??= !HasFiles ? throw new IOException("The volume has no files.")
                    : Kind == ContentKind.Btrfs ? BtrfsTree.Open(Devices) : FileTrees.Open(Kind, Devices[0]);
            }
        }
    }

    /// <summary>The snapshots: files that come from nowhere.</summary>
    internal Volume WithFiles(IFileTree tree)
    {
        _tree = tree;
        return this;
    }

    internal void Close()
    {
        lock (_gate)
        {
            _tree?.Dispose();
            _tree = null;
        }
    }
}
