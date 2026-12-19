namespace ThixRescue.Core.Models;

/// <summary>Files that were saved: kept for the report, with numbers only and no names of files.</summary>
public sealed record RescueRun
{
    public DateTimeOffset Finished { get; init; }

    /// <summary>The disks they came from.</summary>
    public IReadOnlyList<Guid> DiskIds { get; init; } = [];

    /// <summary>The volume ("Fotoarchiv").</summary>
    public string Volume { get; init; } = "";

    public ContentKind Kind { get; init; }

    public string Target { get; init; } = "";

    /// <summary>The volume was saved as an image, not file by file.</summary>
    public bool IsImage { get; init; }

    public long Saved { get; init; }

    public long AlreadyThere { get; init; }

    /// <summary>Saved with zeros where nothing could be read.</summary>
    public long Damaged { get; init; }

    /// <summary>Deleted files that should be checked.</summary>
    public long Doubtful { get; init; }

    public long Failed { get; init; }

    public long Bytes { get; init; }

    /// <summary>Ended early, by the person or by an obstacle.</summary>
    public bool IsStopped { get; init; }
}
