using ThixRescue.Core.Imaging;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Business;

/// <summary>
/// An invented box of 14 disks for the snapshots, the self test and the tests: a Synology NAS with an outdated disk (A), a RAID 6 without metadata that misses a
/// disk and was examined one by one (found by its parity), an Intel mirror, a striped pair found by its partition table, and a single failing disk. Two of them
/// have an image, and one of the failing disk is being made (<see cref="RunningImage"/>).
/// The arrays are found by the real code from what the records say.
/// </summary>
internal static class SampleData
{
    private const long Terabyte4 = 4_000_787_030_016;
    private const long Terabyte8 = 8_001_563_222_016;
    private const long Terabyte1 = 1_000_204_886_016;
    private const long Terabyte2 = 2_000_398_934_016;

    public static IReadOnlyList<DiskDevice> Connected { get; private set; } = [];

    /// <summary>Fills the store and the list of connected disks (a fresh data folder is expected).</summary>
    public static void Create()
    {
        var now = AppClock.UtcNow;
        var disks = new List<KnownDisk>();
        KnownDisk Disk(string model, string serial, long size, DiskHealth health, DiskBus bus, TimeSpan ago) => new()
        {
            Id = new Guid(disks.Count + 1, 0x5448, 0x4958, 1, 2, 3, 4, 5, 6, 7, 8),
            Model = model,
            Serial = serial,
            Size = size,
            Bus = bus,
            FirstSeen = now - ago,
            Examined = now - ago,
            Health = HealthOf(model.Contains("SSD", StringComparison.Ordinal), health, 21_400 + disks.Count * 13, 34 + disks.Count % 5),
        };

        var justNow = TimeSpan.FromMinutes(3);
        (string Serial, long Events)[] nas = [("WD-WCC7K1AB23CD", 51_877), ("WD-WCC7K1AB27FX", 51_877), ("WD-WCC7K4TN90LA", 48_120), ("WD-WCC7K1AB31HM", 51_877)];
        for (var place = 0; place < nas.Length; place++)
        {
            disks.Add(Disk("WDC WD40EFRX", nas[place].Serial, Terabyte4, place == 2 ? DiskHealth.Watch : DiskHealth.Good, DiskBus.Sata, justNow) with
            {
                Table = NasTable(),
                Memberships =
                [
                    Synology("DiskStation:0", "3017a5a8:c86610be", RaidLevel.Raid1, place, 4, 2_550_005_760, 1_310_720, nas[place].Events * 11, now),
                    Synology("DiskStation:2", "9b2f41d7:60c3aa15", RaidLevel.Raid5, place, 4, Terabyte4 - 4_840_000_000, 4_840_000_000, nas[place].Events, now) with { ArraySize = (Terabyte4 - 4_840_000_000) * 3 },
                ],
            });
        }

        // RAID 6 of six disks, the fourth is missing: P and Q wander, the samples are random
        var random = new Random(20261218);
        var yesterday = TimeSpan.FromHours(26);
        string[] serials = ["WKD1F7QZ", "WKD1F8M2", "WKD1G0XB", "", "WKD1F9TT", "WKD1F7RP"];
        var samples = Fingerprint.OffsetsFor(Terabyte8).Length;
        var hashes = serials.Select(_ => new ulong[samples * Fingerprint.Words]).ToArray();
        for (var sample = 0; sample < samples; sample++)
        {
            var q = random.Next(serials.Length);
            for (var word = 0; word < Fingerprint.Words; word++)
            {
                ulong sum = 0;
                for (var disk = 0; disk < serials.Length; disk++)
                {
                    var value = (ulong)random.NextInt64();
                    hashes[disk][sample * Fingerprint.Words + word] = value;
                    sum ^= disk == q ? 0 : value;
                }

                hashes[(q + 1) % serials.Length][sample * Fingerprint.Words + word] ^= sum;
            }
        }

        for (var disk = 0; disk < serials.Length; disk++)
        {
            if (serials[disk].Length > 0)
            {
                disks.Add(Disk("ST8000VN004", serials[disk], Terabyte8, disk == 5 ? DiskHealth.Watch : DiskHealth.Good, DiskBus.Usb, yesterday) with { Fingerprint = Fingerprint.FromHashes(hashes[disk]) });
            }
        }

        foreach (var (serial, place) in new[] { ("S6PTNZ0R415098", 0), ("S6PTNZ0R416341", 1) })
        {
            disks.Add(Disk("Samsung SSD 870 EVO 1TB", serial, Terabyte1, DiskHealth.Good, DiskBus.Sata, justNow) with
            {
                Table = new PartitionTable { Style = PartitionStyle.Gpt, DiskGuid = "5d1c0f5e-31a4-4d0c-9a77-0b6a7c1e2f10", ClaimedSize = Terabyte1 - 5_242_880, Partitions = [new PartitionInfo(1, 1_048_576, Terabyte1 - 10_485_760, "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7")] },
                Memberships =
                [
                    new Membership
                    {
                        Kind = MetadataKind.IntelRst, ArrayId = "1f4c2a90:0:volume1", ArrayName = "Volume1", Level = RaidLevel.Raid1, Places = 2, Place = place, Events = 912, MemberId = serial,
                        AreaLength = Terabyte1, DataLength = Terabyte1 - 5_242_880, ArraySize = Terabyte1 - 5_242_880, Format = "IMSM 1.3.00",
                    },
                ],
            });
        }

        const string stripedDisk = "c0a4d3b8-6b0e-4d55-8a43-2f1f6d1b9e77";
        disks.Add(Disk("TOSHIBA HDWD120", "Z9K2H5PAS", Terabyte2, DiskHealth.Good, DiskBus.Usb, justNow) with
        {
            Table = new PartitionTable { Style = PartitionStyle.Gpt, DiskGuid = stripedDisk, ClaimedSize = Terabyte2 * 2, Partitions = [new PartitionInfo(1, 1_048_576, Terabyte2 * 2 - 2_097_152, "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7")] },
            Contents = [new ContentInfo(ContentKind.Ntfs, 1_048_576, Terabyte2 * 2 - 2_097_152, "", "6e2a41c02a4190b5")],
        });
        disks.Add(Disk("TOSHIBA HDWD120", "Z9K2H61AS", Terabyte2, DiskHealth.Good, DiskBus.Usb, TimeSpan.FromHours(3)) with { Traces = [new Trace(TraceKind.BackupGpt, stripedDisk, 1, Terabyte2 * 2)] });
        disks.Add(Disk("WDC WD20EZRZ", "WD-WCC4M6KD11PE", Terabyte2, DiskHealth.Bad, DiskBus.Usb, justNow) with
        {
            Table = new PartitionTable
            {
                Style = PartitionStyle.Mbr, DiskGuid = "8f3a11c7", ClaimedSize = 500_107_862_016, Partitions = [new PartitionInfo(1, 1_048_576, 500_106_813_440, "0x07")],
            },
            Contents = [new ContentInfo(ContentKind.Ntfs, 1_048_576, 500_106_813_440, "", "b27c9d3e7c9cf5a1")],
            UnreadableSamples = 5,
        });

        foreach (var disk in disks)
        {
            RescueStore.SaveDisk(disk);
        }

        CreateImages(disks, now);
        CreateRuns(disks, now);
        Connected = [.. disks.Where(disk => now - disk.Examined < TimeSpan.FromHours(1)).Select((disk, index) => new DiskDevice
        {
            Id = OperatingSystem.IsMacOS() ? $"/dev/disk{index + 4}" : OperatingSystem.IsLinux() ? $"/dev/sd{(char)('b' + index)}" : $@"\\.\PhysicalDrive{index + 1}", Number = index + 1, Model = disk.Model, Serial = disk.Serial, Size = disk.Size, Bus = disk.Bus,
            IsSolidState = disk.Model.Contains("SSD", StringComparison.Ordinal), Port = new DiskPort(1, index + 1, 0, 0),
            // they came while "Sicher anschließen" was on: Windows holds them back
            IsHeldBack = disk.Model.StartsWith("WDC", StringComparison.Ordinal),
        })];
        DiskService.Reset();
    }

