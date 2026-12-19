using System.Buffers.Binary;
using System.IO.Pipes;
using ThixRescue.Core;
using ThixRescue.Core.Business;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Models;
using ThixRescue.Core.Reading;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Tests;

/// <summary>
/// Entering found partitions into the table of a disk: the sectors themselves, the program that writes them with everything that can go wrong in between, and the way of a person –
/// on disks in memory, never on a real one.
/// </summary>
public sealed class TableTests : IDisposable
{
    private readonly TestData _data = new();

    public void Dispose() => _data.Dispose();

    // ---- The sectors -----------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Entries_of_a_gpt_disk_come_back_one_by_one()
    {
        var image = PartitionTests.Image("many-files");
        var before = PartitionReader.Read(image);
        var entries = before.Partitions.Select(partition => new TableEntry(partition.Start, partition.Length, partition.Name == "ntfs" ? ContentKind.Ntfs : ContentKind.Ext, partition.Name)).ToList();
        PartitionTests.WipeTable(image);

        Apply(image, TableBuilder.Add(image, [.. entries.Where(entry => entry.Name != "xfs")]));
        Apply(image, TableBuilder.Add(image, [.. entries.Where(entry => entry.Name == "xfs")]), count: 4);
        var after = PartitionReader.Read(image);
        Assert.Equal((PartitionStyle.Gpt, false), (after.Style, after.IsFromBackup));
        Assert.Equal(before.Partitions.Select(partition => (partition.Start, partition.Length, partition.Name)).Order(), after.Partitions.Select(partition => (partition.Start, partition.Length, partition.Name)).Order());
        Assert.Equal("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", after.Partitions.Single(partition => partition.Name == "ntfs").TypeId);

        // the copy at the end is worth as much, and entering something repairs the first one
        image.Write(0, new byte[34 * 512]);
        Assert.Equal((true, 5), (PartitionReader.Read(image).IsFromBackup, PartitionReader.Read(image).Partitions.Count));
        var last = after.Partitions.Max(partition => partition.End);
        Apply(image, TableBuilder.Add(image, [new TableEntry(last, 1 << 20, ContentKind.Fat, "klein")]));
        Assert.Equal((false, 6), (PartitionReader.Read(image).IsFromBackup, PartitionReader.Read(image).Partitions.Count));
        Assert.Equal(new byte[] { 0x55, 0xAA }, image.Read(510, 2));
        Assert.Equal(0xEE, image.Read(450, 1)[0]);
    }

    [Fact]
    public void The_simple_table_takes_four_partitions_up_to_2_TB()
    {
        var disk = new SparseImage();
        disk.Write((3L << 40) - 1, [1]);
        var small = new SparseImage();
        small.Write((1L << 40) - 1, [1]);
        small.Write(0, [0x33, 0xC0]); // the boot code of a disk with the simple table
        var entries = Enumerable.Range(0, 4).Select(number => new TableEntry((1L + number * 100L) << 30, 50L << 30, number == 0 ? ContentKind.Fat : ContentKind.Ntfs, "", IsLargeFat: true)).ToList();
        Apply(small, TableBuilder.Add(small, entries), count: 1);
        var table = PartitionReader.Read(small);
        Assert.Equal((PartitionStyle.Mbr, "0x0c", "0x07"), (table.Style, table.Partitions[0].TypeId, table.Partitions[1].TypeId));
        Assert.NotEqual("00000000", table.DiskGuid);
        Assert.Equal(TableProblem.NoFreeSlot, Problem(small, new TableEntry(900L << 30, 1 << 30, ContentKind.Ext, "")));
        Assert.Equal(TableProblem.Overlap, Problem(small, new TableEntry(20L << 30, 1 << 30, ContentKind.Ext, "")));

        // a larger disk needs the other one
        Apply(disk, TableBuilder.Add(disk, entries));
        Assert.Equal((PartitionStyle.Gpt, 4), (PartitionReader.Read(disk).Style, PartitionReader.Read(disk).Partitions.Count));

        // an old table on a large disk: what lies beyond 2 TB cannot be said
        var old = new SparseImage();
        old.Write((3L << 40) - 1, [1]);
        old.Write(0, small.Read(0, 512));
        old.Write(446 + 48, new byte[16]);
        Assert.Equal(TableProblem.TooFar, Problem(old, new TableEntry((2L << 40) + (1 << 20), 1 << 30, ContentKind.Ntfs, "")));
    }

