using System.Buffers.Binary;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// Linux md with the old superblock 0.90 (the system partitions of Synology, old NAS): 4 KiB in the last whole 64 KiB block before the last 64 KiB of the
/// member. All fields are words of 32 bits in the byte order of the computer that wrote them, so big endian on older NAS with PowerPC, ARM or MIPS.
/// </summary>
internal static class LinuxRaidSuperblock0
{
    private const uint Magic = 0xA92B4EFC;
    private const int SuperblockSize = 4096;
    private const int ReservedSize = 64 * 1024;
    private const int MaximumDisks = 27;
    private const int ChecksumOffset = 38 * 4;

    /// <summary>The descriptor of this very disk: the last 32 words.</summary>
    private const int OwnDescriptor = 992 * 4;

    private const uint StateFaulty = 1 << 0;
    private const uint StateActive = 1 << 1;
    private const uint StateSync = 1 << 2;
    private const uint StateRemoved = 1 << 3;

    public static IEnumerable<LinuxRaidFind> Find(MetadataArea area)
    {
        var offset = (area.Length & ~(ReservedSize - 1L)) - ReservedSize;
        if (area.Read(offset, SuperblockSize) is not { } data || ByteOrder(data) is not { } isBigEndian)
        {
            return [];
        }

        var superblock = new Fields(data, isBigEndian);
        var used = Units.Bytes(superblock.UInt32(8 * 4), 1024);
        var disks = superblock.UInt32(10 * 4);
        if (superblock.UInt32(1 * 4) != 0 || disks > MaximumDisks || used > offset || !IsChecksumRight(superblock))
        {
            return []; // "used > offset": the superblock is the one of a larger area that ends here as well (the disk, not this partition)
        }

        return [new LinuxRaidFind(Describe(area, superblock, (int)disks, used, offset), superblock.UInt32(6 * 4))];
    }

    private static bool? ByteOrder(ReadOnlySpan<byte> data) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data) == Magic ? false : BinaryPrimitives.ReadUInt32BigEndian(data) == Magic ? true : null;

    /// <summary>The sum of all words. Old kernels folded it to 16 bits on some processors, so (like the kernel) only the folded sums are compared.</summary>
    private static bool IsChecksumRight(Fields superblock)
    {
        ulong sum = 0;
        for (var offset = 0; offset < SuperblockSize; offset += 4)
        {
            sum += offset == ChecksumOffset ? 0 : superblock.UInt32(offset);
        }

        return Fold((uint)sum + (uint)(sum >> 32)) == Fold(superblock.UInt32(ChecksumOffset));
    }

    private static uint Fold(uint sum)
    {
        sum = (sum & 0xFFFF) + (sum >> 16);
        return (sum & 0xFFFF) + (sum >> 16);
    }

    private static Membership Describe(MetadataArea area, Fields superblock, int disks, long used, long superblockOffset)
    {
        var level = LinuxRaidLayout.Level((int)superblock.UInt32(7 * 4));
        var layout = (int)superblock.UInt32(64 * 4);
        var (role, place) = Role(superblock.At(OwnDescriptor), disks);

        // the two halves of the event counter lie in the byte order, too
        var isBigEndian = superblock.UInt8(0) == 0xA9;
        ulong high = superblock.UInt32((isBigEndian ? 39 : 40) * 4);
        ulong low = superblock.UInt32((isBigEndian ? 40 : 39) * 4);
        return new Membership
        {
            Kind = MetadataKind.LinuxRaid,
            ArrayId = $"{superblock.UInt32(5 * 4):x8}:{superblock.UInt32(13 * 4):x8}:{superblock.UInt32(14 * 4):x8}:{superblock.UInt32(15 * 4):x8}",
            Level = level,
            Layout = LinuxRaidLayout.Parity(level, layout),
            MdLayout = LinuxRaidLayout.HasLayout(level) ? layout : -1,
            Places = disks,
            Place = place,
            Role = role,
            ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.Chunk(superblock.UInt32(65 * 4), 1) : 0,
            Events = Units.Counter(high << 32 | low),
            Updated = Units.FromUnixSeconds(superblock.UInt32(32 * 4)),
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.Start,
            DataLength = used > 0 ? used : superblockOffset,
            ArraySize = LinuxRaidLayout.ArraySize(level, layout, disks, used),
            Format = "md 0.90",
        };
    }

    private static (MemberRole Role, int Place) Role(Fields descriptor, int disks)
    {
        var place = descriptor.UInt32(3 * 4);
        var state = descriptor.UInt32(4 * 4);
        if ((state & (StateFaulty | StateRemoved)) != 0)
        {
            return (MemberRole.Failed, -1);
        }

        return (state & (StateActive | StateSync)) == (StateActive | StateSync) && place < disks ? (MemberRole.Active, (int)place) : (MemberRole.Spare, -1);
    }
}
