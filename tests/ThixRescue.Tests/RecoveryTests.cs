using System.Buffers.Binary;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Tests;

/// <summary>Finding what belongs together, without the app around it: the fingerprint, the relations of the contents, partition tables, file systems, arrays.</summary>
public sealed class RecoveryTests
{
    [Fact]
    public void The_hash_of_a_sample_is_linear_so_a_parity_shows_in_the_fingerprints()
    {
        var random = new Random(1);
        var (a, b) = (new byte[Fingerprint.SampleSize], new byte[Fingerprint.SampleSize]);
        random.NextBytes(a);
        random.NextBytes(b);
        var sum = a.Zip(b, (left, right) => (byte)(left ^ right)).ToArray();
        Span<ulong> hashA = stackalloc ulong[Fingerprint.Words], hashB = stackalloc ulong[Fingerprint.Words], hashSum = stackalloc ulong[Fingerprint.Words];
        Fingerprint.Hash(a, hashA);
        Fingerprint.Hash(b, hashB);
        Fingerprint.Hash(sum, hashSum);
        for (var word = 0; word < Fingerprint.Words; word++)
        {
            Assert.NotEqual(0UL, hashA[word]);
            Assert.Equal(hashSum[word], hashA[word] ^ hashB[word]);
        }

        // what says nothing has no hash: empty, or one byte over and over
        Array.Fill(a, (byte)0xFF);
        Fingerprint.Hash(a, hashA);
        Assert.Equal(0UL, hashA[0] | hashA[1] | hashA[2] | hashA[3]);
    }

    [Fact]
    public void The_samples_lie_at_the_same_places_on_every_disk_and_never_move()
    {
        var small = Fingerprint.OffsetsFor(1_000_204_886_016).ToArray();
        var large = Fingerprint.OffsetsFor(8_001_563_222_016).ToArray();
        Assert.Equal(small, large[..small.Length]);
        Assert.Equal(large.Order(), large);
        Assert.Equal(large.Distinct().Count(), large.Length);
        Assert.All(large, offset => Assert.Equal(0, offset % Fingerprint.SampleSize));
        Assert.InRange(large.Length, 4000, 5000);
        Assert.True(large[^1] + Fingerprint.SampleSize <= 8_001_563_222_016);

        // stored fingerprints are worthless when the places change: these are the ones of the first version
        foreach (var (index, offset) in new (int, long)[] { (0, 8192), (1, 77824), (15, 1032192), (16, 1048576), (500, 17457152), (1576, 8608702464), (2000, 24335507456), (3000, 240093110272), (4000, 2376928169984) })
        {
            Assert.Equal(offset, large[index]);
        }

        Assert.Empty(Fingerprint.OffsetsFor(100).ToArray());
    }

    [Fact]
    public void Seven_mixed_arrays_without_metadata_are_told_apart()
    {
        var pile = new List<(string Array, byte[] Data)>();
        void Add(string name, IEnumerable<byte[]> members) => pile.AddRange(members.Select(member => (name, member)));
        Add("raid5x4", Arrays.Raid(4, 1, 1, outdated: 0.03));
        Add("raid6x5", Arrays.Raid(5, 2, 2, 131072));
        Add("raid5x3", Arrays.Raid(3, 1, 3, 524288));
        Add("raid6x6-1", Arrays.Raid(6, 2, 5).Where((_, index) => index != 1));
        Add("raid0x2", Arrays.Raid(2, 0, 6));
        var mirror = Arrays.Content(Arrays.DiskSize, 7);
        Add("mirror", [mirror, (byte[])mirror.Clone()]);
        Add("single", [Arrays.Content(Arrays.DiskSize, 8)]);
        var random = new Random(9);
        pile = [.. pile.OrderBy(_ => random.Next())];

        var relations = RelationFinder.Find([.. pile.Select(disk => (Examine(disk.Data).Fingerprint, (long)disk.Data.Length))]);

        Assert.All(relations, relation => Assert.Single(relation.Disks.Select(index => pile[index].Array).Distinct()));
        var found = relations.ToDictionary(relation => pile[relation.Disks[0]].Array);
        Assert.Equal(["mirror", "raid5x3", "raid5x4", "raid6x5", "raid6x6-1"], found.Keys.Order(StringComparer.Ordinal));
        Assert.Equal([4, 5, 3, 5, 2], new[] { "raid5x4", "raid6x5", "raid5x3", "raid6x6-1", "mirror" }.Select(name => found[name].Disks.Count));
        Assert.True(found["mirror"].IsMirror);
        Assert.DoesNotContain(found.Where(pair => pair.Key != "mirror"), pair => pair.Value.IsMirror);
    }

