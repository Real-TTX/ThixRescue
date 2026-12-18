using ThixRescue.Core.Business;
using ThixRescue.Core.Imaging;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Tests;

/// <summary>
/// Making images: the map, the passes over a disk with defects, stopping and going on, and everything that gets in the way – the disk unplugged, a dock that
/// hangs, another disk in its place, a full drive. Then the image in place of the disk.
/// </summary>
public sealed class ImagingTests : IDisposable
{
    private const int MiB = 1024 * 1024;

    private readonly TestData _data = new();

    public void Dispose()
    {
        ImageWriter.FailWriteForTests = null;
        ImagingService.SpaceForTests = null;
        _data.Dispose();
    }

    // ---- The map ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_map_says_the_same_as_a_plain_list_of_sectors()
    {
        const int size = 400;
        var random = new Random(1);
        var map = new RescueMap(size);
        var plain = new AreaState[size];
        for (var round = 0; round < 3000; round++)
        {
            var start = random.Next(size);
            var length = random.Next(1, Math.Min(60, size - start) + 1);
            var state = (AreaState)random.Next(5);
            map.Set(start, length, state);
            Array.Fill(plain, state, start, length);
        }

        var areas = map.Areas;
        Assert.Equal(plain, areas.SelectMany(area => Enumerable.Repeat(area.State, (int)area.Length)));
        Assert.All(areas.Zip(areas.Skip(1)), pair => Assert.True(pair.First.End == pair.Second.Start && pair.First.State != pair.Second.State));
        foreach (var state in Enum.GetValues<AreaState>())
        {
            Assert.Equal(plain.Count(other => other == state), map.Count(state));
            for (var from = 0; from < size; from += 7)
            {
                var next = Array.FindIndex(plain, from, other => other == state);
                Assert.Equal(next < 0 ? null : next, map.Next(state, from)?.Start);
                var previous = from == 0 ? -1 : Array.FindLastIndex(plain, from - 1, other => other == state);
                Assert.Equal(previous < 0 ? null : previous + 1, map.Previous(state, from)?.End);
            }
        }
    }

    [Fact]
    public void The_map_is_a_mapfile_of_ddrescue_and_survives_the_way_to_the_drive()
    {
        var path = Path.Combine(_data.Folder, "x.img.map");
        var map = new RescueMap(10 * MiB);
        map.Set(0, 3 * MiB, AreaState.Done);
        map.Set(3 * MiB, 512, AreaState.Bad);
        map.Set(5 * MiB, MiB, AreaState.Failed);
        map.Set(7 * MiB, 4096, AreaState.Trimmed);
        map.Facts["serial"] = "WD-1234";
        map.Save(path);
        var read = RescueMap.Load(path, 10 * MiB)!;
        Assert.Equal(map.Areas, read.Areas);
        Assert.Equal("WD-1234", read.Facts["serial"]);

        // as ddrescue 1.27 writes it; the end it has not reached yet is open
        File.WriteAllText(path, """
            # Mapfile. Created by GNU ddrescue version 1.27
            # Command line: ddrescue -d /dev/sdb disk.img disk.map
            # Start time:   2026-12-01 10:00:00
            # current_pos  current_status  current_pass
            0x00300000     ?               1
            #      pos        size  status
            0x00000000  0x00200000  +
            0x00200000  0x00010000  *
            0x00210000  0x000F0000  ?
            """);
        read = RescueMap.Load(path, 10 * MiB)!;
        Assert.Equal((2L * MiB, 65536L, 10L * MiB - 2 * MiB - 65536), (read.Count(AreaState.Done), read.Count(AreaState.Failed), read.Count(AreaState.Untried)));

        Assert.Null(RescueMap.Load(path, MiB)); // of a larger disk
        File.WriteAllText(path, "0x0 ? 1\n0x0 0x100 +\n0x200 0x100 +\n"); // a gap
        Assert.Null(RescueMap.Load(path, 10 * MiB));
        File.WriteAllText(path, "anything else");
        Assert.Null(RescueMap.Load(path, 10 * MiB));
    }

    [Fact]
    public void A_single_bad_sector_shows_in_the_picture_of_a_large_disk()
    {
        var map = new RescueMap(12_000_000_000_000);
        map.Set(0, 6_000_000_000_000, AreaState.Done);
        map.Set(1_000_000_000_000, 512, AreaState.Bad);
        var cells = map.Cells(512);
        Assert.Equal(1, cells.Count(cell => cell == AreaState.Bad));
        Assert.Equal(256, cells.Count(cell => cell == AreaState.Untried));
    }

