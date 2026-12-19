using System.Security.Cryptography;
using ThixRescue.Core.Business;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>
/// The way of a person: the disks are examined, the array is opened, its files are saved to a folder – with a disk away, with defects, stopped and continued, the disk pulled
/// out in between, a target that must not be. And how the build that was found stays with the array.
/// </summary>
public sealed class RescueTests : IDisposable
{
    private readonly TestData _data = new();
    private readonly string _target;

    public RescueTests()
    {
        _target = Path.Combine(_data.Folder, "Ziel");
        Directory.CreateDirectory(_target);
    }

    public void Dispose() => _data.Dispose();

    // ---- Opening and saving ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_files_of_a_raid_5_with_a_missing_disk_are_saved_and_right()
    {
        var array = FixtureArray.Load("large-ntfs");
        var devices = await ConnectAsync(array);
        _data.Disconnect(devices[1]);
        var opened = await RescueService.OpenAsync(RescueService.Sources()[0]);
        Assert.Equal([1], opened.Arrays.Single(found => found.Level == RaidLevel.Raid5).Missing);
        Assert.Single(opened.Absent);
        var volume = opened.Volumes.Single(volume => volume.HasFiles);

        var outcome = await SaveAsync(volume);
        Assert.Equal((false, null, 0L, 0L, 0L, null), (outcome.IsStopped, outcome.Problem, outcome.AlreadyThere, outcome.Damaged, outcome.Failed, outcome.Report));
        Assert.Equal(array.Files.Count, outcome.Saved);
        Assert.True(opened.Computed > 0);
        CheckSaved(array, Path.Combine(_target, "data"));
        Assert.Empty(Directory.GetFiles(_target, "*.part", SearchOption.AllDirectories));

        // once more into the same folder: nothing is written twice, and a file that was changed meanwhile is not overwritten
        var changed = Path.Combine(_target, "data", "random.bin");
        await File.WriteAllTextAsync(changed, "meins");
        outcome = await SaveAsync(volume);
        Assert.Equal((1L, (long)array.Files.Count - 1), (outcome.Saved, outcome.AlreadyThere));
        Assert.Equal("meins", await File.ReadAllTextAsync(changed));
        Assert.Equal(array.Files.Single(file => file.Name == "random.bin").Sha256, HashOf(Path.Combine(_target, "data", "random (2).bin")));
    }

