using System.IO.Pipes;
using System.Text;
using ThixRescue.Core.Business;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;
using ThixRescue.Core.Reading;
using ThixRescue.Core.Recovery;
using ThixRescue.Labels;

namespace ThixRescue.Tests;

/// <summary>The business layer with disks in memory: examining, knowing disks again, letters, assigning by hand, labels, and the pipe to the elevated reader.</summary>
public sealed class ServiceTests : IDisposable
{
    private readonly TestData _data = new();

    public void Dispose() => _data.Dispose();

    [Fact]
    public async Task Disks_plugged_in_one_after_the_other_become_one_array_that_keeps_its_letter()
    {
        var members = Arrays.Raid(4, 1, 1);
        for (var index = 0; index < members.Count; index++)
        {
            var device = _data.Connect($"SN-{index}", members[index]);
            var result = await ExaminationService.RunAsync([device]);
            Assert.Equal((1, 0), (result.Examined.Count, result.Failed.Count));
            _data.Disconnect(device);
        }

        Assert.Empty(DiskService.Connected);
        var array = Assert.Single(ArrayService.List());
        Assert.Equal(("A", RaidLevel.Raid5, 4), (array.Letter, array.Level, array.Members.Count));
        Assert.All(DiskService.Entries(), entry => Assert.False(entry.IsConnected));

        // a surer array comes: the letters on the labels stay
        var mirror = Arrays.Content(Arrays.DiskSize, 2);
        await ExaminationService.RunAsync([_data.Connect("M-1", mirror), _data.Connect("M-2", (byte[])mirror.Clone())]);
        Assert.Equal([("A", RaidLevel.Raid5), ("B", RaidLevel.Raid1)], ArrayService.List().Select(found => (found.Letter, found.Level)));

        // also after a restart, and when one of its disks is forgotten
        DiskService.Reset();
        DiskService.Forget(DiskService.Entries().First(entry => entry.Serial == "SN-0"));
        Assert.Equal("B", ArrayService.List().Single(found => found.Level == RaidLevel.Raid1).Letter);
    }

    [Fact]
    public async Task A_disk_is_known_again_by_its_serial_number_and_behind_a_dock_by_its_contents()
    {
        var (first, second) = (Arrays.Content(Arrays.DiskSize, 10), Arrays.Content(Arrays.DiskSize, 11));
        var device = _data.Connect("DOCK", first, bus: DiskBus.Usb);
        await ExaminationService.RunAsync([device]);
        var id = DiskService.Known.Single().Id;
        _data.Disconnect(device);
        Assert.Equal(id, Assert.Single(DiskService.Entries()).Known!.Id);

        // the dock tells its own number for another disk, too
        device = _data.Connect("DOCK", second, bus: DiskBus.Usb);
        await ExaminationService.RunAsync([device]);
        Assert.Equal(2, DiskService.Known.Count);
        Assert.NotEqual(id, DiskService.Entries().Single(entry => entry.IsConnected).Known!.Id);
        _data.Disconnect(device);

        // the first one again: recognised, not a third one; before it is examined nobody can tell which of the two it is
        device = _data.Connect("DOCK", first, bus: DiskBus.Usb);
        Assert.Null(DiskService.Entries().Single(entry => entry.IsConnected).Known);
        await ExaminationService.RunAsync([device]);
        Assert.Equal(2, DiskService.Known.Count);
        Assert.Equal(id, DiskService.Entries().Single(entry => entry.IsConnected).Known!.Id);
    }

    [Fact]
    public async Task What_the_person_assigns_goes_before_everything_found()
    {
        var members = Arrays.Raid(3, 1, 20);
        await ExaminationService.RunAsync([.. members.Select((member, index) => _data.Connect($"SN-{index}", member))]);
        var disk = DiskService.Known.Single(known => known.Serial == "SN-1");

        DiskService.Assign(disk.Id, "b", 4);
        var (array, member) = ArrayService.Of(disk.Id)!.Value;
        Assert.Equal(("B", 3, EvidenceKind.Manual), (array.Letter, member.Place, member.Evidence));
        Assert.Equal(2, ArrayService.Find("A")!.Members.Count);

        DiskService.Assign(disk.Id, KnownDisk.NoArray, null);
        Assert.Null(ArrayService.Of(disk.Id));
        Assert.Null(ArrayService.Find("B"));

        DiskService.Assign(disk.Id, null, null);
        Assert.Equal("A", ArrayService.Of(disk.Id)!.Value.Array.Letter);

        Assert.Equal("Array", Assert.Throws<BusinessException>(() => DiskService.Assign(disk.Id, "7", null)).Field);
        Assert.Equal("Place", Assert.Throws<BusinessException>(() => DiskService.Assign(disk.Id, "A", 0)).Field);
    }

