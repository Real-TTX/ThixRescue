using System.Buffers.Binary;
using ThixRescue.Core.Business;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;

namespace ThixRescue.Tests;

/// <summary>The SMART values: what the answers of a disk mean, when a disk is asked, and what stays of it.</summary>
public sealed class SmartTests
{
    // ---- What the disks say -------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_sata_disk_tells_all_its_values_and_a_verdict()
    {
        // the maximum of the temperature stands in the high part, number 240 is one of the maker, 197 comes twice
        var health = SmartReader.ParseAta(false, Table((9, 71, 70, 21_400), (194, 112, 95, 0x0015_0022), (5, 100, 100, 0), (240, 100, 253, 7), (197, 200, 200, 0), (197, 1, 1, 99)))!.Judge();
        Assert.Equal((SmartSource.Ata, DiskHealth.Good, 21_400L, 34, 0L), (health.Source, health.Verdict, health.PowerOnHours, health.Temperature, health.PendingSectors));
        Assert.Equal([9, 194, 5, 240, 197], health.Values.Select(value => value.Id));
        Assert.Equal(new SmartValue(9, 21_400, 71, 70), health.Values[0]);
        Assert.Equal("34 °C", SmartTexts.Raw(health.Values[1]));

        Assert.Equal(DiskHealth.Watch, SmartReader.ParseAta(false, Table((197, 200, 200, 3)))!.Judge().Verdict);
        var dying = SmartReader.ParseAta(false, Table((197, 200, 200, 148)))!.Judge();
        Assert.Equal((DiskHealth.Bad, DiskHealth.Bad), (dying.Verdict, dying.Values[0].Verdict));
        Assert.Equal(DiskHealth.Bad, SmartReader.ParseAta(true, Table((9, 100, 100, 5)))!.Judge().Verdict); // the disk says it itself
        Assert.Equal(DiskHealth.Bad, SmartReader.ParseAta(true, new byte[512])!.Judge().Verdict);
        Assert.Null(SmartReader.ParseAta(false, new byte[512]));
        Assert.Equal(DiskHealth.Unknown, new HealthReport().Judge().Verdict);
    }

    [Fact]
    public void An_nvme_ssd_tells_its_whole_log()
    {
        var log = new byte[512];
        (log[1], log[2], log[3], log[4], log[5], log[128]) = (0x3B, 0x01, 100, 10, 12, 200); // 315 K, 12 % used
        BinaryPrimitives.WriteInt64LittleEndian(log.AsSpan(48), 1_000_000); // thousands of 512 bytes
        var health = SmartReader.ParseNvme(log)!.Judge();
        Assert.Equal((SmartSource.Nvme, DiskHealth.Good, 42, 12, 200L), (health.Source, health.Verdict, health.Temperature, health.WearPercent, health.PowerOnHours));
        Assert.Equal(15, health.Values.Count);
        Assert.Equal("512 GB", SmartTexts.Raw(health.Values.Single(value => value.Id == SmartId.NvmeWritten)));

        log[0] = 0x02; // only too warm
        Assert.Equal((DiskHealth.Good, DiskHealth.Watch), (SmartReader.ParseNvme(log)!.Judge().Verdict, SmartReader.ParseNvme(log)!.Values[0].Verdict));
        log[0] = 0x04;
        Assert.Equal(DiskHealth.Bad, SmartReader.ParseNvme(log)!.Judge().Verdict);
        (log[0], log[3]) = (0, 9); // the spare is below its limit, and the SSD forgot to warn
        var spent = SmartReader.ParseNvme(log)!.Judge();
        Assert.Equal((DiskHealth.Bad, DiskHealth.Bad), (spent.Verdict, spent.Values.Single(value => value.Id == SmartId.NvmeSpare).Verdict));
        Assert.Null(SmartReader.ParseNvme(new byte[512]));
        Assert.Null(SmartReader.ParseNvme(new byte[100]));
    }

    [Fact]
    public void Nonsense_never_throws_and_every_number_has_words()
    {
        var random = new Random(4);
        for (var round = 0; round < 500; round++)
        {
            var noise = new byte[random.Next(0, 600)];
            random.NextBytes(noise);
            foreach (var health in new[] { SmartReader.ParseAta(round % 2 == 0, noise), SmartReader.ParseNvme(noise) }.OfType<HealthReport>())
            {
                Assert.All(health.Judge().Values, value => Assert.True(SmartTexts.Name(value.Id).Length > 0 && SmartTexts.Raw(value).Length > 0));
            }
        }

        Assert.Equal("Wert 99 des Herstellers", SmartTexts.Name(99));
        Assert.Equal("1", SmartTexts.Raw(new SmartValue(SmartId.Timeouts, 0x0001_0001_0001))); // Seagate: three counters in one
        Assert.Equal("Temperatur, nur noch lesbar", SmartTexts.Raw(new SmartValue(SmartId.NvmeWarning, 0b1010)));
    }