    // ---- The passes ------------------------------------------------------------------------------------------------------

    [Fact]
    public void Everything_that_reads_is_in_the_image_and_the_map_names_exactly_the_bad_sectors()
    {
        var disk = new DamagedDisk(Content(24 * MiB, 1), [(5 * MiB + 1024, 512), (9 * MiB + 4096, 20_480), (24 * MiB - 512, 512)]);
        var (image, map) = Copy(disk, retries: 1);
        Assert.Equal([(5L * MiB + 1024, 512L), (9L * MiB + 4096, 20_480L), (24L * MiB - 512, 512L)], map.Areas.Where(area => area.State == AreaState.Bad).Select(area => (area.Start, area.Length)));
        Assert.True(map.IsComplete);
        var expected = (byte[])disk.Data.Clone();
        foreach (var (start, length) in disk.Defects)
        {
            expected.AsSpan(start, length).Clear();
        }

        Assert.True(image.AsSpan().SequenceEqual(expected));

        // the good parts come first: no second look at a defect before everything else is read
        var firstSmallRead = disk.Reads.FindIndex(read => read.Length < MiB);
        Assert.Equal(24, disk.Reads.Take(firstSmallRead).Where(read => read.Length == MiB).Select(read => read.Offset).Distinct().Count());
    }

    [Fact]
    public void A_large_defect_is_skipped_first_and_costs_few_reads()
    {
        var disk = new DamagedDisk(Content(64 * MiB, 2), [(10 * MiB, 20 * MiB)]);
        var (_, map) = Copy(disk, retries: 0, stopWhen: progress => progress.Phase != ImagingPhase.Copying);
        Assert.Equal(44L * MiB, map.Count(AreaState.Done));
        // the far side is read before the inside of the defect is tried block by block
        var lastGood = disk.Reads.FindLastIndex(read => read.Offset >= 30 * MiB && read.Length == MiB);
        Assert.InRange(disk.Reads.Take(lastGood).Count(read => read.Offset is >= 10 * MiB and < 30 * MiB), 1, 12);
    }

    [Fact]
    public void The_progress_is_told_from_the_first_block_on()
    {
        var told = new List<ImagingProgress>();
        Copy(new DamagedDisk(Content(8 * MiB, 5), []), retries: 0, stopWhen: progress =>
        {
            told.Add(progress);
            return false;
        });
        Assert.True(told.Count >= 2);
        Assert.True(told[0].Fraction < 0.5);
        Assert.Equal((8L * MiB, 0L), (told[^1].Done, told[^1].Open));
    }

    [Fact]
    public void A_sector_that_reads_at_the_second_try_is_rescued()
    {
        var disk = new DamagedDisk(Content(4 * MiB, 3), [(MiB + 512, 512)]) { FailuresBeforeGood = 4 };
        var (image, map) = Copy(disk, retries: 3);
        Assert.Equal(0, map.Count(AreaState.Bad));
        Assert.True(image.AsSpan().SequenceEqual(disk.Data));
    }

    [Fact]
    public void A_dock_that_hangs_leaves_no_false_defects_in_the_map()
    {
        var disk = new DamagedDisk(Content(32 * MiB, 4), [(3 * MiB, 4096)]) { HangsAt = 12 * MiB };
        var path = Path.Combine(_data.Folder, "hang.img");
        var map = new RescueMap(disk.Length);
        using (var writer = new ImageWriter(path, map))
        {
            Assert.Throws<DiskGoneException>(() => new ImagingEngine(disk, writer, map, () => false, _ => { }).Run(1, CancellationToken.None));
        }

        // what failed after the dock hung is open again; the defect from before stays one
        Assert.Equal(10L * MiB, map.Count(AreaState.Done)); // the MiB behind the first defect was skipped
        Assert.Equal((long)MiB, map.Count(AreaState.Failed));
        Assert.Equal(map.Areas, RescueMap.Load(RescueMap.PathFor(path), disk.Length)!.Areas);

        disk.HangsAt = null;
        using (var writer = new ImageWriter(path, map))
        {
            new ImagingEngine(disk, writer, map, () => false, _ => { }).Run(1, CancellationToken.None);
        }

        Assert.Equal((32L * MiB - 4096, 4096L), (map.Count(AreaState.Done), map.Count(AreaState.Bad)));
    }

