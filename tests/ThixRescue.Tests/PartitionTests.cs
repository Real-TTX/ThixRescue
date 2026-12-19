using System.Security.Cryptography;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>
/// Partitions that are in no table any more: the disks of the fixtures after somebody deleted their table, their boot sectors or a single entry. What is found must open and hold
/// the files it held before.
/// </summary>
public sealed class PartitionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void All_partitions_of_a_disk_without_its_table_are_found(bool isThorough)
    {
        var image = Image("many-files");
        var table = PartitionReader.Read(image);
        WipeTable(image);
        Assert.Empty(PartitionReader.Read(image).Partitions);
        var result = Search(image, isThorough);
        Assert.Equal(table.Partitions.Select(partition => partition.Start), result.Partitions.Select(partition => partition.Start));
        Assert.Equal([ContentKind.Ext, ContentKind.Ext, ContentKind.Xfs, ContentKind.Xfs, ContentKind.Ntfs], result.Partitions.Select(partition => partition.Kind));
        Assert.Equal(["ext3", "ext4", "xfs", "xfs4", "ntfs"], result.Partitions.Select(partition => partition.Label));
        Assert.All(result.Partitions.Zip(table.Partitions), pair => Assert.InRange(pair.First.Size, pair.Second.Length - (1 << 20), pair.Second.Length));
        CheckFiles("many-files", result);
    }

    [Fact]
    public void One_deleted_partition_is_found_between_the_others()
    {
        var image = Image("many-files");
        var table = PartitionReader.Read(image);
        var without = table with { Partitions = [.. table.Partitions.Where(partition => partition.Index != 3)] };
        var result = PartitionFinder.Quick(Container(image, without), null, CancellationToken.None);
        Assert.Equal((table.Partitions[2].Start, ContentKind.Xfs, "xfs", false), (result.Partitions.Single().Start, result.Partitions[0].Kind, result.Partitions[0].Label, result.Partitions[0].FromCopy));
        Assert.True(result.Searched < 400 << 20, $"{result.Searched >> 20} MB read");
    }

    [Fact]
    public void A_damaged_beginning_is_replaced_by_the_copy()
    {
        // NTFS keeps its copy at the end, FAT32 and exFAT some sectors further, ext and XFS in other groups
        foreach (var name in new[] { "many-files", "md-raid5-parts" })
        {
            var image = name == "many-files" ? Image(name) : ArrayOf(name);
            // the small ext4 has a single group, so there is no copy of its beginning
            var partitions = PartitionReader.Read(image).Partitions.Where(partition => partition.Name != "ext4").ToList();
            WipeTable(image);
            foreach (var partition in partitions)
            {
                image.Write(partition.Start, new byte[2048]);
            }

            var result = Search(image, isThorough: true);
            result = result with { Partitions = [.. result.Partitions.Where(partition => partition.Label != "ext4")] };
            Assert.Equal(partitions.Select(partition => partition.Start), result.Partitions.Select(partition => partition.Start));
            Assert.All(result.Partitions, partition => Assert.True(partition.FromCopy, $"{partition.Kind}"));
            CheckFiles(name, result, without: "ext4");
        }
    }

    [Fact]
    public void A_file_system_that_was_formatted_over_is_still_found_behind_the_new_one()
    {
        // quick format: a small new FAT lies where the ext3 began
        var image = Image("many-files");
        var table = PartitionReader.Read(image);
        var fat = (SparseImage)FixtureArray.Load("del-fat16").Disks[0].Source!;
        image.Write(table.Partitions[0].Start, fat.Read(0, 200_000));
        var result = PartitionFinder.Thorough(Container(image, table), null, CancellationToken.None);
        var old = Assert.Single(result.Partitions, partition => partition.Start == table.Partitions[0].Start);
        Assert.True(old is { Kind: ContentKind.Ext, FromCopy: true });
    }

    [Fact]
    public void The_members_of_a_nas_are_found_after_windows_initialised_the_disk()
    {
        var image = Image("shr");
        var table = PartitionReader.Read(image);
        WipeTable(image);
        var result = Search(image, isThorough: false);
        Assert.Contains(result.Members, member => member.Kind == MetadataKind.LinuxRaid && member.Start == table.Partitions[0].Start);
    }

    [Fact]
    public void An_empty_disk_and_one_of_noise_have_no_partitions()
    {
        var empty = new SparseImage();
        empty.Write(600 << 20, [1]);
        Assert.Empty(Search(empty, isThorough: true).Partitions);
        var noise = new byte[40 << 20];
        new Random(4).NextBytes(noise);
        Assert.Empty(Search(new MemorySource(noise), isThorough: true).Partitions);
    }

    internal static SparseImage Image(string name) => ((SparseImage)FixtureArray.Load(name).Disks[0].Source!).Copy();

    /// <summary>What lies on an array, as one disk.</summary>
    private static SparseImage ArrayOf(string name)
    {
        var source = VolumeBuilder.Build(FixtureArray.Load(name).Disks).Sources[0];
        var image = new SparseImage();
        for (long offset = 0; offset < source.Length; offset += 1 << 20)
        {
            image.Write(offset, source.Read(offset, 1 << 20));
        }

        return image;
    }

    internal static void WipeTable(SparseImage image)
    {
        image.Write(0, new byte[34 * 512]);
        image.Write(image.Length - 33 * 512, new byte[33 * 512]);
    }

    private static PartitionContainer Container(IBlockSource source, PartitionTable table) => new("", source, table, [.. table.Partitions.Select(partition => (partition.Start, partition.End))], null);

    private static PartitionSearchResult Search(IBlockSource source, bool isThorough)
    {
        var container = Container(source, PartitionReader.Read(source));
        return isThorough ? PartitionFinder.Thorough(container, null, CancellationToken.None) : PartitionFinder.Quick(container, null, CancellationToken.None);
    }

    private static void CheckFiles(string name, PartitionSearchResult result, string without = "")
    {
        foreach (var files in FixtureArray.Load(name).Files.Where(file => file.Volume != without).GroupBy(file => file.Volume))
        {
            var partition = result.Partitions.Single(partition => partition.Label.Equals(files.Key, StringComparison.OrdinalIgnoreCase));
            using var tree = FileTrees.Open(partition.Kind, partition.Source);
            foreach (var file in files.Where(file => !file.Name.EndsWith('/') && !file.Name.Contains('/')))
            {
                using var content = tree.Open(tree.List(tree.Root).Single(entry => entry.Name == file.Name));
                Assert.Equal((files.Key, file.Name, file.Sha256), (files.Key, file.Name, Convert.ToHexStringLower(SHA256.HashData(content))));
            }
        }
    }
}