    [Fact]
    public async Task Only_what_was_chosen_is_saved()
    {
        await ConnectAsync(FixtureArray.Load("large-ntfs"));
        var volume = (await RescueService.OpenAsync(RescueService.Sources()[0])).Volumes.Single(volume => volume.HasFiles);
        var root = await RescueService.ListAsync(volume);
        var outcome = await SaveAsync(volume, [.. root.Where(entry => entry.Name is "empty.txt" or "Ordner mit Leerzeichen")]);
        Assert.Equal(43, outcome.Saved);
        Assert.Equal(["Ordner mit Leerzeichen", "empty.txt"], Directory.GetFileSystemEntries(_target).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Defects_without_parity_cost_their_sectors_and_are_named()
    {
        var array = FixtureArray.Load("large-ntfs-raid0");
        var images = array.Disks.Select(disk => ((SparseImage)disk.Source!).Copy()).ToList();
        await ConnectAsync(array, images);
        var volume = (await RescueService.OpenAsync(RescueService.Sources()[0])).Volumes.Single(volume => volume.HasFiles);

        // one defective sector in the middle of the only large text
        var entries = await RescueService.ListAsync(volume);
        var folder = entries.Single(entry => entry.Name == "Ordner mit Leerzeichen");
        var text = (await RescueService.ListAsync(volume, folder)).Single(entry => entry.Name == "numbers.txt");
        var expected = await RescueService.ReadAsync(volume, text, 10_000_000);
        var part = expected.AsSpan(500_000, 64).ToArray();
        var image = images.Single(candidate => candidate.IndexOf(part) >= 0);
        var position = image.IndexOf(part);
        image.Defects.Add((position / 512 * 512, 512));
        await RescueService.OpenAsync(RescueService.Sources()[0]);
        volume = RescueService.Current!.Volumes.Single(candidate => candidate.HasFiles);

        var outcome = await SaveAsync(volume);
        Assert.Equal((1L, 0L, (long)array.Files.Count - 1), (outcome.Damaged, outcome.Failed, outcome.Saved));
        Assert.Contains("numbers.txt: 4 KB nicht lesbar", await File.ReadAllTextAsync(outcome.Report!), StringComparison.Ordinal);
        var saved = await File.ReadAllBytesAsync(Path.Combine(_target, "data", "Ordner mit Leerzeichen", "numbers.txt"));
        Assert.Equal(expected.Length, saved.Length);
        var different = Enumerable.Range(0, saved.Length).Where(index => saved[index] != expected[index]).ToList();
        Assert.InRange(different.Count, 1, 4096);
        Assert.InRange(different[^1] - different[0], 0, 4095);
        Assert.All(different, index => Assert.Equal(0, saved[index]));
    }

    [Fact]
    public async Task A_defect_on_one_disk_of_a_raid_5_costs_nothing()
    {
        var array = FixtureArray.Load("large-ext4");
        var images = array.Disks.Select(disk => ((SparseImage)disk.Source!).Copy()).ToList();
        for (var place = 0; place < images.Count; place++)
        {
            // every disk has defects, but no two in the same row
            images[place].Defects.AddRange(Enumerable.Range(0, 200).Select(index => (135_266_304L + (index * 4 + place) * 262_144L + 8192, 4096L)));
        }

        await ConnectAsync(array, images);
        var volume = (await RescueService.OpenAsync(RescueService.Sources()[0])).Volumes.Single(volume => volume.HasFiles);
        var outcome = await SaveAsync(volume);
        Assert.Equal((0L, 0L, null), (outcome.Damaged, outcome.Failed, outcome.Problem));
        CheckSaved(array, Path.Combine(_target, "data"));
    }

    [Fact]
    public async Task Saving_can_be_stopped_and_goes_on_in_the_same_folder()
    {
        var array = FixtureArray.Load("shr");
        await ConnectAsync(array);
        var volume = (await RescueService.OpenAsync(RescueService.Sources()[0])).Volumes.Single(volume => volume.HasFiles);
        void StopEarly(object? sender, CopyJob job)
        {
            if (job.Progress is { IsCounting: false, Bytes: > 8 << 20 })
            {
                job.Stop();
            }
        }

        // slow enough that something is left to stop
        _data.BeforeRead = (_, _) => Thread.Sleep(20);
        RescueService.ProgressChanged += StopEarly;
        var outcome = await SaveAsync(volume);
        RescueService.ProgressChanged -= StopEarly;
        _data.BeforeRead = null;
        Assert.True(outcome is { IsStopped: true, Problem: null } && outcome.Saved < array.Files.Count, $"{outcome.Saved}");
        Assert.Empty(Directory.GetFiles(_target, "*.part", SearchOption.AllDirectories));

        outcome = await SaveAsync(volume);
        Assert.Equal((false, (long)array.Files.Count), (outcome.IsStopped, outcome.Saved + outcome.AlreadyThere));
        CheckSaved(array, Path.Combine(_target, "volume1"));
    }

    [Fact]
    public async Task A_disk_that_is_pulled_out_ends_saving_instead_of_writing_zeros()
    {
        var array = FixtureArray.Load("shr");
        var devices = await ConnectAsync(array);
        var volume = (await RescueService.OpenAsync(RescueService.Sources()[0])).Volumes.Single(volume => volume.HasFiles);
        _data.BeforeRead = (device, _) =>
        {
            // the dock with the two large disks: together they hold the whole second part of the volume
            if ((device == devices[2].Id || device == devices[3].Id) && Directory.Exists(Path.Combine(_target, "volume1", "mehr")))
            {
                _data.Disks.RemoveAll(disk => disk.Id == devices[2].Id || disk.Id == devices[3].Id);
                throw new IOException("The device is not connected.");
            }
        };
        var outcome = await SaveAsync(volume);
        Assert.Contains("antwortet nicht mehr", outcome.Problem, StringComparison.Ordinal);
        Assert.Equal(0, outcome.Damaged);
        Assert.Empty(Directory.GetFiles(_target, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Nothing_is_saved_onto_a_disk_that_is_being_rescued()
    {
        var array = FixtureArray.Load("large-ntfs");
        var devices = await ConnectAsync(array);
        var opened = await RescueService.OpenAsync(RescueService.Sources()[0]);
        var volume = opened.Volumes.Single(volume => volume.HasFiles);
        Assert.Equal("Target", Assert.Throws<BusinessException>(() => RescueService.Save(volume, [], "")).Field);
        Assert.Equal("Target", Assert.Throws<BusinessException>(() => RescueService.Save(volume, [], Path.Combine(_target, "gibt es nicht"))).Field);

        // the folder lies on one of the disks: Windows has mounted it
        var index = _data.Disks.FindIndex(disk => disk.Id == devices[0].Id);
        _data.Disks[index] = _data.Disks[index] with { Volumes = [new DiskVolume(Path.GetPathRoot(_target)!, "", "NTFS", 1)] };
        DiskService.Refresh();
        Assert.Contains("untersuchten Platten", Assert.Throws<BusinessException>(() => RescueService.Save(volume, [], _target)).Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_target));
        Assert.False(RescueService.IsBusy);
    }

    [Theory]
    [InlineData("Rechnung: 12/2019?.pdf", "Rechnung_ 12_2019_.pdf")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("Ende. . ", "Ende")]
    [InlineData("...", "_")]
    [InlineData("ganz normal.txt", "ganz normal.txt")]
    public void Names_that_windows_forbids_are_changed(string name, string expected) => Assert.Equal(expected, CopyJob.SafeName(name));

    // ---- The build of an array -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_build_that_was_searched_stays_with_the_array_and_opens_it()
    {
        var array = FixtureArray.Load("large-ext4");
        var devices = await ConnectAsync(array, WithoutMetadata(array));
        foreach (var disk in DiskService.Known)
        {
            DiskService.Assign(disk.Id, "X", null); // too little on them to see by itself that they belong together
        }

        var found = ArrayService.Find("X")!;
        Assert.True(LayoutService.NeedsSearch(found));
        var source = RescueService.Sources().Single(candidate => candidate.Key == "X");
        Assert.Equal("Build", (await Assert.ThrowsAsync<BusinessException>(() => RescueService.OpenAsync(source))).Field);

        var fractions = new List<double>();
        var suggestions = await LayoutService.SearchAsync("X", fractions.Add, CancellationToken.None);
        Assert.True(suggestions[0].IsReadable);
        Assert.Equal(1, fractions[^1]);
        LayoutService.Save("X", suggestions[0].Build);

        // the card and the labels show the places now
        found = ArrayService.Find("X")!;
        Assert.Equal((RaidLevel.Raid5, 4, 65536, ParityLayout.LeftSymmetric), (found.Level, found.Places, found.ChunkSize, found.Layout));
        Assert.Equal(["SN-0", "SN-1", "SN-2", "SN-3"], found.Members.Select(member => DiskService.Find(member.DiskId)!.Serial));

        // … also after a restart, and with a disk away
        DiskService.Reset();
        RescueStore.Close();
        _data.Disconnect(devices[2]);
        var opened = await RescueService.OpenAsync(RescueService.Sources().Single(candidate => candidate.Key == "X"));
        Assert.Equal([2], opened.Arrays[0].Missing);
        Assert.Equal(array.Files.Count, (await SaveAsync(opened.Volumes.Single(volume => volume.HasFiles))).Saved);
        CheckSaved(array, Path.Combine(_target, "data"));

        LayoutService.Save("X", null);
        Assert.True(LayoutService.NeedsSearch(ArrayService.Find("X")!));
    }

    [Fact]
    public async Task A_build_by_hand_is_checked_for_what_cannot_be()
    {
        var array = FixtureArray.Load("large-ext4");
        await ConnectAsync(array);
        var right = LayoutService.BuildOf(ArrayService.List()[0])!;
        Assert.Equal((RaidLevel.Raid5, 2, 65536, 135_266_304L, 4), (right.Level, right.MdLayout, right.ChunkSize, right.DataStart, right.Places));
        var good = await LayoutService.CheckAsync(right);
        Assert.True(good is { IsReadable: true, Kind: ContentKind.Ext, Label: "data" });
        var wrong = await LayoutService.CheckAsync(right with { Disks = [right.Disks[1], right.Disks[0], right.Disks[2], right.Disks[3]] });
        Assert.False(wrong.IsReadable);

        string? FieldOf(ArrayBuild build) => Assert.Throws<BusinessException>(() => LayoutService.Validate(build)).Field;
        Assert.Equal("Disks", FieldOf(right with { Disks = [right.Disks[0], right.Disks[0], right.Disks[1]] }));
        Assert.Equal("Disks", FieldOf(right with { Disks = [right.Disks[0], null, null] }));
        Assert.Equal("Disks", FieldOf(right with { Level = RaidLevel.Raid0, Disks = [right.Disks[0], null] }));
        Assert.Equal("Disks", FieldOf(right with { Disks = [right.Disks[0], right.Disks[1]] }));
        Assert.Equal("DataStart", FieldOf(right with { DataStart = 100 }));
    }

    [Fact]
    public void The_picture_of_a_raid_shows_data_and_parity_where_they_lie()
    {
        ArrayBuild Build(RaidLevel level, int layout, int places) => new() { Level = level, MdLayout = layout, ChunkSize = 65536, Disks = [.. Enumerable.Range(0, places).Select(_ => (Guid?)Guid.NewGuid())] };
        string Text(ArrayBuild build, int rows) => string.Join(" / ", StripePicture.Rows(build, rows).Select(row => string.Join(" ", row.Select(cell => cell.IsP ? "P" : cell.IsQ ? "Q" : cell.Data < 0 ? "." : cell.Data.ToString()))));
        Assert.Equal("0 1 2 P / 4 5 P 3 / 8 P 6 7 / P 9 10 11", Text(Build(RaidLevel.Raid5, 2, 4), 4));
        Assert.Equal("0 1 2 P / 3 4 P 5 / 6 P 7 8 / P 9 10 11", Text(Build(RaidLevel.Raid5, 0, 4), 4));
        Assert.Equal("Q 0 1 2 P / 3 4 5 P Q", Text(Build(RaidLevel.Raid6, 2, 5), 2));
        Assert.Equal("0 0 1 1 / 2 2 3 3", Text(Build(RaidLevel.Raid10, 0x102, 4), 2));
        Assert.Equal("0 1 2 3 / 4 5 6 7 / 3 0 1 2 / 7 4 5 6", Text(Build(RaidLevel.Raid10, 0x201, 4), 4));
        Assert.Equal("", Text(Build(RaidLevel.Raid1, -1, 2), 4));
    }

    [Fact]
    public async Task A_missing_disk_of_unraid_is_computed_from_the_others()
    {
        // three data disks with a file system of their own – two of them real ones – and the parity over them
        var disks = new[] { FixtureArray.Load("md-raid1-090").Disks[0], FixtureArray.Load("md-raid1-10").Disks[0] }.Select(disk => (SparseImage)disk.Source!).ToList();
        var parity = new SparseImage();
        for (long offset = 0; offset < disks[0].Length; offset += 1 << 20)
        {
            var block = disks[0].Read(offset, 1 << 20);
            ParityMath.Xor(block, disks[1].Read(offset, 1 << 20));
            parity.Write(offset, block);
        }

        List<VolumeDisk> all = [.. new[] { parity, disks[0], disks[1] }.Select((image, index) => FixtureArray.Examine(image, index))];
        var build = new ArrayBuild { Level = RaidLevel.Unraid, Disks = [all[0].Id, null, all[2].Id] };
        var volumes = VolumeBuilder.Build(all, build).Volumes;
        var computed = Assert.Single(volumes, volume => volume is { IsComputed: true, HasFiles: true });
        var expected = FixtureArray.Load("md-raid1-090").Files.Single(file => file.Name == "Documents/numbers.txt");
        var documents = computed.Files.List(computed.Files.Root).Single(entry => entry.Name == "Documents");
        await using var content = computed.Files.Open(computed.Files.List(documents).Single(entry => entry.Name == "numbers.txt"));
        Assert.Equal(expected.Sha256, Convert.ToHexStringLower(await SHA256.HashDataAsync(content)));
    }

    // ---- Help ------------------------------------------------------------------------------------------------------------------------

    private async Task<List<DiskDevice>> ConnectAsync(FixtureArray array, List<SparseImage>? images = null)
    {
        var devices = array.Disks.Select((disk, index) => _data.Connect($"SN-{index}", images?[index] ?? disk.Source!)).ToList();
        await ExaminationService.RunAsync(devices);
        return devices;
    }

    /// <summary>The disks of a Linux array after somebody wiped its superblocks.</summary>
    private static List<SparseImage> WithoutMetadata(FixtureArray array) => [.. array.Disks.Select(disk =>
    {
        var image = ((SparseImage)disk.Source!).Copy();
        image.Write(0, new byte[65536]);
        return image;
    })];

    private async Task<CopyOutcome> SaveAsync(Volume volume, IReadOnlyList<FileEntry>? entries = null)
    {
        var finished = new TaskCompletionSource<CopyOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Take(object? sender, CopyOutcome outcome) => finished.TrySetResult(outcome);
        RescueService.Finished += Take;
        try
        {
            RescueService.Save(volume, entries ?? [], _target);
            return await finished.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            RescueService.Finished -= Take;
        }
    }

    private static void CheckSaved(FixtureArray array, string folder) => Assert.All(array.Files, file =>
    {
        var path = Path.Combine(folder, file.Name.Replace('/', Path.DirectorySeparatorChar));
        Assert.Equal((file.Name, file.Sha256), (file.Name, HashOf(path)));
        Assert.Equal(2026, File.GetLastWriteTimeUtc(path).Year);
    });

    private static string HashOf(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
}
