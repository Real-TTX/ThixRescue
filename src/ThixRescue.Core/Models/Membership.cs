namespace ThixRescue.Core.Models;

/// <summary>Who wrote the metadata that says where a disk belongs.</summary>
public enum MetadataKind
{
    Unknown = 0,

    /// <summary>Linux md (mdadm): Synology, QNAP, Asustor and most other NAS.</summary>
    LinuxRaid = 1,

    /// <summary>A physical volume of LVM2: the volume group is the array.</summary>
    Lvm = 2,

    /// <summary>SNIA DDF: LSI / Dell PERC and others.</summary>
    Ddf = 3,

    /// <summary>Intel RST / Matrix Storage (IMSM).</summary>
    IntelRst = 4,

    /// <summary>A ZFS pool (TrueNAS): the top-level vdev of the disk is the array.</summary>
    Zfs = 5,

    /// <summary>A Btrfs file system over several devices.</summary>
    Btrfs = 6,

    /// <summary>A pool of Windows Storage Spaces.</summary>
    StorageSpaces = 7,

    /// <summary>A disk group of Windows dynamic disks (LDM).</summary>
    DynamicDisk = 8,

    /// <summary>A Fusion Drive of Apple: a container of APFS over a fast and a slow disk.</summary>
    AppleFusion = 9,

    Adaptec = 20,
    Highpoint = 21,
    JMicron = 22,
    LsiMegaRaid = 23,
    Nvidia = 24,
    Promise = 25,
    SiliconImage = 26,
    Via = 27,
}

/// <summary>How an array keeps its data. <see cref="Pool"/>: the members are known, the layout is decided further up (LVM, Storage Spaces, dynamic disks).</summary>
public enum RaidLevel
{
    Unknown = 0,
    Linear = 1,
    Raid0 = 2,
    Raid1 = 3,
    Raid1E = 4,
    Raid4 = 5,
    Raid5 = 6,
    Raid6 = 7,
    Raid10 = 8,
    Raid50 = 9,
    Raid60 = 10,
    RaidZ1 = 11,
    RaidZ2 = 12,
    RaidZ3 = 13,
    Pool = 14,

    /// <summary>Unraid: every data disk has its own file system, the parity disk is the XOR of them.</summary>
    Unraid = 15,
}

/// <summary>How the parity wanders over the members.</summary>
public enum ParityLayout
{
    Unknown = 0,
    LeftAsymmetric = 1,
    RightAsymmetric = 2,
    LeftSymmetric = 3,
    RightSymmetric = 4,
    ParityFirst = 5,
    ParityLast = 6,
}

/// <summary>What a disk is in its array.</summary>
public enum MemberRole
{
    Unknown = 0,
    Active = 1,
    Spare = 2,

    /// <summary>The metadata itself calls the disk failed or removed.</summary>
    Failed = 3,

    /// <summary>A journal or cache device.</summary>
    Journal = 4,
}

/// <summary>
/// What the metadata on one disk (or on one of its partitions) says: the array, its build and the place of this disk. A disk may carry several (an md
/// member per partition of a NAS disk, two volumes of Intel RST). Plain data, no texts: the app words it.
/// </summary>
public sealed record Membership
{
    public required MetadataKind Kind { get; init; }

    /// <summary>The same text on every member and on no other array: the UUID or GUID of the array, else a key made of what identifies it (lower case).</summary>
    public required string ArrayId { get; init; }

    /// <summary>The name the array has in its metadata ("DiskStation:2", "vg1", "tank", "Volume1"), or empty.</summary>
    public string ArrayName { get; init; } = "";

    public RaidLevel Level { get; init; }

    public ParityLayout Layout { get; init; }

    /// <summary>
    /// The layout as Linux md numbers it, which tells more than <see cref="Layout"/>: for RAID 5 and 6 the algorithm (0–5; 8–10 and 16–20 are RAID 6 with
    /// Q at another place), for RAID 10 the copies (low byte: near, next byte: far, bit 16: the far copies are offset copies). DDF, Intel and the old
    /// controllers are translated to it. -1: not known, or the level has none.
    /// </summary>
    public int MdLayout { get; init; } = -1;

    /// <summary>How many disks the array is made of (without spares); 0: not known.</summary>
    public int Places { get; init; }

    /// <summary>The place of this disk, counted from 0; -1: none (a spare) or not known.</summary>
    public int Place { get; init; } = -1;

    public MemberRole Role { get; init; } = MemberRole.Active;

    /// <summary>The array was being converted (more disks, another level): its data lies partly in the old, partly in the new way.</summary>
    public bool IsReshaping { get; init; }

    /// <summary>Bytes of one chunk (stripe unit); 0: none or not known.</summary>
    public int ChunkSize { get; init; }

    /// <summary>A counter that grows with every change of the array: a member with a smaller one than the others is outdated. 0: the format has none.</summary>
    public long Events { get; init; }

    public DateTimeOffset? Updated { get; init; }

    /// <summary>The UUID or serial of this member inside the array, or empty.</summary>
    public string MemberId { get; init; } = "";

    /// <summary>The ids of all members the metadata names (as <see cref="MemberId"/>, in the order of the places when they are known), or empty.</summary>
    public IReadOnlyList<string> MemberIds { get; init; } = [];

    /// <summary>Where the area begins that carries the metadata: 0 for the whole disk, else the start of the partition (bytes).</summary>
    public long AreaStart { get; init; }

    public long AreaLength { get; init; }

    /// <summary>Where the data of the array begins on the disk (bytes from the start of the disk).</summary>
    public long DataStart { get; init; }

    /// <summary>The bytes of this member that hold data of the array; 0: not known.</summary>
    public long DataLength { get; init; }

    /// <summary>The usable size of the whole array (bytes); 0: not known.</summary>
    public long ArraySize { get; init; }

    /// <summary>It lies in a partition that is in no table any more; the search for lost partitions has found it.</summary>
    public bool IsLost { get; init; }

    /// <summary>The format and its version as experts know it ("md 1.2", "DDF 2.0", "IMSM 1.3.00").</summary>
    public string Format { get; init; } = "";
}
