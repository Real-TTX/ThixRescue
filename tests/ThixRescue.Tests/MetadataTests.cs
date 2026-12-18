using System.Buffers.Binary;
using System.Collections;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Tests;

/// <summary>
/// The metadata of RAID systems, NAS and volume managers: superblocks written here after the descriptions of their formats (the builders at the end of this
/// file) and read back by the scanner; damaged, truncated and hostile content, where nothing may throw; and – when tests/fixtures/data is there – real arrays
/// made by the tools of Linux (tests/fixtures/build-fixtures.sh), compared with what those tools say.
/// </summary>
public sealed class MetadataTests
{
    private const int KiB = 1024;
    private const int MiB = 1024 * KiB;

    private const string ArrayUuidText = "00112233:44556677:8899aabb:ccddeeff";

    // ---- Linux md ------------------------------------------------------------------------------------------------------

    [Fact]
    public void Every_member_of_a_raid_5_tells_the_array_and_its_place()
    {
        var members = Enumerable.Range(0, 5).Select(device => Only(Scan(new Md { Device = device, Roles = [0, 1, 2, 3, 0xFFFF], Events = 4711 }.Version1()))).ToList();

        Assert.All(members, member =>
        {
            Assert.Equal(MetadataKind.LinuxRaid, member.Kind);
            Assert.Equal(ArrayUuidText, member.ArrayId);
            Assert.Equal("DiskStation:2", member.ArrayName);
            Assert.Equal(RaidLevel.Raid5, member.Level);
            Assert.Equal(ParityLayout.LeftSymmetric, member.Layout);
            Assert.Equal(2, member.MdLayout);
            Assert.Equal(4, member.Places);
            Assert.Equal(64 * KiB, member.ChunkSize);
            Assert.Equal(4711, member.Events);
            Assert.Equal(new DateTimeOffset(2026, 11, 14, 22, 13, 20, TimeSpan.Zero), member.Updated);
            Assert.Equal("md 1.2", member.Format);
            Assert.Equal((0, 2 * MiB), (member.AreaStart, member.AreaLength));
            Assert.Equal((128 * KiB, MiB), (member.DataStart, member.DataLength));
            Assert.Equal(3 * MiB, member.ArraySize);
        });
        Assert.Equal([0, 1, 2, 3, -1], members.Select(member => member.Place));
        Assert.Equal([MemberRole.Active, MemberRole.Active, MemberRole.Active, MemberRole.Active, MemberRole.Spare], members.Select(member => member.Role));
        Assert.Equal(5, members.Select(member => member.MemberId).Distinct().Count());
    }

    [Fact]
    public void An_outdated_member_has_fewer_events()
    {
        var current = Only(Scan(new Md { Device = 0, Events = 900 }.Version1()));
        var outdated = Only(Scan(new Md { Device = 2, Events = 120 }.Version1()));
        Assert.Equal(current.ArrayId, outdated.ArrayId);
        Assert.Equal((900, 120), (current.Events, outdated.Events));
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("1.1")]
    [InlineData("1.2")]
    public void The_versions_of_the_superblock_lie_at_their_places(string version)
    {
        var member = Only(Scan(new Md { Version = version, Device = 1 }.Version1()));
        Assert.Equal($"md {version}", member.Format);
        Assert.Equal(1, member.Place);
    }

    [Theory]
    [InlineData(0xFFFF, MemberRole.Spare)]
    [InlineData(0xFFFE, MemberRole.Failed)]
    [InlineData(0xFFFD, MemberRole.Journal)]
    public void Devices_without_a_place_say_what_they_are(int role, MemberRole expected)
    {
        var member = Only(Scan(new Md { Device = 4, Roles = [0, 1, 2, 3, (ushort)role] }.Version1()));
        Assert.Equal((expected, -1), (member.Role, member.Place));
    }

    [Fact]
    public void A_member_that_is_being_rebuilt_keeps_its_place_but_is_not_active()
    {
        var member = Only(Scan(new Md { Device = 3, RecoveredSectors = 100 }.Version1()));
        Assert.Equal((MemberRole.Spare, 3), (member.Role, member.Place));
    }