    /// <summary>The attribute table of an invented hard disk or SATA SSD.</summary>
    private static HealthReport HealthOf(bool isSolidState, DiskHealth health, int hours, int temperature)
    {
        var (moved, waiting) = (health == DiskHealth.Good ? 0 : 16, health == DiskHealth.Bad ? 148 : 0);
        var age = Math.Max(1, 100 - hours / 730);
        IReadOnlyList<SmartValue> values = isSolidState
            ?
            [
                new(SmartId.Reallocated, moved, 100, 100), new(SmartId.PowerOnHours, hours, 95, 95), new(12, 214, 99, 99), new(177, 37, 98, 98), new(179, moved, 100, 100), new(181, 0, 100, 100), new(182, 0, 100, 100),
                new(183, 0, 100, 100), new(SmartId.ReportedErrors, 0, 100, 100), new(SmartId.AirflowTemperature, temperature, 100 - temperature, 52), new(195, 0, 200, 200), new(SmartId.CableErrors, 0, 100, 100),
                new(235, 41, 99, 99), new(241, 51_904_118_337, 99, 99),
            ]
            :
            [
                new(1, moved / 8, 200, 200), new(3, 4_425, 178, 173), new(4, 296, 100, 100), new(SmartId.Reallocated, moved, moved > 0 ? 184 : 200, moved > 0 ? 184 : 200), new(7, 0, 200, 200),
                new(SmartId.PowerOnHours, hours, age, age), new(10, 0, 100, 253), new(12, 188, 100, 100), new(192, 61, 200, 200), new(193, 2_140, 200, 200), new(SmartId.Temperature, temperature, 150 - temperature, 102),
                new(196, moved > 0 ? 5 : 0, 200, 200), new(SmartId.Pending, waiting, waiting > 0 ? 198 : 200, waiting > 0 ? 198 : 200), new(SmartId.Uncorrectable, 0, 100, 253), new(SmartId.CableErrors, 0, 200, 200), new(200, 0, 100, 253),
            ];
        return new HealthReport
        {
            Source = SmartSource.Ata, Values = values, PowerOnHours = hours, Temperature = temperature, ReallocatedSectors = moved, PendingSectors = isSolidState ? null : waiting,
            UncorrectableSectors = isSolidState ? null : 0,
        }.Judge();
    }

