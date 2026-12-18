using System.Text.Json.Serialization;

namespace ThixRescue.Core.Models;

public enum ImageState
{
    /// <summary>Stopped by the person or by an obstacle (<see cref="DiskImage.Obstacle"/>): it can go on.</summary>
    Paused = 0,

    /// <summary>Everything that can be read is in it; <see cref="DiskImage.BadBytes"/> are not.</summary>
    Complete = 1,
}

/// <summary>Why an image stopped by itself.</summary>
public enum ImageObstacle
{
    None = 0,

    /// <summary>The disk was unplugged or does not answer any more.</summary>
    DiskGone = 1,

    /// <summary>No space left where the image is.</summary>
    TargetFull = 2,

    /// <summary>The image could not be written for another reason.</summary>
    TargetFailed = 3,
}

/// <summary>An image ThixRescue makes or made of a disk. What exactly is in it stands in the map beside the file; this is the summary for the list.</summary>
public sealed record DiskImage
{
    public Guid Id { get; init; }

    /// <summary>The raw image.</summary>
    public string Path { get; init; } = "";

    /// <summary>The known disk it was made of; empty when the disk was never examined.</summary>
    public Guid DiskId { get; init; }

    public string Model { get; init; } = "";

    public string Serial { get; init; } = "";

    public long Size { get; init; }

    public int SectorSize { get; init; } = 512;

    public ImageState State { get; init; }

    public ImageObstacle Obstacle { get; init; }

    public long DoneBytes { get; init; }

    public long BadBytes { get; init; }

    /// <summary>How often the unreadable sectors are read once more.</summary>
    public int Retries { get; init; }

    public DateTimeOffset Created { get; init; }

    public DateTimeOffset Updated { get; init; }

    [JsonIgnore]
    public double Fraction => Size == 0 ? 0 : (double)(DoneBytes + BadBytes) / Size;

    [JsonIgnore]
    public bool IsThere => ExistsForTests?.Invoke(Path) ?? File.Exists(Path);

    /// <summary>The snapshots and tests: which image files are there.</summary>
    internal static Func<string, bool>? ExistsForTests { get; set; }
}

/// <summary>What the form "Neues Image" asks for.</summary>
public sealed record ImageRequest(DiskDevice Disk, string Path, int Retries = 1);
