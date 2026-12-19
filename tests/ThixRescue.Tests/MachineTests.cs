using System.Security.Cryptography;
using ThixRescue.Core.Business;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>
/// The disks of virtual machines as they lie in a pool: with volume groups, arrays and pools of their own, also in several machines that are copies of each other. And the members of a pool
/// whose disks have lost their partition tables, and a pool without its log. The real disks of the fixtures play the disks of the machines.
/// </summary>
public sealed class MachineTests
{
    [Theory]
    [InlineData("lvm", ContentKind.Ext)]
    [InlineData("md-raid5", ContentKind.Ext)]
    [InlineData("zfs-raidz1", ContentKind.Zfs)]
    public void What_a_machine_puts_together_itself_is_opened(string name, ContentKind kind)
    {
        var array = FixtureArray.Load(name);
        var result = VolumeBuilder.BuildMachines(Machine(array, "tank/vm-118"));
        var volume = Assert.Single(result.Volumes, volume => volume.HasFiles);
        Assert.Equal((kind, array.Disks.Count), (volume.Kind, volume.Disks.Count));
        Assert.StartsWith("tank/vm-118/", volume.Location, StringComparison.Ordinal);
        Assert.All(result.Arrays, found => Assert.Equal(OpenProblem.None, found.Problem));
        CheckFiles(array, volume);
    }