    [Fact]
    public async Task A_disk_that_cannot_be_read_is_reported_and_the_others_are_examined()
    {
        var good = _data.Connect("GOOD", Arrays.Content(Arrays.DiskSize, 30));
        var gone = new DiskDevice { Id = @"\\.\PhysicalDrive77", Model = "Weg", Size = 1000, Serial = "GONE" };
        var result = await ExaminationService.RunAsync([gone, good]);
        Assert.Equal("GOOD", Assert.Single(result.Examined).Serial);
        Assert.Equal("GONE", Assert.Single(result.Failed).Disk.Serial);
        Assert.False(ExaminationService.IsBusy);

        AccessPolicy.UsePolicyReaderForTests(name => name == "DisableReading");
        await Assert.ThrowsAsync<BusinessException>(() => ExaminationService.RunAsync([good]));
    }

    [Fact]
    public async Task An_image_file_is_examined_like_a_disk_and_forgotten_without_deleting_it()
    {
        var path = Path.Combine(_data.Folder, "platte.img");
        await File.WriteAllBytesAsync(path, Arrays.Content(4 * 1024 * 1024, 40));
        DiskAccess.OpenForTests = null; // a file needs no rights: it is read here
        DiskService.AddImage(path);
        var image = Assert.Single(DiskService.Connected);
        Assert.False(ExaminationService.WillAskForRights([image]));
        Assert.Single((await ExaminationService.RunAsync([image])).Examined);
        DiskService.Forget(Assert.Single(DiskService.Entries()));
        Assert.Empty(DiskService.Entries());
        Assert.True(File.Exists(path));
        Assert.Throws<BusinessException>(() => DiskService.AddImage(Path.Combine(_data.Folder, "nicht da.img")));
    }