    [Theory]
    [InlineData(6, 5, 2, RaidLevel.Raid6, ParityLayout.LeftSymmetric, 2, 3 * MiB)]
    [InlineData(6, 5, 8, RaidLevel.Raid6, ParityLayout.RightAsymmetric, 8, 3 * MiB)]
    [InlineData(4, 5, 0, RaidLevel.Raid4, ParityLayout.ParityLast, -1, 4 * MiB)]
    [InlineData(10, 4, 0x102, RaidLevel.Raid10, ParityLayout.Unknown, 0x102, 2 * MiB)]
    [InlineData(1, 2, 0, RaidLevel.Raid1, ParityLayout.Unknown, -1, MiB)]
    [InlineData(0, 3, 0, RaidLevel.Raid0, ParityLayout.Unknown, -1, 0)]
    [InlineData(-1, 3, 0, RaidLevel.Linear, ParityLayout.Unknown, -1, 0)]
    public void Levels_and_layouts_are_translated(int level, int disks, int layout, RaidLevel expected, ParityLayout parity, int mdLayout, long size)
    {
        var member = Only(Scan(new Md { Level = level, Disks = disks, Layout = layout, Roles = [0, 1, 2, 3, 4] }.Version1()));
        Assert.Equal((expected, parity, mdLayout, size), (member.Level, member.Layout, member.MdLayout, member.ArraySize));
        Assert.Equal(expected is RaidLevel.Raid1 or RaidLevel.Linear ? 0 : 64 * KiB, member.ChunkSize);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_old_superblock_is_read_in_both_byte_orders(bool isBigEndian)
    {
        var active = Only(Scan(new Md { Device = 2, Events = (5L << 32) + 7, IsBigEndian = isBigEndian }.Version0()));
        var spare = Only(Scan(new Md { Device = 4, IsBigEndian = isBigEndian }.Version0()));
        var failed = Only(Scan(new Md { Device = 1, IsFaulty = true, IsBigEndian = isBigEndian }.Version0()));

        Assert.Equal(ArrayUuidText, active.ArrayId);
        Assert.Equal(ArrayUuidText, spare.ArrayId);
        Assert.Equal("md 0.90", active.Format);
        Assert.Equal((RaidLevel.Raid5, ParityLayout.LeftSymmetric, 4, 2), (active.Level, active.Layout, active.Places, active.Place));
        Assert.Equal((64 * KiB, (5L << 32) + 7), (active.ChunkSize, active.Events));
        Assert.Equal((0, MiB, 3 * MiB), (active.DataStart, active.DataLength, active.ArraySize));
        Assert.Equal((MemberRole.Spare, -1), (spare.Role, spare.Place));
        Assert.Equal((MemberRole.Failed, -1), (failed.Role, failed.Place));
    }

    [Fact]
    public void A_superblock_with_a_wrong_checksum_is_none()
    {
        var newer = new Md().Version1();
        newer[4096 + 92]++; // the number of disks
        Assert.Empty(Scan(newer));

        var older = new Md().Version0();
        older[^(64 * KiB - 40)]++;
        Assert.Empty(Scan(older));
    }

    [Theory]
    [InlineData("0.90")]
    [InlineData("1.0")]
    public void At_the_end_of_the_last_partition_the_superblock_belongs_to_what_it_fits(string version)
    {
        var small = new Md { Length = 2 * MiB, Version = version };
        var large = new Md { Length = 4 * MiB, Version = version, UsedKiB = 3 * KiB };

        // the last partition is the member, and it ends with the disk
        var disk = new byte[4 * MiB];
        (version == "0.90" ? small.Version0() : small.Version1()).CopyTo(disk, 2 * MiB);
        var inPartition = Only(Scan(disk, (MiB, MiB), (2 * MiB, 2 * MiB)));
        Assert.Equal((2 * MiB, 2 * MiB), (inPartition.AreaStart, inPartition.AreaLength));

        // the whole disk is the member, and the array has partitions
        var onDisk = Only(Scan(version == "0.90" ? large.Version0() : large.Version1(), (2 * MiB, 2 * MiB)));
        Assert.Equal((0, 4 * MiB), (onDisk.AreaStart, onDisk.AreaLength));
    }

    [Fact]
    public void Of_two_superblocks_in_one_area_the_array_created_last_counts()
    {
        var disk = new Md { Version = "1.0", Created = 1_500_000_000, Name = "old", Uuid = [9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9] }.Version1();
        new Md { Created = 1_700_000_000 }.Version1().AsSpan(0, 8192).CopyTo(disk);
        Assert.Equal("DiskStation:2", Only(Scan(disk)).ArrayName);
    }

    [Fact]
    public void A_disk_of_a_nas_is_a_member_of_several_arrays()
    {
        var disk = new byte[8 * MiB];
        new Md { Length = MiB, Level = 1, UsedKiB = 512, Uuid = [1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4] }.Version0().CopyTo(disk, MiB);
        new Md { Length = 2 * MiB }.Version1().CopyTo(disk, 4 * MiB);
        var found = Scan(disk, (MiB, MiB), (2 * MiB, 2 * MiB), (4 * MiB, 2 * MiB));
        Assert.Equal([(MiB, "01010101:02020202:03030303:04040404"), (4L * MiB, ArrayUuidText)], found.Select(member => (member.AreaStart, member.ArrayId)));
        Assert.Equal(4 * MiB + 128 * KiB, found[1].DataStart);
    }

    [Fact]
    public void Positions_on_large_disks_are_found()
    {
        const long Size = 4_000_787_030_016;
        var end = new Md { Version = "1.0", SuperblockSector = (Size - 8192) / 512 }.Version1();
        var found = Only(MetadataScanner.Scan(new SparseSource(Size) { { Size - end.Length, end } }, []));
        Assert.Equal((ArrayUuidText, Size), (found.ArrayId, found.AreaLength));
    }

    // ---- LVM -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void Lvm_names_the_group_and_all_of_its_volumes()
    {
        var members = new[] { 0, 1 }.Select(index => Only(Scan(Lvm.Volume(index, 12)))).ToList();
        Assert.All(members, member =>
        {
            Assert.Equal((MetadataKind.Lvm, RaidLevel.Pool, "vg1"), (member.Kind, member.Level, member.ArrayName));
            Assert.Equal(Lvm.GroupId, member.ArrayId, ignoreCase: true);
            Assert.Equal(Lvm.VolumeIds, member.MemberIds);
            Assert.Equal((2, 12), (member.Places, member.Events));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_790_000_000), member.Updated);
            Assert.Equal((MiB, 8 * MiB, 16 * MiB), (member.DataStart, member.DataLength, member.ArraySize));
        });
        Assert.Equal([0, 1], members.Select(member => member.Place));
        Assert.Equal(Lvm.VolumeIds, members.Select(member => member.MemberId));
    }

    [Fact]
    public void The_text_of_lvm_may_go_on_at_the_start_of_its_ring()
    {
        var member = Only(Scan(Lvm.Volume(1, 77, textOffset: Lvm.AreaSize - 512)));
        Assert.Equal(("vg1", 77, 1), (member.ArrayName, member.Events, member.Place));
    }

    [Fact]
    public void When_the_pointer_is_damaged_the_newest_text_of_the_ring_is_taken()
    {
        var disk = Lvm.Volume(0, 5);
        Lvm.WriteText(disk, 9, 8 * 512);
        Lvm.WriteText(disk, 8, Lvm.AreaSize - 1024);
        disk[Lvm.AreaStart + 8] ^= 0xFF;
        var member = Only(Scan(disk));
        Assert.Equal(("vg1", 9, 0), (member.ArrayName, member.Events, member.Place));
    }

    [Fact]
    public void A_volume_without_metadata_of_its_own_still_gives_its_id()
    {
        var used = Only(Scan(Lvm.Volume(1, 5, hasText: false)));
        Assert.Equal((Lvm.VolumeIds[1], MemberRole.Unknown, -1), (used.MemberId, used.Role, used.Place));
    }

    [Fact]
    public void A_volume_taken_out_of_its_group_is_no_member_anymore()
    {
        var disk = Lvm.Volume(1, 5, hasText: false, isInUse: false);
        Lvm.WriteText(disk, 5, 512); // what is left in the ring
        Assert.Empty(Scan(disk));
    }

    [Fact]
    public void A_label_with_a_wrong_checksum_is_none()
    {
        var disk = Lvm.Volume(0, 5);
        disk[512 + 40]++;
        Assert.Empty(Scan(disk));
    }

    // ---- DDF -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void Ddf_tells_every_virtual_disk_with_the_place()
    {
        var members = Enumerable.Range(0, 3).Select(index => Only(Scan(new Ddf { Disk = index }.Build()))).ToList();
        Assert.All(members, member =>
        {
            Assert.Equal(MetadataKind.Ddf, member.Kind);
            Assert.Equal("4c534920:20202020:10000079:10280000:00000000:00000001", member.ArrayId);
            Assert.Equal(("data", "DDF 1.2"), (member.ArrayName, member.Format));
            Assert.Equal((RaidLevel.Raid5, ParityLayout.LeftSymmetric, 2), (member.Level, member.Layout, member.MdLayout));
            Assert.Equal((3, 64 * KiB, 21), (member.Places, member.ChunkSize, member.Events));
            Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), member.Updated);
            Assert.Equal((MiB, MiB, 2 * MiB), (member.DataStart, member.DataLength, member.ArraySize));
            Assert.Equal(["aa000000", "aa000001", "aa000002"], member.MemberIds);
            Assert.Equal(MemberRole.Active, member.Role);
        });
        Assert.Equal([0, 1, 2], members.Select(member => member.Place));
    }

    [Fact]
    public void Ddf_with_a_second_level_is_raid_10()
    {
        var members = Enumerable.Range(0, 4).Select(index => Only(Scan(new Ddf { Disk = index, IsRaid10 = true }.Build()))).ToList();
        Assert.All(members, member => Assert.Equal((RaidLevel.Raid10, 0x102, 4, 2 * MiB), (member.Level, member.MdLayout, member.Places, member.ArraySize)));
        Assert.Equal([0, 1, 2, 3], members.Select(member => member.Place));
    }

    [Fact]
    public void Ddf_survives_damage_and_takes_the_newer_copy()
    {
        var withoutHeader = new Ddf { Disk = 1 }.Build();
        withoutHeader[Ddf.Primary] = 0;
        Assert.Equal((1, 21), (Only(Scan(withoutHeader)).Place, Only(Scan(withoutHeader)).Events));

        var withoutPrimary = new Ddf { Disk = 1 }.Build();
        withoutPrimary.AsSpan(Ddf.Primary, 64 * KiB).Clear();
        Assert.Equal(1, Only(Scan(withoutPrimary)).Place);

        var withoutHeaders = new Ddf { Disk = 1 }.Build();
        withoutHeaders[Ddf.Primary] = withoutHeaders[Ddf.Secondary] = 0;
        Assert.Equal((1, 0), (Only(Scan(withoutHeaders)).Place, Only(Scan(withoutHeaders)).Events));

        Assert.Equal(22, Only(Scan(new Ddf { Disk = 1, SecondarySequence = 22 }.Build())).Events);
    }

    [Fact]
    public void The_anchor_of_ddf_may_lie_before_the_end()
    {
        var disk = new byte[Ddf.Length + 100 * 512];
        new Ddf { Disk = 2 }.Build().CopyTo(disk, 0);
        Assert.Equal(2, Only(Scan(disk)).Place);
    }

    [Fact]
    public void Ddf_knows_failed_disks_and_spares()
    {
        Assert.Equal(MemberRole.Failed, Only(Scan(new Ddf { Disk = 1, FailedDisk = 1 }.Build())).Role);

        var spare = Only(Scan(new Ddf { Disk = 3 }.Build()));
        Assert.Equal((MemberRole.Spare, "data", -1), (spare.Role, spare.ArrayName, spare.Place));
        Assert.Equal(Only(Scan(new Ddf { Disk = 0 }.Build())).ArrayId, spare.ArrayId);
    }

    [Fact]
    public void Controllers_that_change_the_guid_at_every_start_are_identified_by_the_header()
    {
        var before = Only(Scan(new Ddf { Disk = 0, Vendor = "LSI     ", Volume = 1 }.Build()));
        var after = Only(Scan(new Ddf { Disk = 1, Vendor = "LSI     ", Volume = 2 }.Build()));
        Assert.Equal(before.ArrayId, after.ArrayId);
    }

    [Fact]
    public void Ddf_with_wrong_checksums_is_none()
    {
        var disk = new Ddf { Disk = 0 }.Build();
        disk[Ddf.Primary + Ddf.ConfigurationSector * 512 + 64]++;
        disk[Ddf.Secondary + Ddf.ConfigurationSector * 512 + 64]++;
        Assert.Empty(Scan(disk));
    }

    // ---- Intel RST -------------------------------------------------------------------------------------------------------

    [Fact]
    public void Intel_tells_every_volume_and_the_place_by_the_serial_number()
    {
        var disks = Enumerable.Range(0, 4).Select(index => MetadataScanner.Scan(new MemorySource(Imsm.Member()), [], $"  WD-{Imsm.Serial(index)[..6]} {Imsm.Serial(index)[6..]}")).ToList();
        Assert.All(disks, found =>
        {
            Assert.Equal(["Volume0", "Volume1"], found.Select(member => member.ArrayName));
            Assert.Equal([RaidLevel.Raid5, RaidLevel.Raid10], found.Select(member => member.Level));
            Assert.Equal([ParityLayout.LeftAsymmetric, ParityLayout.Unknown], found.Select(member => member.Layout));
            Assert.All(found, member => Assert.Equal((MetadataKind.IntelRst, 4, 321, "IMSM 1.3.00"), (member.Kind, member.Places, member.Events, member.Format)));
            Assert.Equal([128 * KiB, 64 * KiB], found.Select(member => member.ChunkSize));
            Assert.Equal((0, 512 * KiB, 1536 * KiB), (found[0].DataStart, found[0].DataLength, found[0].ArraySize));
            Assert.Equal((MiB, 256 * KiB, 512 * KiB), (found[1].DataStart, found[1].DataLength, found[1].ArraySize));
        });
        Assert.Equal([0, 1, 2, 3], disks.Select(found => found[0].Place));
        Assert.Equal([3, 2, 1, 0], disks.Select(found => found[1].Place));
        Assert.Single(disks.Select(found => found[0].ArrayId).Distinct());
        Assert.NotEqual(disks[0][0].ArrayId, disks[0][1].ArrayId);
    }

    [Fact]
    public void Without_the_serial_number_the_place_stays_open()
    {
        var member = Scan(Imsm.Member())[0];
        Assert.Equal((-1, "", MemberRole.Active), (member.Place, member.MemberId, member.Role));
        Assert.Equal(Enumerable.Range(0, 4).Select(Imsm.Serial), member.MemberIds);
    }

    [Fact]
    public void Intel_spares_and_wrong_checksums()
    {
        var spare = Only(Scan(Imsm.Spare()));
        Assert.Equal((MemberRole.Spare, "SPARE-1"), (spare.Role, spare.MemberId));

        var disk = Imsm.Member();
        disk[^(3 * 512)]++; // in the part before the anchor
        Assert.Empty(Scan(disk));
    }

    // ---- ZFS -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void Zfs_tells_the_pool_and_the_vdev()
    {
        var members = Enumerable.Range(0, 3).Select(index => Only(Scan(Zfs.RaidZ(index, 100)))).ToList();
        Assert.All(members, member =>
        {
            Assert.Equal(("777:888", "tank"), (member.ArrayId, member.ArrayName));
            Assert.Equal((MetadataKind.Zfs, RaidLevel.RaidZ1, 3), (member.Kind, member.Level, member.Places));
            Assert.Equal(["1000", "1001", "1002"], member.MemberIds);
            Assert.Equal((100, 6 * MiB), (member.Events, member.ArraySize));
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_790_000_500), member.Updated);
            Assert.Equal(("ZFS v5000", 4L * MiB), (member.Format, member.DataStart));
        });
        Assert.Equal([0, 1, 2], members.Select(member => member.Place));
        Assert.Equal(["1000", "1001", "1002"], members.Select(member => member.MemberId));
    }

    [Fact]
    public void Of_the_labels_of_zfs_the_newest_intact_one_counts()
    {
        var disk = Zfs.RaidZ(0, 100);
        Zfs.WriteLabel(disk, 0, Zfs.RaidZConfiguration(0, 120));
        Assert.Equal(120, Only(Scan(disk)).Events);

        disk[(16 + 100) * KiB]++; // no longer intact
        Assert.Equal(100, Only(Scan(disk)).Events);

        disk.AsSpan(0, 512 * KiB).Clear(); // only the labels at the end are left
        Assert.Equal((100, 0), (Only(Scan(disk)).Events, Only(Scan(disk)).Place));
    }

    [Fact]
    public void Zfs_mirrors_single_disks_logs_and_spares()
    {
        static Membership Member((string, object)[] configuration)
        {
            var disk = new byte[8 * MiB];
            Zfs.WriteLabel(disk, 1, configuration);
            return Only(Scan(disk));
        }

        static (RaidLevel Level, int Places, int Place) Build(Membership member) => (member.Level, member.Places, member.Place);

        Assert.Equal((RaidLevel.Raid1, 2, 1), Build(Member(Zfs.Configuration("mirror", 1001, 1000, 1001))));
        Assert.Equal((RaidLevel.Raid0, 1, 0), Build(Member(Zfs.Configuration("disk", 888))));
        Assert.Equal((RaidLevel.RaidZ3, 5, 4), Build(Member(Zfs.Configuration("raidz", 1004, 1000, 1001, 1002, 1003, 1004))));
        Assert.Equal(MemberRole.Journal, Member(Zfs.Configuration("disk", 888, isLog: true)).Role);
        Assert.Equal(MemberRole.Spare, Member([("version", 5000UL), ("state", 3UL), ("guid", 55UL)]).Role);
    }

    // ---- Btrfs ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void Btrfs_over_several_devices_tells_the_level_of_its_data()
    {
        var members = new[] { 1, 2, 3 }.Select(device => Only(Scan(Btrfs.Device(device)))).ToList();
        Assert.All(members, member =>
        {
            Assert.Equal((MetadataKind.Btrfs, "00112233-4455-6677-8899-aabbccddeeff", "photos"), (member.Kind, member.ArrayId, member.ArrayName));
            Assert.Equal((3, 50), (member.Places, member.Events));
        });
        Assert.Equal([0, 1, 2], members.Select(member => member.Place));
        Assert.Equal(["1", "2", "3"], members.Select(member => member.MemberId));

        // the tree with the profiles lies on the first two devices only
        Assert.Equal([RaidLevel.Raid1, RaidLevel.Raid1, RaidLevel.Pool], members.Select(member => member.Level));
        Assert.Equal(["1", "2", "3"], members[0].MemberIds);
    }

    [Fact]
    public void Mirrored_metadata_says_nothing_about_the_data_of_btrfs()
    {
        Assert.Equal(RaidLevel.Pool, Only(Scan(Btrfs.Device(1, dataProfile: 0))).Level);
        Assert.Equal(RaidLevel.Raid5, Only(Scan(Btrfs.Device(1, dataProfile: 1 << 7))).Level);
    }

    [Fact]
    public void Btrfs_on_one_device_is_no_array() => Assert.Empty(Scan(Btrfs.Device(1, devices: 1)));

    [Fact]
    public void Without_the_first_superblock_the_copy_of_btrfs_is_read()
    {
        var copy = Btrfs.Superblock(2, position: 64 * MiB);
        Assert.Equal(1, Only(MetadataScanner.Scan(new SparseSource(100L * MiB) { { 64L * MiB, copy } }, [])).Place);

        copy[300]++;
        Assert.Empty(MetadataScanner.Scan(new SparseSource(100L * MiB) { { 64L * MiB, copy } }, []));
    }

    // ---- Windows ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dynamic_disks_name_their_group_and_its_disks(bool isGpt)
    {
        var member = Only(Scan(Ldm.Disk(1, isGpt), isGpt ? [(Ldm.DatabaseStart, MiB)] : []));
        Assert.Equal((MetadataKind.DynamicDisk, RaidLevel.Pool, Ldm.Group.ToString(), "PC-Dg0"), (member.Kind, member.Level, member.ArrayId, member.ArrayName));
        Assert.Equal(Ldm.Disks.Select(id => id.ToString()), member.MemberIds);
        Assert.Equal((Ldm.Disks[1].ToString(), 1, 3, 42), (member.MemberId, member.Place, member.Places, member.Events));
        Assert.Equal(("LDM 2.12", MiB, 2 * MiB), (member.Format, member.DataStart, member.DataLength));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Storage_spaces_name_the_pool_and_its_disks(int version)
    {
        var disk = new byte[4 * MiB];
        Spaces.Write(disk, MiB, version, 1);
        var member = Only(Scan(disk, (MiB, 3 * MiB)));
        Assert.Equal((MetadataKind.StorageSpaces, RaidLevel.Pool, Spaces.Pool.ToString(), Spaces.Name), (member.Kind, member.Level, member.ArrayId, member.ArrayName));
        Assert.Equal((Spaces.Disks[1].ToString(), 1, 3, 1234), (member.MemberId, member.Place, member.Places, member.Events));
        Assert.Equal(MiB, member.AreaStart);

        disk[MiB + 0x100]++;
        Assert.Empty(Scan(disk, (MiB, 3 * MiB)));
    }

    // ---- Old controllers -------------------------------------------------------------------------------------------------

    [Fact]
    public void Jmicron()
    {
        var member = Only(Scan(Controllers.JMicron()));
        Assert.Equal((MetadataKind.JMicron, "10000010-10000020-10000030", "BACKUP"), (member.Kind, member.ArrayId, member.ArrayName));
        Assert.Equal((RaidLevel.Raid5, ParityLayout.LeftAsymmetric, 3, 1, 64 * KiB, MiB), (member.Level, member.Layout, member.Places, member.Place, member.ChunkSize, member.DataLength));
    }

    [Fact]
    public void Nvidia()
    {
        var member = Only(Scan(Controllers.Nvidia()));
        Assert.Equal((MetadataKind.Nvidia, "0102030405060708090a0b0c0d0e0f10", "STRIPE"), (member.Kind, member.ArrayId, member.ArrayName));
        Assert.Equal((RaidLevel.Raid0, 2, 1, 64 * KiB, MiB), (member.Level, member.Places, member.Place, member.ChunkSize, member.ArraySize));
    }

    [Fact]
    public void Silicon_image()
    {
        var member = Only(Scan(Controllers.SiliconImage()));
        Assert.Equal((MetadataKind.SiliconImage, "000102030405", "SiI Set"), (member.Kind, member.ArrayId, member.ArrayName));
        Assert.Equal((RaidLevel.Raid1, 2, 1, 7, MiB), (member.Level, member.Places, member.Place, member.Events, member.ArraySize));
    }

    [Fact]
    public void Via()
    {
        var member = Only(Scan(Controllers.Via()));
        Assert.Equal((MetadataKind.Via, "aaaa0001-aaaa0002", RaidLevel.Raid0), (member.Kind, member.ArrayId, member.Level));
        Assert.Equal((2, 1, 64 * KiB, MiB), (member.Places, member.Place, member.ChunkSize, member.DataLength));
    }

    [Fact]
    public void Promise_with_two_arrays_on_a_disk()
    {
        var members = Scan(Controllers.Promise());
        Assert.Equal(["Array 1", "Array 2"], members.Select(member => member.ArrayName).Order());
        var mirror = members.Single(member => member.ArrayName == "Array 1");
        Assert.Equal((MetadataKind.Promise, "1111111111111111", RaidLevel.Raid1), (mirror.Kind, mirror.ArrayId, mirror.Level));
        Assert.Equal((2, 1, 3, 2048, MiB), (mirror.Places, mirror.Place, mirror.Events, mirror.DataStart, mirror.DataLength));
    }

    [Fact]
    public void Highpoint_in_both_generations()
    {
        var older = Only(Scan(Controllers.HighpointOld()));
        Assert.Equal((MetadataKind.Highpoint, "12345678", RaidLevel.Raid0, 3, 2, 64 * KiB), (older.Kind, older.ArrayId, older.Level, older.Places, older.Place, older.ChunkSize));
        var newer = Only(Scan(Controllers.HighpointNew()));
        Assert.Equal((MetadataKind.Highpoint, "9abcdef0", RaidLevel.Raid5, 4, 3, 64 * KiB), (newer.Kind, newer.ArrayId, newer.Level, newer.Places, newer.Place, newer.ChunkSize));
    }

    [Fact]
    public void Lsi_in_both_versions()
    {
        var older = Only(Scan(Controllers.LsiOld()));
        Assert.Equal((MetadataKind.LsiMegaRaid, "5f000000:1", RaidLevel.Raid1, 2, 1), (older.Kind, older.ArrayId, older.Level, older.Places, older.Place));
        var newer = Only(Scan(Controllers.LsiNew()));
        Assert.Equal((MetadataKind.LsiMegaRaid, "5e000000:0", RaidLevel.Raid0, 2, 1, 64 * KiB), (newer.Kind, newer.ArrayId, newer.Level, newer.Places, newer.Place, newer.ChunkSize));
    }

    [Fact]
    public void Adaptec()
    {
        var member = Only(Scan(Controllers.Adaptec()));
        Assert.Equal((MetadataKind.Adaptec, "cafe0001", "HostRAID"), (member.Kind, member.ArrayId, member.ArrayName));
        Assert.Equal((RaidLevel.Raid0, 2, 1, 64 * KiB, 6), (member.Level, member.Places, member.Place, member.ChunkSize, member.Events));
    }

    // ---- Damaged and hostile content ---------------------------------------------------------------------------------------

    [Fact]
    public void Empty_random_and_tiny_disks_have_no_memberships()
    {
        Assert.Empty(Scan(new byte[8 * MiB], (MiB, MiB), (-5, 10), (100L * MiB, MiB), (0, 0)));

        var random = new byte[2 * MiB];
        new Random(1).NextBytes(random);
        Assert.Empty(Scan(random, (64 * KiB, MiB)));
        for (var length = 0; length < 70 * KiB; length += length < 1100 ? 1 : 509)
        {
            Assert.Empty(Scan(random[..length], (0, length), (512, length)));
        }
    }

    [Fact]
    public void A_disk_that_cannot_be_read_has_none() =>
        Assert.Empty(MetadataScanner.Scan(new DefectiveSource(new Md().Version1(), 0, long.MaxValue), [(0, MiB)]));

    [Fact]
    public void A_defect_in_one_copy_leads_to_the_next()
    {
        Assert.Equal(1, Only(MetadataScanner.Scan(new DefectiveSource(new Ddf { Disk = 1 }.Build(), Ddf.Primary, 512), [])).Place);
        Assert.Equal(100, Only(MetadataScanner.Scan(new DefectiveSource(Zfs.RaidZ(0, 100), 0, 512 * KiB), [])).Events);
        Assert.Equal(RaidLevel.Pool, Only(MetadataScanner.Scan(new DefectiveSource(Btrfs.Device(1), MiB, MiB), [])).Level);
    }

    public static TheoryData<string> Samples => [.. Sample.All().Select(sample => sample.Name)];

    /// <summary>Numbers are changed in the metadata, mostly to extremes, and the checksums put right again: so the hostile values get past them.</summary>
    [Theory]
    [MemberData(nameof(Samples))]
    public void No_mutation_of_the_metadata_throws(string name)
    {
        var sample = Sample.All().Single(candidate => candidate.Name == name);
        Assert.NotEmpty(Scan(sample.Disk, sample.Partitions));

        var random = new Random(name.Sum(character => character));
        for (var round = 0; round < 2000; round++)
        {
            var (start, length) = sample.Regions[random.Next(sample.Regions.Length)];
            var original = sample.Disk.AsSpan(start, length).ToArray();
            for (var change = random.Next(1, 5); change > 0; change--)
            {
                Mutate(random, sample.Disk.AsSpan(start, length));
            }

            if (random.Next(5) != 0)
            {
                sample.Sign(sample.Disk);
            }

            foreach (var member in Scan(sample.Disk, sample.Partitions))
            {
                Assert.True(member is { ArrayId.Length: > 0, ChunkSize: >= 0, DataLength: >= 0, ArraySize: >= 0, DataStart: >= 0, Places: >= 0, Events: >= 0, Place: >= -1 }, $"{name}: {member}");
                Assert.True(member.Place < Math.Max(1, member.Places), $"{name}: place {member.Place} of {member.Places}");
            }

            original.CopyTo(sample.Disk, start);
            sample.Sign(sample.Disk);
        }

        for (var round = 0; round < 200; round++)
        {
            _ = Scan(sample.Disk[..random.Next(sample.Disk.Length)], sample.Partitions);
        }
    }

    private static void Mutate(Random random, Span<byte> region)
    {
        uint[] extremes = [0, 1, 2, 0x7F, 0xFF, 0xFFFF, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF, 0xFFFFFFF0, 512, 4096];
        var offset = random.Next(region.Length);
        switch (random.Next(5))
        {
            case 0:
                region[offset] = (byte)random.Next(256);
                break;
            case 1:
                region[offset] ^= (byte)(1 << random.Next(8));
                break;
            case 2 when offset + 4 <= region.Length:
                BinaryPrimitives.WriteUInt32LittleEndian(region[offset..], extremes[random.Next(extremes.Length)]);
                break;
            case 3 when offset + 8 <= region.Length:
                BinaryPrimitives.WriteUInt64BigEndian(region[offset..], ulong.MaxValue >> random.Next(64));
                break;
            default:
                region.Slice(offset, Math.Min(random.Next(1, 64), region.Length - offset)).Fill((byte)(random.Next(2) * 255));
                break;
        }
    }

    // ---- Real arrays -----------------------------------------------------------------------------------------------------

    /// <summary>Skipped silently when the fixtures are not there: making them needs Linux.</summary>
    [Fact]
    public void Real_arrays_are_read_as_their_own_tools_read_them()
    {
        var root = Path.Combine(Repository.Root, "tests", "fixtures", "data");
        foreach (var folder in Directory.Exists(root) ? Directory.GetDirectories(root).Order() : Enumerable.Empty<string>())
        {
            var file = Path.Combine(folder, "expected.json");
            if (File.Exists(file))
            {
                using var expected = JsonDocument.Parse(File.ReadAllText(file));
                CheckFixture(folder, expected.RootElement);
            }
        }
    }

    private static void CheckFixture(string folder, JsonElement expected)
    {
        var partitions = expected.GetProperty("partitions").EnumerateArray().Select(partition => (partition.GetProperty("start").GetInt64(), partition.GetProperty("length").GetInt64())).ToArray();
        foreach (var member in expected.GetProperty("members").EnumerateArray())
        {
            var file = member.GetProperty("file").GetString()!;
            var found = MetadataScanner.Scan(new MemorySource(Unpack(Path.Combine(folder, file))), partitions, member.GetProperty("serial").GetString()!);
            foreach (var wanted in member.GetProperty("memberships").EnumerateArray())
            {
                var kind = Enum.Parse<MetadataKind>(wanted.GetProperty("kind").GetString()!);
                var id = wanted.GetProperty("arrayId").GetString()!;
                var where = $"{Path.GetFileName(folder)}/{file}: {kind} {id}; found {string.Join(", ", found.Select(candidate => $"{candidate.Kind} {candidate.ArrayId}"))}";
                var match = found.SingleOrDefault(candidate => candidate.Kind == kind && candidate.ArrayId.Equals(id, StringComparison.OrdinalIgnoreCase));
                Assert.True(match is not null, where);
                CompareFixture(wanted, match, where);
            }
        }
    }

    private static void CompareFixture(JsonElement wanted, Membership match, string where)
    {
        (string Name, object Found)[] fields =
        [
            ("format", match.Format), ("name", match.ArrayName), ("level", match.Level), ("layout", match.MdLayout), ("places", match.Places), ("place", match.Place), ("role", match.Role),
            ("chunk", match.ChunkSize), ("events", match.Events), ("memberId", match.MemberId), ("dataStart", match.DataStart), ("dataLength", match.DataLength), ("arraySize", match.ArraySize),
        ];
        foreach (var (name, found) in fields)
        {
            var isOpen = name == "level" && match is { Kind: MetadataKind.Btrfs, Level: RaidLevel.Pool }; // not every device holds the tree that tells it
            if (!isOpen && wanted.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
            {
                Assert.True(string.Equals($"{value}", $"{found}", StringComparison.OrdinalIgnoreCase), $"{where}: {name} is {found}, not {value}");
            }
        }
    }

    internal static byte[] Unpack(string file)
    {
        using Stream packed = file.EndsWith(".br", StringComparison.Ordinal) ? new BrotliStream(File.OpenRead(file), CompressionMode.Decompress) : new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        packed.CopyTo(raw);
        return raw.ToArray();
    }

    // ---- Help ------------------------------------------------------------------------------------------------------------

    private static IReadOnlyList<Membership> Scan(byte[] disk, params (long Start, long Length)[] partitions) => MetadataScanner.Scan(new MemorySource(disk), partitions);

    private static Membership Only(IReadOnlyList<Membership> found) => Assert.Single(found);

    /// <summary>A large disk of which only some places hold something.</summary>
    private sealed class SparseSource(long length) : IBlockSource, IEnumerable
    {
        private readonly List<(long Offset, byte[] Data)> _parts = [];

        public long Length => length;

        public int SectorSize => 512;

        public void Add(long offset, byte[] data) => _parts.Add((offset, data));

        public byte[] Read(long offset, int count)
        {
            if (offset < 0 || offset >= length)
            {
                return [];
            }

            var result = new byte[Math.Min(count, length - offset)];
            foreach (var (start, data) in _parts)
            {
                var from = Math.Max(start, offset);
                var to = Math.Min(start + data.Length, offset + result.Length);
                if (from < to)
                {
                    data.AsSpan((int)(from - start), (int)(to - from)).CopyTo(result.AsSpan((int)(from - offset)));
                }
            }

            return result;
        }

        public IEnumerator GetEnumerator() => _parts.GetEnumerator();
    }

    /// <summary>A disk with a defect: every read that touches it fails.</summary>
    private sealed class DefectiveSource(byte[] data, long defect, long size) : IBlockSource
    {
        private readonly MemorySource _source = new(data);

        public long Length => _source.Length;

        public int SectorSize => 512;

        public byte[] Read(long offset, int count) =>
            offset + count > defect && offset - defect < size ? throw new IOException("defect") : _source.Read(offset, count);
    }
}

// ---- Builders --------------------------------------------------------------------------------------------------------------

/// <summary>Puts numbers and texts into a disk.</summary>
file static class Bytes
{
    public const int MiB = 1024 * 1024;

    public static void Put8(this byte[] data, int offset, int value) => data[offset] = (byte)value;

    public static void Put16(this byte[] data, int offset, int value, bool isBigEndian = false) => Put(data.AsSpan(offset, 2), (ulong)value, isBigEndian);

    public static void Put32(this byte[] data, int offset, long value, bool isBigEndian = false) => Put(data.AsSpan(offset, 4), (ulong)value, isBigEndian);

    public static void Put64(this byte[] data, int offset, long value, bool isBigEndian = false) => Put(data.AsSpan(offset, 8), (ulong)value, isBigEndian);

    public static void Put(this byte[] data, int offset, ReadOnlySpan<byte> bytes) => bytes.CopyTo(data.AsSpan(offset));

    public static void PutText(this byte[] data, int offset, string text) => Encoding.ASCII.GetBytes(text).CopyTo(data, offset);

    public static uint Get32(this byte[] data, int offset, bool isBigEndian = false) =>
        isBigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset)) : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));

    public static long Get64(this byte[] data, int offset) => BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(offset));

    /// <summary>A CRC bit by bit, without the final inversion.</summary>
    public static uint Crc(ReadOnlySpan<byte> data, uint start = 0xFFFFFFFF, uint polynomial = 0xEDB88320)
    {
        foreach (var value in data)
        {
            start ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                start = (start >> 1) ^ ((start & 1) * polynomial);
            }
        }

        return start;
    }

    private static void Put(Span<byte> target, ulong value, bool isBigEndian)
    {
        for (var index = 0; index < target.Length; index++)
        {
            target[isBigEndian ? target.Length - 1 - index : index] = (byte)(value >> (index * 8));
        }
    }
}

