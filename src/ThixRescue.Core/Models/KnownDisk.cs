using System.Text.Json.Serialization;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Models;

public enum PartitionStyle
{
    None = 0,
    Mbr = 1,
    Gpt = 2,
}

/// <summary>A partition of a disk in bytes; <see cref="TypeId"/> is the type byte of an MBR entry ("0x83") or the type GUID of a GPT entry (lower case).</summary>
public sealed record PartitionInfo(int Index, long Start, long Length, string TypeId, string Name = "")
{
    [JsonIgnore]
    public long End => Start + Length;
}

/// <summary>
/// The partition table of a disk. <see cref="ClaimedSize"/> is the size of the disk the table was written for (bytes): larger than the disk itself on the
/// first member of a striped array without metadata of its own.
/// </summary>
public sealed record PartitionTable
{
    public PartitionStyle Style { get; init; }

    /// <summary>The sector size the table counts in (a USB dock may show another one than the disk had inside its computer).</summary>
    public int SectorSize { get; init; } = 512;

    public string DiskGuid { get; init; } = "";

    public long ClaimedSize { get; init; }

    /// <summary>The primary GPT is gone, the copy at the end of the disk was read.</summary>
    public bool IsFromBackup { get; init; }

    public IReadOnlyList<PartitionInfo> Partitions { get; init; } = [];
}

public enum ContentKind
{
    Unknown = 0,
    Ntfs = 1,
    Fat = 2,
    ExFat = 3,
    Ext = 4,
    Xfs = 5,
    Btrfs = 6,
    HfsPlus = 7,
    Apfs = 8,
    ReFs = 9,
    BitLocker = 10,
    Luks = 11,
    Swap = 12,

    /// <summary>A pool; its disks are members, so it never begins a disk by itself.</summary>
    Zfs = 13,
}

/// <summary>A file system (or an encrypted container) that begins at <see cref="Start"/>; <see cref="Size"/> is what it says of itself.</summary>
public sealed record ContentInfo(ContentKind Kind, long Start, long Size, string Label = "", string Uuid = "");

public enum TraceKind
{
    /// <summary>Blocks of a file system that carry its UUID lie on the disk, whatever its beginning says.</summary>
    FileSystemUuid = 0,

    /// <summary>The copy of a GPT that belongs to a larger disk: this disk is the end of an array.</summary>
    BackupGpt = 1,
}

/// <summary>A trace of what a disk once belonged to, found without any RAID metadata.</summary>
public sealed record Trace(TraceKind Kind, string Value, int Hits, long ClaimedSize = 0);

/// <summary>
/// A disk ThixRescue has examined. It stays known after it is unplugged: with its metadata and its fingerprint it takes part in finding the arrays, so the
/// disks may come one after the other.
/// </summary>
public sealed record KnownDisk
{
    /// <summary>The value of <see cref="ManualArray"/> for a disk the person says belongs to no array.</summary>
    public const string NoArray = "-";

    public Guid Id { get; init; }

    public string Model { get; init; } = "";

    public string Serial { get; init; } = "";

    public long Size { get; init; }

    public int SectorSize { get; init; } = 512;

    public DiskBus Bus { get; init; }

    /// <summary>The disk has no moving parts; null when it did not tell (and in older records).</summary>
    public bool? IsSolidState { get; init; }

    /// <summary>The path of an image file; empty for a real disk.</summary>
    public string ImagePath { get; init; } = "";

    public DateTimeOffset FirstSeen { get; init; }

    public DateTimeOffset Examined { get; init; }

    public HealthReport Health { get; init; } = new();

    /// <summary>When the disk told its <see cref="Health"/>; null in older records: when it was examined.</summary>
    public DateTimeOffset? HealthRead { get; init; }

    [JsonIgnore]
    public SmartReading Smart => new(Health, HealthRead ?? Examined);

    public PartitionTable Table { get; init; } = new();

    public IReadOnlyList<ContentInfo> Contents { get; init; } = [];

    public IReadOnlyList<Membership> Memberships { get; init; } = [];

    public IReadOnlyList<Trace> Traces { get; init; } = [];

    /// <summary>Samples that could not be read: the disk has defects.</summary>
    public int UnreadableSamples { get; init; }

    /// <summary>The array the person put the disk into (its letter), <see cref="NoArray"/> for none, null: ThixRescue decides.</summary>
    public string? ManualArray { get; init; }

    /// <summary>The place the person gave it, counted from 0.</summary>
    public int? ManualPlace { get; init; }

    /// <summary>The hashes of the samples (stored beside the record, not in its JSON).</summary>
    [JsonIgnore]
    public Fingerprint Fingerprint { get; init; } = Fingerprint.Empty;