    /// <summary>The image of the failing disk at 62 percent, with a few defects.</summary>
    public static ImagingJob RunningImage()
    {
        var disk = Connected.Single(device => device.Serial == "WD-WCC4M6KD11PE");
        const int mebibyte = 1 << 20;
        var map = new RescueMap(disk.Size);
        map.Set(0, disk.Size / 100 * 62 / mebibyte * mebibyte, AreaState.Done);
        foreach (var perMille in new[] { 118, 121, 342, 344, 346, 377, 512, 546, 548 })
        {
            map.Set(disk.Size / 1000 / mebibyte * perMille * mebibyte, 8192, AreaState.Bad);
        }

        var (done, bad) = (map.Count(AreaState.Done), map.Count(AreaState.Bad));
        return new ImagingJob(new DiskImage { Id = new Guid(9, 0, 0, new byte[8]), Path = Folder + "WDC-WD20EZRZ.img", Model = disk.Model, Serial = disk.Serial, Size = disk.Size, Created = AppClock.UtcNow }, isComparison: false)
        {
            Map = map, Progress = new ImagingProgress(ImagingPhase.Copying, 1, disk.Size, done, bad, disk.Size - done - bad, 96_000_000),
        };
    }

    private static string Folder => OperatingSystem.IsMacOS() ? "/Volumes/Rettung/" : OperatingSystem.IsLinux() ? "/media/anna/Rettung/" : @"R:\Rettung\";