/// <summary>A disk with the metadata of a format: where that lies, and how to put its checksums right after a change.</summary>
file sealed record Sample(string Name, byte[] Disk, (long Start, long Length)[] Partitions, (int Start, int Length)[] Regions, Action<byte[]> Sign)
{
    private const int MiB = Bytes.MiB;

    public static IEnumerable<Sample> All()
    {
        yield return new Sample("md 1.2", new Md().Version1(), [], [(4096, 300)], disk => Md.Sign1(disk, 4096));
        yield return new Sample("md 1.0", new Md { Version = "1.0" }.Version1(), [(MiB, MiB)], [(2 * MiB - 8192, 300)], disk => Md.Sign1(disk, 2 * MiB - 8192));
        yield return new Sample("md 0.90", new Md().Version0(), [], [(2 * MiB - 65536, 300), (2 * MiB - 65536 + 3968, 128)], disk => Md.Sign0(disk, 2 * MiB - 65536, false));
        yield return new Sample("LVM", Lvm.Volume(0, 5), [], [(512, 200), (Lvm.AreaStart, 80), (Lvm.AreaStart + 512, 1200)], Lvm.Sign);
        yield return new Sample("DDF", new Ddf { Disk = 1, HasSecondary = false }.Build(), [], [(Ddf.Primary, 260), (Ddf.Primary + 1024, 400), (Ddf.Primary + 2048, 200),
            (Ddf.Primary + Ddf.ConfigurationSector * 512, 90), (Ddf.Primary + Ddf.ConfigurationSector * 512 + 512, 192), (Ddf.Length - 512, 260)], Ddf.Sign);
        yield return new Sample("DDF spare", new Ddf { Disk = 3, HasSecondary = false }.Build(), [], [(Ddf.Primary, 260), (Ddf.Primary + 1024, 400), (Ddf.Primary + 2048, 200)], Ddf.Sign);
        yield return new Sample("IMSM", Imsm.Member(), [], [(2 * MiB - 1024, 512), (2 * MiB - 1536, 260)], Imsm.Sign);
        yield return new Sample("ZFS", Zfs.OneLabel(), [], [(16 * 1024, 1500), (128 * 1024 + 3072, 64)], disk => Zfs.Sign(disk, 0));
        yield return new Sample("Btrfs", Btrfs.Device(1), [], [(65536 + 32, 300), (65536 + 0x32B, 140), (MiB + 16384, 700)], disk => Btrfs.Sign(disk, 65536));
        yield return new Sample("LDM", Ldm.Disk(1, false), [], [(6 * 512, 400), (Ldm.DatabaseStart + 512, 120), (Ldm.DatabaseStart + 17 * 512, 220), (Ldm.DatabaseStart + 18 * 512, 700)], _ => { });
        yield return new Sample("Storage Spaces", Spaces.Disk(), [(MiB, 3 * MiB)], [(MiB, 128), (MiB + 4096, 128), (MiB + 4096 + 512, 512)], disk => Spaces.Sign(disk, MiB));
        yield return new Sample("JMicron", Controllers.JMicron(), [], [(2 * MiB - 512, 128)], Controllers.SignJMicron);
        yield return new Sample("Nvidia", Controllers.Nvidia(), [], [(2 * MiB - 1024, 120)], Controllers.SignNvidia);
        yield return new Sample("Silicon Image", Controllers.SiliconImage(), [], [(2 * MiB - 512 + 100, 220)], Controllers.SignSiliconImage);
        yield return new Sample("VIA", Controllers.Via(), [], [(2 * MiB - 512, 51)], Controllers.SignVia);
        yield return new Sample("Promise", Controllers.Promise(), [], [(2 * MiB - 63 * 512 + 510, 400)], disk => Controllers.SignPromise(disk, 63));
        yield return new Sample("HPT37x", Controllers.HighpointOld(), [], [(9 * 512 + 30, 60)], _ => { });
        yield return new Sample("HPT45x", Controllers.HighpointNew(), [], [(2 * MiB - 11 * 512, 160)], _ => { });
        yield return new Sample("LSI 2", Controllers.LsiOld(), [], [(2 * MiB - 512, 512)], _ => { });
        yield return new Sample("LSI 3", Controllers.LsiNew(), [], [(2 * MiB - 512, 512)], Controllers.SignLsiNew);
        yield return new Sample("Adaptec", Controllers.Adaptec(), [], [(2 * MiB - 512, 300), (2 * MiB - 17 * 512, 300)], _ => { });
    }
}