    // ---- Stopping, going on, obstacles -----------------------------------------------------------------------------------

    [Fact]
    public async Task An_image_is_paused_goes_on_where_it_was_and_then_stands_for_the_disk()
    {
        var content = Content(40 * MiB, 10);
        var disk = _data.Connect("SN-1", content, model: "WDC WD40EFRX");
        var path = Path.Combine(_data.Folder, "wd.img");
        var gate = new ManualResetEventSlim();
        _data.BeforeRead = (_, offset) =>
        {
            if (offset >= 15 * MiB)
            {
                gate.Set();
                Thread.Sleep(20);
            }
        };
        var job = await ImagingService.StartAsync(new ImageRequest(disk, path));
        Assert.True(gate.Wait(TimeSpan.FromSeconds(20)));
        Assert.Throws<BusinessException>(() => ImagingService.Delete(job.Image.Id, true));
        job.Stop();
        await job.Work;
        _data.BeforeRead = null;
        var paused = Assert.Single(ImagingService.List());
        Assert.Equal((ImageState.Paused, ImageObstacle.None), (paused.State, paused.Obstacle));
        Assert.InRange(paused.DoneBytes, 15L * MiB, 39L * MiB);

        var reads = new List<long>();
        _data.BeforeRead = (_, offset) => reads.Add(offset);
        var outcome = await FinishAsync(() => ImagingService.ResumeAsync(paused.Id));
        Assert.Equal((ImageState.Complete, 0L, null), (outcome.Image.State, outcome.Image.BadBytes, outcome.Problem));
        Assert.True((await File.ReadAllBytesAsync(path)).AsSpan().SequenceEqual(content));
        Assert.DoesNotContain(reads, offset => offset < paused.DoneBytes && offset % MiB == 0 && offset > 0 && offset < 14L * MiB && reads.Count(other => other == offset) > 1);

        var comparison = await FinishAsync(() => ImagingService.CompareAsync(paused.Id));
        Assert.True(comparison is { IsComparison: true, Problem: null, DifferentBytes: 0 });

        // the disk goes into the drawer, the image is examined in its place: still one disk, with its own name
        _data.BeforeRead = null;
        _data.Disconnect(disk);
        Assert.True(DiskService.Entries().Count == 0);
        DiskService.AddImage(path);
        Assert.Empty(SettingsService.Get().Images); // it is one of the images already
    }

