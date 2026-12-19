using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>
/// Finding order, chunk size and rotation without any metadata of the array, on the images of real arrays – small ones and such with disks of terabytes –, shuffled, also
/// with a disk missing. What is found must bring back every file with its checksum.
/// </summary>
public sealed class LayoutTests
{
    [Theory]
    [InlineData("large-ext4", RaidLevel.Raid5, 64, 2)]
    [InlineData("large-btrfs", RaidLevel.Raid5, 64, 2)]
    [InlineData("large-ntfs", RaidLevel.Raid5, 256, 0)]
    [InlineData("large-xfs", RaidLevel.Raid6, 64, 2)]
    [InlineData("large-ntfs-raid0", RaidLevel.Raid0, 128, -1)]
    public void The_build_of_a_large_array_is_found_without_its_metadata(string name, RaidLevel level, int chunk, int layout)
    {
        var array = FixtureArray.Load(name);
        var disks = Shuffled(array.Disks);
        Expect(array, disks, new LayoutHint(level, 0, false), level, chunk, layout, missing: []);
        Expect(array, disks, new LayoutHint(RaidLevel.Unknown, 0, false), level, chunk, layout, missing: []);
    }

    [Theory]
    [InlineData("large-ext4", RaidLevel.Raid5, 64, 2)]
    [InlineData("large-btrfs", RaidLevel.Raid5, 64, 2)]
    [InlineData("large-ntfs", RaidLevel.Raid5, 256, 0)]
    [InlineData("large-xfs", RaidLevel.Raid6, 64, 2)]
    public void A_missing_disk_gets_its_place_whichever_it_is(string name, RaidLevel level, int chunk, int layout)
    {
        var array = FixtureArray.Load(name);
        for (var missing = 0; missing < array.Disks.Count; missing++)
        {
            Expect(array, Shuffled([.. array.Disks.Where((_, index) => index != missing)]), new LayoutHint(level, 0, true), level, chunk, layout, missing: [missing]);
        }
    }

    /// <summary>Hardly anything on it tells its place: the files decide, an archive and a text.</summary>
    [Theory]
    [InlineData(3, 65536, 2)]
    [InlineData(4, 65536, 0)]
    [InlineData(4, 131072, 3)]
    [InlineData(5, 32768, 1)]
    public void A_small_ntfs_is_found_by_its_files(int places, int chunk, int layout)
    {
        var members = SmallNtfs(places, chunk, layout);
        var disks = members.Select((data, index) => new VolumeDisk(new Guid(index + 1, 0, 0, new byte[8]), $"Disk {index}", new MemorySource(data), [], new PartitionTable())).ToList();
        var found = LayoutFinder.Find(disks, new LayoutHint(RaidLevel.Raid5, 0, false), null, CancellationToken.None);
        var all = string.Join("\n", found.Select(candidate => $"{candidate.Score:P1} {candidate.Hits}/{candidate.Anchors} {candidate.Kind} {candidate.IsReadable}: {candidate.Build.ChunkSize / 1024}K layout {candidate.Build.MdLayout} start {candidate.Build.DataStart} {string.Join(",", candidate.Build.Disks.Select(id => disks.FindIndex(disk => disk.Id == id)))}"));
        Assert.True(found.Count > 0 && found[0].Build is var best && (best.ChunkSize, best.MdLayout, best.DataStart) == (chunk, layout, 0) && best.Disks.SequenceEqual(disks.Select(disk => (Guid?)disk.Id)), all);
    }

    private static List<byte[]> SmallNtfs(int places, int chunk, int layout)
    {
        var rows = (32 << 20) / chunk;
        var content = new byte[rows * (places - 1) * chunk];
        using (var stream = new MemoryStream(content))
        using (var files = DiscUtils.Ntfs.NtfsFileSystem.Format(stream, "Test", DiscUtils.Geometry.FromCapacity(content.Length), 0, content.Length / 512))
        {
            using (var text = files.OpenFile("Text.txt", FileMode.Create, FileAccess.Write))
            {
                text.Write(System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 60_000).Select(line => $"Zeile {line}\n"))));
            }

            using var packed = files.OpenFile("archiv.zip", FileMode.Create, FileAccess.Write);
            using var buffer = new MemoryStream();
            using (var archive = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                using var entry = archive.CreateEntry("inhalt.bin", System.IO.Compression.CompressionLevel.NoCompression).Open();
                var data = new byte[3_000_000];
                new Random(6).NextBytes(data);
                entry.Write(data);
            }

            packed.Write(buffer.ToArray());
        }

        var members = Enumerable.Range(0, places).Select(_ => new byte[rows * chunk]).ToList();
        var patterns = ArrayGeometry.ParityPatterns(5, layout, places)!;
        for (var row = 0; row < rows; row++)
        {
            var pattern = patterns[row % patterns.Length];
            var parity = members[pattern.P].AsSpan(row * chunk, chunk);
            for (var index = 0; index < places - 1; index++)
            {
                var part = content.AsSpan((row * (places - 1) + index) * chunk, chunk);
                part.CopyTo(members[pattern.Data[index]].AsSpan(row * chunk));
                ParityMath.Xor(parity, part);
            }
        }

        return members;
    }

    private static List<VolumeDisk> Shuffled(IReadOnlyList<VolumeDisk> disks)
    {
        var random = new Random(3);
        return [.. disks.OrderBy(_ => random.Next()).Select(disk => disk with { Memberships = [] })];
    }

    private static void Expect(FixtureArray array, List<VolumeDisk> disks, LayoutHint hint, RaidLevel level, int chunk, int layout, int[] missing)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var found = LayoutFinder.Find(disks, hint, null, CancellationToken.None);
        var all = $"hint {hint}, without {string.Join(",", missing)}, {watch.ElapsedMilliseconds} ms\n" + string.Join("\n", found.Select(candidate => $"{candidate.Score:P0} {candidate.Hits}/{candidate.Anchors} {candidate.Kind} {candidate.Label} readable {candidate.IsReadable}: {candidate.Build.Level} {candidate.Build.ChunkSize / 1024}K layout {candidate.Build.MdLayout} start {candidate.Build.DataStart} "
            + string.Join(",", candidate.Build.Disks.Select(id => id is null ? "-" : array.Disks.ToList().FindIndex(disk => disk.Id == id).ToString()))));
        Assert.True(found.Count > 0, all);
        var best = found[0].Build;
        var start = array.Disks[0].Memberships[0].DataStart;
        var expected = array.Disks.Select((disk, index) => missing.Contains(index) ? (Guid?)null : disk.Id);
        Assert.True((level, chunk * 1024, layout, start) == (best.Level, best.ChunkSize, best.MdLayout, best.DataStart) && expected.SequenceEqual(best.Disks) && found[0].IsReadable, all);
        VolumeTests.CheckFiles(array, disks, best);
        Console.WriteLine(all);
    }
}
