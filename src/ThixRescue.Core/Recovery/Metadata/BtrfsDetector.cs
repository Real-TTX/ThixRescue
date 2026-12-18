using System.Security.Cryptography;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// Btrfs over several devices: a superblock of 4 KiB at 64 KiB of every device, with copies at 64 MiB and 256 GiB. How the data is spread is written chunk
/// by chunk in a tree (<see cref="BtrfsChunkTree"/>) that not every device holds. A file system on a single device is no array and not reported.
/// </summary>
internal static class BtrfsDetector
{
    private const int SuperblockSize = 4096;

    /// <summary>The checksum covers what follows it.</summary>
    private const int ChecksumLength = 32;

    private const ushort ChecksumCrc32C = 0;
    private const ushort ChecksumSha256 = 2;

    private static ReadOnlySpan<byte> Signature => "_BHRfS_M"u8;

    public static IEnumerable<Membership> Detect(MetadataArea area)
    {
        foreach (var offset in new[] { 64L * 1024, 64L * 1024 * 1024, 256L * 1024 * 1024 * 1024 })
        {
            if (Read(area, offset) is { } superblock)
            {
                return superblock.UInt64(0x88) > 1 ? [Describe(area, superblock)] : [];
            }
        }

        return [];
    }

    private static Fields? Read(MetadataArea area, long offset)
    {
        var superblock = area.ReadFields(offset, SuperblockSize);
        return superblock.Slice(0x40, 8).SequenceEqual(Signature) && superblock.UInt64(0x30) == (ulong)offset && IsChecksumRight(superblock) ? superblock : null;
    }

    /// <summary>CRC-32C is the default. xxHash and BLAKE2 do not come with .NET: there the signature and the stored position have to do.</summary>
    private static bool IsChecksumRight(Fields superblock)
    {
        var content = superblock.Bytes[ChecksumLength..];
        return superblock.UInt16(0xC4) switch
        {
            ChecksumCrc32C => Checksums.Crc32C(content) == superblock.UInt32(0),
            ChecksumSha256 => SHA256.HashData(content).AsSpan().SequenceEqual(superblock.Slice(0, ChecksumLength)),
            _ => true,
        };
    }

    private static Membership Describe(MetadataArea area, Fields superblock)
    {
        var places = (int)Math.Min(superblock.UInt64(0x88), 1024);
        var device = superblock.UInt64(0xC9);
        var tree = BtrfsChunkTree.Read(area, superblock);

        // numbers of devices are never used again: with the whole list at hand the place is the rank in it
        var devices = tree.Devices.Order().ToList();
        var isWholeList = devices.Count == places && devices.Contains(device);
        var place = isWholeList ? devices.IndexOf(device) : device >= 1 && device <= (ulong)places ? (int)device - 1 : -1;
        var level = LevelOf(tree.DataProfiles);
        return new Membership
        {
            Kind = MetadataKind.Btrfs,
            ArrayId = superblock.Guid(0x20, isBigEndian: true).ToString(),
            ArrayName = superblock.Text(0x12B, 256),
            Level = level,
            Places = places,
            Place = place,
            ChunkSize = level is RaidLevel.Raid0 or RaidLevel.Raid5 or RaidLevel.Raid6 or RaidLevel.Raid10 ? BtrfsChunkTree.StripeLength : 0,
            Events = Units.Counter(superblock.UInt64(0x48)),
            MemberId = Units.Invariant(device),
            MemberIds = [.. devices.Select(Units.Invariant)],
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.Start,
            DataLength = Units.Bytes(superblock.UInt64(0xD1), 1),
            ArraySize = UsableSize(level, tree.DataProfiles, Units.Bytes(superblock.UInt64(0x70), 1), places),
            Format = "Btrfs",
        };
    }

    /// <summary>The level of the data. Without redundancy, with several profiles side by side, or when the tree cannot be read here, it stays a pool.</summary>
    private static RaidLevel LevelOf(IReadOnlyCollection<ulong> profiles) => profiles.Count != 1 ? RaidLevel.Pool : profiles.First() switch
    {
        BtrfsChunkTree.Raid0 => RaidLevel.Raid0,
        BtrfsChunkTree.Raid1 or BtrfsChunkTree.Raid1C3 or BtrfsChunkTree.Raid1C4 => RaidLevel.Raid1,
        BtrfsChunkTree.Raid10 => RaidLevel.Raid10,
        BtrfsChunkTree.Raid5 => RaidLevel.Raid5,
        BtrfsChunkTree.Raid6 => RaidLevel.Raid6,
        _ => RaidLevel.Pool,
    };

    /// <summary>The raw size of all devices without what the redundancy takes; an estimate when they differ in size.</summary>
    private static long UsableSize(RaidLevel level, IReadOnlyCollection<ulong> profiles, long total, int places) => level switch
    {
        RaidLevel.Raid0 => total,
        RaidLevel.Raid10 => total / 2,
        RaidLevel.Raid1 => total / (profiles.First() switch { BtrfsChunkTree.Raid1C3 => 3, BtrfsChunkTree.Raid1C4 => 4, _ => 2 }),
        RaidLevel.Raid5 => Units.Times(total / places, places - 1),
        RaidLevel.Raid6 => Units.Times(total / places, places - 2),
        _ => 0,
    };
}