    [Fact]
    public async Task Another_disk_in_the_same_dock_never_gets_into_the_image()
    {
        var first = _data.Connect("DOCK", Content(20 * MiB, 11), bus: DiskBus.Usb);
        var image = await PausedAsync(first, "dock.img", 8 * MiB);
        _data.Disconnect(first);
        _data.Connect("DOCK", Content(20 * MiB, 12), bus: DiskBus.Usb);
        var before = await File.ReadAllBytesAsync(image.Path);
        var error = await Assert.ThrowsAsync<BusinessException>(() => ImagingService.ResumeAsync(image.Id));
        Assert.Contains("andere Platte", error.Message, StringComparison.Ordinal);
        Assert.False(ImagingService.IsBusy);
        Assert.True((await File.ReadAllBytesAsync(image.Path)).AsSpan().SequenceEqual(before));

        // nothing plugged in at all
        _data.Disconnect(_data.Disks[0]);
        Assert.Contains("anschließen", (await Assert.ThrowsAsync<BusinessException>(() => ImagingService.ResumeAsync(image.Id))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unplugged_disk_pauses_the_image_and_is_no_defect()
    {
        var disk = _data.Connect("SN-2", Content(30 * MiB, 13));
        _data.BeforeRead = (device, offset) =>
        {
            if (offset >= 10 * MiB)
            {
                _data.Disks.RemoveAll(candidate => candidate.Id == device);
                throw new IOException("The device is not connected.");
            }
        };
        var outcome = await FinishAsync(() => ImagingService.StartAsync(new ImageRequest(disk, Path.Combine(_data.Folder, "gone.img"))));
        Assert.Equal((ImageState.Paused, ImageObstacle.DiskGone, 10L * MiB, 0L), (outcome.Image.State, outcome.Image.Obstacle, outcome.Image.DoneBytes, outcome.Image.BadBytes));
        Assert.Contains("antwortet nicht", outcome.Problem, StringComparison.Ordinal);
        Assert.Equal(20L * MiB, RescueMap.Load(RescueMap.PathFor(outcome.Image.Path), 30 * MiB)!.Count(AreaState.Untried));
    }

    [Fact]
    public async Task A_full_drive_pauses_the_image_and_the_map_only_promises_what_was_written()
    {
        var content = Content(30 * MiB, 14, isDense: true);
        var disk = _data.Connect("SN-3", content);
        ImageWriter.FailWriteForTests = offset => offset >= 12 * MiB ? new IOException("full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28) : null;
        var outcome = await FinishAsync(() => ImagingService.StartAsync(new ImageRequest(disk, Path.Combine(_data.Folder, "full.img"))));
        Assert.Equal((ImageObstacle.TargetFull, 12L * MiB), (outcome.Image.Obstacle, outcome.Image.DoneBytes));
        Assert.Contains("kein Platz", outcome.Problem, StringComparison.Ordinal);

        ImageWriter.FailWriteForTests = null;
        outcome = await FinishAsync(() => ImagingService.ResumeAsync(outcome.Image.Id));
        Assert.Equal((ImageState.Complete, ImageObstacle.None), (outcome.Image.State, outcome.Image.Obstacle));
        Assert.True((await File.ReadAllBytesAsync(outcome.Image.Path)).AsSpan().SequenceEqual(content));
    }

    [Fact]
    public async Task The_form_is_checked_before_anything_is_written()
    {
        var mount = OperatingSystem.IsWindows() ? "Q:" : "/Volumes/Quelle";
        var disk = _data.Connect("SN-4", Content(8 * MiB, 15), mountPoint: mount);
        async Task<BusinessException> Refused(string path, int retries = 1) => await Assert.ThrowsAsync<BusinessException>(() => ImagingService.StartAsync(new ImageRequest(disk, path, retries)));
        Assert.Equal("Path", (await Refused("")).Field);
        Assert.Equal("Path", (await Refused("nur ein Name.img")).Field);
        Assert.Equal("Path", (await Refused(Path.Combine(_data.Folder, "gibt es nicht", "x.img"))).Field);
        Assert.Equal("Path", (await Refused(Path.Combine(_data.Folder, "x.vhdx"))).Field);
        Assert.Equal("Retries", (await Refused(Path.Combine(_data.Folder, "x.img"), 99)).Field);

        var taken = Path.Combine(_data.Folder, "da.img");
        await File.WriteAllTextAsync(taken, "wichtig");
        Assert.Contains("überschreibt kein Image", (await Refused(taken)).Message, StringComparison.Ordinal);
        Assert.Equal("wichtig", await File.ReadAllTextAsync(taken));

        ImagingService.SpaceForTests = _ => (4L * MiB, "exFAT");
        Assert.Contains("frei", (await Refused(Path.Combine(_data.Folder, "x.img"))).Message, StringComparison.Ordinal);
        ImagingService.SpaceForTests = _ => (4L * MiB, "NTFS"); // may be enough: the empty parts take no space
        Assert.NotNull(ImagingService.WarningFor(new ImageRequest(disk, Path.Combine(_data.Folder, "x.img"))));
        ImagingService.SpaceForTests = _ => (1L << 40, "FAT32");
        Assert.Contains("FAT32", (await Assert.ThrowsAsync<BusinessException>(() => Big("y.img"))).Message, StringComparison.Ordinal);
        Assert.Empty(ImagingService.List());
        Assert.Empty(Directory.GetFiles(_data.Folder, "*.img.map"));

        Task Big(string name)
        {
            var big = disk with { Id = @"\\.\PhysicalDrive50", Number = 50, Serial = "BIG", Size = 5_000_000_000_000 };
            _data.Disks.Add(big);
            DiskService.Refresh();
            return ImagingService.StartAsync(new ImageRequest(big, Path.Combine(_data.Folder, name)));
        }
    }

    [Fact]
    public async Task A_changed_disk_shows_in_the_comparison()
    {
        var content = Content(12 * MiB, 16, isDense: true);
        var disk = _data.Connect("SN-5", content);
        var made = await FinishAsync(() => ImagingService.StartAsync(new ImageRequest(disk, Path.Combine(_data.Folder, "vergleich.img"))));
        content[7 * MiB + 100] ^= 1;
        var comparison = await FinishAsync(() => ImagingService.CompareAsync(made.Image.Id));
        Assert.Equal(512, comparison.DifferentBytes);
        Assert.Contains("1 Sektoren", comparison.Problem, StringComparison.Ordinal);
    }

    // ---- The image in place of the disk ----------------------------------------------------------------------------------

    [Fact]
    public async Task An_array_is_found_from_images_alone_and_an_image_is_no_second_disk()
    {
        var members = Arrays.Raid(3, 1, 40);
        var devices = members.Select((member, index) => _data.Connect($"SN-{index}", member)).ToList();
        foreach (var device in devices)
        {
            await FinishAsync(() => ImagingService.StartAsync(new ImageRequest(device, Path.Combine(_data.Folder, $"{device.Serial}.img"))));
        }

        // one disk was examined itself before, two only exist as images
        await ExaminationService.RunAsync([devices[0]]);
        foreach (var device in devices)
        {
            _data.Disconnect(device);
        }

        var first = Assert.Single(DiskService.Entries());
        Assert.Equal(DiskBus.File, first.Source!.Bus);
        foreach (var image in ImagingService.List())
        {
            await ExaminationService.RunAsync([new DiskDevice { Id = image.Path, Model = image.Model, Serial = image.Serial, Size = image.Size, Bus = DiskBus.File }]);
        }

        Assert.Equal(["SN-0", "SN-1", "SN-2"], DiskService.Known.Select(disk => disk.Serial).Order());
        Assert.Equal(DiskBus.Sata, DiskService.Known.Single(disk => disk.Serial == "SN-0").Bus);
        Assert.Equal((RaidLevel.Raid5, 3), (Assert.Single(ArrayService.List()).Level, ArrayService.List()[0].Members.Count));

        // the disk comes back: one entry, read from the image
        _data.Connect("SN-1", members[1]);
        Assert.Equal(3, DiskService.Entries().Count);
        Assert.Equal(DiskBus.File, DiskService.Entries().Single(entry => entry.Serial == "SN-1").Source!.Bus);
    }

    [Fact]
    public async Task What_is_missing_in_an_image_is_unknown_and_not_empty()
    {
        var content = Content(24 * MiB, 41, isDense: true);
        var disk = _data.Connect("SN-6", content);
        var image = await PausedAsync(disk, "halb.img", 10 * MiB);
        using var source = (IDisposable)ImageSources.Open(image.Path);
        var examination = DiskExaminer.Examine((IBlockSource)source, null, CancellationToken.None);
        Assert.Equal(0, examination.UnreadableSamples);
        var offsets = Fingerprint.OffsetsFor(content.Length).ToArray();
        var full = DiskExaminer.Examine(new MemorySource(content), null, CancellationToken.None).Fingerprint;
        for (var sample = 0; sample < offsets.Length; sample++)
        {
            Assert.Equal(offsets[sample] + 4096 > image.DoneBytes, examination.Fingerprint.IsUnknown(sample));
            Assert.False(examination.Fingerprint.IsUnknown(sample) && examination.Fingerprint.IsBlank(sample));
        }

        // half an image is a full match for what it has, and does not forget what the disk had told before
        Assert.Equal(1, examination.Fingerprint.SimilarityTo(full));
        Assert.Equal(full.ToBytes(), examination.Fingerprint.FilledFrom(full).ToBytes());
    }

    [Fact]
    public async Task The_map_beside_an_opened_image_tells_which_disk_it_was()
    {
        var disk = _data.Connect("SN-7", Content(8 * MiB, 42), model: "ST8000VN004");
        var made = await FinishAsync(() => ImagingService.StartAsync(new ImageRequest(disk, Path.Combine(_data.Folder, "wandert.img"))));
        _data.Disconnect(disk);
        ImagingService.Delete(made.Image.Id, deleteFiles: false); // as on another computer
        Assert.True(File.Exists(made.Image.Path));
        DiskService.AddImage(made.Image.Path);
        var opened = Assert.Single(DiskService.Connected);
        Assert.Equal(("ST8000VN004", "SN-7"), (opened.Model, opened.Serial));
    }

    [Theory]
    [InlineData(".vhdx")]
    [InlineData(".vhd")]
    [InlineData(".vmdk")]
    public void The_disk_in_a_virtual_machine_is_read_like_any_other(string extension)
    {
        var content = Content(16 * MiB, 43);
        var path = Path.Combine(_data.Folder, "maschine" + extension);
        using (var disk = Create())
        {
            disk.Content.Write(content);
        }

        DiscUtils.VirtualDisk Create() => extension switch
        {
            ".vhdx" => DiscUtils.Vhdx.Disk.InitializeDynamic(File.Create(path), DiscUtils.Streams.Ownership.Dispose, content.Length),
            ".vhd" => DiscUtils.Vhd.Disk.InitializeDynamic(File.Create(path), DiscUtils.Streams.Ownership.Dispose, content.Length),
            _ => DiscUtils.Vmdk.Disk.Initialize(path, content.Length, DiscUtils.Vmdk.DiskCreateType.MonolithicSparse),
        };

        var source = ImageSources.Open(path);
        using ((IDisposable)source)
        {
            Assert.InRange(source.Length, content.Length, content.Length + 2 * MiB);
            Assert.True(source.Read(0, content.Length).AsSpan().SequenceEqual(content));
        }

        File.WriteAllBytes(path, Content(MiB, 44));
        Assert.Throws<IOException>(() => ImageSources.Open(path));
        Assert.Throws<BusinessException>(() => DiskService.AddImage(path));
    }

    // ---- Help ------------------------------------------------------------------------------------------------------------

    private (byte[] Image, RescueMap Map) Copy(DamagedDisk disk, int retries, Func<ImagingProgress, bool>? stopWhen = null)
    {
        var path = Path.Combine(_data.Folder, Guid.NewGuid().ToString("N") + ".img");
        var map = new RescueMap(disk.Length);
        using var stop = new CancellationTokenSource();
        using (var writer = new ImageWriter(path, map))
        {
            try
            {
                new ImagingEngine(disk, writer, map, () => false, progress =>
                {
                    if (stopWhen?.Invoke(progress) == true)
                    {
                        stop.Cancel();
                    }
                }).Run(retries, stop.Token);
            }
            catch (OperationCanceledException)
            {
            }
        }

        return (File.ReadAllBytes(path), map);
    }

    private static async Task<ImagingOutcome> FinishAsync(Func<Task<ImagingJob>> start)
    {
        var finished = new TaskCompletionSource<ImagingOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Take(object? sender, ImagingOutcome outcome) => finished.TrySetResult(outcome);
        ImagingService.Finished += Take;
        try
        {
            var job = await start();
            await job.Work.WaitAsync(TimeSpan.FromSeconds(60));
            return await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            ImagingService.Finished -= Take;
        }
    }

    /// <summary>An image that was stopped after about so many bytes.</summary>
    private async Task<DiskImage> PausedAsync(DiskDevice disk, string name, long after)
    {
        ImagingJob? job = null;
        var ready = new ManualResetEventSlim();
        _data.BeforeRead = (_, offset) =>
        {
            if (offset >= after)
            {
                ready.Wait(TimeSpan.FromSeconds(20));
                job!.Stop();
            }
        };
        job = await ImagingService.StartAsync(new ImageRequest(disk, Path.Combine(_data.Folder, name)));
        ready.Set();
        await job.Work.WaitAsync(TimeSpan.FromSeconds(60));
        _data.BeforeRead = null;
        return ImagingService.List().Single(image => image.Id == job.Image.Id);
    }

    /// <summary>Contents with empty parts, or (<paramref name="isDense"/>) without any.</summary>
    private static byte[] Content(int size, int seed, bool isDense = false)
    {
        if (!isDense)
        {
            return Arrays.Content(size, seed);
        }

        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>A disk with defects that remembers what was asked of it.</summary>
    private sealed class DamagedDisk(byte[] data, (int Start, int Length)[] defects) : IBlockSource
    {
        private int _failures;

        public byte[] Data => data;

        public (int Start, int Length)[] Defects => defects;

        public List<(long Offset, int Length)> Reads { get; } = [];

        /// <summary>So many reads of a defect fail, then it reads.</summary>
        public int FailuresBeforeGood { get; init; } = int.MaxValue;

        /// <summary>From the first read of this place on every read fails.</summary>
        public long? HangsAt
        {
            get;
            set
            {
                field = value;
                _hasHung = false;
            }
        }

        private bool _hasHung;

        public long Length => data.Length;

        public int SectorSize => 512;

        public byte[] Read(long offset, int count)
        {
            Reads.Add((offset, count));
            _hasHung |= offset + count > HangsAt;
            if (_hasHung)
            {
                throw new IOException("I/O device error");
            }

            if (defects.Any(defect => offset < defect.Start + defect.Length && offset + count > defect.Start) && _failures < FailuresBeforeGood)
            {
                _failures++;
                throw new IOException("CRC error");
            }

            return data.AsSpan((int)offset, count).ToArray();
        }
    }
}
