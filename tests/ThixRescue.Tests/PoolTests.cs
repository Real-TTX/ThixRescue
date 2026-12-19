using System.Security.Cryptography;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>Pools of ZFS and containers of APFS as Linux and macOS have written them (tests/fixtures/zfs and apfs): every file by its checksum, also with disks missing.</summary>
public sealed class PoolTests
{
    [Theory]
    [InlineData("zfs-everything", 2)] // RAID-Z2 with every way to pack and every checksum, datasets in datasets, a clone, an old dataset
    [InlineData("zfs-raidz3", 3)]
    [InlineData("zfs-outdated", 0)] // one disk is outdated: it is computed
    [InlineData("zfs-expanded", 1)] // a disk was added to the RAID-Z1: old blocks have narrower stripes
    public void The_files_of_a_pool_are_right_also_without_the_disks_it_can_miss(string name, int tolerance)
    {
        var array = FixtureArray.Load(name);
        CheckPool(array, array.Disks);
        var numbers = Enumerable.Range(0, array.Disks.Count).ToList();
        for (var first = 0; tolerance > 0 && first < numbers.Count; first += tolerance > 1 ? 2 : 1)
        {
            // so many neighbours at once, around the end
            CheckPool(array, [.. array.Disks.Where((_, index) => (index - first + numbers.Count) % numbers.Count >= tolerance)]);
        }
    }

    [Fact]
    public void A_pool_over_two_mirrors_needs_one_disk_of_each()
    {
        var array = FixtureArray.Load("zfs-mirrors"); // the fifth disk holds the log
        CheckPool(array, array.Disks);
        CheckPool(array, [array.Disks[0], array.Disks[3]]);
        CheckPool(array, [array.Disks[1], array.Disks[2], array.Disks[4]]);

        var result = VolumeBuilder.Build([array.Disks[0], array.Disks[1]]);
        Assert.Contains(result.Arrays, found => found.Problem == OpenProblem.TooManyMissing);
    }

    [Fact]
    public void Too_many_missing_disks_are_said_to_be_missing()
    {
        var array = FixtureArray.Load("zfs-everything");
        var result = VolumeBuilder.Build([.. array.Disks.Take(2)]);
        Assert.Equal((OpenProblem.TooManyMissing, RaidLevel.RaidZ2), (Assert.Single(result.Arrays).Problem, result.Arrays[0].Level));
        Assert.Equal(OpenProblem.TooManyMissing, Assert.Single(result.Volumes).Problem);
    }

    /// <summary>What ZFS itself has written with each of them is checked below; these are the published examples.</summary>
    [Fact]
    public void The_checksums_are_those_of_their_inventors()
    {
        static string Hex(Action<ulong[]> hash)
        {
            var sum = new ulong[4];
            hash(sum);
            return Convert.ToHexStringLower(System.Runtime.InteropServices.MemoryMarshal.AsBytes<ulong>(sum));
        }

        Assert.Equal("53048e2681941ef99b2e29b76b4c7dabe4c2d0c634fc6d46e0e2f13107e7af23", Hex(sum => ZfsHashes.Sha512Of256("abc"u8, sum)));
        Assert.Equal("92b2b75604ed3c761f9d6f62392c8a9227ad0ea3f09573e783f1498a4ed60d26", Hex(sum => ZfsHashes.Blake3([], "whats the Elvish word for friend"u8, sum)));
    }

    [Fact]
    public void Wrong_content_on_a_disk_is_noticed_and_computed()
    {
        // two of five disks give back nonsense without any error: the checksums tell
        var array = FixtureArray.Load("zfs-everything");
        var random = new Random(3);
        List<VolumeDisk> disks = [.. array.Disks.Select((disk, index) => index is 1 or 3 ? disk with { Source = new NonsenseSource(disk.Source!, 4 << 20, disk.Source!.Length - (1 << 20), random) } : disk)];
        CheckPool(array, disks, "edonr/numbers.txt"); // the only kind of checksum that is not computed
    }