    [Theory]
    [InlineData(4, 1, RaidLevel.Raid5)]
    [InlineData(5, 2, RaidLevel.Raid6)]
    [InlineData(3, 1, RaidLevel.Raid5)]
    public void The_level_shows_in_how_the_samples_cancel_out(int disks, int parity, RaidLevel level)
    {
        var known = Arrays.Raid(disks, parity, disks * 10 + parity).Select((data, index) => Known($"disk{index}", data)).ToList();
        var array = Assert.Single(ArrayFinder.Find(known));
        Assert.Equal((level, disks, disks, 0), (array.Level, array.Places, array.Members.Count, array.Missing));
        Assert.Equal((Certainty.Likely, EvidenceKind.Parity), (array.Certainty, array.Evidence));
        Assert.InRange(array.Hits, 1, array.Windows);
    }

    [Fact]
    public void Two_disks_may_share_some_content_without_being_a_mirror()
    {
        var (left, right) = (Arrays.Content(Arrays.DiskSize, 20), Arrays.Content(Arrays.DiskSize, 21));
        left.AsSpan(0, Arrays.DiskSize / 4).CopyTo(right); // the same installer on both
        Assert.Empty(ArrayFinder.Find([Known("left", left), Known("right", right)]));
    }

    [Fact]
    public void Cloned_pairs_stay_two_pairs_and_a_mirror_that_went_on_alone_is_only_a_guess()
    {
        var first = Arrays.Content(Arrays.DiskSize, 22);
        var second = (byte[])first.Clone();
        for (var offset = 0; offset < second.Length; offset += 1 << 20)
        {
            new Random(offset).NextBytes(second.AsSpan(offset, 200_000)); // the same installation, used since: a fifth is different
        }

        var arrays = ArrayFinder.Find([Known("a1", first), Known("b1", second), Known("a2", (byte[])first.Clone()), Known("b2", (byte[])second.Clone())]);
        Assert.Equal(2, arrays.Count);
        Assert.All(arrays, array => Assert.Equal((RaidLevel.Raid1, 2, Certainty.Likely), (array.Level, array.Members.Count, array.Certainty)));
        Assert.Equal(Certainty.Guess, Assert.Single(ArrayFinder.Find([Known("a1", first), Known("b1", second)])).Certainty);
    }