/// <summary>A member of an md array (include/uapi/linux/raid/md_p.h).</summary>
file sealed class Md
{
    private const uint Magic = 0xA92B4EFC;

    public int Length { get; init; } = 2 * Bytes.MiB;

    public string Version { get; init; } = "1.2";

    public byte[] Uuid { get; init; } = Convert.FromHexString("00112233445566778899aabbccddeeff");

    public string Name { get; init; } = "DiskStation:2";

    public int Level { get; init; } = 5;

    public int Layout { get; init; } = 2;

    public int Disks { get; init; } = 4;

    public int Device { get; init; }

    public ushort[] Roles { get; init; } = [0, 1, 2, 3];

    public long Events { get; init; } = 1;

    public long Created { get; init; } = 1_790_000_000;

    public long UsedKiB { get; init; } = 1024;

    public long? RecoveredSectors { get; init; }

    public long? SuperblockSector { get; init; }

    public bool IsBigEndian { get; init; }

    public bool IsFaulty { get; init; }

    public byte[] Version1()
    {
        var disk = new byte[Length];
        var start = Version switch { "1.0" => (Length & ~4095) - 8192, "1.1" => 0, _ => 4096 };
        var block = new byte[256 + Roles.Length * 2];
        block.Put32(0, Magic);
        block.Put32(4, 1);
        block.Put32(8, RecoveredSectors is null ? 0 : 2);
        block.Put(16, Uuid);
        block.PutText(32, Name);
        block.Put64(64, Created);
        block.Put32(72, Level);
        block.Put32(76, Layout);
        block.Put64(80, UsedKiB * 2);
        block.Put32(88, 128); // 64 KiB
        block.Put32(92, Disks);
        block.Put64(128, Version == "1.0" ? 0 : 256);
        block.Put64(136, UsedKiB * 2 + 64);
        block.Put64(144, SuperblockSector ?? start / 512);
        block.Put64(152, RecoveredSectors ?? 0);
        block.Put32(160, Device);
        block.Put(168, [.. Enumerable.Repeat((byte)(Device + 1), 16)]);
        block.Put64(192, 1_794_694_400 | 5L << 40);
        block.Put64(200, Events);
        block.Put32(220, Roles.Length);
        for (var index = 0; index < Roles.Length; index++)
        {
            block.Put16(256 + index * 2, Roles[index]);
        }

        block.CopyTo(disk, start);
        Sign1(disk, start);
        return disk;
    }

    public static void Sign1(byte[] disk, int start)
    {
        var roles = disk.Get32(start + 220);
        var size = roles > 1920 ? 256 : 256 + (int)roles * 2;
        disk.Put32(start + 216, 0);
        ulong sum = 0;
        for (var offset = 0; offset < size; offset += 4)
        {
            sum += offset + 4 <= size ? disk.Get32(start + offset) : BinaryPrimitives.ReadUInt16LittleEndian(disk.AsSpan(start + offset));
        }

        disk.Put32(start + 216, (uint)(sum + (sum >> 32)));
    }

    public byte[] Version0()
    {
        var disk = new byte[Length];
        var start = (Length & ~65535) - 65536;
        void Word(int index, long value) => disk.Put32(start + index * 4, value, IsBigEndian);
        Word(0, Magic);
        Word(2, 90);
        for (var index = 0; index < 4; index++)
        {
            Word(index == 0 ? 5 : 12 + index, BinaryPrimitives.ReadUInt32BigEndian(Uuid.AsSpan(index * 4)));
        }

        Word(6, Created);
        Word(7, Level);
        Word(8, UsedKiB);
        Word(9, Disks);
        Word(10, Disks);
        Word(32, 1_794_694_400);
        Word(IsBigEndian ? 40 : 39, Events & 0xFFFFFFFF);
        Word(IsBigEndian ? 39 : 40, Events >> 32);
        Word(64, Layout);
        Word(65, 65536);
        Word(992, Device);
        Word(995, Device);
        Word(996, IsFaulty ? 1 : Device < Disks ? 6 : 0);
        Sign0(disk, start, IsBigEndian);
        return disk;
    }

    public static void Sign0(byte[] disk, int start, bool isBigEndian)
    {
        disk.Put32(start + 152, 0);
        ulong sum = 0;
        for (var offset = 0; offset < 4096; offset += 4)
        {
            sum += disk.Get32(start + offset, isBigEndian);
        }

        disk.Put32(start + 152, (uint)(sum + (sum >> 32)), isBigEndian);
    }
}

