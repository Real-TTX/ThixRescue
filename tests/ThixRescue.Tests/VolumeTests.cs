using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>
/// Putting arrays together and reading their files. The images were made by the tools of Linux (tests/fixtures): every arrangement of md filled with the numbers
/// of its sectors, and arrays with volume groups and file systems whose files have known checksums – all of them also with missing, outdated and defective disks.
/// </summary>
public sealed class VolumeTests
{
    private static readonly string Layouts = Path.Combine(Repository.Root, "tests", "fixtures", "layouts");

    // ---- Every arrangement ---------------------------------------------------------------------------------------------------

    public static TheoryData<string> LayoutNames() => [.. JsonDocument.Parse(File.ReadAllText(Path.Combine(Layouts, "index.json"))).RootElement.EnumerateArray().Select(layout => layout.GetProperty("name").GetString()!)];

    [Theory]
    [MemberData(nameof(LayoutNames))]
    public void An_arrangement_of_linux_is_read_whole_and_without_every_disk_it_can_miss(string name)
    {
        using var index = JsonDocument.Parse(File.ReadAllText(Path.Combine(Layouts, "index.json")));
        var layout = index.RootElement.EnumerateArray().Single(item => item.GetProperty("name").GetString() == name);
        var raw = MetadataTests.Unpack(Path.Combine(Layouts, name + ".br"));
        var disks = new List<VolumeDisk>();
        var start = 0;
        foreach (var member in layout.GetProperty("members").EnumerateArray())
        {
            var image = new SparseImage();
            image.Write(0, raw.AsSpan(start, member.GetProperty("length").GetInt32()));
            start += member.GetProperty("length").GetInt32();
            disks.Add(FixtureArray.Examine(image, disks.Count));
        }

        var size = layout.GetProperty("size").GetInt64();
        var count = disks.Count;
        var parities = name[7] switch { '4' or '5' => 1, '6' => 2, _ => 0 };
        CheckNumbers(disks, size, []);
        for (var first = 0; first < count; first++)
        {
            if (parities >= 1 || name.StartsWith("layout-10", StringComparison.Ordinal))
            {
                CheckNumbers(disks, size, [first]);
            }

            for (var second = first + 1; parities == 2 && second < count; second++)
            {
                CheckNumbers(disks, size, [first, second]);
            }
        }

        // one more than it can miss: it says so
        var tooMany = parities == 0 ? Math.Min(4, count - 1) : parities + 1;
        var result = VolumeBuilder.Build([.. disks.Skip(tooMany)]);
        Assert.Equal(OpenProblem.TooManyMissing, Assert.Single(result.Arrays).Problem);
        Assert.Empty(result.Volumes);
    }