    [Fact]
    public void Copies_of_a_machine_are_never_mixed()
    {
        // the same ids everywhere: a volume group over two disks, three times, and only the content of one file differs
        var array = FixtureArray.Load("lvm");
        var disks = new List<VirtualDisk>();
        foreach (var number in new[] { 1, 2, 3 })
        {
            var images = array.Disks.Select(disk => ((SparseImage)disk.Source!).Copy()).ToList();
            Mark(images, number);
            disks.AddRange(images.Select((image, index) => new VirtualDisk($"tank/vm-10{number}-disk-{index}", image.Length) { Source = image }));
        }

        // in any order
        var random = new Random(5);
        var volumes = VolumeBuilder.BuildMachines([.. disks.OrderBy(_ => random.Next())]).Volumes.Where(volume => volume.HasFiles).ToList();
        Assert.Equal(3, volumes.Count);
        foreach (var number in new[] { 1, 2, 3 })
        {
            var volume = Assert.Single(volumes, volume => volume.Location.StartsWith($"tank/vm-10{number}/", StringComparison.Ordinal));
            Assert.Equal([$"vm-10{number}-disk-0", $"vm-10{number}-disk-1"], volume.Disks.Select(disk => disk.Name).Order(StringComparer.Ordinal));
            Assert.Contains($"copy {number}", TextOf(volume, "hello.txt"), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Disks_with_other_names_find_each_other_unless_there_are_copies()
    {
        var array = FixtureArray.Load("lvm");
        var alone = VolumeBuilder.BuildMachines([Disk(array, 0, "tank/web"), Disk(array, 1, "tank/daten")]);
        CheckFiles(array, Assert.Single(alone.Volumes, volume => volume.HasFiles));

        // whose second disk it is cannot be told: nothing is guessed, and it is said that a disk is missing
        var copied = VolumeBuilder.BuildMachines([Disk(array, 0, "tank/web"), Disk(array, 1, "tank/daten"), Disk(array, 0, "tank/web2"), Disk(array, 1, "tank/daten2")]);
        Assert.Equal(4, copied.Arrays.Count);
        Assert.All(copied.Arrays, found => Assert.Single(found.Missing));
        Assert.All(copied.Volumes, volume => Assert.Single(volume.Disks));
    }

    [Fact]
    public void A_machine_with_machines_of_its_own_is_opened_to_the_last_one()
    {
        var array = FixtureArray.Load("zfs-everything");
        var result = VolumeBuilder.BuildMachines(Machine(array, "rpool/vm-7"));
        var pool = result.Volumes.Single(volume => volume.Kind == ContentKind.Zfs);
        var inner = result.Volumes.Single(volume => volume.Name == "vm");
        Assert.Equal(("vmdisk", $"rpool/vm-7/{pool.Label}"), (inner.Label, inner.Location));
        Assert.Equal("vm", Assert.Single(pool.Disks).Name); // the machine in it, not the one it lies on
    }

    [Fact]
    public void Ordinary_partitions_of_a_machine_stay_what_they_were()
    {
        var array = FixtureArray.Load("many-files");
        var source = array.Disks[0].Source!;
        var volumes = VolumeBuilder.BuildMachines([new VirtualDisk("tank/vm-5-disk-0", source.Length) { Source = source }]).Volumes;
        Assert.Equal(5, volumes.Count(volume => volume.HasFiles));
        Assert.All(volumes, volume => Assert.Equal(("tank/vm-5-disk-0", "vm-5-disk-0"), (volume.Location, volume.Disks.Single().Name)));
    }

    [Fact]
    public void The_leftover_of_an_old_pool_does_not_hide_a_file_system()
    {
        // the disk was once in a pool, and was formatted: the labels at its end are still there
        var ext = ((SparseImage)FixtureArray.Load("del-ext4").Disks[0].Source!).Copy();
        var table = PartitionReader.Read(ext);
        var partition = table.Partitions.Count > 0 ? (table.Partitions[0].Start, table.Partitions[0].Length) : (Start: 0L, ext.Length);
        var label = FixtureArray.Load("zfs-raidz1").Disks[0].Source!.Read(16 * 1024, 112 * 1024);
        ext.Write(partition.Start + partition.Length / (256 * 1024) * (256 * 1024) - 240 * 1024, label);
        Assert.Contains(Core.Recovery.Metadata.MetadataScanner.ScanVirtual(ext, [partition]), membership => membership.Kind == MetadataKind.Zfs);
        var volume = Assert.Single(VolumeBuilder.BuildMachines([new VirtualDisk("tank/vm-9-disk-0", ext.Length) { Source = ext }]).Volumes);
        Assert.Equal((ContentKind.Ext, true), (volume.Kind, volume.HasFiles));
    }

    // ---- Pools whose disks have no partition table any more ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(1L << 20, false)]
    [InlineData(1L << 20, true)]
    [InlineData(4_194_432L * 512, false)] // behind the swap partition of older TrueNAS
    public void The_members_of_a_pool_are_found_without_a_partition_table(long start, bool isFirstLabelGone)
    {
        var array = FixtureArray.Load("zfs-raidz1");
        List<VolumeDisk> disks = [.. array.Disks.Select((disk, index) =>
        {
            var image = Embed(disk.Source!, start);
            if (isFirstLabelGone)
            {
                image.Write(start, Noise(200 * 1024));
            }

            var found = DiskExaminer.Examine(image, null, CancellationToken.None);
            Assert.Empty(found.Table.Partitions);
            var membership = Assert.Single(found.Memberships);
            Assert.Equal((MetadataKind.Zfs, start, disk.Source!.Length, true, index), (membership.Kind, membership.AreaStart, membership.AreaLength, membership.IsLost, membership.Place)); // its whole length: the labels at the end count, too
            return disk with { Source = image, Memberships = found.Memberships, Table = found.Table };
        })];
        CheckFiles(array, Assert.Single(VolumeBuilder.Build(disks).Volumes, volume => volume.HasFiles));
        CheckFiles(array, Assert.Single(VolumeBuilder.Build([disks[0], disks[2]]).Volumes, volume => volume.HasFiles));
    }

    [Fact]
    public void A_member_at_an_unusual_place_is_found_by_the_search()
    {
        const long Start = 37L << 20;
        var image = Embed(FixtureArray.Load("zfs-raidz1").Disks[1].Source!, Start);
        Assert.Empty(DiskExaminer.Examine(image, null, CancellationToken.None).Memberships);
        var result = PartitionFinder.Quick(new PartitionContainer("", image, PartitionReader.Read(image), [], null), null, CancellationToken.None);
        Assert.Equal((MetadataKind.Zfs, Start), (Assert.Single(result.Members).Kind, result.Members[0].Start));
    }

    // ---- The log ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_pool_without_its_log_is_whole()
    {
        var array = FixtureArray.Load("zfs-mirrors"); // two mirrors, and the fifth disk holds the log
        var result = VolumeBuilder.Build([.. array.Disks.Take(4)]);
        Assert.All(result.Arrays, found => Assert.Equal(OpenProblem.None, found.Problem));
        Assert.Equal([2], Assert.Single(result.Arrays, found => found.IsLog).Missing);
        CheckFiles(array, Assert.Single(result.Volumes));
        var (text, isWarning) = NotesOf(array, result);
        Assert.Contains("nur die Platten mit dem Schreib-Log", text, StringComparison.Ordinal);
        Assert.DoesNotContain("zu viele", text, StringComparison.Ordinal);
        Assert.False(isWarning);

        Assert.DoesNotContain(VolumeBuilder.Build(array.Disks).Arrays, found => found.IsLog);

        // a mirror is missing, and the log: that is something else
        result = VolumeBuilder.Build([.. array.Disks.Take(2)]);
        Assert.Contains(result.Arrays, found => found.Problem == OpenProblem.TooManyMissing);
        Assert.True(NotesOf(array, result).IsWarning);
    }

    private static (string Text, bool IsWarning) NotesOf(FixtureArray array, VolumeBuilder.Result result) =>
        Texts.Notes(new OpenedSource(new RescueSource(null, null), null, result)) ?? throw new InvalidOperationException($"{array.Disks.Count} disks, nothing to say");

    // ---- Saving the disks of machines -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_disk_of_a_machine_is_saved_whole()
    {
        using var data = new TestData();
        var array = FixtureArray.Load("zfs-everything");
        await ExaminationService.RunAsync([.. array.Disks.Select((disk, index) => data.Connect($"POOL{index}", disk.Source!))]);
        var opened = await RescueService.OpenAsync(RescueService.Sources()[0]);
        var pool = opened.Volumes.Single(volume => volume.Kind == ContentKind.Zfs);
        Assert.Equal((false, true), (RescueService.CanSaveImage(pool), RescueService.CanSaveDisks(pool)));
        Assert.False(RescueService.CanSaveDisks(opened.Volumes.Single(volume => volume.Name == "vm"))); // it fills its disk: the image of the volume is the same

        var target = Directory.CreateDirectory(Path.Combine(data.Folder, "Images")).FullName;
        var outcome = await SaveAsync(() => RescueService.SaveDisks(pool, target));
        Assert.Equal((1L, 0L, 0L, null), (outcome.Saved, outcome.Damaged, outcome.Failed, outcome.Problem));
        var image = Assert.Single(Directory.GetFiles(target));
        Assert.Equal("vm.img", Path.GetFileName(image));
        Assert.Equal(HashOf(pool.Disks[0].Source!.AsStream()), HashOf(File.OpenRead(image)));
    }

    [Fact]
    public async Task Disks_of_the_same_name_from_two_folders_do_not_meet()
    {
        using var data = new TestData();
        var content = FixtureArray.Load("many-files").Disks[0].Source!;
        await ExaminationService.RunAsync([data.Connect("EINE", content)]);
        var opened = await RescueService.OpenAsync(RescueService.Sources()[0]);
        var volume = opened.Volumes[0];
        volume.Disks = [Small("tank/a/disk", 1), Small("tank/b/disk", 2), Small("tank/andere", 3)];
        var target = Directory.CreateDirectory(Path.Combine(data.Folder, "Images")).FullName;
        var outcome = await SaveAsync(() => RescueService.SaveDisks(volume, target));
        Assert.Equal(3, outcome.Saved);
        Assert.Equal([("andere.img", 3), ("tank-a-disk.img", 1), ("tank-b-disk.img", 2)], Directory.GetFiles(target).Order(StringComparer.Ordinal).Select(file => (Path.GetFileName(file), (int)File.ReadAllBytes(file)[0])));
        Assert.StartsWith("3 Images", Texts.Outcome(outcome).Text, StringComparison.Ordinal);

        static VirtualDisk Small(string path, byte value) => new(path, 8192) { Source = new MemorySource([.. Enumerable.Repeat(value, 8192)]) };
    }

    private static async Task<CopyOutcome> SaveAsync(Func<CopyJob> start)
    {
        var finished = new TaskCompletionSource<CopyOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Finish(object? sender, CopyOutcome outcome) => finished.TrySetResult(outcome);
        RescueService.Finished += Finish;
        try
        {
            start();
            return await finished.Task.WaitAsync(TimeSpan.FromMinutes(2));
        }
        finally
        {
            RescueService.Finished -= Finish;
        }
    }

    // ---- Help ------------------------------------------------------------------------------------------------------------------------------

    private static VirtualDisk Disk(FixtureArray array, int index, string path) => new(path, array.Disks[index].Source!.Length) { Source = array.Disks[index].Source };

    private static List<VirtualDisk> Machine(FixtureArray array, string path) => [.. array.Disks.Select((_, index) => Disk(array, index, $"{path}-disk-{index}"))];

    /// <summary>A larger disk without any table on which this one is a partition.</summary>
    private static SparseImage Embed(IBlockSource member, long start)
    {
        var image = new SparseImage();
        for (long offset = 0; offset < member.Length; offset += 1 << 20)
        {
            image.Write(start + offset, member.Read(offset, 1 << 20));
        }

        image.Write(start + member.Length + (9 << 20), new byte[512]);
        return image;
    }

    private static byte[] Noise(int length)
    {
        var data = new byte[length];
        new Random(9).NextBytes(data);
        return data;
    }

    /// <summary>Writes the number of the copy over the first letters of hello.txt, wherever it lies.</summary>
    private static void Mark(List<SparseImage> images, int number)
    {
        var text = System.Text.Encoding.ASCII.GetBytes(TextOf(VolumeBuilder.Build(FixtureArray.Load("lvm").Disks).Volumes.Single(volume => volume.HasFiles), "hello.txt"));
        var image = images.Single(image => image.IndexOf(text) >= 0);
        image.Write(image.IndexOf(text), System.Text.Encoding.ASCII.GetBytes($"copy {number}"));
    }

    private static string TextOf(Volume volume, string name)
    {
        using var reader = new StreamReader(volume.Files.Open(volume.Files.List(volume.Files.Root).Single(entry => entry.Name == name)));
        return reader.ReadToEnd();
    }

    private static void CheckFiles(FixtureArray array, Volume volume)
    {
        var found = FilesOf(volume.Files, volume.Files.Root).ToDictionary(file => file.Path);
        var expected = array.Files.Where(file => !file.Name.EndsWith('/')).ToList();
        Assert.NotEmpty(expected);
        Assert.All(expected, file => Assert.Equal((file.Name, file.Sha256), (file.Name, HashOf(volume.Files.Open(found[file.Name])))));
    }

    private static IEnumerable<FileEntry> FilesOf(IFileTree tree, FileEntry folder) =>
        tree.List(folder).Where(entry => !entry.IsAside).SelectMany(entry => entry.IsFolder ? FilesOf(tree, entry) : entry.Kind == FileKind.File ? [entry] : []);

    private static string HashOf(Stream content)
    {
        using (content)
        {
            return Convert.ToHexStringLower(SHA256.HashData(content));
        }
    }
}
