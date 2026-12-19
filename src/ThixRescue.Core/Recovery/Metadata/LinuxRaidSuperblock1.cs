using System.Buffers.Binary;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// Linux md with a superblock of version 1 (mdadm since 2006; the volumes of nearly every NAS). 1.2 lies 4 KiB after the start of the member, 1.1 at its
/// start, 1.0 at least 8 KiB before its end. Little endian; 256 bytes, then two bytes for the role of every device the array has ever had.
/// </summary>
internal static class LinuxRaidSuperblock1
{
    private const uint Magic = 0xA92B4EFC;
    private const int HeaderSize = 256;
    private const int ChecksumOffset = 216;

    /// <summary>The superblock is 4 KiB at most.</summary>
    private const int MaximumRoles = (4096 - HeaderSize) / 2;

    private const uint FeatureRecovery = 2;
    private const uint FeatureReshape = 4;

    /// <summary>The upper 24 bits of a time are microseconds.</summary>
    private const ulong SecondsMask = 0xFF_FFFF_FFFF;

    private const ushort RoleSpare = 0xFFFF;
    private const ushort RoleFaulty = 0xFFFE;
    private const ushort RoleJournal = 0xFFFD;

    public static IEnumerable<LinuxRaidFind> Find(MetadataArea area)
    {
        (long Offset, string Version)[] places = [(4096, "1.2"), (0, "1.1"), ((area.Length & ~4095L) - 8192, "1.0")];
        foreach (var (offset, version) in places)
        {
            if (Read(area, offset) is { } superblock)
            {
                yield return new LinuxRaidFind(Describe(area, superblock, version), superblock.UInt64(64) & SecondsMask);
            }
        }
    }

    private static Fields? Read(MetadataArea area, long offset)
    {
        var header = area.ReadFields(offset, HeaderSize);
        if (header.UInt32(0) != Magic || header.UInt32(4) != 1 || Units.Bytes(header.UInt64(144)) != offset)
        {
            return null; // also a superblock that counts from another start: a partition has it, not the disk
        }

        var roles = header.UInt32(220);
        if (roles > MaximumRoles)
        {
            return null;
        }

        var superblock = area.Read(offset, HeaderSize + (int)roles * 2);
        return superblock is not null && Checksum(superblock) == BinaryPrimitives.ReadUInt32LittleEndian(superblock.AsSpan(ChecksumOffset)) ? new Fields(superblock) : null;
    }

    private static uint Checksum(ReadOnlySpan<byte> superblock)
    {
        ulong sum = 0;
        var offset = 0;
        for (; offset + 4 <= superblock.Length; offset += 4)
        {
            sum += offset == ChecksumOffset ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(superblock[offset..]);
        }

        if (offset + 2 <= superblock.Length)
        {
            sum += BinaryPrimitives.ReadUInt16LittleEndian(superblock[offset..]);
        }

        return (uint)sum + (uint)(sum >> 32);
    }

    private static Membership Describe(MetadataArea area, Fields superblock, string version)
    {
        var level = LinuxRaidLayout.Level((int)superblock.UInt32(72));
        var layout = (int)superblock.UInt32(76);
        var places = (int)Math.Min(superblock.UInt32(92), MaximumRoles);
        var available = Units.Bytes(superblock.UInt64(136));
        var used = Units.Bytes(superblock.UInt64(80));
        var (role, place) = Role(superblock, places);
        return new Membership
        {
            Kind = MetadataKind.LinuxRaid,
            ArrayId = superblock.Hex(16, 16, 4),
            ArrayName = superblock.Text(32, 32),
            Level = level,
            Layout = LinuxRaidLayout.Parity(level, layout),
            MdLayout = LinuxRaidLayout.HasLayout(level) || level == RaidLevel.Raid0 && layout is 1 or 2 ? layout : -1,
            IsReshaping = (superblock.UInt32(8) & FeatureReshape) != 0,
            Places = places,
            Place = place,
            Role = role,
            ChunkSize = LinuxRaidLayout.HasChunks(level) ? Units.Chunk(superblock.UInt32(88)) : 0,
            Events = Units.Counter(superblock.UInt64(200)),
            Updated = Units.FromUnixSeconds(superblock.UInt64(192) & SecondsMask),
            MemberId = superblock.Hex(168, 16, 4),
            AreaStart = area.Start,
            AreaLength = area.Length,
            DataStart = area.ToDisk(Units.Bytes(superblock.UInt64(128))),
            DataLength = used > 0 ? used : available, // RAID 0 and linear use all there is and store no size
            ArraySize = LinuxRaidLayout.ArraySize(level, layout, places, used),
            Format = $"md {version}",
        };
    }

    private static (MemberRole Role, int Place) Role(Fields superblock, int places)
    {
        var device = superblock.UInt32(160);
        var role = device < superblock.UInt32(220) ? superblock.UInt16(HeaderSize + (int)device * 2) : RoleSpare;
        switch (role)
        {
            case RoleSpare:
                return (MemberRole.Spare, -1);
            case RoleFaulty:
                return (MemberRole.Failed, -1);
            case RoleJournal:
                return (MemberRole.Journal, -1);
        }

        if (role >= places)
        {
            return (MemberRole.Unknown, -1);
        }

        // being rebuilt (or replacing another disk): it has a place, but not all of its data yet
        var isRecovering = (superblock.UInt32(8) & FeatureRecovery) != 0 && superblock.UInt64(152) < superblock.UInt64(80);
        return (isRecovering ? MemberRole.Spare : MemberRole.Active, role);
    }
}
