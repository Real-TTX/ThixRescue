using System.Text.Json.Serialization;

namespace ThixRescue.Core.Models;

/// <summary>
/// How an array is put together: found without metadata or entered by hand. The order of <see cref="Disks"/> is that of the places; null is a missing disk.
/// </summary>
public sealed record ArrayBuild
{
    public RaidLevel Level { get; init; }

    /// <summary>The arrangement as Linux md numbers it (<see cref="Membership.MdLayout"/>); -1: the level has none.</summary>
    public int MdLayout { get; init; } = -1;

    public int ChunkSize { get; init; }

    /// <summary>RAID 50 and 60: how many arrays are striped.</summary>
    public int Groups { get; init; } = 1;

    /// <summary>Where the data begins on every disk (bytes).</summary>
    public long DataStart { get; init; }

    /// <summary>The bytes of every disk that hold data; 0: to the end of the smallest disk.</summary>
    public long DataLength { get; init; }

    public IReadOnlyList<Guid?> Disks { get; init; } = [];

    [JsonIgnore]
    public int Places => Disks.Count;

    [JsonIgnore]
    public int Missing => Disks.Count(disk => disk is null);

    public bool IsSameAs(ArrayBuild? other) => other is not null && (Level, MdLayout, ChunkSize, Groups, DataStart, DataLength) == (other.Level, other.MdLayout, other.ChunkSize, other.Groups, other.DataStart, other.DataLength)
        && Disks.SequenceEqual(other.Disks);
}

/// <summary>Why an array or volume cannot be opened.</summary>
public enum OpenProblem
{
    None = 0,

    /// <summary>More disks are missing than the level can do without.</summary>
    TooManyMissing = 1,

    /// <summary>Order, chunk size or rotation are not known: they have to be searched first.</summary>
    UnknownBuild = 2,

    /// <summary>A kind ThixRescue knows but cannot read yet (Storage Spaces, dynamic disks, special kinds of LVM volumes, dRAID).</summary>
    Unsupported = 3,

    /// <summary>The array was being converted to another level or number of disks: a part lies in the old, a part in the new way.</summary>
    Reshaping = 4,

    /// <summary>There is nothing ThixRescue knows on it (or it is encrypted).</summary>
    NoFiles = 5,

    /// <summary>The files are there, but encrypted.</summary>
    Encrypted = 6,

    /// <summary>It is known, but its structures are too damaged.</summary>
    Damaged = 7,
}

/// <summary>An array that was put together, or why it was not.</summary>
public sealed record OpenedArray
{
    public MetadataKind Kind { get; init; }

    public string Name { get; init; } = "";

    public RaidLevel Level { get; init; }

    public int Places { get; init; }

    /// <summary>The places that are computed from the others.</summary>
    public IReadOnlyList<int> Missing { get; init; } = [];

    /// <summary>The places whose disk was left behind by the array and had to be used all the same.</summary>
    public IReadOnlyList<int> Outdated { get; init; } = [];

    /// <summary>What is missing is only the log of a pool: the last seconds before a crash, no files.</summary>
    public bool IsLog { get; init; }

    public OpenProblem Problem { get; init; }
}