    // ---- The service --------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_disk_is_asked_when_it_comes_and_only_again_when_the_person_wants_it()
    {
        using var data = new TestData();
        var asked = new List<string>();
        var health = Health(pending: 0);
        data.ReadSmart = device =>
        {
            lock (asked)
            {
                asked.Add(device.Serial);
            }

            return health;
        };
        var first = data.Connect("SN-1", new byte[1 << 20]);
        SmartService.Start();
        await Until(() => SmartService.Of(first) is not null);
        var second = data.Connect("SN-2", new byte[1 << 20]);
        await Until(() => SmartService.Of(second) is not null);
        data.Connect("SN-3", new byte[1 << 20]);
        await Until(() => DiskService.Entries().All(entry => entry.Smart is not null));
        Assert.Equal(["SN-1", "SN-2", "SN-3"], asked); // each once, though the list changed twice
        Assert.All(DiskService.Entries(), entry => Assert.Equal((null, DiskHealth.Good), (entry.Known, entry.Verdict)));

        health = Health(pending: 148);
        await SmartService.RefreshAsync(first);
        Assert.Equal(DiskHealth.Bad, DiskService.Entries().Single(entry => entry.Serial == "SN-1").Verdict);

        // another disk at the same device is another disk
        data.Disconnect(first);
        var other = data.Connect("SN-4", new byte[1 << 20]);
        Assert.Equal(first.Id, other.Id);
        Assert.NotEqual("SN-1", DiskService.Entries().Single(entry => entry.Device?.Id == other.Id).Serial);
        await Until(() => SmartService.Of(other) is not null);
        Assert.Null(SmartService.Of(first));
    }

    [Fact]
    public async Task A_disk_that_does_not_answer_holds_up_no_other()
    {
        using var data = new TestData();
        using var mayAnswer = new ManualResetEventSlim();
        data.ReadSmart = device =>
        {
            if (device.Serial == "DYING")
            {
                mayAnswer.Wait(TimeSpan.FromSeconds(20));
                throw new IOException("no answer");
            }

            return Health(pending: 0);
        };
        var dying = data.Connect("DYING", new byte[1 << 20]);
        var others = Enumerable.Range(0, 20).Select(index => data.Connect($"SN-{index}", new byte[1 << 20])).ToList();
        SmartService.Start();
        await Until(() => others.TrueForAll(device => SmartService.Of(device) is not null));
        Assert.Equal((null, true), (SmartService.Of(dying), SmartService.IsReading(dying)));
        mayAnswer.Set();
        await Until(() => !SmartService.IsReading(dying));
        Assert.True(SmartService.Of(dying)!.Health.IsSilent);
    }

    [Fact]
    public async Task What_an_examined_disk_told_stays_also_when_a_dock_keeps_silent()
    {
        using var data = new TestData();
        AppClock.Pin(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero));
        var told = Health(pending: 3);
        var disk = data.Connect("SN-1", Arrays.Content(4 << 20, 1), health: told);
        await ExaminationService.RunAsync([disk]);
        var known = DiskService.Known.Single();
        Assert.Equal((3L, 2, AppClock.UtcNow), (known.Health.PendingSectors, known.Health.Values.Count, known.Smart.Read));

        // newer values take the place of the old ones, also in the store
        AppClock.Pin(new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero));
        data.ReadSmart = _ => Health(pending: 60);
        await SmartService.RefreshAsync(disk);
        Assert.Equal((DiskHealth.Bad, AppClock.UtcNow), (DiskService.Known.Single().Verdict, DiskService.Known.Single().Smart.Read));
        Assert.Equal(new SmartValue(197, 60, 200, 200), RescueStore.LoadDisks().Single().Health.Values[1]);

        // silence takes nothing away, neither when it is asked nor when it is examined again
        AppClock.Pin(new DateTimeOffset(2026, 12, 3, 8, 0, 0, TimeSpan.Zero));
        data.ReadSmart = _ => new HealthReport();
        await SmartService.RefreshAsync(disk);
        data.Disconnect(disk);
        await ExaminationService.RunAsync([data.Connect("SN-1", Arrays.Content(4 << 20, 1), health: new HealthReport())]);
        known = DiskService.Known.Single();
        Assert.Equal((DiskHealth.Bad, 60L, 2, 3), (known.Verdict, known.Health.PendingSectors, known.Smart.Read.Day, known.Examined.Day));
    }

    [Fact]
    public void A_record_from_before_the_table_still_shows_its_verdict()
    {
        using var data = new TestData();
        var examined = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        const string old = """{"id":"6f1c9a0e-32a5-4cbb-9a57-0d1f0b5c7a11","model":"WDC","serial":"SN-1","size":1048576,"examined":"2026-12-01T08:00:00+00:00","health":{"verdict":"Watch","powerOnHours":900,"reallocatedSectors":4,"predictsFailure":false}}""";
        var disk = System.Text.Json.JsonSerializer.Deserialize<KnownDisk>(old, RescueStore.Json)!;
        Assert.Equal((DiskHealth.Watch, 900L, 0, examined, false), (disk.Verdict, disk.Health.PowerOnHours, disk.Health.Values.Count, disk.Smart.Read, disk.Health.IsSilent));
        Assert.Equal("Die einzelnen Werte erscheinen, sobald die Platte wieder angeschlossen ist.", SmartTexts.WhyNone(new DiskEntry(null, disk)));
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------------------------

    internal static HealthReport Health(uint pending) => SmartReader.ParseAta(false, Table((9, 71, 71, 21_400), (197, 200, 200, pending)))!.Judge();

    private static byte[] Table(params (byte Id, byte Current, byte Worst, uint Raw)[] values)
    {
        var table = new byte[512];
        for (var index = 0; index < values.Length; index++)
        {
            var entry = table.AsSpan(2 + index * 12);
            (entry[0], entry[3], entry[4]) = (values[index].Id, values[index].Current, values[index].Worst);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[5..], values[index].Raw);
        }

        return table;
    }

    private static async Task Until(Func<bool> isTrue)
    {
        for (var round = 0; round < 1000 && !isTrue(); round++)
        {
            await Task.Delay(10);
        }

        Assert.True(isTrue(), "waited 10 seconds in vain");
    }
}
