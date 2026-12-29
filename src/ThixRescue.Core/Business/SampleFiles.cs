using System.Buffers.Binary;
using System.Text;
using ThixRescue.Core.Encryption;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;
using ThixRescue.Core.Search;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Business;

/// <summary>Invented files on the array A of <see cref="SampleData"/>, the suggestions for the one without metadata and files that are being saved: for the snapshots and the self test.</summary>
internal sealed class SampleFiles : IFileTree
{
    /// <summary>The letter of the RAID 6 without metadata.</summary>
    public const string OpenArray = "C";

    private static readonly DateTimeOffset Summer = new(2019, 7, 3, 19, 14, 0, TimeSpan.Zero);

    private readonly Dictionary<string, List<FileEntry>> _folders = [];

    private SampleFiles()
    {
        Folder("", T("Dokumente", "Documents"), -40);
        Folder("", Photos, -2);
        Folder("", T("Musik", "Music"), -300);
        Folder("", T("Sicherung PC", "PC backup"), -9);
        File("", T("Inventar.xlsx", "Inventory.xlsx"), 184_320, -14);
        File("", T("Lies mich.txt", "Read me.txt"), 1_204, -900);
        Folder(Photos, "2018", -700);
        Folder(Photos, "2019", -360);
        Folder($"{Photos}/2019", Norway, -360);
        Folder(Trip, T("Auswahl Fotobuch", "Photo book"), -320);
        foreach (var (number, size, minutes) in new[] { (4471, 6_210_000L, 0), (4472, 5_930_000L, 1), (4475, 6_440_000L, 8), (4480, 6_120_000L, 746) })
        {
            Add(Trip, $"IMG_{number}.jpg", FileKind.File, size, Summer.AddMinutes(minutes));
        }

        Add(Trip, "Fjord.mp4", FileKind.File, 412_000_000, Summer.AddHours(11));
        Add(Trip, "Route.pdf", FileKind.File, 2_300_000, Summer.AddDays(-30));
    }

    public FileEntry Root { get; } = new() { Name = "", Kind = FileKind.Folder };

    public IReadOnlyList<FileEntry> List(FileEntry folder) => FileTrees.Sorted(_folders.GetValueOrDefault(folder.Path) ?? []);

    /// <summary>A drawn landscape for every picture, else some text; zeros up to the size of the file.</summary>
    public Stream Open(FileEntry file)
    {
        var content = file.Name.EndsWith(".jpg", StringComparison.Ordinal) ? Landscape() : Encoding.UTF8.GetBytes("ThixRescue");
        return new ContentStream(file.Size, (offset, buffer) =>
        {
            buffer.Clear();
            if (offset < content.Length)
            {
                var length = (int)Math.Min(buffer.Length, content.Length - offset);
                content.AsSpan((int)offset, length).CopyTo(buffer);
            }
        });
    }

    public void Dispose()
    {
    }

    /// <summary>The array A, opened: the volume of the NAS and its small system partition.</summary>
    public static OpenedSource Opened()
    {
        var array = ArrayService.Find("A")!;
        var volumes = new[]
        {
            new Volume { Name = "volume_1", Location = "vg1", Kind = ContentKind.Btrfs, Label = "volume_1", Size = array.Size }.WithFiles(new SampleFiles()),
            new Volume { Location = "DiskStation:0", Kind = ContentKind.Ext, Label = "1.42.6-5004", Size = 2_550_005_760 }.WithFiles(new SampleFiles()),
        };
        return new OpenedSource(new RescueSource(array, null), null, new VolumeBuilder.Result(
            [new OpenedArray { Kind = MetadataKind.LinuxRaid, Name = "DiskStation:2", Level = RaidLevel.Raid5, Places = 4, Missing = [2] }], volumes, [], []));
    }

    /// <summary>The mirror of two SSDs, with a volume that Windows has encrypted.</summary>
    public static OpenedSource Encrypted()
    {
        var array = ArrayService.List().First(array => array.Kind == MetadataKind.IntelRst);
        var volume = new Volume
        {
            Name = T("Daten", "Data"), Location = "Volume1", Partition = 1, Kind = ContentKind.BitLocker, Size = array.Size, Problem = OpenProblem.Encrypted, Devices = [new MemorySource(new byte[4096])],
            Lock = new SampleLock([new LockKey(LockKeyKind.RecoveryKey, "7C1E5A90-3F42-4B8D-A6E1-52D90B7C34F8"), new LockKey(LockKeyKind.Password)]),
        };
        return new OpenedSource(new RescueSource(array, null), null, new VolumeBuilder.Result([new OpenedArray { Kind = MetadataKind.IntelRst, Name = "Volume1", Level = RaidLevel.Raid1, Places = 2 }], [volume], [], []));
    }

