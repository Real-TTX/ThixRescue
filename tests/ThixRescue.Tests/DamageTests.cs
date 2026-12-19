using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>
/// File systems whose structures were overwritten at random: reading them may end in an <see cref="IOException"/> or leave entries out, but never in another exception,
/// an endless loop or an enormous allocation.
/// </summary>
public sealed class DamageTests
{
    [Theory]
    [InlineData("md-raid1-090", ContentKind.Ext)]
    [InlineData("ext4-crash", ContentKind.Ext)]
    [InlineData("large-btrfs", ContentKind.Btrfs)]
    [InlineData("large-xfs", ContentKind.Xfs)]
    [InlineData("large-ntfs", ContentKind.Ntfs)]
    [InlineData("del-fat32", ContentKind.Fat)]
    [InlineData("del-fat16", ContentKind.Fat)]
    [InlineData("del-exfat", ContentKind.ExFat)]
    [InlineData("apfs-files", ContentKind.Apfs)]
    public async Task Damaged_structures_never_end_in_more_than_an_io_error(string name, ContentKind kind)
    {
        await Scramble(VolumeBuilder.Build(FixtureArray.Load(name).Disks).Volumes.First(candidate => candidate.Kind == kind).Devices[0], source => ReadAll(kind, source));
    }

    [Theory]
    [InlineData("del-ntfs", ContentKind.Ntfs)]
    [InlineData("del-fat32", ContentKind.Fat)]
    [InlineData("del-fat16", ContentKind.Fat)]
    [InlineData("del-exfat", ContentKind.ExFat)]
    [InlineData("del-ext4", ContentKind.Ext)]
    [InlineData("del-ext3", ContentKind.Ext)]
    public Task The_search_for_deleted_files_survives_damage_as_well(string name, ContentKind kind) => Scramble(FixtureArray.Load(name).Disks[0].Source!, source => ReadDeleted(kind, source));

    [Fact]
    public Task The_search_for_deleted_files_of_macOS_survives_damage() => Scramble(VolumeBuilder.Build(FixtureArray.Load("apfs-files").Disks).Volumes[0].Devices[0], source => ReadDeleted(ContentKind.Apfs, source));

    [Theory]
    [InlineData("zfs-everything")]
    [InlineData("zfs-mirrors")]
    [InlineData("zfs-expanded")]
    public Task A_damaged_pool_never_ends_in_more_than_an_io_error(string name) => Scramble(new Nothing(), source => ReadPool(name, ((Scrambled)source).Seed, ((Scrambled)source).Strength));

    [Theory]
    [InlineData("types")]
    [InlineData("formatted-ntfs")]
    [InlineData("formatted-fat32")]
    [InlineData("win-formatted-exfat")]
    [InlineData("apfs-deleted")]
    public Task The_deep_search_survives_damage(string name) => Scramble(FixtureArray.Load(name).Disks[0].Source!, Search);

    /// <summary>Found by a long run: a block that is shorter than the description of its file says.</summary>
    [Fact]
    public void A_block_of_a_pool_that_is_too_short_is_an_io_error() => ReadPool("zfs-everything", 213_056, 1);

    private sealed class Nothing : IBlockSource
    {
        public long Length => 0;

        public int SectorSize => 512;

        public byte[] Read(long offset, int count) => [];
    }

