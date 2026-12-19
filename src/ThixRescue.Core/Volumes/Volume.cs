using ThixRescue.Core.Encryption;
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

    /// <summary>In no partition table: the search found it (<see cref="Business.SearchService"/>).</summary>
    public bool IsLost { get; init; }

    /// <summary>No volume of a disk, but what a deep search has found.</summary>
    public bool IsFound { get; init; }

    /// <summary>Where it was found; null for a whole disk or array.</summary>
    public Volume? FoundIn { get; init; }

    /// <summary>The beginning is damaged, the search found it by a copy of it.</summary>
    public bool IsFromCopy { get; init; }

    /// <summary>Where a found partition begins on its disk or array (bytes).</summary>
    public long Start { get; init; }

    /// <summary>How long a found partition is cannot be told: it goes as far as there is room.</summary>
    public bool IsSizeGuessed { get; init; }

    /// <summary>What a found partition lies on.</summary>
    internal PartitionContainer? Container { get; init; }

    /// <summary>The deleted files that were found, wherever they were; null before the search. Of a deep search all its files.</summary>
    public IReadOnlyList<FileEntry>? DeletedFiles
    {
        get
        {
            lock (_gate)
            {
                return IsFound ? (Opener!() as Search.FoundTree)?.All : (_tree as CombinedTree)?.All;
            }
        }
    }

    public bool HasFiles => Problem == OpenProblem.None && (Opener is not null || (Devices.Count > 0 || _tree is not null) && FileTrees.CanOpen(Kind));

    /// <summary>Where it is read from: one source, or the devices of a Btrfs.</summary>
    internal IReadOnlyList<IBlockSource> Devices { get; init; } = [];

    /// <summary>The disks of a virtual machine this volume lies on; for a pool all disks in it. Empty for a volume of real disks.</summary>
    public IReadOnlyList<VirtualDisk> Disks { get; internal set; } = [];

    /// <summary>It was encrypted, and reads as if it had never been.</summary>
    public bool IsDecrypted { get; internal set; }

    /// <summary>It was opened with a key of the person (not one that lay open on the disk).</summary>
    internal bool IsFromKey { get; set; }

    /// <summary>The encryption that keeps it closed; null when there is none, or its description is damaged.</summary>
    internal VolumeLock? Lock { get; init; }

    /// <summary>What opens it; empty when it is not encrypted.</summary>
    public IReadOnlyList<LockKey> Keys => Lock?.Keys ?? [];

    /// <summary>"AES-XTS 256", empty when it is not encrypted.</summary>
    public string Cipher => Lock?.Cipher ?? "";

    /// <summary>Opens the files where a single source is not enough (a pool, one volume of several in a container); null: by <see cref="Kind"/>.</summary>
    internal Func<IFileTree>? Opener { get; init; }

    /// <summary>The files; opened when they are asked for the first time.</summary>
    /// <exception cref="IOException">The file system cannot be read.</exception>
    public IFileTree Files
    {
        get
        {
            lock (_gate)
            {
                return _tree ??= !HasFiles ? throw new IOException("The volume has no files.")
                    : Opener is not null ? Opener() : Kind == ContentKind.Btrfs ? BtrfsTree.Open(Devices) : FileTrees.Open(Kind, Devices[0]);
            }
        }
    }

    /// <summary>The files without the deleted ones.</summary>
    internal IFileTree Present => Files is CombinedTree combined ? combined.Present : Files;

    /// <summary>From now on the deleted files stand among the others.</summary>
    internal void ShowDeleted(IReadOnlyList<DeletedFile> deleted)
    {
        var tree = new CombinedTree(Present, deleted);
        lock (_gate)
        {
            _tree = tree;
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