    /// <summary>A lock without a key.</summary>
    private sealed class SampleLock(IReadOnlyList<LockKey> keys) : VolumeLock
    {
        public override ContentKind Kind => ContentKind.BitLocker;

        public override string Cipher => "AES-XTS 256";

        public override IReadOnlyList<LockKey> Keys => keys;

        public override IBlockSource? Open(string key) => null;

        public override IBlockSource? Open(byte[] file) => null;
    }

    /// <summary>The disk with defects, whose only partition is in no table any more: it was found, and the deleted files on it, too.</summary>
    public static OpenedSource OpenedDisk()
    {
        var disk = DiskService.Entries().Single(entry => entry.Serial == "WD-WCC4M6KD11PE");
        var nothing = new MemorySource(new byte[4096]);
        var container = new PartitionContainer(disk.Model, nothing, new PartitionTable(), [], disk.Known!.Id);
        var volume = new Volume { IsLost = true, Start = 1 << 20, Container = container, Location = disk.Model, Kind = ContentKind.Ntfs, Label = T("Fotoarchiv", "Photo archive"), Size = disk.Size - (2 << 20), Devices = [nothing] }.WithFiles(new SampleFiles());
        DeletedFile Deleted(string folder, string name, long size, int minutes, FileCondition condition) => new(name, folder, size, Summer.AddMinutes(minutes), condition, () => new SampleFiles().Open(new FileEntry { Name = name, Size = size }));
        volume.ShowDeleted(
        [
            Deleted(T("Dokumente", "Documents"), T("Steuer 2019.pdf", "Taxes 2019.pdf"), 1_840_000, 90_000, FileCondition.InBin),
            Deleted(Trip, "IMG_4473.jpg", 6_020_000, 2, FileCondition.Deleted),
            Deleted(Trip, "IMG_4474.jpg", 6_310_000, 5, FileCondition.Deleted),
            Deleted(Trip, "IMG_4481.jpg", 5_870_000, 760, FileCondition.PartlyOverwritten),
            Deleted(Trip, T("Wasserfall.mp4", "Waterfall.mp4"), 288_000_000, 800, FileCondition.Deleted),
            Deleted(T("Musik", "Music"), T("Alte Aufnahmen.zip", "Old recordings.zip"), 734_000_000, -200_000, FileCondition.Overwritten),
        ]);
        return new OpenedSource(new RescueSource(null, disk), null, new VolumeBuilder.Result([], [volume], [], [container]));
    }

    /// <summary>The same disk after a deep search: files under their old names, and others that were recognised by their content.</summary>
    public static (OpenedSource Opened, Volume Found) Searched()
    {
        var opened = OpenedDisk();
        var names = T("Mit alten Namen", "With their old names");
        var content = T("Am Inhalt erkannt", "Recognised by their content");
        DeletedFile Found(string folder, string name, long size, int minutes, FileCondition condition) => new(name, folder, size, Summer.AddMinutes(minutes), condition, () => new SampleFiles().Open(new FileEntry { Name = name, Size = size }));
        List<DeletedFile> files =
        [
            Found($"{names}/{T("Hochzeit", "Wedding")}", "DSC_0107.jpg", 7_420_000, -500_000, FileCondition.Deleted),
            Found($"{names}/{T("Hochzeit", "Wedding")}", "DSC_0108.jpg", 7_910_000, -499_998, FileCondition.Deleted),
            Found($"{names}/{F("Ordner {0}", "Folder {0}", 1184)}", T("Gästeliste.xlsx", "Guests.xlsx"), 48_200, -520_000, FileCondition.Deleted),
        ];
        foreach (var (minutes, size, condition) in new[] { (0, 6_210_000L, FileCondition.ByContent), (1, 5_930_000L, FileCondition.ByContent), (8, 2_097_152L, FileCondition.Cut), (746, 6_120_000L, FileCondition.ByContent), (790, 6_540_000L, FileCondition.ByContent) })
        {
            files.Add(Found($"{content}/{Photos}/2019", $"{Summer.AddMinutes(minutes).ToLocalTime():yyyy-MM-dd HH.mm.ss} Testkamera X100.jpg", size, minutes, condition));
        }

        files.Add(Found($"{content}/{T("Dokumente", "Documents")}/PDF", T("Mietvertrag.pdf", "Lease.pdf"), 812_000, -900_000, FileCondition.ByContent));
        files.Add(Found($"{content}/{T("Filme", "Films")}", F("Datei {0}", "File {0}", 190_482_432) + ".mp4", 412_000_000, 660, FileCondition.ByContent));
        return (opened, opened.ShowFound(new DeepSearchPlace(opened.Volumes[0], null), new FoundTree(files)));
    }