    private static void CreateRuns(List<KnownDisk> disks, DateTimeOffset now)
    {
        RescueStore.AddRun(new RescueRun
        {
            Finished = now.AddHours(-18), DiskIds = [.. disks.Where(disk => disk.Memberships.Any(membership => membership.ArrayName == "Volume1")).Select(disk => disk.Id)], Volume = T("Daten", "Data"), Kind = ContentKind.Ntfs,
            Target = Folder + T("Daten", "Data"), Saved = 12_408, Bytes = 612_400_000_000,
        });
        RescueStore.AddRun(new RescueRun
        {
            Finished = now.AddHours(-2), DiskIds = [.. disks.Take(4).Select(disk => disk.Id)], Volume = "volume_1", Kind = ContentKind.Btrfs, Target = Folder + T("Fotos", "Photos"), Saved = 48_193, AlreadyThere = 1_204, Damaged = 17,
            Failed = 2, Bytes = 3_940_000_000_000,
        });
    }

    private static void CreateImages(List<KnownDisk> disks, DateTimeOffset now)
    {
        DiskImage.ExistsForTests = path => path.StartsWith(Folder, StringComparison.Ordinal);
        var (nas, large) = (disks.Single(disk => disk.Serial == "WD-WCC7K4TN90LA"), disks.Single(disk => disk.Serial == "WKD1F7RP"));
        DiskImage Image(int number, KnownDisk disk, ImageState state, double part, long bad, TimeSpan ago) => new()
        {
            Id = new Guid(number, 0, 0, new byte[8]), DiskId = disk.Id, Path = $"{Folder}{disk.Model.Replace(' ', '-')}-{disk.Serial}.img", Model = disk.Model, Serial = disk.Serial, Size = disk.Size, State = state,
            DoneBytes = (long)(disk.Size * part) - bad, BadBytes = bad, Created = now - ago, Updated = now - ago,
        };
        RescueStore.SaveImage(Image(1, nas, ImageState.Complete, 1, 65_536, TimeSpan.FromHours(20)));
        RescueStore.SaveImage(Image(2, large, ImageState.Paused, 0.34, 0, TimeSpan.FromHours(25)));
    }

    private static PartitionTable NasTable() => new()
    {
        Style = PartitionStyle.Gpt,
        DiskGuid = "0f0e1d2c-3b4a-4958-8776-655443322110",
        ClaimedSize = Terabyte4,
        Partitions =
        [
            new PartitionInfo(1, 1_310_720, 2_550_136_832, "a19d880f-05fc-4d3b-a006-743f0f84911e"), new PartitionInfo(2, 2_551_447_552, 2_147_483_648, "a19d880f-05fc-4d3b-a006-743f0f84911e"),
            new PartitionInfo(3, 4_840_000_000 - 1_048_576, Terabyte4 - 4_840_000_000, "a19d880f-05fc-4d3b-a006-743f0f84911e"),
        ],
    };

    private static Membership Synology(string name, string id, RaidLevel level, int place, int places, long length, long start, long events, DateTimeOffset now) => new()
    {
        Kind = MetadataKind.LinuxRaid,
        ArrayId = $"{id}:1f8b7e22:{(level == RaidLevel.Raid1 ? "00000000" : "5c0a9e34")}",
        ArrayName = name,
        Level = level,
        Layout = level == RaidLevel.Raid5 ? ParityLayout.LeftSymmetric : ParityLayout.Unknown,
        ChunkSize = level == RaidLevel.Raid5 ? 65536 : 0,
        Places = places,
        Place = place,
        Events = events,
        Updated = now - TimeSpan.FromDays(40),
        MemberId = $"{id}:{place}",
        AreaStart = level == RaidLevel.Raid1 ? start : start - 1_048_576,
        AreaLength = length + 1_048_576,
        DataStart = start,
        DataLength = length,
        ArraySize = level == RaidLevel.Raid1 ? length : 0,
        Format = level == RaidLevel.Raid1 ? "md 0.90" : "md 1.2",
    };
}