/// <summary>A physical volume of LVM2 (lib/label/label.h, lib/format_text/layout.h).</summary>
file static class Lvm
{
    public const int AreaStart = 4096;
    public const int AreaSize = 64 * 1024;

    public const string GroupId = "QfG8bH-1aBc-2dEf-3gHi-4jKl-5mNo-6pQrSt";

    public static readonly string[] VolumeIds = ["aaaaaa-1aBc-2dEf-3gHi-4jKl-5mNo-VOLUM0", "bbbbbb-1aBc-2dEf-3gHi-4jKl-5mNo-VOLUM1"];

    private const uint InitialCrc = 0xF597A6CF;

    public static byte[] Volume(int index, int sequence, int textOffset = 512, bool hasText = true, bool isInUse = true)
    {
        var disk = new byte[4 * Bytes.MiB];
        disk.PutText(512, "LABELONE");
        disk.Put64(512 + 8, 1);
        disk.Put32(512 + 20, 32);
        disk.PutText(512 + 24, "LVM2 001");
        disk.PutText(512 + 32, VolumeIds[index].Replace("-", ""));
        disk.Put64(512 + 64, disk.Length);
        disk.Put64(512 + 72, Bytes.MiB); // the data area, then an empty entry
        disk.Put64(512 + 104, AreaStart); // the metadata area, then an empty entry
        disk.Put64(512 + 112, AreaSize);
        disk.Put32(512 + 136, 2);
        disk.Put32(512 + 140, isInUse ? 1 : 0);

        disk.Put(AreaStart + 4, " LVM2 x[5A%r0N*>"u8);
        disk.Put32(AreaStart + 20, 1);
        disk.Put64(AreaStart + 24, AreaStart);
        disk.Put64(AreaStart + 32, AreaSize);
        if (hasText)
        {
            disk.Put64(AreaStart + 40, textOffset);
            disk.Put64(AreaStart + 48, WriteText(disk, sequence, textOffset));
        }

        Sign(disk);
        return disk;
    }

    /// <summary>One version of the description, over the end of the ring when it does not fit.</summary>
    public static int WriteText(byte[] disk, int sequence, int offset)
    {
        var volumes = string.Concat(VolumeIds.Select((id, index) =>
            $"pv{index} {{\nid = \"{id}\"\ndevice = \"/dev/sd{(char)('b' + index)}\"\t# Hint only\n\nstatus = [\"ALLOCATABLE\"]\nflags = []\ndev_size = 8192\npe_start = 2048\npe_count = 2\n}}\n\n"));
        var text = $"vg1 {{\nid = \"{GroupId}\"\nseqno = {sequence}\nformat = \"lvm2\"\t\t\t# informational\nstatus = [\"RESIZEABLE\", \"READ\", \"WRITE\"]\nflags = []\nextent_size = 8192\t\t# 4 Megabytes\n"
            + $"max_lv = 0\nmax_pv = 0\nmetadata_copies = 0\n\nphysical_volumes {{\n\n{volumes}}}\n\nlogical_volumes {{\n\ndata {{\nid = \"{GroupId}\"\nstatus = [\"READ\", \"WRITE\"]\n}}\n}}\n\n}}\n"
            + "# Generated by LVM2 version 2.03.16 \"quoted {\"\n\ncontents = \"Text Format Volume Group\"\nversion = 1\n\ndescription = \"Write from vgcreate \\\"x\\\".\"\n\ncreation_time = 1790000000\t# now\n\n\0";
        for (var index = 0; index < text.Length; index++)
        {
            var position = offset + index;
            disk[AreaStart + (position < AreaSize ? position : position - AreaSize + 512)] = (byte)text[index];
        }

        return text.Length;
    }

    public static void Sign(byte[] disk)
    {
        var (offset, size) = (disk.Get64(AreaStart + 40), disk.Get64(AreaStart + 48));
        if (offset is >= 512 and < AreaSize && size is > 0 and < AreaSize - 512)
        {
            var first = (int)Math.Min(size, AreaSize - offset);
            var crc = Bytes.Crc(disk.AsSpan(AreaStart + (int)offset, first), InitialCrc);
            disk.Put32(AreaStart + 56, Bytes.Crc(disk.AsSpan(AreaStart + 512, (int)size - first), crc));
        }

        disk.Put32(AreaStart, Bytes.Crc(disk.AsSpan(AreaStart + 4, 508), InitialCrc));
        disk.Put32(512 + 16, Bytes.Crc(disk.AsSpan(512 + 20, 492), InitialCrc));
    }
}

