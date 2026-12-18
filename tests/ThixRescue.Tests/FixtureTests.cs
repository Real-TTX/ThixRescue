using System.Text.Json;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Tests;

/// <summary>
/// The whole way with the images of real arrays (tests/fixtures/data, made by mdadm, LVM and ZFS): all their members in one pile, examined and sorted – with
/// their metadata, and for the arrays with redundancy also without it.
/// </summary>
public sealed class FixtureTests
{
    private static readonly Lazy<IReadOnlyList<(string Array, KnownDisk Disk)>> Pile = new(Load);

    [Fact]
    public void A_pile_of_real_disks_is_sorted_by_its_metadata()
    {
        var pile = Pile.Value;
        var arrays = ArrayFinder.Find([.. pile.Select(item => item.Disk)]);
        var names = arrays.Select(array => array.Members.Select(member => pile.Single(item => item.Disk.Id == member.DiskId).Array).Distinct().ToList()).ToList();
        Assert.All(names, found => Assert.Single(found));
        Assert.Equal(pile.Select(item => item.Array).Distinct().Order(StringComparer.Ordinal), names.Select(found => found[0]).Order(StringComparer.Ordinal));

        FoundArray Of(string name) => arrays[names.FindIndex(found => found[0] == name)];
        Assert.All(arrays, array => Assert.Equal((Certainty.Sure, 0), (array.Certainty, array.Missing)));
        Assert.Equal(
            [("btrfs-raid1", RaidLevel.Raid1, 3), ("ddf-raid5", RaidLevel.Raid5, 4), ("imsm-raid5", RaidLevel.Raid5, 4), ("lvm", RaidLevel.Pool, 2), ("md-raid10", RaidLevel.Raid10, 4), ("md-raid5", RaidLevel.Raid5, 4), ("md-raid6", RaidLevel.Raid6, 5), ("nas", RaidLevel.Raid5, 3), ("zfs-raidz1", RaidLevel.RaidZ1, 3)],
            new[] { "btrfs-raid1", "ddf-raid5", "imsm-raid5", "lvm", "md-raid10", "md-raid5", "md-raid6", "nas", "zfs-raidz1" }.Select(name => (name, Of(name).Level, Of(name).Places)));

        // the third member of this one failed and stayed behind; the NAS has its mirrored system partition as a second part
        Assert.Equal(2, Assert.Single(Of("md-raid5").Members, member => member.IsOutdated).Place);
        Assert.Equal(2, Of("nas").Parts.Count);
        Assert.All(arrays.Where(array => array != Of("lvm")), array => Assert.Equal(Enumerable.Range(0, array.Places), array.Members.Select(member => member.Place)));
    }

    /// <summary>
    /// Every array carries the same files at nearly the same places, like cloned computers, and only about ten samples of a member say anything at all: the hardest
    /// pile there is. What is found must be right; that the RAID 5 and 6 of md stay out of it is fine, as they cannot be told apart from each other here.
    /// </summary>
    [Fact]
    public void Without_metadata_the_contents_never_mix_two_real_arrays()
    {
        var pile = Pile.Value.Where(item => item.Array is not ("btrfs-raid1" or "lvm" or "nas" or "zfs-raidz1")).ToList();
        var arrays = ArrayFinder.Find([.. pile.Select(item => WithoutMetadata(item.Disk))]);
        var found = arrays.Select(array => (Names: array.Members.Select(member => pile.Single(item => item.Disk.Id == member.DiskId).Array).Distinct().ToList(), array.Level, array.Members.Count)).ToList();
        Assert.All(found, array => Assert.Single(array.Names));
        Assert.Equal(
            [("ddf-raid5", RaidLevel.Raid5, 4), ("imsm-raid5", RaidLevel.Raid5, 4), ("md-raid1-090", RaidLevel.Raid1, 2), ("md-raid1-10", RaidLevel.Raid1, 2), ("md-raid1-12", RaidLevel.Raid1, 2), ("md-raid10", RaidLevel.Raid1, 2), ("md-raid10", RaidLevel.Raid1, 2)],
            found.Select(array => (array.Names[0], array.Level, array.Count)).Order());
    }

    [Theory]
    [InlineData("ddf-raid5", RaidLevel.Raid5, 4)]
    [InlineData("imsm-raid5", RaidLevel.Raid5, 4)]
    [InlineData("md-raid5", RaidLevel.Raid5, 4)]
    [InlineData("md-raid6", RaidLevel.Raid6, 5)]
    public void A_real_array_is_found_by_its_contents_alone(string name, RaidLevel level, int disks)
    {
        var array = Assert.Single(ArrayFinder.Find([.. Pile.Value.Where(item => item.Array == name).Select(item => WithoutMetadata(item.Disk))]));
        Assert.Equal((level, disks, EvidenceKind.Parity), (array.Level, array.Members.Count, array.Evidence));
    }

    private static KnownDisk WithoutMetadata(KnownDisk disk) => disk with { Memberships = [], Traces = [], Contents = [], Table = new PartitionTable() };

    private static IReadOnlyList<(string Array, KnownDisk Disk)> Load()
    {
        var pile = new List<(string, KnownDisk)>();
        foreach (var folder in Directory.GetDirectories(Path.Combine(Repository.Root, "tests", "fixtures", "data")))
        {
            using var expected = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "expected.json")));
            foreach (var member in expected.RootElement.GetProperty("members").EnumerateArray())
            {
                var raw = MetadataTests.Unpack(Path.Combine(folder, member.GetProperty("file").GetString()!));
                var serial = member.GetProperty("serial").GetString()!;
                var found = DiskExaminer.Examine(new MemorySource(raw), null, CancellationToken.None, serial);
                pile.Add((Path.GetFileName(folder), new KnownDisk
                {
                    Id = Guid.NewGuid(), Serial = serial, Size = raw.Length, Table = found.Table, Contents = found.Contents, Memberships = found.Memberships, Traces = found.Traces, Fingerprint = found.Fingerprint,
                }));
            }
        }

        var random = new Random(1);
        return [.. pile.OrderBy(_ => random.Next())];
    }
}