    private static void CheckNumbers(List<VolumeDisk> disks, long size, int[] missing)
    {
        var result = VolumeBuilder.Build([.. disks.Where((_, index) => !missing.Contains(index))]);
        Assert.Equal((OpenProblem.None, string.Join(",", missing)), (Assert.Single(result.Arrays).Problem, string.Join(",", result.Arrays[0].Missing)));
        var source = Assert.Single(result.Sources);
        Assert.Equal(size, source.Length);
        var data = source.Read(0, (int)size);
        for (var sector = 0; sector < size / 512; sector++)
        {
            var found = (BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(sector * 512)), BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(sector * 512 + 8)));
            Assert.True(found == ((ulong)sector + 1, (ulong)sector + 2), $"sector {sector} without {string.Join(" and ", missing)}: {found}");
        }

        // the same in small pieces at odd places
        var random = new Random(7);
        for (var round = 0; round < 200; round++)
        {
            var offset = random.Next((int)size);
            var length = random.Next(1, 200_000);
            Assert.True(source.Read(offset, length).AsSpan().SequenceEqual(data.AsSpan(offset, (int)Math.Min(length, size - offset))));
        }
    }

    // ---- Real arrays with their files ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("md-raid1-090", 1)]
    [InlineData("md-raid1-10", 1)]
    [InlineData("md-raid1-12", 1)]
    [InlineData("md-raid5", 0)] // one disk is outdated: it is computed
    [InlineData("md-raid6", 2)]
    [InlineData("md-raid10", 1)]
    [InlineData("ddf-raid5", 1)]
    [InlineData("imsm-raid5", 1)]
    [InlineData("lvm", 0)]
    [InlineData("nas", 1)]
    [InlineData("btrfs-raid1", 1)]
    [InlineData("shr", 1)]
    [InlineData("lvm-thin", 0)]
    [InlineData("lvm-raid", 0)]
    [InlineData("md-raid0-ntfs", 0)]
    [InlineData("md-raid5-parts", 1)]
    [InlineData("md-raid6-xfs", 2)]
    [InlineData("btrfs-packed", 0)] // subvolumes, a snapshot, zlib and LZO, another default than the top
    [InlineData("many-files", 0)] // ext3, ext4, XFS and NTFS with a large folder, a file in pieces and links
    [InlineData("large-ext4", 1)]
    [InlineData("large-xfs", 2)]
    [InlineData("large-btrfs", 1)]
    [InlineData("large-ntfs", 1)]
    [InlineData("large-ntfs-raid0", 0)]
    [InlineData("ext4-crash", 0)] // the last files are only in the journal
    [InlineData("zfs-raidz1", 1)]
    [InlineData("zfs-raidz3", 2)]
    [InlineData("zfs-outdated", 0)] // one disk is outdated: it is computed
    [InlineData("zfs-expanded", 1)] // a disk was added to the RAID-Z1: old blocks have narrower stripes
    public void The_files_of_a_real_array_are_right_also_without_the_disks_it_can_miss(string name, int tolerance)
    {
        var array = FixtureArray.Load(name);
        CheckFiles(array, array.Disks);
        for (var first = 0; tolerance >= 1 && first < array.Disks.Count; first++)
        {
            CheckFiles(array, [.. array.Disks.Where((_, index) => index != first)]);
        }

        for (var first = 1; tolerance >= 2 && first < array.Disks.Count; first++)
        {
            CheckFiles(array, [.. array.Disks.Where((_, index) => index != 0 && index != first)]);
        }
    }

    /// <summary>Every file the script wrote is there with its content.</summary>
    internal static void CheckFiles(FixtureArray array, IReadOnlyList<VolumeDisk> disks, ArrayBuild? build = null)
    {
        var result = VolumeBuilder.Build(disks, build);
        var problems = string.Join("; ", result.Arrays.Select(found => $"{found.Kind} {found.Name} {found.Level} missing [{string.Join(",", found.Missing)}] {found.Problem}"))
                       + " | " + string.Join("; ", result.Volumes.Select(volume => $"{volume.Location}/{volume.Name} {volume.Kind} {volume.Label} {volume.Size} {volume.Problem}"));
        foreach (var files in array.Files.GroupBy(file => file.Volume))
        {
            var volumes = result.Volumes.Where(volume => volume.HasFiles && (files.Key.Length == 0 || result.Volumes.Count(other => other.HasFiles) == 1 ? volume.Label == "fixture" || result.Volumes.Count(other => other.HasFiles) == 1 : IsNamed(volume, files.Key))).OrderBy(volume => volume.Name != files.Key).ToList();
            Assert.True(volumes.Count == 1 || volumes.Count > 1 && volumes[0].Name == files.Key, $"{files.Key}: {problems}");
            Compare(volumes[0].Files, files, isNtfs: volumes[0].Kind == ContentKind.Ntfs);
        }
    }

    private static bool IsNamed(Volume volume, string name) => volume.Name == name || volume.Label.Equals(name, StringComparison.OrdinalIgnoreCase) || name is "ntfs" && volume.Kind == ContentKind.Ntfs || name is "xfs" && volume.Kind == ContentKind.Xfs;

    private static void Compare(IFileTree tree, IEnumerable<ExpectedFile> expected, bool isNtfs)
    {
        var found = AllFiles(tree, tree.Root).Where(file => !file.Path.StartsWith("lost+found", StringComparison.Ordinal)).ToDictionary(file => file.Path);

        if (isNtfs) // Linux keeps links there as small files of its own kind
        {
            foreach (var link in new[] { "far", "link.bin", "loop" })
            {
                found.Remove(link);
            }
        }

        // a folder with hundreds of files is one entry: how many there are, and the checksum of the list of their checksums
        foreach (var folder in expected.Where(file => file.Name.EndsWith('/')))
        {
            var inside = found.Keys.Where(path => path.StartsWith(folder.Name, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
            Assert.Equal((folder.Name, folder.Size), (folder.Name, inside.Count));
            var list = string.Concat(inside.Select(path => HashOf(tree, found[path]) + "\n"));
            Assert.Equal(folder.Sha256, Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(list))));
            inside.ForEach(path => found.Remove(path));
        }

        expected = expected.Where(file => !file.Name.EndsWith('/'));
        Assert.Equal(expected.Select(file => file.Name).Order(StringComparer.Ordinal), found.Keys.Order(StringComparer.Ordinal));
        foreach (var file in expected)
        {
            Assert.Equal((file.Name, file.Size, file.Sha256), (file.Name, found[file.Name].Size, HashOf(tree, found[file.Name])));
            Assert.InRange(found[file.Name].Modified!.Value, new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero));
        }
    }

    [Fact]
    public void Volumes_have_the_names_they_had_in_their_computer()
    {
        Assert.Equal(["FAT", "exfat", "windows"], VolumeBuilder.Build(FixtureArray.Load("md-raid5-parts").Disks).Volumes.Select(volume => volume.Label).Order(StringComparer.Ordinal));
        Assert.Equal(["ext3", "ext4", "ntfs", "xfs"], VolumeBuilder.Build(FixtureArray.Load("many-files").Disks).Volumes.Where(volume => volume.HasFiles && volume.Label != "xfs4").Select(volume => volume.Label).Order(StringComparer.Ordinal));
    }

    private static string HashOf(IFileTree tree, FileEntry file)
    {
        using var content = tree.Open(file);
        return Convert.ToHexStringLower(SHA256.HashData(content));
    }

    private static IEnumerable<FileEntry> AllFiles(IFileTree tree, FileEntry folder) => tree.List(folder).SelectMany(entry => entry.IsFolder ? AllFiles(tree, entry) : entry.Kind == FileKind.File ? [entry] : []);
}