/// <summary>A disk of a controller with DDF: three members and a global spare, or four members of a RAID 10.</summary>
file sealed class Ddf
{
    public const int Length = 2 * Bytes.MiB;
    public const int Primary = Length - 512 * 1024;
    public const int Secondary = Length - 256 * 1024;
    public const int ConfigurationSector = 6;

    private const int MembersPerRecord = 16;

    public int Disk { get; init; }

    public bool IsRaid10 { get; init; }

    public int FailedDisk { get; init; } = -1;

    public int SecondarySequence { get; init; } = 21;

    public bool HasSecondary { get; init; } = true;

    public string Vendor { get; init; } = "Linux-MD";

    public int Volume { get; init; } = 1;

    private byte[] VolumeGuid
    {
        get
        {
            var guid = new byte[24];
            guid.PutText(0, "LSI     ");
            guid.Put32(8, 0x10000079, true);
            guid.Put32(12, 0x10280000, true);
            guid.Put32(20, Volume, true);
            return guid;
        }
    }

    public byte[] Build()
    {
        var disk = new byte[Length];
        WriteHeader(disk, Primary, 1, 21);
        WriteSections(disk, Primary);
        if (HasSecondary)
        {
            WriteHeader(disk, Secondary, 2, SecondarySequence);
            WriteSections(disk, Secondary);
        }

        WriteHeader(disk, Length - 512, 0, 0xFFFFFFFF);
        Sign(disk);
        return disk;
    }

    /// <summary>Every structure has its CRC (from zero, not inverted) in the second word and counts that as FF.</summary>
    public static void Sign(byte[] disk)
    {
        foreach (var (start, size) in new[] { Primary, Secondary }.SelectMany(start => new[] { (start, 512), (start + 512, 512), (start + 1024, 1024), (start + 2048, 1024), (start + 3072, 1024),
                     (start + 4096, 1024), (start + 5120, 512) }).Append((Length - 512, 512)))
        {
            disk.Put32(start + 4, 0xFFFFFFFF);
            disk.Put32(start + 4, Bytes.Crc(disk.AsSpan(start, size), 0), true);
        }
    }

    private static void WriteHeader(byte[] disk, int start, int type, long sequence)
    {
        disk.AsSpan(start, 512).Fill(0xFF);
        disk.Put32(start, 0xDE11DE11, true);
        disk.PutText(start + 8, "Linux-MD0123456789ABCDEF");
        disk.PutText(start + 32, "01.02.00");
        disk.Put32(start + 40, sequence, true);
        disk.Put32(start + 44, 1_451_692_800 - 100, true);
        disk.Put8(start + 48, 0);
        disk.Put64(start + 96, Primary / 512, true);
        disk.Put64(start + 104, Secondary / 512, true);
        disk.Put8(start + 112, type);
        disk.Put16(start + 128, 15, true);
        disk.Put16(start + 130, 15, true);
        disk.Put16(start + 132, 2, true);
        disk.Put16(start + 134, 2, true);
        disk.Put16(start + 136, MembersPerRecord, true);
        (int Offset, int Length)[] sections = [(1, 1), (2, 2), (4, 2), (ConfigurationSector, 4), (10, 1)];
        for (var index = 0; index < sections.Length; index++)
        {
            disk.Put32(start + 192 + index * 8, sections[index].Offset, true);
            disk.Put32(start + 196 + index * 8, sections[index].Length, true);
        }
    }

    private void WriteSections(byte[] disk, int start)
    {
        disk.Put32(start + 512, 0xAD111111, true);
        disk.PutText(start + 512 + 8, Vendor);

        var physical = start + 1024;
        disk.AsSpan(physical, 1024).Fill(0xFF);
        disk.Put32(physical, 0x22222222, true);
        for (var index = 0; index < 4; index++)
        {
            var entry = physical + 64 + index * 64;
            disk.PutText(entry, $"ATA     SERIAL-NUMBER--{index}");
            disk.Put32(entry + 24, Reference(index), true);
            disk.Put16(entry + 28, index == 3 && !IsRaid10 ? 4 : 2, true);
            disk.Put16(entry + 30, index == FailedDisk ? 3 : 1, true);
        }

        var volumes = start + 2048;
        disk.AsSpan(volumes, 1024).Fill(0xFF);
        disk.Put32(volumes, 0xDDDDDDDD, true);
        disk.Put(volumes + 64, VolumeGuid);
        disk.PutText(volumes + 64 + 48, "data            ");

        if (IsRaid10)
        {
            WriteRaid10(disk, start + 3072, 1 - Disk / 2); // the other half first
            WriteRaid10(disk, start + 4096, Disk / 2);
        }
        else if (Disk < 3)
        {
            WriteRecord(disk, start + 3072, level: 5, qualifier: 3, first: 0, count: 3, group: 0, groups: 1, secondary: 0xFF, arrayBlocks: 4096);
        }

        disk.Put32(start + 5120, 0x33333333, true);
        disk.Put32(start + 5120 + 32, Reference(Disk), true);
    }

    private void WriteRaid10(byte[] disk, int start, int group) =>
        WriteRecord(disk, start, level: 1, qualifier: 0, first: group * 2, count: 2, group, groups: 2, secondary: 3, arrayBlocks: 2048);

    private void WriteRecord(byte[] disk, int start, int level, int qualifier, int first, int count, int group, int groups, int secondary, int arrayBlocks)
    {
        disk.AsSpan(start, 1024).Fill(0xFF);
        disk.Put32(start, 0xEEEEEEEE, true);
        disk.Put(start + 8, VolumeGuid);
        disk.Put32(start + 32, 1_451_692_800, true);
        disk.Put32(start + 36, 1, true);
        disk.Put16(start + 64, count, true);
        disk.Put8(start + 66, 7); // 512 bytes << 7
        disk.Put8(start + 67, level);
        disk.Put8(start + 68, qualifier);
        disk.Put8(start + 69, groups);
        disk.Put8(start + 70, group);
        disk.Put8(start + 71, secondary);
        disk.Put64(start + 72, 2048, true);
        disk.Put64(start + 80, arrayBlocks, true);
        for (var index = 0; index < count; index++)
        {
            var slot = index + 1; // the first entry stays unused
            disk.Put32(start + 512 + slot * 4, Reference(first + index), true);
            disk.Put64(start + 512 + MembersPerRecord * 4 + slot * 8, 2048, true);
        }
    }

    private static long Reference(int index) => 0xAA000000 + index;
}

/// <summary>A disk of Intel RST (super-intel.c): four disks with a RAID 5 and a RAID 10 on them.</summary>
file static class Imsm
{
    private const int Length = 2 * Bytes.MiB;

    /// <summary>Sixteen characters, what is left of the serial numbers in the test.</summary>
    public static string Serial(int index) => $"WX{1000 + index}90ABCDEFGH";

    public static byte[] Member()
    {
        var block = new byte[1024];
        WriteHeader(block, size: 0xD8 + 4 * 48 + 2 * 176, disks: 4, volumes: 2);
        for (var index = 0; index < 4; index++)
        {
            block.PutText(0xD8 + index * 48, Serial(index));
            block.Put32(0xD8 + index * 48 + 24, 2);
        }

        WriteVolume(block, 0xD8 + 4 * 48, "Volume0", 5, 256, 0, 1024, 3072, [0, 1, 2, 3]);
        WriteVolume(block, 0xD8 + 4 * 48 + 176, "Volume1", 1, 128, 2048, 512, 1024, [3, 2, 1, 0]);
        return Write(block);
    }

    public static byte[] Spare()
    {
        var block = new byte[512];
        WriteHeader(block, size: 0xD8 + 48, disks: 1, volumes: 0);
        block.PutText(0xD8, "SPARE-1");
        block.Put32(0xD8 + 24, 1);
        return Write(block);
    }

    /// <summary>The first sector of the block is the second to last of the disk, the rest lies before it.</summary>
    public static void Sign(byte[] disk)
    {
        var anchor = disk.Length - 1024;
        var size = disk.Get32(anchor + 0x24);
        if (size is < 264 or > 1024)
        {
            return;
        }

        disk.Put32(anchor + 0x20, 0);
        uint sum = 0;
        for (var offset = 0; offset + 4 <= size; offset += 4)
        {
            sum += disk.Get32(offset < 512 ? anchor + offset : anchor - 512 + offset - 512);
        }

        disk.Put32(anchor + 0x20, sum);
    }

    private static byte[] Write(byte[] block)
    {
        var disk = new byte[Length];
        block.AsSpan(0, 512).CopyTo(disk.AsSpan(Length - 1024));
        block.AsSpan(512).CopyTo(disk.AsSpan(Length - 1024 - (block.Length - 512)));
        Sign(disk);
        return disk;
    }

    private static void WriteHeader(byte[] block, int size, int disks, int volumes)
    {
        block.PutText(0, "Intel Raid ISM Cfg Sig. 1.3.00");
        block.Put32(0x24, size);
        block.Put32(0x28, 0x1234);
        block.Put32(0x2C, 321);
        block.Put8(0x38, disks);
        block.Put8(0x39, volumes);
        block.Put32(0x40, 0x5678);
    }

    private static void WriteVolume(byte[] block, int start, string name, int level, int strip, int first, int blocks, int size, int[] order)
    {
        block.PutText(start, name);
        block.Put32(start + 16, size);
        var map = start + 112;
        block.Put32(map, first);
        block.Put32(map + 4, blocks);
        block.Put16(map + 12, strip);
        block.Put8(map + 15, level);
        block.Put8(map + 16, order.Length);
        block.Put8(map + 18, 0xFF);
        for (var index = 0; index < order.Length; index++)
        {
            block.Put32(map + 48 + index * 4, order[index]);
        }
    }
}

