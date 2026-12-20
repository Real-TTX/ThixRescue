using System.Buffers.Binary;
using System.IO.Pipes;
using System.Reflection;
using ThixRescue.Core.Business;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;
using ThixRescue.Core.Reading;

namespace ThixRescue.Tests;

/// <summary>Asking disks directly, past docks and SAS controllers: that nothing but reading commands exists, what every kind of disk answers, the process that does it, and the way of a person.</summary>
public sealed class DirectSmartTests
{
    // ---- Safety -------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Only_reading_commands_exist()
    {
        SmartTable[] tables = Enum.GetValues<SmartTable>();
        Assert.Equal([0xD0, 0xD1], tables.Select(table => (int)table)); // SMART READ DATA, READ THRESHOLDS
        List<SmartCommand> all =
        [
            SmartCommand.Identity, SmartCommand.GrownDefects(true), SmartCommand.GrownDefects(false), .. Enum.GetValues<SasPage>().Select(SmartCommand.Log), .. tables.Select(SmartCommand.Packed), .. tables.Select(SmartCommand.PackedShort),
        ];
        Assert.Equal(13, all.Count);
        Assert.All(all, command => Assert.True(command.Bytes.ToArray() is var bytes && bytes[0] switch
        {
            0x12 => bytes.Length == 6 && bytes[1] == 0, // INQUIRY
            0x37 => bytes.Length == 10 && (bytes[2] & 0xF8) == 0x08, // READ DEFECT DATA, the grown list
            0x4D => bytes.Length == 10 && bytes[1] == 0, // LOG SENSE, without "save"
            0x85 => bytes.Length == 16 && bytes[14] == 0xB0 && bytes[4] is 0xD0 or 0xD1 && bytes[1] == 8 && bytes[2] == 0x0E && (bytes[10], bytes[12]) == (0x4F, 0xC2), // SMART, data from the disk
            0xA1 => bytes.Length == 12 && bytes[9] == 0xB0 && bytes[3] is 0xD0 or 0xD1 && bytes[1] == 8 && bytes[2] == 0x0E && (bytes[6], bytes[7]) == (0x4F, 0xC2),
            _ => false,
        }, Convert.ToHexString(command.Bytes)));

        // nobody can make another command, and a port takes nothing else
        Assert.All(typeof(SmartCommand).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic), constructor => Assert.True(constructor.IsPrivate));
        Assert.Equal(["GrownDefects", "Log", "Packed", "PackedShort", "get_Identity"], typeof(SmartCommand).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Select(method => method.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["ReadAta(SmartTable)", "ReadScsi(SmartCommand)", "get_IsStuck()"], typeof(ISmartPort).GetMethods().Select(method => $"{method.Name}({string.Join(", ", method.GetParameters().Select(parameter => parameter.ParameterType.Name))})").Order(StringComparer.Ordinal));
        Assert.DoesNotContain(typeof(WindowsSmartPort).GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly), method => method.GetParameters().Any(parameter => parameter.ParameterType == typeof(byte[])));
    }

    [Fact]
    public void Only_a_disk_is_asked_in_the_form_that_a_drive_for_discs_would_take_for_erasing()
    {
        foreach (var kind in new byte[]?[] { [5, 0x80], [0x1F], [], null }) // a drive for discs, nothing there, no answer
        {
            var port = new Port { Scsi = command => command[0] == 0x12 ? kind : Table((9, 100, 100, 1)) };
            Assert.True(SmartReader.ReadDirectly(port, DiskBus.Usb).IsSilent);
            Assert.Equal([0x12], port.Commands.Select(command => command[0]));
        }
    }

    [Fact]
    public async Task The_process_asks_only_disks_the_system_lists_and_knows_nothing_else()
    {
        var dock = new DiskDevice { Id = @"\\.\PhysicalDrive1", Size = 100, Bus = DiskBus.Usb };
        DiskDevice[] disks = [dock, dock with { Id = @"\\.\PhysicalDrive2", IsSystem = true }, dock with { Id = @"\\.\PhysicalDrive3", Bus = DiskBus.Nvme }, dock with { Id = @"\\.\PhysicalDrive4", Bus = DiskBus.Virtual }];
        var asked = new List<string>();
        var pipe = Connect(() => disks, device =>
        {
            lock (asked)
            {
                asked.Add(device.Id);
            }

            return SmartTests.Health(pending: 3);
        });
        using (var client = new ReaderClient(pipe))
        {
            var health = client.AskHealth(dock);
            Assert.Equal((3L, 2, DiskHealth.Watch), (health.PendingSectors, health.Values.Count, health.Verdict));
            Assert.Throws<IOException>(() => client.AskHealth(dock with { Size = 99 })); // another disk in its place
            Assert.Throws<IOException>(() => client.AskHealth(dock with { Id = @"C:\Windows\win.ini" }));
            Assert.All(disks.Skip(1), disk => Assert.Throws<IOException>(() => client.AskHealth(disk)));
            Assert.Throws<IOException>(() => client.Open(dock)); // it opens nothing and reads nothing
            await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => Task.Run(() => Assert.Equal(3, client.AskHealth(dock).PendingSectors))));
        }

        Assert.All(asked, id => Assert.Equal(dock.Id, id));
    }

    // ---- What the disks say -------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_sata_disk_tells_its_limits_and_only_those_that_announce_the_end_make_it_bad()
    {
        // 190 is the temperature of a Seagate: at its limit the disk is warm, not dying
        var values = Table((5, 100, 100, 8, true), (9, 71, 71, 21_400, false), (190, 44, 40, 56, false), (7, 80, 60, 12, true), (12, 0, 0, 3, true));
        var health = SmartReader.ReadDirectly(new Port { Ata = { [SmartTable.Values] = values, [SmartTable.Limits] = Limits((5, 36), (190, 45), (7, 45), (9, 0), (12, 20)) } }, DiskBus.Sata);
        Assert.Equal((SmartSource.Ata, DiskHealth.Watch, false, 8L, 56), (health.Source, health.Verdict, health.PredictsFailure, health.ReallocatedSectors, health.Temperature));
        Assert.Equal(new SmartValue(5, 8, 100, 100, 36, true), health.Values[0]);
        Assert.Equal([DiskHealth.Watch, DiskHealth.Unknown, DiskHealth.Watch, DiskHealth.Unknown, DiskHealth.Unknown], health.Values.Select(value => value.Verdict));

        health = SmartReader.ReadDirectly(new Port { Ata = { [SmartTable.Values] = values, [SmartTable.Limits] = Limits((7, 80)) } }, DiskBus.Sata);
        Assert.Equal((DiskHealth.Bad, true, DiskHealth.Bad), (health.Verdict, health.PredictsFailure, health.Values[3].Verdict)); // whatever the counters say

        // the usual way tells no limits: those that are known stay
        var usual = SmartReader.ParseAta(false, values)!.Judge();
        Assert.Equal((DiskHealth.Watch, null), (usual.Verdict, usual.Values[3].Threshold));
        Assert.Equal((DiskHealth.Bad, 80), (usual.WithLimitsOf(health).Verdict, usual.WithLimitsOf(health).Values[3].Threshold));
    }

    [Theory]
    [InlineData(0x85)]
    [InlineData(0xA1)]
    public void A_disk_behind_a_dock_answers_in_one_of_two_forms(byte form)
    {
        var port = new Port { Scsi = command => command[0] == 0x12 ? Disk : command[0] != form ? null : command.Contains((byte)0xD0) ? Table((9, 90, 90, 7000, false), (197, 100, 100, 3, false)) : Limits((9, 0)) };
        var health = SmartReader.ReadDirectly(port, DiskBus.Usb);
        Assert.Equal((7000L, 3L, DiskHealth.Watch, 0), (health.PowerOnHours, health.PendingSectors, health.Verdict, health.Values[0].Threshold));
        Assert.DoesNotContain(port.Commands, command => command[0] is 0x4D or 0x37); // no dock holds a SAS disk
    }

    [Fact]
    public void A_sas_disk_tells_its_log_pages_and_the_sectors_it_replaced()
    {
        var pages = new Dictionary<byte, byte[]>
        {
            [0x0D] = Page(0x0D, (0, [0, 41]), (1, [0, 60])), [0x15] = Page(0x15, (0, Big(1_284_000, 4))), [0x0E] = Page(0x0E, (4, Big(130, 4))), [0x03] = Page(0x03, (3, Big(5000, 4)), (5, Big(9_000_000_000_000, 8)), (6, Big(2, 4))),
            [0x02] = Page(0x02, (3, Big(1, 4)), (6, Big(0, 4))), [0x05] = Page(0x05, (6, Big(0, 4))),
        };
        var port = new Port { Scsi = command => command[0] switch { 0x12 => Disk, 0x4D => pages.GetValueOrDefault((byte)(command[2] & 0x3F)), 0x37 => [0, 0x0D, 0, 24], _ => null } };
        var health = SmartReader.ReadDirectly(port, DiskBus.Sas);
        Assert.Equal((SmartSource.Scsi, 41, 21_400L, 3L, 2L, DiskHealth.Watch), (health.Source, health.Temperature, health.PowerOnHours, health.ReallocatedSectors, health.UncorrectableSectors, health.Verdict));
        Assert.Equal("9 TB", SmartTexts.Raw(health.Values.Single(value => value.Id == SmartId.ScsiRead)));
    }

    [Fact]
    public void A_disk_that_hangs_is_asked_nothing_more_and_nonsense_means_unknown()
    {
        Port stuck = null!;
        stuck = new Port
        {
            Scsi = _ =>
            {
                stuck.IsStuck = stuck.Commands.Count == 2;
                return stuck.Commands.Count == 1 ? Disk : null;
            },
        };
        Assert.True(SmartReader.ReadDirectly(stuck, DiskBus.Sas).IsSilent);
        Assert.Equal(2, stuck.Commands.Count);

        var random = new Random(4);
        for (var round = 0; round < 500; round++)
        {
            byte[] Noise()
            {
                var bytes = new byte[random.Next(0, 600)];
                random.NextBytes(bytes);
                return bytes;
            }

            var port = new Port { Scsi = command => command[0] == 0x12 ? Disk : Noise() };
            Assert.NotEqual(SmartSource.Ata, SmartReader.ReadDirectly(port, round % 2 == 0 ? DiskBus.Sas : DiskBus.Usb).Source); // the sum of a table is wrong
        }
    }

    // ---- The service --------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Once_the_person_wants_it_every_silent_disk_is_asked_directly()
    {
        using var data = new TestData();
        var answers = new Dictionary<string, HealthReport> { ["DOCK-1"] = SmartTests.Health(pending: 148), ["DOCK-2"] = new(), ["DOCK-3"] = SmartTests.Health(pending: 0) };
        data.ReadSmart = _ => new HealthReport();
        var first = data.Connect("DOCK-1", Arrays.Content(4 << 20, 1), bus: DiskBus.Usb, health: new HealthReport());
        var second = data.Connect("DOCK-2", new byte[1 << 20], bus: DiskBus.Sas);
        data.Connect("SSD", new byte[1 << 20], bus: DiskBus.Virtual);
        SmartService.Start();
        await Until(() => DiskService.Entries().All(entry => entry.Smart is not null));
        Assert.True(SmartService.CanAskDirectly(first));
        Assert.Contains("„SMART neu lesen“", SmartTexts.WhyNone(DiskService.Entries()[0]), StringComparison.Ordinal);

        // without rights nothing changes
        SmartAccess.ConnectForTests = () => throw new BusinessException("declined");
        await Assert.ThrowsAsync<BusinessException>(() => SmartService.AskDirectlyAsync());
        SmartAccess.ConnectForTests = () => throw new IOException("no pipe");
        Assert.Contains("no pipe", (await Assert.ThrowsAsync<BusinessException>(() => SmartService.AskDirectlyAsync())).Message, StringComparison.Ordinal);
        Assert.True(SmartService.CanAskDirectly(first));

        var starts = 0;
        SmartAccess.ConnectForTests = () =>
        {
            starts++;
            return Connect(() => DiskService.Connected, device => answers[device.Serial]);
        };
        Assert.Equal(new DirectOutcome(1, 1), await SmartService.AskDirectlyAsync());
        Assert.Equal((DiskHealth.Bad, DiskHealth.Unknown), (SmartService.Of(first)!.Health.Verdict, SmartService.Of(second)!.Health.Verdict));
        Assert.Equal((false, false), (SmartService.CanAskDirectly(first), SmartService.CanAskDirectly(second)));
        Assert.StartsWith("Dieser Controller gibt keine SMART-Werte heraus.", SmartTexts.WhyNone(DiskService.Entries()[1]), StringComparison.Ordinal);

        // a disk that comes later answers at once, without another question to the person
        var third = data.Connect("DOCK-3", new byte[1 << 20], bus: DiskBus.Usb);
        await Until(() => SmartService.Of(third) is not null);
        Assert.Equal((DiskHealth.Good, true, 1), (SmartService.Of(third)!.Health.Verdict, SmartService.Of(third)!.WasAskedDirectly, starts));

        // the reader of an examination hears nothing through the dock: what the disk told directly stays
        data.Disconnect(second);
        await ExaminationService.RunAsync([first]);
        Assert.Equal((DiskHealth.Bad, 148L), (DiskService.Known.Single().Health.Verdict, DiskService.Known.Single().Health.PendingSectors));

        // the process ended: the values stay, also when the disk is silent now
        SmartAccess.Close();
        Assert.True((await SmartService.RefreshAsync(first)).IsSilent);
        Assert.Equal(DiskHealth.Bad, SmartService.Of(first)!.Health.Verdict);
    }

    [Fact]
    public async Task Once_the_window_is_there_every_disk_that_keeps_something_back_is_asked_directly_without_a_button()
    {
        using var data = new TestData();
        data.ReadSmart = _ => new HealthReport(); // nothing comes through the docks the usual way
        var starts = 0;
        SmartAccess.ConnectForTests = () =>
        {
            Interlocked.Increment(ref starts);
            return Connect(() => DiskService.Connected, device => device.Serial == "DOCK-1" ? SmartTests.Health(pending: 148) : SmartTests.Health(pending: 0));
        };
        var first = data.Connect("DOCK-1", Arrays.Content(4 << 20, 1), bus: DiskBus.Usb);
        SmartService.Start();
        await Until(() => SmartService.Of(first) is not null);
        await Task.Delay(100);
        Assert.Equal((0, false), (starts, SmartService.Of(first)!.WasAskedDirectly)); // no question of Windows before the window is there

        SmartService.AskWithRights(); // the window is on the screen
        await Until(() => SmartService.Of(first) is { WasAskedDirectly: true });
        Assert.Equal((1, DiskHealth.Bad), (starts, SmartService.Of(first)!.Health.Verdict));

        // a disk that comes later is asked directly at once, without another question
        var second = data.Connect("DOCK-2", new byte[1 << 20], bus: DiskBus.Usb);
        await Until(() => SmartService.Of(second) is { WasAskedDirectly: true });
        Assert.Equal((1, DiskHealth.Good), (starts, SmartService.Of(second)!.Health.Verdict));
    }

    [Fact]
    public async Task A_person_who_says_no_is_asked_again_only_by_read_smart_again()
    {
        using var data = new TestData();
        data.ReadSmart = _ => new HealthReport();
        var questions = 0;
        var mayStart = false;
        SmartAccess.ConnectForTests = () =>
        {
            Interlocked.Increment(ref questions);
            return Volatile.Read(ref mayStart) ? Connect(() => DiskService.Connected, _ => SmartTests.Health(pending: 3)) : throw new IOException("declined");
        };
        var dock = data.Connect("DOCK-1", Arrays.Content(4 << 20, 1), bus: DiskBus.Usb);
        SmartService.Start();
        SmartService.AskWithRights();
        await Until(() => SmartService.IsDeclined && !SmartService.IsAskingWithRights);
        Assert.Equal(1, questions);
        Assert.Contains("„SMART neu lesen“ fragt die Platte selbst, mit Administratorrechten.", SmartTexts.WhyNone(DiskService.Entries()[0]), StringComparison.Ordinal);

        // nothing asks by itself again: not a disk that comes, not the end of an examination
        var second = data.Connect("DOCK-2", new byte[1 << 20], bus: DiskBus.Usb);
        await Until(() => SmartService.Of(second) is not null);
        await ExaminationService.RunAsync([second]);
        await Task.Delay(100);
        Assert.Equal(1, questions);

        // "SMART neu lesen" asks: no again (the disk is asked the usual way), then yes
        Assert.True((await SmartService.ReadAgainAsync(dock)).IsSilent);
        Assert.Equal(2, questions);
        Volatile.Write(ref mayStart, true);
        Assert.Equal(DiskHealth.Watch, (await SmartService.ReadAgainAsync(dock)).Verdict);
        Assert.Equal((3, true, false), (questions, SmartService.Of(dock)!.WasAskedDirectly, SmartService.IsDeclined));
    }

    [Fact]
    public async Task While_disks_are_read_nobody_is_asked_directly()
    {
        using var data = new TestData();
        using var mayGoOn = new ManualResetEventSlim();
        data.ReadSmart = _ => new HealthReport();
        data.BeforeRead = (_, _) => mayGoOn.Wait(TimeSpan.FromSeconds(20));
        var asked = new List<string>();
        SmartAccess.ConnectForTests = () => Connect(() => DiskService.Connected, device =>
        {
            lock (asked)
            {
                asked.Add(device.Serial);
            }

            return SmartTests.Health(pending: 0);
        });
        var first = data.Connect("DOCK-1", Arrays.Content(4 << 20, 1), bus: DiskBus.Usb);
        SmartService.Start();
        await Until(() => SmartService.Of(first) is not null);
        await SmartService.AskDirectlyAsync();
        Assert.Equal(["DOCK-1"], asked);

        var examining = ExaminationService.RunAsync([first]);
        await Until(() => ExaminationService.IsBusy);
        var second = data.Connect("DOCK-2", new byte[1 << 20], bus: DiskBus.Usb);
        await Until(() => SmartService.Of(second) is not null);
        Assert.Equal(["DOCK-1"], asked);
        Assert.StartsWith("ThixRescue liest gerade von Platten.", (await Assert.ThrowsAsync<BusinessException>(() => SmartService.AskDirectlyAsync())).Message, StringComparison.Ordinal);
        SmartService.AskWithRights(); // the window: it waits for the end of the examination, too
        await Task.Delay(100);
        Assert.Equal(["DOCK-1"], asked);
        mayGoOn.Set();
        await examining;
        await Until(() => SmartService.Of(second) is { WasAskedDirectly: true });
        Assert.Equal(["DOCK-1", "DOCK-2"], asked);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------------------------

    /// <summary>The head of the answer to INQUIRY: an ordinary disk.</summary>
    private static byte[] Disk => [0, 0x80, 6, 2, 31, 0, 0, 0];

    /// <summary>The app's end of a pipe to the real host, which asks the disks of the test.</summary>
    internal static Stream Connect(Func<IReadOnlyList<DiskDevice>> list, Func<DiskDevice, HealthReport> ask)
    {
        var name = OperatingSystem.IsWindows() ? $"thixrescue-test-{Guid.NewGuid():N}" : Path.Combine("/tmp", $"thixrescue-test-{Guid.NewGuid():N}");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Task.Factory.StartNew(() =>
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(5000);
            SmartHost.Serve(pipe, list, ask);
        }, TaskCreationOptions.LongRunning);
        server.WaitForConnection();
        return server;
    }

    private static byte[] Table(params (byte Id, byte Current, byte Worst, uint Raw, bool IsPrefailure)[] values)
    {
        var table = new byte[512];
        for (var index = 0; index < values.Length; index++)
        {
            var entry = table.AsSpan(2 + index * 12);
            (entry[0], entry[1], entry[3], entry[4]) = (values[index].Id, (byte)(values[index].IsPrefailure ? 0x33 : 0x32), values[index].Current, values[index].Worst);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[5..], values[index].Raw);
        }

        return Sealed(table);
    }

    private static byte[] Table((byte Id, byte Current, byte Worst, uint Raw) value) => Table((value.Id, value.Current, value.Worst, value.Raw, false));

    private static byte[] Limits(params (byte Id, byte Limit)[] limits)
    {
        var table = new byte[512];
        for (var index = 0; index < limits.Length; index++)
        {
            (table[2 + index * 12], table[3 + index * 12]) = (limits[index].Id, limits[index].Limit);
        }

        return Sealed(table);
    }

    /// <summary>The last byte makes the sum of all zero.</summary>
    private static byte[] Sealed(byte[] table)
    {
        table[511] = (byte)-table.Aggregate(0, (sum, value) => sum + value);
        return table;
    }

    private static byte[] Page(byte code, params (int Number, byte[] Value)[] parameters)
    {
        var body = parameters.SelectMany(parameter => (byte[])[(byte)(parameter.Number >> 8), (byte)parameter.Number, 0, (byte)parameter.Value.Length, .. parameter.Value]).ToArray();
        return [code, 0, (byte)(body.Length >> 8), (byte)body.Length, .. body];
    }

    private static byte[] Big(long value, int length) => [.. Enumerable.Range(0, length).Select(index => (byte)(value >> (8 * (length - 1 - index))))];

    private static async Task Until(Func<bool> isTrue)
    {
        for (var round = 0; round < 1000 && !isTrue(); round++)
        {
            await Task.Delay(10);
        }

        Assert.True(isTrue(), "waited 10 seconds in vain");
    }

    private sealed class Port : ISmartPort
    {
        public Dictionary<SmartTable, byte[]> Ata { get; } = [];

        public Func<byte[], byte[]?> Scsi { get; init; } = _ => null;

        public List<byte[]> Commands { get; } = [];

        public bool IsStuck { get; set; }

        public byte[]? ReadAta(SmartTable table) => Ata.GetValueOrDefault(table);

        public byte[]? ReadScsi(SmartCommand command)
        {
            Commands.Add(command.Bytes.ToArray());
            return Scsi(command.Bytes.ToArray());
        }
    }
}
