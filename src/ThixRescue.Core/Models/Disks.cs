namespace ThixRescue.Core.Models;

/// <summary>How a disk is connected (Windows: STORAGE_BUS_TYPE, macOS: the BusProtocol of diskutil).</summary>
public enum DiskBus
{
    Unknown = 0,
    Usb = 1,
    SdCard = 2,
    Sata = 3,
    Nvme = 4,
    Thunderbolt = 5,
    FireWire = 6,
    Virtual = 7,
    Other = 8,
    Sas = 9,

    /// <summary>A volume of a RAID controller, not a single disk.</summary>
    Raid = 10,

    /// <summary>An image file opened like a disk.</summary>
    File = 11,
}

/// <summary>A mounted volume of a disk: its drive letter or mount point, its name and file system.</summary>
public sealed record DiskVolume(string MountPoint, string Label, string FileSystem, long Size);

/// <summary>
/// A disk that is connected right now, as the system describes it (no rights needed). <see cref="Id"/> is the device of the system
/// (<c>\\.\PhysicalDrive3</c>, <c>/dev/disk4</c>) or the path of an image file. It changes from one day to the next; a disk is known again by its
/// serial number and its content (<see cref="KnownDisk"/>).
/// </summary>
public sealed record DiskDevice
{
    public string Id { get; init; } = "";

    /// <summary>The number of the system (PhysicalDrive3 → 3, disk4 → 4); -1 for an image file.</summary>
    public int Number { get; init; } = -1;

    /// <summary>Vendor and model ("WDC WD40EFRX-68N32N0").</summary>
    public string Model { get; init; } = "";

    /// <summary>The serial number as it is printed on the disk; empty when the system does not know it (some USB docks).</summary>
    public string Serial { get; init; } = "";

    public long Size { get; init; }

    public int SectorSize { get; init; } = 512;

    public DiskBus Bus { get; init; }

    public bool IsRemovable { get; init; }

    /// <summary>Holds the running system.</summary>
    public bool IsSystem { get; init; }

    public IReadOnlyList<DiskVolume> Volumes { get; init; } = [];

    public bool IsFile => Bus == DiskBus.File;

    /// <summary>"E:, F:" or "/Volumes/BOOT".</summary>
    public string MountPoints => string.Join(", ", Volumes.Where(volume => volume.MountPoint.Length > 0).Select(volume => volume.MountPoint));
}

/// <summary>What SMART says of a disk, as a verdict.</summary>
public enum DiskHealth
{
    /// <summary>The disk (or its USB dock) does not tell.</summary>
    Unknown = 0,
    Good = 1,

    /// <summary>First signs: a few sectors moved or waiting.</summary>
    Watch = 2,

    /// <summary>Many unreadable sectors, or the disk itself expects to fail: make an image first.</summary>
    Bad = 3,
}

/// <summary>The SMART values that matter for a rescue; null: the disk does not tell the value.</summary>
public sealed record HealthReport
{
    public DiskHealth Verdict { get; init; }

    public long? PowerOnHours { get; init; }

    public int? Temperature { get; init; }

    /// <summary>Sectors the disk replaced by spare ones.</summary>
    public long? ReallocatedSectors { get; init; }

    /// <summary>Sectors that could not be read and wait for a decision.</summary>
    public long? PendingSectors { get; init; }

    public long? UncorrectableSectors { get; init; }

    /// <summary>The used part of an SSD's life in percent.</summary>
    public int? WearPercent { get; init; }

    /// <summary>The disk itself predicts its failure.</summary>
    public bool PredictsFailure { get; init; }

    /// <summary>The verdict from the values: what the disk predicts, then the counted sectors.</summary>
    public HealthReport Judge()
    {
        var waiting = (PendingSectors ?? 0) + (UncorrectableSectors ?? 0);
        var moved = ReallocatedSectors ?? 0;
        var isSilent = PendingSectors is null && UncorrectableSectors is null && ReallocatedSectors is null && WearPercent is null && PowerOnHours is null;
        var verdict = PredictsFailure || waiting >= 50 || moved >= 500 ? DiskHealth.Bad
            : waiting > 0 || moved > 0 || WearPercent >= 90 ? DiskHealth.Watch
            : isSilent ? DiskHealth.Unknown : DiskHealth.Good;
        return this with { Verdict = verdict };
    }
}