    /// <summary>A part of a disk gives back something else than was written.</summary>
    private sealed class NonsenseSource(IBlockSource source, long start, long end, Random random) : IBlockSource
    {
        public long Length => source.Length;

        public int SectorSize => source.SectorSize;

        public byte[] Read(long offset, int count)
        {
            var data = source.Read(offset, count);
            var (first, last) = (Math.Max(start - offset, 0), Math.Min(end - offset, data.Length));
            for (var at = first; at < last; at += 4096)
            {
                lock (random)
                {
                    data[at + random.Next((int)Math.Min(4096, last - at))] ^= 0x55;
                }
            }

            return data;
        }
    }

    [Fact]
    public void Snapshots_machines_and_encrypted_datasets_are_what_they_are()
    {
        var array = FixtureArray.Load("zfs-everything");
        var volumes = VolumeBuilder.Build(array.Disks).Volumes;
        var pool = volumes.Single(volume => volume.Kind == ContentKind.Zfs);
        var tree = pool.Files;

        // the state of yesterday stands beside the files, and is left out when everything is saved
        var packed = tree.List(tree.Root).Single(entry => entry.Name == "zstd");
        var snapshots = tree.List(packed).Single(entry => entry.IsAside);
        var yesterday = Assert.Single(tree.List(snapshots));
        Assert.Equal("gestern", yesterday.Name);
        Assert.InRange(yesterday.Modified!.Value, new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
        var prefix = yesterday.Path + "/";
        Assert.Equal(array.Files.Where(file => file.Volume == "zstd@gestern").Select(file => (file.Name, file.Size, file.Sha256)).Order(), FilesOf(tree, yesterday).Select(file => (file.Path[prefix.Length..], file.Size, HashOf(tree, file))).Order());

        var machine = volumes.Single(volume => volume.Name == "vm");
        Assert.Equal((ContentKind.Ext, "vmdisk"), (machine.Kind, machine.Label));
        var expected = array.Files.Single(file => file.Volume == "vm" && !file.Name.StartsWith("lost", StringComparison.Ordinal));
        var inside = machine.Files.List(machine.Files.Root).Single(entry => entry.Kind == FileKind.File);
        Assert.Equal((expected.Name, expected.Sha256), (inside.Name, HashOf(machine.Files, inside)));

        var secret = tree.List(tree.Root).Single(entry => entry.Name == "geheim");
        Assert.Contains("encrypted", Assert.Throws<IOException>(() => tree.List(secret)).Message);
    }

    private static void CheckPool(FixtureArray array, IReadOnlyList<VolumeDisk> disks, string? without = null)
    {
        var result = VolumeBuilder.Build(disks);
        var volume = result.Volumes.Single(volume => volume.Kind == ContentKind.Zfs);
        Assert.True(volume.HasFiles, $"{volume.Problem} {volume.Detail}");
        CheckFiles(array, volume, "", path => path == without || path.StartsWith("geheim/", StringComparison.Ordinal));
    }

    private static void CheckFiles(FixtureArray array, Volume volume, string name, Func<string, bool>? isLeftOut = null)
    {
        isLeftOut ??= _ => false;
        var tree = volume.Files;
        var found = FilesOf(tree, tree.Root).Where(file => !isLeftOut(file.Path)).ToDictionary(file => file.Path);
        foreach (var folder in array.Files.Where(file => file.Volume == name && file.Name.EndsWith('/')))
        {
            var inside = found.Keys.Where(path => path.StartsWith(folder.Name, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
            var list = string.Concat(inside.Select(path => HashOf(tree, found[path]) + "\n"));
            Assert.Equal((folder.Size, folder.Sha256), (inside.Count, Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(list)))));
            inside.ForEach(path => found.Remove(path));
        }

        var expected = array.Files.Where(file => file.Volume == name && !file.Name.EndsWith('/') && !isLeftOut(file.Name)).ToList();
        Assert.Equal(expected.Select(file => file.Name).Order(StringComparer.Ordinal), found.Keys.Order(StringComparer.Ordinal));
        Assert.All(expected, file => Assert.Equal((file.Name, file.Size, file.Sha256), (file.Name, found[file.Name].Size, HashOf(tree, found[file.Name]))));
        Assert.All(found.Values, file => Assert.Equal(2026, file.Modified?.Year));
    }

    private static string HashOf(IFileTree tree, FileEntry file)
    {
        using var content = tree.Open(file);
        return Convert.ToHexStringLower(SHA256.HashData(content));
    }

    /// <summary>All files but those of older states; an encrypted folder has none.</summary>
    private static IEnumerable<FileEntry> FilesOf(IFileTree tree, FileEntry folder)
    {
        IReadOnlyList<FileEntry> entries;
        try
        {
            entries = tree.List(folder);
        }
        catch (IOException exception) when (exception.Message.Contains("encrypted", StringComparison.Ordinal))
        {
            return [];
        }

        return entries.Where(entry => !entry.IsAside).SelectMany(entry => entry.IsFolder ? FilesOf(tree, entry) : entry.Kind == FileKind.File ? [entry] : []);
    }

    // ---- APFS -------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_files_of_macOS_are_right_however_they_are_packed()
    {
        var array = FixtureArray.Load("apfs-files");
        var volumes = VolumeBuilder.Build(array.Disks).Volumes;
        Assert.Equal(["Daten", "Geheim", "Genau"], volumes.Select(volume => volume.Label).Order(StringComparer.Ordinal));
        CheckFiles(array, volumes.Single(volume => volume.Label == "Daten"), "Daten", IsOfSystem);
        CheckFiles(array, volumes.Single(volume => volume.Label == "Genau"), "Genau", IsOfSystem);
        Assert.Equal(OpenProblem.Encrypted, volumes.Single(volume => volume.Label == "Geheim").Problem);

        var tree = volumes.Single(volume => volume.Label == "Daten").Files;
        Assert.Equal((FileKind.Link, "Dokumente/brief.txt"), tree.List(tree.Root).Where(entry => entry.Name == "link.txt").Select(entry => (entry.Kind, entry.Target)).Single());
    }

    [Fact]
    public void Files_deleted_from_APFS_come_back_from_its_older_states()
    {
        var array = FixtureArray.Load("apfs-states"); // large enough that the container still knows its states of the last minute
        var volume = Assert.Single(VolumeBuilder.Build(array.Disks).Volumes);
        CheckFiles(array, volume, "live", IsOfSystem);
        volume.ShowDeleted(DeletedFiles.Find(ContentKind.Apfs, volume.Devices[0], volume.Present, null, CancellationToken.None));
        var all = string.Join("\n", volume.DeletedFiles!.Select(entry => $"{entry.Path} {entry.Size} {entry.Condition}"));
        foreach (var file in array.Files.Where(file => file.Volume == "deleted"))
        {
            var entry = volume.DeletedFiles!.SingleOrDefault(entry => entry.Path == file.Name);
            Assert.True(entry is not null && (entry.Size, HashOf(volume.Files, entry), entry.Condition) == (file.Size, file.Sha256, FileCondition.Deleted), $"{file.Name} {file.Size} in\n{all}");
        }

        Assert.DoesNotContain(volume.DeletedFiles!, entry => entry.Name == "bleibt.txt");
    }

    private static bool IsOfSystem(string path) => path.StartsWith(".fseventsd/", StringComparison.Ordinal) || path.StartsWith(".Spotlight-V100/", StringComparison.Ordinal) || path.StartsWith(".Trashes/", StringComparison.Ordinal) || path.EndsWith(".DS_Store", StringComparison.Ordinal);

    [Fact]
    public void The_files_of_the_older_Mac_system_are_right()
    {
        var array = FixtureArray.Load("hfs-files");
        CheckFiles(array, VolumeBuilder.Build(array.Disks).Volumes.Single(volume => volume.Kind == ContentKind.HfsPlus), "Alt", path => IsOfSystem(path) || path.StartsWith(".journal", StringComparison.Ordinal) || path.StartsWith('\0') || path.StartsWith("Gepackt/", StringComparison.Ordinal)); // packed with LZVN: the library cannot
    }
}