    [Fact]
    public void What_does_not_fit_is_refused()
    {
        var disk = new SparseImage();
        disk.Write((100L << 30) - 1, [1]);
        Assert.Equal(TableProblem.Outside, Problem(disk, new TableEntry(0, 1 << 30, ContentKind.Ntfs, "")));
        Assert.Equal(TableProblem.Outside, Problem(disk, new TableEntry(99L << 30, 2L << 30, ContentKind.Ntfs, "")));
        Assert.Equal(TableProblem.Outside, Problem(disk, new TableEntry((1 << 20) + 5, 1 << 30, ContentKind.Ntfs, "")));
        Assert.Equal(TableProblem.Overlap, Problem(disk, new TableEntry(1 << 20, 1 << 30, ContentKind.Ntfs, ""), new TableEntry(1 << 25, 1 << 30, ContentKind.Ntfs, "")));
        Assert.Equal(TableProblem.Kind, Problem(disk, new TableEntry(1 << 20, 1 << 30, ContentKind.Luks, "")));

        // a logical drive lies inside of an extended partition
        var mbr = new byte[512];
        (mbr[510], mbr[511], mbr[450]) = (0x55, 0xAA, 0x0F);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(454), 2048);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(458), 100_000_000);
        mbr[466] = 0x07;
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(470), 150_000_000);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(474), 1000);
        disk.Write(0, mbr);
        Assert.Equal(TableProblem.InExtended, Problem(disk, new TableEntry(1L << 30, 1 << 30, ContentKind.Ntfs, "")));

        // a file system from the first sector on
        Assert.Equal(TableProblem.Occupied, Problem(PartitionTests.Image("del-ntfs"), new TableEntry(1 << 20, 1 << 20, ContentKind.Ntfs, "")));
    }

    // ---- The program that writes -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_change_that_fails_is_taken_back()
    {
        var image = PartitionTests.Image("many-files");
        var entries = PartitionReader.Read(image).Partitions.Select(partition => new TableEntry(partition.Start, partition.Length, ContentKind.Ext, partition.Name)).ToList();
        PartitionTests.WipeTable(image);
        var empty = Table(image);
        var device = new DiskDevice { Id = @"\\.\PhysicalDrive7", Size = image.Length, Serial = "S1" };
        var request = new TableRequest(device.Id, device.Size, device.Serial, entries, []);

        // the third write fails; then the disk forgets the last one
        Assert.Equal((false, true), Outcome(await AskAsync(device, new TableImage(image) { FailAt = 3 }, request)));
        Assert.Equal(empty, Table(image));
        Assert.Equal((false, true), Outcome(await AskAsync(device, new TableImage(image) { ForgetAt = 5 }, request)));
        Assert.Equal(empty, Table(image));

        // another disk, the one of the system, and a file are not touched
        Assert.Equal((false, true), Outcome(await AskAsync(device with { Size = device.Size + 512 }, new TableImage(image), request)));
        Assert.Equal((false, true), Outcome(await AskAsync(device with { Serial = "S2" }, new TableImage(image), request)));
        Assert.Equal((false, true), Outcome(await AskAsync(device with { IsSystem = true }, new TableImage(image), request)));
        Assert.Equal((false, true), Outcome(await AskAsync(device with { Bus = DiskBus.File }, new TableImage(image), request)));

        // the old sectors could not be saved: nothing is written
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => AskAsync(device, new TableImage(image), request, _ => throw new UnauthorizedAccessException()));
        Assert.Equal(empty, Table(image));

        // done, and back again; not a second time, because something else stands there now
        IReadOnlyList<TableArea> written = [];
        Assert.Equal((true, false), Outcome(await AskAsync(device, new TableImage(image), request, areas => written = areas)));
        Assert.Equal(5, PartitionReader.Read(image).Partitions.Count);
        Assert.Equal((true, false), Outcome(await AskAsync(device, new TableImage(image), request with { Entries = [], Restore = written })));
        Assert.Equal(empty, Table(image));
        Assert.Equal((false, true), Outcome(await AskAsync(device, new TableImage(image), request with { Entries = [], Restore = written })));

        // a request for other sectors is no table
        var foreign = new TableArea(50 << 20, image.Read(50 << 20, 512), image.Read(50 << 20, 512));
        Assert.Equal((false, true), Outcome(await AskAsync(device, new TableImage(image), request with { Entries = [], Restore = [foreign] })));
    }

    [Fact]
    public void Nothing_but_the_table_can_be_written()
    {
        Assert.True(TableBuilder.IsTableArea(0, 512, 1L << 40));
        Assert.True(TableBuilder.IsTableArea((1L << 40) - 33 * 512, 33 * 512, 1L << 40));
        Assert.False(TableBuilder.IsTableArea(1 << 20, 512, 1L << 40));
        Assert.False(TableBuilder.IsTableArea(0, 1 << 20, 1L << 40));
        Assert.False(TableBuilder.IsTableArea((1L << 40) - 512, 1024, 1L << 40));
        Assert.False(TableBuilder.IsTableArea(-512, 512, 1L << 40));
    }

    // ---- The way of a person -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_partition_Windows_deleted_is_found_entered_and_taken_out_again()
    {
        var array = FixtureArray.Load("win-exfat");
        var image = ((SparseImage)array.Disks[0].Source!).Copy();
        var before = Table(image);
        var device = _data.Connect("WIN1", image);
        UseWriter(() => _data.Disks[0], image);
        await ExaminationService.RunAsync([device]);
        var opened = await RescueService.OpenAsync(RescueService.Sources().Single());
        Assert.Single(opened.Volumes);

        Assert.Equal((1, 0, false), await SearchService.SearchPartitionsAsync(isThorough: false) is var found ? (found.Found, found.Members, found.IsStopped) : default);
        Assert.Equal(1, (await SearchService.SearchPartitionsAsync(isThorough: true)).Found);
        var lost = opened.Volumes.Single(volume => volume.IsLost); // the second search does not list it twice
        Assert.Equal(("verloren", ContentKind.Ntfs, false), (lost.Label, lost.Kind, lost.IsFromCopy));
        Assert.Contains(await RescueService.ListAsync(lost), entry => entry.Name == "verloren.txt" && entry.Size == array.Files.Single(file => file.Volume == "verloren").Size);

        var plan = TableService.Plan([lost]);
        Assert.Equal((PartitionStyle.Mbr, false), (plan.Style, plan.HasImage));
        var backup = await TableService.WriteAsync(plan);
        Assert.Equal([(lost.Start, lost.Size)], PartitionReader.Read(image).Partitions.Skip(1).Select(partition => (partition.Start, partition.Length)));
        Assert.Equal(2, DiskService.Known.Single().Table.Partitions.Count); // the app knows the new table without examining the disk again
        opened = await RescueService.OpenAsync(RescueService.Sources().Single());
        Assert.Equal([ContentKind.ExFat, ContentKind.Ntfs], opened.Volumes.Select(volume => volume.Kind).Order().Reverse());
        Assert.Equal(0, (await SearchService.SearchPartitionsAsync(isThorough: false)).Found);

        // the old sectors are in a file that a restart finds again
        Assert.Equal(backup.Written, TableService.LastChange(DiskService.Known.Single().Id)!.Written);
        Assert.True(File.Exists(backup.Path));
        await TableService.UndoAsync(TableService.LastChange(backup.DiskId)!);
        Assert.Equal(before, Table(image));
        Assert.Null(TableService.LastChange(backup.DiskId));
        Assert.Single(DiskService.Known.Single().Table.Partitions);
    }

    [Fact]
    public async Task Members_of_arrays_images_and_damaged_partitions_are_never_entered()
    {
        // a NAS disk after somebody initialised it: its members are found, and the disk joins its array again
        var array = FixtureArray.Load("shr");
        var devices = array.Disks.Select((disk, index) =>
        {
            var image = ((SparseImage)disk.Source!).Copy();
            PartitionTests.WipeTable(image);
            return _data.Connect($"NAS{index}", image);
        }).ToList();
        await ExaminationService.RunAsync(devices);
        Assert.All(DiskService.Known, disk => Assert.Contains(disk.Memberships, membership => membership.IsLost));
        Assert.Equal(devices.Count, ArrayService.List().Single(found => found.Certainty == Certainty.Sure).Members.Count);

        // the second part of each disk lies at a place that differs from NAS to NAS: the search finds it
        await RescueService.OpenAsync(RescueService.Sources()[0]);
        Assert.True((await SearchService.SearchPartitionsAsync(isThorough: false)).Members > 0);

        var nas = ArrayService.List().First(found => found.Certainty == Certainty.Sure);
        Assert.Equal(devices.Count, nas.Members.Count);
        Assert.Contains((await RescueService.OpenAsync(RescueService.Sources()[0])).Volumes, volume => volume.HasFiles);

        // and it still belongs to it after it was examined once more
        await ExaminationService.RunAsync([devices[0]]);
        Assert.Equal(devices.Count, ArrayService.List().First(found => found.Certainty == Certainty.Sure).Members.Count);
        var member = DiskService.Find(nas.Members[0].DiskId)!;
        var container = new PartitionContainer("", member.Known is null ? null! : new SparseImage(), new PartitionTable(), [], member.Known!.Id);
        Assert.Contains("gehört zu einem Verbund", Assert.Throws<BusinessException>(() => TableService.Plan([Lost(container)])).Message, StringComparison.Ordinal);
        Assert.Contains("beschädigt", Assert.Throws<BusinessException>(() => TableService.Plan([Lost(container, isFromCopy: true)])).Message, StringComparison.Ordinal);

        // an image file is not changed
        var file = Path.Combine(_data.Folder, "platte.img");
        await File.WriteAllBytesAsync(file, new byte[8 << 20]);
        DiskService.AddImage(file);
        await ExaminationService.RunAsync([DiskService.Connected.Single(disk => disk.IsFile)]);
        var known = DiskService.Known.Single(disk => disk.ImagePath.Length > 0);
        Assert.Contains("nicht an einem Image", Assert.Throws<BusinessException>(() => TableService.Plan([Lost(container with { DiskId = known.Id })])).Message, StringComparison.Ordinal);
    }

    private static Volume Lost(PartitionContainer container, bool isFromCopy = false) =>
        new() { IsLost = true, IsFromCopy = isFromCopy, Container = container, Kind = ContentKind.Ntfs, Start = 1 << 20, Size = 1 << 20, Devices = [new MemorySource(new byte[512])] };

    private static TableProblem Problem(IBlockSource disk, params TableEntry[] entries) => Assert.Throws<TableException>(() => TableBuilder.Add(disk, entries)).Problem;

    /// <summary>Writes a change as the writer does.</summary>
    private static void Apply(SparseImage image, IReadOnlyList<TableArea> areas, int? count = null)
    {
        Assert.Equal(count ?? areas.Count, areas.Count);
        foreach (var area in areas)
        {
            Assert.Equal(area.Before, image.Read(area.Offset, area.Before.Length));
            image.Write(area.Offset, area.After);
        }
    }

    /// <summary>The first and last sectors of a disk.</summary>
    private static string Table(IBlockSource disk) => Convert.ToHexString([.. disk.Read(0, 65536), .. disk.Read(disk.Length - 65536, 65536)]);

    private static (bool IsDone, bool IsUnchanged) Outcome(TableAnswer answer) => (answer.IsDone, answer.IsUnchanged);

    /// <summary>The writer works on the disk in memory.</summary>
    internal static void UseWriter(Func<DiskDevice> device, SparseImage image) => TableService.ConnectForTests = () =>
    {
        var (server, client) = Connect();
        _ = Task.Run(() =>
        {
            using (client)
            {
                TableWriterHost.Serve(client, () => [device()], _ => new TableImage(image));
            }
        });
        return server;
    };

    private static async Task<TableAnswer> AskAsync(DiskDevice device, ITableDisk disk, TableRequest request, Action<IReadOnlyList<TableArea>>? save = null)
    {
        var (server, client) = Connect();
        var host = Task.Run(() =>
        {
            using (client)
            {
                TableWriterHost.Serve(client, () => [device], _ => disk);
            }
        });
        try
        {
            return await Task.Run(() => TableWriterHost.Ask(server, request, save ?? (_ => { }))).WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            await server.DisposeAsync();
            await host.WaitAsync(TimeSpan.FromSeconds(20)); // it always ends with its one change
        }
    }

    private static (Stream Server, Stream Client) Connect()
    {
        var name = OperatingSystem.IsWindows() ? $"thixrescue-test-{Guid.NewGuid():N}" : Path.Combine("/tmp", $"thixrescue-test-{Guid.NewGuid():N}");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task.WaitAll(server.WaitForConnectionAsync(), client.ConnectAsync(5000));
        return (server, client);
    }

    /// <summary>A disk in memory that is written, and may fail.</summary>
    private sealed class TableImage(SparseImage image) : ITableDisk
    {
        private int _writes;

        public int FailAt { get; init; }

        public int ForgetAt { get; init; }

        public long Length => image.Length;

        public int SectorSize => image.SectorSize;

        public byte[] Read(long offset, int count) => image.Read(offset, count);

        public void Write(long offset, byte[] data)
        {
            _writes++;
            if (_writes == FailAt)
            {
                throw new IOException("write error");
            }

            if (_writes != ForgetAt)
            {
                image.Write(offset, data);
            }
        }

        public void Finish()
        {
        }

        public void Dispose()
        {
        }
    }
}