    /// <summary>Every disk is damaged in its own way.</summary>
    internal static bool ReadPool(string name, int seed, int strength)
    {
        try
        {
            using var tree = ZfsTree.Open(ZfsPool.Open([.. FixtureArray.Load(name).Disks.Select((disk, index) => new Scrambled(disk.Source!, seed + index, strength))]));
            ReadTree(tree);
            foreach (var disk in tree.Disks)
            {
                VolumeBuilder.Build([new VolumeDisk(Guid.NewGuid(), disk.Name, disk.Source, [], PartitionReader.Read(disk.Source))]);
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    internal static bool Search(IBlockSource source)
    {
        var result = Core.Search.DeepSearch.Run(new Core.Search.DeepSearchScope(source, ContentKind.Unknown, null, IsOnlyFree: false), null, CancellationToken.None);
        var tree = new Core.Search.FoundTree(result.Files);
        foreach (var entry in tree.All.Take(300))
        {
            Read(tree, entry);
        }

        return true;
    }

    /// <summary>Found by a long run: sizes of exabytes in the first record of the MFT and in an inode, which were believed.</summary>
    [Theory]
    [InlineData("del-ntfs", ContentKind.Ntfs, 100_156)]
    [InlineData("del-ext4", ContentKind.Ext, 101_195)]
    public async Task Sizes_beyond_the_disk_are_not_believed(string name, ContentKind kind, int seed)
    {
        var source = new Scrambled(FixtureArray.Load(name).Disks[0].Source!, seed, 1 + seed % 8);
        var work = Task.Run(() => ReadAll(kind, source) | ReadDeleted(kind, source));
        Assert.True(await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(20))) == work, "does not end");
        await work;
    }

    private static async Task Scramble(IBlockSource whole, Func<IBlockSource, bool> read)
    {
        var random = new Random(11);
        var (succeeded, refused) = (0, 0);
        for (var round = 0; round < 60; round++)
        {
            var source = new Scrambled(whole, random.Next(), 1 + round / 6);
            var work = Task.Run(() => read(source));
            Assert.True(await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(20))) == work, $"round {round} does not end");
            if (await work)
            {
                succeeded++;
            }
            else
            {
                refused++;
            }
        }

        Assert.True(succeeded > 0 && succeeded + refused == 60, $"{succeeded} read, {refused} refused");
    }

    internal static bool ReadAll(ContentKind kind, IBlockSource source)
    {
        try
        {
            using var tree = FileTrees.Open(kind, source);
            ReadTree(tree);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void ReadTree(IFileTree tree)
    {
        var open = new Queue<FileEntry>([tree.Root]);
        for (var count = 0; count < 300 && open.TryDequeue(out var folder); count++)
        {
            try
            {
                foreach (var entry in tree.List(folder))
                {
                    if (entry.IsFolder)
                    {
                        open.Enqueue(entry);
                    }
                    else if (entry.Kind == FileKind.File)
                    {
                        Read(tree, entry);
                    }
                }
            }
            catch (IOException)
            {
            }
        }
    }

    internal static bool ReadDeleted(ContentKind kind, IBlockSource source)
    {
        try
        {
            var present = FileTrees.Open(kind, source);
            using var tree = new CombinedTree(present, DeletedFiles.Find(kind, source, present, null, CancellationToken.None));
            foreach (var entry in tree.All.Take(300).Where(entry => entry.Condition != FileCondition.NameOnly))
            {
                Read(tree, entry);
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void Read(IFileTree tree, FileEntry file)
    {
        try
        {
            using var content = tree.Open(file);
            content.ReadExactly(new byte[Math.Min(file.Size, 300_000)]);
            content.Position = Math.Max(0, file.Size - 1000);
            content.ReadExactly(new byte[Math.Min(file.Size, 1000)]);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Puts random bytes over some places of the blocks that are read, always the same ones for a seed.</summary>
    internal sealed class Scrambled(IBlockSource source, int seed, int strength) : IBlockSource
    {
        public int Seed => seed;

        public int Strength => strength;

        public long Length => source.Length;

        public int SectorSize => source.SectorSize;

        public byte[] Read(long offset, int count)
        {
            var data = source.Read(offset, count);
            for (var page = offset / 4096; page * 4096 < offset + data.Length; page++)
            {
                var random = new Random(unchecked((int)(page * 0x9E3779B1L ^ page >> 7) * 31 + seed)); // the same damage in every run
                if (random.Next(100) >= strength * 4)
                {
                    continue;
                }

                for (var change = 0; change < strength; change++)
                {
                    var at = page * 4096 + random.Next(4096) - offset;
                    var value = random.Next(3) switch { 0 => (byte)0xFF, 1 => (byte)random.Next(8), _ => (byte)random.Next(256) };
                    if (at >= 0 && at < data.Length)
                    {
                        data[at] = value;
                    }
                }
            }

            return data;
        }
    }
}