/// <summary>A device of a ZFS pool: the labels with their nvlist in XDR.</summary>
file static class Zfs
{
    private const int LabelSize = 256 * 1024;
    private const int BlockSize = 112 * 1024;

    public static byte[] RaidZ(int index, ulong transaction)
    {
        var disk = new byte[8 * Bytes.MiB];
        for (var label = 0; label < 4; label++)
        {
            WriteLabel(disk, label, RaidZConfiguration(index, transaction));
        }

        return disk;
    }

    public static byte[] OneLabel()
    {
        var disk = new byte[2 * Bytes.MiB];
        WriteLabel(disk, 0, RaidZConfiguration(1, 100));
        return disk;
    }

    public static (string, object)[] RaidZConfiguration(int index, ulong transaction) => Configuration("raidz", 1000 + (ulong)index, [1000, 1001, 1002], transaction);

    public static (string, object)[] Configuration(string type, ulong own, params ulong[] children) => Configuration(type, own, children, 100);

    public static (string, object)[] Configuration(string type, ulong own, bool isLog) => Configuration(type, own, [], 100, isLog);

    private static (string, object)[] Configuration(string type, ulong own, ulong[] children, ulong transaction, bool isLog = false) =>
    [
        ("version", 5000UL),
        ("name", "tank"),
        ("state", 0UL),
        ("txg", transaction),
        ("pool_guid", 777UL),
        ("hostname", "truenas"),
        ("top_guid", 888UL),
        ("guid", own),
        ("vdev_children", 2UL),
        ("vdev_tree", (ValueTuple<string, object>[])
        [
            ("type", type),
            ("id", 0UL),
            ("guid", 888UL),
            ("nparity", children.Length >= 5 ? 3UL : 1UL),
            ("asize", 9UL * Bytes.MiB),
            ("is_log", isLog ? 1UL : 0UL),
            ("children", children.Select((guid, index) => ((string, object)[])[("type", "disk"), ("id", (ulong)index), ("guid", guid), ("path", $"/dev/sd{index}")]).ToArray()),
        ]),
        ("features_for_read", (ValueTuple<string, object>[])[("com.delphix:hole_birth", true)]),
    ];

    public static void WriteLabel(byte[] disk, int label, (string, object)[] configuration)
    {
        var start = label < 2 ? label * LabelSize : disk.Length - (4 - label) * LabelSize;
        disk.AsSpan(start, LabelSize).Clear();
        disk.Put(start + 16 * 1024, [1, 1, 0, 0, .. List(configuration)]);
        foreach (var (slot, transaction, time) in new[] { (3, 90L, 1_790_000_500L), (4, 80L, 1_790_000_100L) })
        {
            disk.Put64(start + LabelSize / 2 + slot * 1024, 0x00BAB10C);
            disk.Put64(start + LabelSize / 2 + slot * 1024 + 16, transaction);
            disk.Put64(start + LabelSize / 2 + slot * 1024 + 32, time);
        }

        Sign(disk, start);
    }

    /// <summary>A SHA-256 over the block with its position in place of the checksum, stored as four numbers.</summary>
    public static void Sign(byte[] disk, int label)
    {
        var block = label + 16 * 1024;
        disk.Put64(block + BlockSize - 40, 0x0210DA7AB10C7A11);
        disk.AsSpan(block + BlockSize - 32, 32).Clear();
        disk.Put64(block + BlockSize - 32, block);
        var hash = SHA256.HashData(disk.AsSpan(block, BlockSize));
        for (var index = 0; index < 32; index++)
        {
            disk[block + BlockSize - 32 + index] = hash[index / 8 * 8 + 7 - index % 8];
        }
    }

    private static byte[] List((string Name, object Value)[] values) => [.. Number(0), .. Number(1), .. values.SelectMany(value => Pair(value.Name, value.Value)), .. new byte[8]];

    private static byte[] Pair(string name, object value)
    {
        var (type, count, data) = value switch
        {
            ulong number => (8, 1, [.. Number((uint)(number >> 32)), .. Number((uint)number)]),
            string text => (9, 1, Text(text)),
            (string, object)[] list => (19, 1, List(list)),
            (string, object)[][] lists => (20, lists.Length, [.. lists.SelectMany(List)]),
            _ => (1, 0, Array.Empty<byte>()),
        };
        byte[] body = [.. Text(name), .. Number((uint)type), .. Number((uint)count), .. data];
        return [.. Number((uint)body.Length + 8), .. Number((uint)body.Length + 32), .. body];
    }

    private static byte[] Text(string text) => [.. Number((uint)text.Length), .. Encoding.ASCII.GetBytes(text), .. new byte[(4 - text.Length % 4) % 4]];

    private static byte[] Number(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
}

/// <summary>A device of a Btrfs (include/uapi/linux/btrfs_tree.h) whose chunk tree is mirrored on the first two devices.</summary>
file static class Btrfs
{
    private const long Chunk = 0x1500000;
    private const int NodeSize = 16 * 1024;
    private const ulong Raid1 = 1 << 4;

    public static byte[] Device(int device, int devices = 3, ulong dataProfile = Raid1)
    {
        var disk = new byte[4 * Bytes.MiB];
        Superblock(device, 65536, devices).CopyTo(disk, 65536);
        if (device <= 2)
        {
            WriteTree(disk, device * Bytes.MiB + NodeSize, devices, dataProfile);
        }

        return disk;
    }

    public static byte[] Superblock(int device, long position, int devices = 3)
    {
        var block = new byte[4096];
        block.Put(0x20, Convert.FromHexString("00112233445566778899aabbccddeeff"));
        block.Put64(0x30, position);
        block.Put(0x40, "_BHRfS_M"u8);
        block.Put64(0x48, 50);
        block.Put64(0x58, Chunk + NodeSize);
        block.Put64(0x70, 12 * Bytes.MiB);
        block.Put64(0x88, devices);
        block.Put32(0x90, 4096);
        block.Put32(0x94, NodeSize);
        block.Put32(0xA0, 17 + 48 + 2 * 32);
        block.Put64(0xC9, device);
        block.Put64(0xD1, 4 * Bytes.MiB);
        block.PutText(0x12B, "photos");
        WriteKey(block, 0x32B, 256, 228, Chunk);
        WriteChunk(block, 0x32B + 17, 2 | Raid1);
        Sign(block, 0);
        return block;
    }

    public static void Sign(byte[] disk, int start) => disk.Put32(start, ~Bytes.Crc(disk.AsSpan(start + 32, 4096 - 32), polynomial: 0x82F63B78));

    private static void WriteTree(byte[] disk, int start, int devices, ulong dataProfile)
    {
        disk.Put64(start + 0x30, Chunk + NodeSize);
        disk.Put32(start + 0x60, devices + 2);
        var end = NodeSize - 101;
        for (var index = 0; index < devices + 2; index++)
        {
            var isDevice = index < devices;
            var size = isDevice ? 98 : 48 + 64;
            end -= size;
            var item = start + 101 + index * 25;
            WriteKey(disk, item, isDevice ? 1 : 256, isDevice ? 216 : 228, isDevice ? index + 1 : Chunk + index * 1000L * Bytes.MiB);
            disk.Put32(item + 17, end);
            disk.Put32(item + 21, size);
            if (isDevice)
            {
                disk.Put64(start + 101 + end, index + 1);
            }
            else
            {
                WriteChunk(disk, start + 101 + end, index == devices ? 2 | Raid1 : 1 | dataProfile);
            }
        }
    }

    private static void WriteKey(byte[] data, int offset, long id, int type, long number)
    {
        data.Put64(offset, id);
        data.Put8(offset + 8, type);
        data.Put64(offset + 9, number);
    }

    private static void WriteChunk(byte[] data, int offset, ulong type)
    {
        data.Put64(offset, 8 * Bytes.MiB);
        data.Put64(offset + 16, 65536);
        data.Put64(offset + 24, (long)type);
        data.Put16(offset + 44, 2);
        for (var stripe = 0; stripe < 2; stripe++)
        {
            data.Put64(offset + 48 + stripe * 32, stripe + 1);
            data.Put64(offset + 56 + stripe * 32, (stripe + 1) * Bytes.MiB);
        }
    }
}

/// <summary>A dynamic disk of Windows: 4 MiB with the database in the last one.</summary>
file static class Ldm
{
    public const int DatabaseStart = 3 * Bytes.MiB;

    public static readonly Guid Group = new("11111111-2222-3333-4444-555555555555");

    public static readonly Guid[] Disks = [new("aaaaaaaa-0000-0000-0000-000000000001"), new("aaaaaaaa-0000-0000-0000-000000000002"), new("aaaaaaaa-0000-0000-0000-000000000003")];

    public static byte[] Disk(int index, bool isGpt)
    {
        var disk = new byte[4 * Bytes.MiB];
        var header = isGpt ? disk.Length - 512 : 6 * 512;
        disk.PutText(header, "PRIVHEAD");
        disk.Put16(header + 0x0C, 2, true);
        disk.Put16(header + 0x0E, 12, true);
        disk.Put64(header + 0x10, 132_223_104_000_000_000, true);
        disk.PutText(header + 0x30, Disks[index].ToString());
        disk.PutText(header + 0xB0, Group.ToString());
        disk.PutText(header + 0xF0, "PC-Dg0");
        disk.Put64(header + 0x11B, 2048, true);
        disk.Put64(header + 0x123, 4096, true);
        disk.Put64(header + 0x12B, DatabaseStart / 512, true);
        disk.Put64(header + 0x133, 2048, true);

        disk.PutText(DatabaseStart + 512, "TOCBLOCK");
        disk.PutText(DatabaseStart + 512 + 0x24, "config");
        disk.Put64(DatabaseStart + 512 + 0x2E, 17, true);

        var records = DatabaseStart + 17 * 512;
        disk.PutText(records, "VMDB");
        disk.Put32(records + 4, 5, true);
        disk.Put32(records + 8, 128, true);
        disk.Put32(records + 12, 512, true);
        disk.Put64(records + 0x75, 42, true);
        WriteRecord(disk, records + 512, 0x45, [1, 1, 6, .. "PC-Dg0"u8, .. Group.ToByteArray(bigEndian: true)]);
        WriteRecord(disk, records + 512 + 128, 0x34, [1, 2, 5, .. "Disk1"u8, 36, .. Encoding.ASCII.GetBytes(Disks[0].ToString())]);
        WriteRecord(disk, records + 512 + 256, 0x44, [2, 1, 0, 5, .. "Disk2"u8, .. Disks[1].ToByteArray(bigEndian: true)]);
        WriteRecord(disk, records + 512 + 384, 0x51, [1, 9, 7, .. "Volume1"u8]);
        WriteRecord(disk, records + 512 + 512, 0x34, [1, 4, 5, .. "Disk3"u8, 36, .. Encoding.ASCII.GetBytes(Disks[2].ToString())]);
        return disk;
    }

    private static void WriteRecord(byte[] disk, int offset, int type, byte[] content)
    {
        disk.PutText(offset, "VBLK");
        disk.Put16(offset + 0x0E, 1, true);
        disk.Put8(offset + 0x13, type);
        disk.Put32(offset + 0x14, content.Length, true);
        disk.Put(offset + 0x18, content);
    }
}

/// <summary>A disk of a pool of Storage Spaces: the header and a copy of the pool's store.</summary>
file static class Spaces
{
    public const string Name = "Speicherpool mit langem Namen";

    public static readonly Guid Pool = new("99999999-8888-7777-6666-555555555555");

    public static readonly Guid[] Disks = [new("bbbbbbbb-0000-0000-0000-000000000001"), new("bbbbbbbb-0000-0000-0000-000000000002"), new("bbbbbbbb-0000-0000-0000-000000000003")];

    public static byte[] Disk()
    {
        var disk = new byte[4 * Bytes.MiB];
        Write(disk, Bytes.MiB, 3, 1);
        return disk;
    }

    public static void Write(byte[] disk, int start, int version, int index)
    {
        disk.PutText(start, "SPACEDB ");
        disk.Put16(start + 8, version, true);
        disk.Put16(start + 10, 512, true);
        disk.Put(start + (version == 1 ? 0x10 : 0x20), Pool.ToByteArray(bigEndian: true));
        disk.Put(start + (version == 1 ? 0x20 : 0x30), Disks[index].ToByteArray(bigEndian: true));

        var store = start + 4096;
        disk.PutText(store, "SDBC    ");
        disk.Put16(store + 8, 1, true);
        disk.Put16(store + 10, 512, true);
        disk.Put(store + 0x10, Pool.ToByteArray(bigEndian: true));
        disk.Put32(store + 0x20, 1024, true);
        disk.Put32(store + 0x24, 64, true);
        disk.Put32(store + 0x28, 8 + 7, true);
        disk.Put16(store + 0x30, 1, true);
        disk.Put64(store + 0x38, 1234, true);

        // a record in two blocks with those of other records between them
        byte[] pool = [1, 1, 1, 5, .. Pool.ToByteArray(bigEndian: true), 0, (byte)(Name.Length + 1), .. Encoding.BigEndianUnicode.GetBytes(Name + "\0"), 0, 0];
        WriteBlock(disk, store, 8, 1, 0, 2, [1, 9, 0, 0, 0, 0, 0, (byte)pool.Length, .. pool[..40]]);
        WriteBlock(disk, store, 9, 2, 0, 1, Record(0));
        WriteBlock(disk, store, 10, 3, 0, 1, Record(1));
        WriteBlock(disk, store, 11, 1, 1, 2, pool[40..]);
        WriteBlock(disk, store, 12, 0, 0, 0, []);
        WriteBlock(disk, store, 13, 4, 0, 1, Record(2));
        WriteBlock(disk, store, 14, 5, 0, 1, Record(2, flags: 2)); // of a change that was never finished
        Sign(disk, start);
    }

    public static void Sign(byte[] disk, int start)
    {
        foreach (var header in new[] { start, start + 4096 })
        {
            disk.Put32(header + 12, 0);
            disk.Put32(header + 12, ~Bytes.Crc(disk.AsSpan(header, 512)), true);
        }
    }

    private static byte[] Record(int disk, int flags = 0) => [2, 7, 0, 0, 0, (byte)flags, 0, 22, 1, (byte)(2 + disk), 2, 1, 0, .. Disks[disk].ToByteArray(bigEndian: true)];

    private static void WriteBlock(byte[] disk, int store, int block, int record, int part, int parts, byte[] content)
    {
        var offset = store + block * 64;
        disk.PutText(offset, "SDBB");
        disk.Put32(offset + 4, block, true);
        disk.Put32(offset + 8, record, true);
        disk.Put16(offset + 12, part, true);
        disk.Put16(offset + 14, parts, true);
        disk.Put(offset + 16, content);
    }
}

/// <summary>The formats of old RAID controllers, after their descriptions in util-linux and FreeBSD.</summary>
file static class Controllers
{
    private const int Length = 2 * Bytes.MiB;
    private const int Last = Length - 512;

    public static byte[] JMicron()
    {
        var disk = new byte[Length];
        disk.PutText(Last, "JM");
        disk.Put16(Last + 2, 1);
        disk.Put32(Last + 16, 0x10000021);
        disk.Put16(Last + 28, 2048);
        disk.PutText(Last + 32, "BACKUP          ");
        disk.Put8(Last + 48, 5);
        disk.Put8(Last + 49, 6);
        disk.Put32(Last + 64, 0x10000010);
        disk.Put32(Last + 68, 0x10000021);
        disk.Put32(Last + 72, 0x10000030);
        SignJMicron(disk);
        return disk;
    }

    public static void SignJMicron(byte[] disk) => disk.Put16(Last + 4, -Sum16(disk, Last, 128, Last + 4));

    public static byte[] Nvidia()
    {
        const int Start = Length - 1024;
        var disk = new byte[Length];
        disk.PutText(Start, "NVIDIA  ");
        disk.Put32(Start + 8, 30);
        disk.Put16(Start + 16, 100);
        disk.Put8(Start + 18, 1);
        disk.Put32(Start + 20, 2048);
        disk.PutText(Start + 28, "STRIPE  ");
        disk.Put(Start + 56, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
        disk.Put8(Start + 73, 2);
        disk.Put8(Start + 74, 2);
        disk.Put16(Start + 76, 0x80);
        disk.Put32(Start + 80, 128);
        SignNvidia(disk);
        return disk;
    }

    public static void SignNvidia(byte[] disk)
    {
        const int Start = Length - 1024;
        disk.Put32(Start + 12, 0);
        disk.Put32(Start + 12, -(long)Sum32(disk, Start, (int)Math.Min(disk.Get32(Start + 8), 128)));
    }

    public static byte[] SiliconImage()
    {
        var disk = new byte[Length];
        disk.Put64(Last + 108, 2048);
        disk.Put16(Last + 262, 0x1095);
        disk.Put16(Last + 266, 2);
        disk.Put(Last + 268, [0, 1, 2, 3, 4, 5]);
        disk.Put16(Last + 274, 128);
        disk.Put8(Last + 278, 1);
        disk.Put8(Last + 279, 1);
        disk.Put8(Last + 280, 0xFF);
        disk.Put8(Last + 282, 2);
        disk.Put32(Last + 292, 7);
        disk.Put8(Last + 296, 1);
        disk.PutText(Last + 302, "SiI Set         ");
        SignSiliconImage(disk);
        return disk;
    }

    public static void SignSiliconImage(byte[] disk) => disk.Put16(Last + 318, -Sum16(disk, Last, 320, Last + 318));

    public static byte[] Via()
    {
        var disk = new byte[Length];
        disk.Put16(Last, 0xAA55);
        disk.Put8(Last + 2, 1);
        disk.Put8(Last + 3, 0x05); // RAID 0, a boot disk
        disk.Put8(Last + 5, 0x42); // 4 KiB << 4, two disks
        disk.Put64(Last + 6, 2048);
        disk.Put32(Last + 14, 0xAAAA0002);
        disk.Put32(Last + 18, 0xAAAA0001);
        disk.Put32(Last + 22, 0xAAAA0002);
        SignVia(disk);
        return disk;
    }

    public static void SignVia(byte[] disk) => disk.Put8(Last + 50, disk.AsSpan(Last, 50).ToArray().Sum(value => value));

    public static byte[] Promise()
    {
        var disk = new byte[Length];
        foreach (var (distance, number, width) in new[] { (63, 1, 1), (49, 2, 2) })
        {
            var start = Length - distance * 512;
            disk.PutText(start, "Promise Technology, Inc.");
            disk.Put32(start + 512, 0x80);
            disk.Put8(start + 516, 7);
            disk.Put(start + 520, [.. Enumerable.Repeat((byte)0x72, 8)]);
            disk.Put32(start + 528, 4);
            disk.Put32(start + 532, 2048);
            disk.Put16(start + 540, 3);
            disk.Put8(start + 543, number == 1 ? 1 : 0);
            disk.Put8(start + 544, 2);
            disk.Put8(start + 545, 7);
            disk.Put8(start + 546, width);
            disk.Put(start + 556, [.. Enumerable.Repeat((byte)(number * 0x11), 8)]);
            disk.Put(start + 568, [.. Enumerable.Repeat((byte)0x71, 8)]);
            disk.Put(start + 580, [.. Enumerable.Repeat((byte)0x72, 8)]);
            disk.PutText(start + 660, $"Array {number}");
            SignPromise(disk, distance);
        }

        return disk;
    }

    public static void SignPromise(byte[] disk, int distance) => disk.Put32(Length - distance * 512 + 2044, Sum32(disk, Length - distance * 512, 511));

    public static byte[] HighpointOld()
    {
        const int Start = 9 * 512;
        var disk = new byte[Length];
        disk.Put32(Start + 32, 0x5A7816F0);
        disk.Put32(Start + 36, 0x12345678);
        disk.Put32(Start + 44, 4);
        disk.Put8(Start + 48, 3);
        disk.Put8(Start + 49, 7);
        disk.Put8(Start + 51, 2);
        return disk;
    }

    public static byte[] HighpointNew()
    {
        const int Start = Length - 11 * 512;
        var disk = new byte[Length];
        disk.Put32(Start, 0x5A7816F3);
        disk.Put32(Start + 4, 0x9ABCDEF0);
        disk.Put8(Start + 11, 1);
        disk.Put32(Start + 12, 6144);
        disk.Put8(Start + 16, 8);
        disk.Put8(Start + 17, 4);
        disk.Put8(Start + 18, 3);
        disk.Put8(Start + 19, 7);
        return disk;
    }

    public static byte[] LsiOld()
    {
        var disk = new byte[Length];
        disk.PutText(Last, "$XIDE$");
        disk.Put16(Last + 8, 0x0201);
        disk.Put8(Last + 16 + 16, 2);
        disk.Put8(Last + 16 + 16 + 4, 1);
        disk.Put8(Last + 16 + 16 + 5, 2);
        disk.Put8(Last + 16 + 16 + 6, 0x40);
        disk.Put8(Last + 496, 1);
        disk.Put8(Last + 497, 1);
        disk.Put32(Last + 498, 0x5F000000);
        return disk;
    }

    public static byte[] LsiNew()
    {
        var disk = new byte[Length];
        disk.PutText(Last, "$_IDE$");
        disk.Put16(Last + 8, 0x0131);
        disk.Put16(Last + 16, 16);
        disk.Put8(Last + 16 + 4, 2);
        disk.Put8(Last + 16 + 5, 2);
        disk.Put32(Last + 16 + 16, 2048);
        disk.Put8(Last + 503, 0x10);
        disk.Put32(Last + 504, 0x5E000000);
        SignLsiNew(disk);
        return disk;
    }

    public static void SignLsiNew(byte[] disk) => disk.Put8(Last + 511, -disk.AsSpan(Last, 511).ToArray().Sum(value => value));

    public static byte[] Adaptec()
    {
        const int Table = Length - 17 * 512;
        var disk = new byte[Length];
        disk.Put32(Last, 0x37FC4D1E, true);
        disk.Put32(Last + 64, 0xCAFE0011, true);
        disk.PutText(Last + 256, "DPTM");
        disk.Put32(Table, 0x900765C4, true);
        disk.Put32(Table + 4, 6, true);
        disk.Put16(Table + 64, 2, true);
        disk.Put32(Table + 64 + 4, 0xCAFE0001, true);
        disk.Put32(Table + 64 + 24, 4096, true);
        disk.Put16(Table + 64 + 28, 128, true);
        disk.PutText(Table + 64 + 48, "HostRAID");
        disk.Put32(Table + 128 + 4, 0xCAFE0010, true);
        disk.Put32(Table + 192 + 4, 0xCAFE0011, true);
        return disk;
    }

    private static int Sum16(byte[] disk, int start, int length, int skipped) =>
        Enumerable.Range(0, length / 2).Select(index => start + index * 2).Where(offset => offset != skipped).Sum(offset => BinaryPrimitives.ReadUInt16LittleEndian(disk.AsSpan(offset)));

    private static uint Sum32(byte[] disk, int start, int words)
    {
        uint sum = 0;
        for (var index = 0; index < words; index++)
        {
            sum += disk.Get32(start + index * 4);
        }

        return sum;
    }
}