    [Fact]
    public async Task Nothing_is_saved_onto_a_disk_that_is_being_rescued()
    {
        var mount = OperatingSystem.IsWindows() ? "R:" : "/Volumes/Rettung";
        var mirror = Arrays.Content(Arrays.DiskSize, 50);
        await ExaminationService.RunAsync([_data.Connect("M-1", mirror, mountPoint: mount), _data.Connect("M-2", (byte[])mirror.Clone())]);
        var error = Assert.Throws<BusinessException>(() => LabelSheet.Save(LabelSheet.For(), Path.Combine(mount + Path.DirectorySeparatorChar, "Plattenkarte.pdf")));
        Assert.Contains("anderes Laufwerk", error.Message, StringComparison.Ordinal);

        var path = Path.Combine(_data.Folder, "Plattenkarte.pdf");
        LabelSheet.Save(LabelSheet.For(), path);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(await File.ReadAllBytesAsync(path)), StringComparison.Ordinal);
        Assert.Equal(["A", "A"], LabelSheet.For("A").Select(label => label.Mark));
    }

    [Fact]
    public async Task Safe_attach_puts_back_what_was_set_before()
    {
        _data.SafeAttach = new SafeAttachService.State(2, true);
        await SafeAttachService.SetAsync(true);
        Assert.True(SafeAttachService.IsOn);
        Assert.Equal(new SafeAttachService.State(3, false), _data.SafeAttach);
        await SafeAttachService.SetAsync(false);
        Assert.Equal(new SafeAttachService.State(2, true), _data.SafeAttach);

        SafeAttachService.ApplyForTests = _ => false; // declined
        await Assert.ThrowsAsync<BusinessException>(() => SafeAttachService.SetAsync(true));
        SafeAttachService.ApplyForTests = _ => true; // "done", but the system did not change
        await Assert.ThrowsAsync<BusinessException>(() => SafeAttachService.SetAsync(true));
        Assert.Null(SettingsService.Get().SafeAttachBefore);
    }

    [Fact]
    public async Task The_elevated_reader_answers_many_disks_over_one_pipe_and_only_those_the_system_lists()
    {
        var contents = Enumerable.Range(1, 3).ToDictionary(number => $@"\\.\PhysicalDrive{number}", number => Arrays.Content(6 * 1024 * 1024, number));
        var devices = contents.Select(disk => new DiskDevice { Id = disk.Key, Size = disk.Value.Length }).ToList();
        var name = OperatingSystem.IsWindows() ? $"thixrescue-test-{Guid.NewGuid():N}" : Path.Combine("/tmp", $"thixrescue-test-{Guid.NewGuid():N}");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var host = Task.Run(() =>
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(5000);
            return ReaderHost.Serve(pipe, () => devices, id => new MemorySource(contents[id]), _ => new HealthReport { Verdict = DiskHealth.Good, PowerOnHours = 7 });
        });
        await server.WaitForConnectionAsync();
        using (var client = new ReaderClient(server))
        {
            await Parallel.ForEachAsync(devices, async (device, _) =>
            {
                await Task.Yield();
                using var disk = client.Open(device);
                Assert.Equal(contents[device.Id], disk.Read(0, (int)disk.Length)); // more than one answer may carry
                Assert.Equal(contents[device.Id].AsSpan(12345, 678).ToArray(), disk.Read(12345, 678));
                Assert.Empty(disk.Read(disk.Length, 10));
                Assert.Equal(7, disk.ReadHealth().PowerOnHours);
            });
            Assert.Throws<IOException>(() => client.Open(devices[0] with { Size = 1 })); // another disk in its place
            Assert.Throws<IOException>(() => client.Open(new DiskDevice { Id = @"C:\Windows\win.ini", Size = 92 }));
        }

        Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task A_reader_that_ends_fails_the_waiting_reads()
    {
        var name = OperatingSystem.IsWindows() ? $"thixrescue-test-{Guid.NewGuid():N}" : Path.Combine("/tmp", $"thixrescue-test-{Guid.NewGuid():N}");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var other = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(), other.ConnectAsync(5000));
        using var client = new ReaderClient(server);
        var opening = Task.Run(() => client.Open(new DiskDevice { Id = @"\\.\PhysicalDrive1", Size = 1 }));
        await Task.Delay(100);
        await other.DisposeAsync();
        await Assert.ThrowsAsync<ReaderLostException>(() => opening.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Throws<ReaderLostException>(() => client.Open(new DiskDevice { Id = @"\\.\PhysicalDrive1", Size = 1 }));
    }

    [Fact]
    public void Smart_values_become_a_verdict()
    {
        var table = new byte[512];
        void Set(int index, byte id, uint raw)
        {
            table[2 + index * 12] = id;
            BitConverter.TryWriteBytes(table.AsSpan(2 + index * 12 + 5), raw);
        }

        Set(0, 9, 21_400);
        Set(1, 194, 0x0015_0022); // the maximum in the high part
        Set(2, 5, 0);
        Set(3, 197, 0);
        if (OperatingSystem.IsWindows())
        {
            var good = WindowsHealth.ParseAta(false, table)!.Judge();
            Assert.Equal((DiskHealth.Good, 21_400L, 34), (good.Verdict, good.PowerOnHours, good.Temperature));
            Set(3, 197, 3);
            Assert.Equal(DiskHealth.Watch, WindowsHealth.ParseAta(false, table)!.Judge().Verdict);
            Set(3, 197, 148);
            Assert.Equal(DiskHealth.Bad, WindowsHealth.ParseAta(false, table)!.Judge().Verdict);
            Assert.Null(WindowsHealth.ParseAta(false, new byte[512]));

            var log = new byte[512];
            (log[1], log[2], log[5]) = (0x3B, 0x01, 12); // 315 K, 12 % used
            log[128] = 200;
            var nvme = WindowsHealth.ParseNvme(log).Judge();
            Assert.Equal((DiskHealth.Good, 42, 12, 200L), (nvme.Verdict, nvme.Temperature, nvme.WearPercent, nvme.PowerOnHours));
            log[0] = 0x04;
            Assert.Equal(DiskHealth.Bad, WindowsHealth.ParseNvme(log).Judge().Verdict);

            Assert.Equal("WD-WCC7K1AB23CD", WindowsDisks.SerialOf("2020202057202d4443573743314b424133324443"));
            Assert.Equal("S6PTNZ0R415098", WindowsDisks.SerialOf(" S6PTNZ0R415098. "));
        }

        Assert.Equal(DiskHealth.Unknown, new HealthReport().Judge().Verdict);
    }

    [Fact]
    public void A_mac_lists_its_disks_with_the_serial_numbers_of_ioreg()
    {
        const string head = """<?xml version="1.0" encoding="UTF-8"?><plist version="1.0">""";
        MacDisks.DiskutilForTests = arguments => arguments[0] switch
        {
            "list" => head + "<dict><key>AllDisksAndPartitions</key><array><dict><key>DeviceIdentifier</key><string>disk4</string><key>Size</key><integer>4000787030016</integer></dict></array></dict></plist>",
            "info" => head + "<dict><key>BusProtocol</key><string>USB</string><key>MediaName</key><string>WDC WD40EFRX</string><key>TotalSize</key><integer>4000787030016</integer><key>DeviceBlockSize</key><integer>4096</integer><key>SMARTStatus</key><string>Verified</string></dict></plist>",
            _ => head + "<array><dict><key>Device Characteristics</key><dict><key>Serial Number</key><string> WD-WCC7K1AB23CD</string></dict><key>IORegistryEntryChildren</key><array><dict><key>IORegistryEntryChildren</key><array><dict><key>Whole</key><true/><key>BSD Name</key><string>disk4</string></dict></array></dict></array></dict></array></plist>",
        };
        try
        {
            var disk = Assert.Single(MacDisks.List());
            Assert.Equal(("/dev/disk4", "WD-WCC7K1AB23CD", 4096, DiskBus.Usb, false), (disk.Id, disk.Serial, disk.SectorSize, disk.Bus, disk.IsSystem));
            Assert.Equal(DiskHealth.Good, MacDisks.ReadHealth(disk.Id).Verdict);
        }
        finally
        {
            MacDisks.DiskutilForTests = null;
        }
    }
}