    /// <summary>The verdict a person sees: SMART, and what reading showed.</summary>
    [JsonIgnore]
    public DiskHealth Verdict => UnreadableSamples > 2 ? DiskHealth.Bad
        : UnreadableSamples > 0 && Health.Verdict != DiskHealth.Bad ? DiskHealth.Watch : Health.Verdict;
}

/// <summary>How sure a place in an array is.</summary>
public enum Certainty
{
    /// <summary>It fits (the size, the claims of a partition table), nothing more.</summary>
    Guess = 0,

    /// <summary>The contents fit together: parity, equal blocks, the same file system.</summary>
    Likely = 1,

    /// <summary>The metadata on the disk says so.</summary>
    Sure = 2,
}

/// <summary>What the place of a disk in an array rests on.</summary>
public enum EvidenceKind
{
    Metadata = 0,

    /// <summary>The XOR of the members is zero at the sampled places.</summary>
    Parity = 1,

    /// <summary>The disks are equal at the sampled places.</summary>
    Mirror = 2,

    /// <summary>The disks carry the blocks or the partition table of one file system or disk.</summary>
    Traces = 3,

    /// <summary>Only the sizes fit.</summary>
    Size = 4,

    /// <summary>The person said so.</summary>
    Manual = 5,
}

/// <summary>A disk in an array.</summary>
public sealed record ArrayMember
{
    public required Guid DiskId { get; init; }

    /// <summary>The place, counted from 0; -1: not known (or a spare).</summary>
    public int Place { get; init; } = -1;

    public MemberRole Role { get; init; } = MemberRole.Active;

    public Certainty Certainty { get; init; }

    public EvidenceKind Evidence { get; init; }

    /// <summary>The array went on without this disk: its data is older than that of the others.</summary>
    public bool IsOutdated { get; init; }
}

/// <summary>A part of an array that has several (the volumes of Intel RST, the md arrays of a Synology Hybrid RAID, the system partitions of a NAS).</summary>
public sealed record ArrayPart(MetadataKind Kind, string Name, RaidLevel Level, int Places, int Found, int ChunkSize, ParityLayout Layout, long Size, string Format);

/// <summary>Disks that belong together, as found from everything the known disks tell.</summary>
public sealed record FoundArray
{
    /// <summary>A, B, C … – stays the same while the array is known (it is printed on labels).</summary>
    public string Letter { get; init; } = "";

    /// <summary>What identifies the array over time: the id of its metadata, or empty when it was found by its contents.</summary>
    public string Key { get; init; } = "";

    public string Name { get; init; } = "";

    /// <summary>Who wrote the metadata; <see cref="MetadataKind.Unknown"/> when the contents alone tell.</summary>
    public MetadataKind Kind { get; init; }

    public RaidLevel Level { get; init; }

    /// <summary>How many disks it is made of; 0: not known.</summary>
    public int Places { get; init; }

    public int ChunkSize { get; init; }

    public ParityLayout Layout { get; init; }

    /// <summary>The usable size (bytes); 0: not known.</summary>
    public long Size { get; init; }

    public string Format { get; init; } = "";

    public Certainty Certainty { get; init; }

    public EvidenceKind Evidence { get; init; }

    /// <summary>At how many of <see cref="Windows"/> sampled places the contents fit (0/0 when the metadata tells).</summary>
    public int Hits { get; init; }

    public int Windows { get; init; }

    /// <summary>At least one disk is missing although <see cref="Places"/> does not say which.</summary>
    public bool IsIncomplete { get; init; }

    public IReadOnlyList<ArrayMember> Members { get; init; } = [];

    /// <summary>The other parts on the same disks; empty for an ordinary array.</summary>
    public IReadOnlyList<ArrayPart> Parts { get; init; } = [];

    [JsonIgnore]
    public int Active => Members.Count(member => member.Role == MemberRole.Active);

    [JsonIgnore]
    public int Outdated => Members.Count(member => member is { Role: MemberRole.Active, IsOutdated: true });

    /// <summary>The disks that are known to be missing.</summary>
    [JsonIgnore]
    public int Missing => Places > 0 ? Math.Max(0, Places - Active) : IsIncomplete ? 1 : 0;

    /// <summary>How many disks the level can do without (0 for a level that is not known).</summary>
    [JsonIgnore]
    public int Tolerance => Level switch
    {
        RaidLevel.Raid1 => Math.Max(1, Places - 1),
        RaidLevel.Raid1E or RaidLevel.Raid4 or RaidLevel.Raid5 or RaidLevel.Raid10 or RaidLevel.Raid50 or RaidLevel.RaidZ1 or RaidLevel.Unraid => 1,
        RaidLevel.Raid6 or RaidLevel.Raid60 or RaidLevel.RaidZ2 => 2,
        RaidLevel.RaidZ3 => 3,
        _ => 0,
    };
}