    [Fact]
    public void A_nearly_empty_parity_array_is_no_mirror_and_a_copy_of_a_member_joins_its_array()
    {
        // only every fifth chunk holds something: nearly everywhere the parity is a copy of the only data in the stripe
        var content = Arrays.Content(Arrays.DiskSize * 2, 23);
        for (var chunk = 0; chunk < content.Length / 65536; chunk++)
        {
            if (chunk % 5 != 0)
            {
                content.AsSpan(chunk * 65536, 65536).Clear();
            }
        }

        for (var chunk = 0; chunk < content.Length / 65536; chunk += 40)
        {
            new Random(chunk).NextBytes(content.AsSpan(chunk * 65536, 2 * 65536)); // a few full stripes
        }

        var members = Arrays.Raid(3, 1, 23, content: content).Select((data, index) => Known($"sparse{index}", data)).ToList();
        Assert.Equal((RaidLevel.Raid5, 3), (Assert.Single(ArrayFinder.Find(members)).Level, 3));

        var copy = members[1] with { Id = Guid.NewGuid(), Serial = "copy.img" };
        var array = Assert.Single(ArrayFinder.Find([.. members, copy]));
        Assert.Equal((RaidLevel.Raid5, 3, 4), (array.Level, array.Places, array.Members.Count));
        Assert.Contains(array.Members, member => member is { Evidence: EvidenceKind.Mirror });
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void Unraid_is_recognised_by_the_file_system_of_its_own_on_every_data_disk(int dataDisks)
    {
        var data = Enumerable.Range(0, dataDisks).Select(index => WithExt(Arrays.Content(Arrays.DiskSize, 30 + index), (byte)(1 << index))).ToList();
        var parity = new byte[Arrays.DiskSize];
        foreach (var disk in data)
        {
            for (var index = 0; index < parity.Length; index++)
            {
                parity[index] ^= disk[index];
            }
        }

        var known = data.Append(parity).Select((disk, index) => Known($"unraid{index}", disk)).ToList();
        var array = Assert.Single(ArrayFinder.Find(known));
        Assert.Equal((RaidLevel.Unraid, dataDisks * (long)Arrays.DiskSize), (array.Level, array.Size));

        // three superblocks make a fourth one: then nobody can tell the parity from equal disks, and ThixRescue does not claim to
        Assert.Equal(dataDisks % 2 == 0 ? known[^1].Id : null, array.Members.SingleOrDefault(member => member.Place == 0)?.DiskId);
    }

    [Fact]
    public void Metadata_sorts_the_disks_marks_the_outdated_one_and_keeps_small_system_partitions_aside()
    {
        // two volumes of one NAS: the system partition is mirrored over all four disks and must not join them
        var disks = Enumerable.Range(0, 4).Select(index => Known($"nas{index}", null) with
        {
            Size = 4_000_000_000_000,
            Memberships =
            [
                Member("system", RaidLevel.Raid1, 4, index, 2_000_000_000, 900),
                index < 2 ? Member("volume1", RaidLevel.Raid1, 2, index, 3_900_000_000_000, 100) : Member("volume2", RaidLevel.Raid1, 2, index - 2, 3_900_000_000_000, index == 3 ? 40 : 77),
            ],
        }).ToList();
        var arrays = ArrayFinder.Find(disks);
        Assert.Equal(2, arrays.Count);
        var (first, second) = (arrays.Single(array => array.Name == "volume1"), arrays.Single(array => array.Name == "volume2"));
        Assert.Equal([disks[0].Id, disks[1].Id], first.Members.Select(member => member.DiskId));
        Assert.Equal(0, first.Outdated);
        Assert.Equal(disks[3].Id, Assert.Single(second.Members, member => member.IsOutdated).DiskId);
        Assert.Contains(first.Parts, part => part.Name == "system");
        Assert.All(arrays, array => Assert.Equal((Certainty.Sure, EvidenceKind.Metadata), (array.Certainty, array.Evidence)));
    }

    [Fact]
    public void A_disk_whose_metadata_is_gone_takes_the_free_place_its_contents_fit_to()
    {
        var members = Arrays.Raid(4, 1, 40).Select((data, index) => Known($"md{index}", data)).ToList();
        var disks = members.Select((disk, index) => index == 2 ? disk : disk with { Memberships = [Member("md", RaidLevel.Raid5, 4, index, disk.Size, 10)] }).ToList();
        var array = Assert.Single(ArrayFinder.Find(disks));
        Assert.Equal((4, 0), (array.Members.Count, array.Missing));
        var found = array.Members.Single(member => member.DiskId == disks[2].Id);
        Assert.Equal((2, Certainty.Likely, EvidenceKind.Parity), (found.Place, found.Certainty, found.Evidence));
    }

    [Fact]
    public void A_volume_group_inside_an_array_is_no_array_of_its_own()
    {
        var disks = Enumerable.Range(0, 2).Select(index => Known($"mirror{index}", null) with
        {
            Memberships = [Member("md", RaidLevel.Raid1, 2, index, 1_000_000, 5), Member("vg", RaidLevel.Pool, 1, 0, 900_000, 3) with { Kind = MetadataKind.Lvm, AreaLength = 1_000_000 }],
        }).ToList();
        Assert.Equal("md", Assert.Single(ArrayFinder.Find(disks)).Name);
    }

    [Fact]
    public void A_pool_without_redundancy_is_one_array_and_a_volume_that_lost_its_group_is_named_by_the_others()
    {
        var pool = Enumerable.Range(1, 3).Select(index => Known($"zfs{index}", null) with
        {
            Memberships = [Member("tank", RaidLevel.Raid0, 1, 0, 1_000_000, 9) with { Kind = MetadataKind.Zfs, ArrayId = $"77:{index}" }],
        }).ToList();
        var striped = Assert.Single(ArrayFinder.Find(pool));
        Assert.Equal((RaidLevel.Raid0, 3, 0), (striped.Level, striped.Members.Count, striped.Places));

        Membership Volume(string id) => Member("vg", RaidLevel.Pool, 2, 0, 1_000_000, 4) with { Kind = MetadataKind.Lvm, MemberId = id, MemberIds = ["pv-a", "pv-b"] };
        var group = Assert.Single(ArrayFinder.Find(
        [
            Known("a", null) with { Memberships = [Volume("pv-a")] },
            Known("b", null) with { Memberships = [Volume("pv-b") with { ArrayId = "pv:pv-b", ArrayName = "", Places = 0, Place = -1, MemberIds = [], Events = 0, Role = MemberRole.Unknown }] },
        ]));
        Assert.Equal(("vg", 2, 1), (group.Name, group.Active, group.Members[1].Place));
    }

    [Fact]
    public void A_striped_pair_is_found_by_the_two_ends_of_its_partition_table()
    {
        const long size = Arrays.DiskSize;
        var content = Arrays.Content(Arrays.DiskSize * 2, 50);
        WriteGpt(content, size * 2);
        var members = Arrays.Raid(2, 0, 50, content: content);
        var array = Assert.Single(ArrayFinder.Find([Known("second", members[1]), Known("first", members[0])]));
        Assert.Equal((RaidLevel.Raid0, 2, EvidenceKind.Traces, size * 2), (array.Level, array.Places, array.Evidence, array.Size));
    }

    [Fact]
    public void A_partition_table_larger_than_its_disk_makes_the_matching_rest_a_guess()
    {
        var first = Arrays.Content(Arrays.DiskSize, 60);
        WriteGpt(first, Arrays.DiskSize * 2L, withBackup: false);
        var blank = Arrays.Content(Arrays.DiskSize, 61);
        blank.AsSpan(0, 8192).Fill(0x5A); // nothing that looks like a partition table
        var guess = Assert.Single(ArrayFinder.Find([Known("first", first), Known("rest", blank)]));
        Assert.Equal((RaidLevel.Raid0, 2, Certainty.Guess, EvidenceKind.Size), (guess.Level, guess.Members.Count, guess.Certainty, guess.Evidence));

        // alone it is still the beginning of something larger
        var alone = Assert.Single(ArrayFinder.Find([Known("first", first)]));
        Assert.Equal((true, 1), (alone.IsIncomplete, alone.Members.Count));
    }

    [Fact]
    public void The_partition_reader_takes_the_copy_at_the_end_and_other_sector_sizes()
    {
        var disk = new byte[8 * 1024 * 1024];
        WriteGpt(disk, disk.Length);
        var table = PartitionReader.Read(new MemorySource(disk));
        Assert.Equal((PartitionStyle.Gpt, (long)disk.Length, false), (table.Style, table.ClaimedSize, table.IsFromBackup));
        Assert.Equal((1_048_576L, "Daten"), (table.Partitions.Single().Start, table.Partitions.Single().Name));

        // behind a dock that shows 4096-byte sectors, the table still counts in 512
        Assert.Equal(512, PartitionReader.Read(new MemorySource(disk, 4096)).SectorSize);

        disk.AsSpan(0, 34 * 512).Clear();
        var copy = PartitionReader.Read(new MemorySource(disk));
        Assert.True(copy.IsFromBackup);
        Assert.Equal(table.Partitions, copy.Partitions);
    }

    [Fact]
    public void The_partition_reader_follows_the_logical_drives_and_is_not_fooled_by_a_boot_sector()
    {
        var disk = new byte[4 * 1024 * 1024];
        WriteMbr(disk, 0, (0x83, 2048, 1000), (0x05, 4096, 4000));
        WriteMbr(disk, 4096, (0x07, 63, 900), (0x05, 1500, 1000));
        WriteMbr(disk, 4096 + 1500, (0x83, 63, 800));
        var table = PartitionReader.Read(new MemorySource(disk));
        Assert.Equal([(2048L, "0x83"), (4159L, "0x07"), (5659L, "0x83")], table.Partitions.Select(partition => (partition.Start / 512, partition.TypeId)));

        // a chain that points back to itself ends
        WriteMbr(disk, 4096 + 1500, (0x83, 63, 800), (0x05, 1500, 1000));
        Assert.Equal(3, PartitionReader.Read(new MemorySource(disk)).Partitions.Count);

        "NTFS    "u8.CopyTo(disk.AsSpan(3));
        Assert.Equal(PartitionStyle.None, PartitionReader.Read(new MemorySource(disk)).Style);
    }

    [Fact]
    public void Broken_and_random_disks_are_examined_without_an_exception()
    {
        var random = new Random(70);
        for (var round = 0; round < 40; round++)
        {
            var disk = new byte[random.Next(1, 200) * 4096];
            random.NextBytes(disk);
            if (round % 2 == 0)
            {
                WriteGpt(disk, random.NextInt64(1 << 20, 1L << 45), withBackup: false);
                random.NextBytes(disk.AsSpan(1024, Math.Min(2048, disk.Length - 1024)));
            }

            var examination = Examine(disk);
            Assert.True(examination.UnreadableSamples == 0);
            ArrayFinder.Find([Known("random", disk)]);
        }
    }

    [Fact]
    public void Defects_are_counted_and_a_dying_disk_is_left_alone()
    {
        var disk = new DefectiveSource(Arrays.Content(Arrays.DiskSize, 80), from: 8 * 1024 * 1024);
        var examination = DiskExaminer.Examine(disk, null, CancellationToken.None);
        Assert.InRange(examination.UnreadableSamples, 3, 100);
        Assert.Equal(DiskHealth.Bad, (Known("defective", null) with { UnreadableSamples = examination.UnreadableSamples }).Verdict);
    }

    private static Examination Examine(byte[] data) => DiskExaminer.Examine(new MemorySource(data), null, CancellationToken.None);

    private static KnownDisk Known(string serial, byte[]? data)
    {
        var disk = new KnownDisk { Id = Guid.NewGuid(), Model = "Test", Serial = serial, Size = data?.Length ?? 1_000_000 };
        if (data is null)
        {
            return disk;
        }

        var examination = Examine(data);
        return disk with { Table = examination.Table, Contents = examination.Contents, Memberships = examination.Memberships, Traces = examination.Traces, Fingerprint = examination.Fingerprint };
    }

    private static Membership Member(string name, RaidLevel level, int places, int place, long length, long events) => new()
    {
        Kind = MetadataKind.LinuxRaid, ArrayId = name, ArrayName = name, Level = level, Places = places, Place = place, AreaLength = length, DataLength = length, Events = events,
    };

    /// <summary>An ext4 superblock over the whole disk.</summary>
    private static byte[] WithExt(byte[] disk, byte id)
    {
        disk.AsSpan(0, 4096).Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(disk.AsSpan(1024 + 4), (uint)(disk.Length / 4096));
        BinaryPrimitives.WriteUInt32LittleEndian(disk.AsSpan(1024 + 24), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(disk.AsSpan(1024 + 56), 0xEF53);
        disk.AsSpan(1024 + 104, 16).Fill(id);
        return disk;
    }

    private static void WriteMbr(byte[] disk, int sector, params (byte Type, uint Start, uint Length)[] entries)
    {
        var mbr = disk.AsSpan(sector * 512, 512);
        mbr.Clear();
        for (var index = 0; index < entries.Length; index++)
        {
            mbr[446 + index * 16 + 4] = entries[index].Type;
            BinaryPrimitives.WriteUInt32LittleEndian(mbr[(446 + index * 16 + 8)..], entries[index].Start);
            BinaryPrimitives.WriteUInt32LittleEndian(mbr[(446 + index * 16 + 12)..], entries[index].Length);
        }

        (mbr[510], mbr[511]) = (0x55, 0xAA);
    }

    /// <summary>A GPT for a disk of <paramref name="size"/> with one partition; the copy at the end when it fits into the array.</summary>
    private static void WriteGpt(byte[] disk, long size, bool withBackup = true)
    {
        var last = size / 512 - 1;
        if (disk.Length >= 512)
        {
            WriteMbr(disk, 0, (0xEE, 1, uint.MaxValue));
        }

        var entries = new byte[128 * 128];
        new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7").TryWriteBytes(entries);
        Guid.NewGuid().TryWriteBytes(entries.AsSpan(16));
        BinaryPrimitives.WriteInt64LittleEndian(entries.AsSpan(32), 2048);
        BinaryPrimitives.WriteInt64LittleEndian(entries.AsSpan(40), last - 40);
        System.Text.Encoding.Unicode.GetBytes("Daten").CopyTo(entries, 56);
        void Write(long own, long other, long entriesAt)
        {
            if ((own + 1) * 512 > disk.Length || entriesAt * 512 + entries.Length > disk.Length)
            {
                return;
            }

            var header = new byte[512];
            "EFI PART"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 0x00010000);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), 92);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(24), own);
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(32), other);
            new Guid("11111111-2222-3333-4444-555555555555").TryWriteBytes(header.AsSpan(56));
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(72), entriesAt);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(80), 128);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(84), 128);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), ThixRescue.Core.Recovery.Crc32.Compute(header.AsSpan(0, 92)));
            header.CopyTo(disk, own * 512);
            entries.CopyTo(disk, entriesAt * 512);
        }

        Write(1, last, 2);
        if (withBackup)
        {
            Write(last, 1, last - 32);
        }
    }

    private sealed class DefectiveSource(byte[] data, long from) : IBlockSource
    {
        public long Length => data.Length;

        public int SectorSize => 512;

        public byte[] Read(long offset, int count) => offset + count > from ? throw new IOException("CRC error") : new MemorySource(data).Read(offset, count);
    }
}