    /// <summary>The folders the picture of a deep search shows.</summary>
    public static IReadOnlyList<string> FoundFolders => [T("Am Inhalt erkannt", "Recognised by their content"), Photos, "2019"];

    /// <summary>The whole disk is being searched, a third is done.</summary>
    public static SearchProgress Searching => new(SearchKind.AllPartitions, 0.34, TimeSpan.FromMinutes(148), IsStopping: false);

    /// <summary>The folder the pictures show.</summary>
    public static IReadOnlyList<string> Folders => [Photos, "2019", Norway];

    // the snapshots are drawn in both languages
    private static string Photos => T("Fotos", "Photos");

    private static string Norway => T("Norwegen", "Norway");

    private static string Trip => $"{Photos}/2019/{Norway}";

    /// <summary>The volume is being saved, a third is done.</summary>
    public static CopyJob Saving(OpenedSource opened) => new(opened.Volumes[0], [], OperatingSystem.IsMacOS() ? "/Volumes/Rettung" : OperatingSystem.IsLinux() ? "/media/anna/Rettung" : @"R:\Rettung", opened)
    {
        Progress = new CopyProgress(16_204, 48_210, 1_310_000_000_000, 3_940_000_000_000, $"{Trip}/IMG_4475.jpg", 148_000_000, false),
    };

    /// <summary>What the search finds for <see cref="OpenArray"/>, the RAID 6 without metadata whose fourth disk is missing.</summary>
    public static IReadOnlyList<LayoutCandidate> Suggestions()
    {
        var ids = ArrayService.Find(OpenArray)!.Members.Select(member => member.DiskId).ToDictionary(id => DiskService.Find(id)!.Serial);
        Guid?[] Order(params string[] serials) => [.. serials.Select(serial => serial.Length == 0 ? (Guid?)null : ids[serial])];
        var right = new ArrayBuild { Level = RaidLevel.Raid6, MdLayout = 2, ChunkSize = 131_072, Disks = Order("WKD1F7QZ", "WKD1F8M2", "WKD1G0XB", "", "WKD1F9TT", "WKD1F7RP") };
        return
        [
            new LayoutCandidate { Build = right, Score = 0.98, Hits = 1_468, Anchors = 1_500, Kind = ContentKind.Ext, Label = T("Archiv", "Archive"), IsReadable = true },
            new LayoutCandidate { Build = right with { ChunkSize = 262_144, MdLayout = 1 }, Score = 0.41, Hits = 612, Anchors = 1_500, Kind = ContentKind.Ext, Label = T("Archiv", "Archive") },
            new LayoutCandidate { Build = right with { ChunkSize = 524_288, MdLayout = 0 }, Score = 0.12, Hits = 180, Anchors = 1_500 },
        ];
    }

    private void Folder(string parent, string name, int days) => Add(parent, name, FileKind.Folder, 0, AppClock.UtcNow.AddDays(days));

    private void File(string parent, string name, long size, int days) => Add(parent, name, FileKind.File, size, AppClock.UtcNow.AddDays(days));

    private void Add(string parent, string name, FileKind kind, long size, DateTimeOffset modified)
    {
        if (!_folders.TryGetValue(parent, out var entries))
        {
            _folders[parent] = entries = [];
        }

        entries.Add(new FileEntry { Name = name, Path = parent.Length == 0 ? name : $"{parent}/{name}", Kind = kind, Size = size, Modified = modified });
    }

    /// <summary>A picture without any file of somebody: sky, mountains and water, as a bitmap.</summary>
    private static byte[] Landscape()
    {
        const int width = 440, height = 292, stride = width * 3;
        var data = new byte[54 + stride * height];
        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(2), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22), -height);
        data[26] = 1;
        data[28] = 24;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var far = 96 + 46 * Math.Abs(Math.Sin(x * 0.021)) + 14 * Math.Sin(x * 0.07);
                var near = 150 + 52 * Math.Abs(Math.Sin(x * 0.014 + 1)) + 8 * Math.Sin(x * 0.09);
                var light = Math.Min(1, y / 190.0);
                var (red, green, blue) = y > 218 ? (134 - (y - 218) / 2, 160 - (y - 218) / 2, 180 - (y - 218) / 2) : y > near ? (74, 96, 120) : y > far ? (124, 143, 168) : (91 + (int)(151 * light), 127 + (int)(69 * light), 166 - (int)(11 * light));
                var at = 54 + y * stride + x * 3;
                (data[at], data[at + 1], data[at + 2]) = ((byte)blue, (byte)green, (byte)red);
            }
        }

        return data;
    }
}
