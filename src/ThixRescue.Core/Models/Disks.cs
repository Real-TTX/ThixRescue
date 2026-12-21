using System.Text.Json.Serialization;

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

/// <summary>The address a controller gives a disk (SCSI_ADDRESS of Windows). USB docks and NVMe SSDs are a controller of their own each.</summary>
public sealed record DiskPort(int Controller, int Path, int Target, int Lun);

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

    /// <summary>The disk has no moving parts; null when it does not tell.</summary>
    public bool? IsSolidState { get; init; }

    /// <summary>
    /// Windows keeps the disk offline and read-only ("Sicher anschließen", or Windows Server with SAS disks). Nothing stands on the disk about that; <see cref="Business.GuardService"/> changes it.
    /// </summary>
    public bool IsHeldBack { get; init; }

    /// <summary>Where the disk hangs; null when the system does not tell (macOS).</summary>
    public DiskPort? Port { get; init; }

    /// <summary>
    /// The slot as the controller counts it: the port of a SATA controller, the place at a SAS or RAID controller. The case may be labelled differently. Null where the number says nothing (USB, NVMe).
    /// </summary>
    public string? Slot => Port is not { } port || Bus is not (DiskBus.Sata or DiskBus.Sas or DiskBus.Raid or DiskBus.Other) ? null
        : (Bus == DiskBus.Sata && port.Target == 0 ? $"{port.Path}" : port.Path == 0 ? $"{port.Target}" : $"{port.Path}.{port.Target}") + (port.Lun == 0 ? "" : $"/{port.Lun}");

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

/// <summary>What SMART says of a disk: the values that matter for a rescue (null: the disk does not tell the value), and everything else it tells in <see cref="Values"/>.</summary>
public sealed record HealthReport
{
    /// <summary>From here on sectors that cannot be read are many: the disk is failing.</summary>
    internal const int ManyWaiting = 50;

    /// <summary>From here on sectors that were replaced are many.</summary>
    internal const int ManyMoved = 500;

    /// <summary>An SSD that has used up this much of its life.</summary>
    internal const int WornPercent = 90;

    /// <summary>The warnings of an NVMe disk that announce its end: spare used up, unreliable, read only, backup failed – not the temperature.</summary>
    internal const int FailureWarnings = 0b0001_1101;

    public DiskHealth Verdict { get; init; }

    public SmartSource Source { get; init; }

    /// <summary>Everything the disk tells, in its own order; the properties below are picked from it.</summary>
    public IReadOnlyList<SmartValue> Values { get; init; } = [];

    /// <summary>The disk told nothing at all.</summary>
    [JsonIgnore]
    public bool IsSilent => Source == SmartSource.None && Verdict == DiskHealth.Unknown && Values.Count == 0;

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

    /// <summary>The limits of the maker never change: an answer without them takes those of an earlier one.</summary>
    public HealthReport WithLimitsOf(HealthReport before)
    {
        if (Source != SmartSource.Ata || before.Source != SmartSource.Ata || Values.Any(value => value.Threshold is not null))
        {
            return this;
        }

        var limits = before.Values.ToDictionary(value => value.Id, value => value.Threshold);
        return (this with { Values = [.. Values.Select(value => value with { Threshold = limits.GetValueOrDefault(value.Id) })] }).Judge();
    }

    /// <summary>The verdict from the values: what the disk predicts, also by a value that has reached its limit, then the counted sectors.</summary>
    public HealthReport Judge()
    {
        var isFailing = PredictsFailure || Values.Any(value => value is { HasReachedLimit: true, IsPrefailure: true });
        var waiting = (PendingSectors ?? 0) + (UncorrectableSectors ?? 0);
        var moved = ReallocatedSectors ?? 0;
        var isUnknown = PendingSectors is null && UncorrectableSectors is null && ReallocatedSectors is null && WearPercent is null && PowerOnHours is null;
        var verdict = isFailing || waiting >= ManyWaiting || moved >= ManyMoved ? DiskHealth.Bad
            : waiting > 0 || moved > 0 || WearPercent >= WornPercent ? DiskHealth.Watch
            : isUnknown ? DiskHealth.Unknown : DiskHealth.Good;
        return this with { Verdict = verdict, PredictsFailure = isFailing };
    }
}
