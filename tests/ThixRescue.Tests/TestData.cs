using ThixRescue.Core.Business;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Platform;
using ThixRescue.Core.Reading;
using ThixRescue.Core.Recovery;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ThixRescue.Tests;

/// <summary>
/// The test process never sees the person's data folder (%LocalAppData%\ThixRescue, ~/Library/Application Support/ThixRescue): from the
/// moment the assembly loads – before any test, also those without <see cref="TestData"/> – and between the tests the data folder is
/// <see cref="Outside"/>. The variable also covers a program a test starts.
/// </summary>
internal static class TestSandbox
{
    public static readonly string Outside = Path.Combine(Path.GetTempPath(), "thixrescue-tests", "outside-" + Environment.ProcessId);

    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Initialize()
    {
        Directory.CreateDirectory(Outside);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryVariable, Outside);
        AppPaths.UseDirectoryForTests(Outside);
        TableService.ConnectForTests = () => throw new IOException("No test writes a partition table."); // unless it brings a disk in memory
        SmartAccess.ConnectForTests = () => throw new IOException("No test asks a disk directly."); // unless it answers itself
        GuardService.SetForTests = (_, _) => throw new IOException("No test changes the protection of a real disk.");
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(Outside, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        };
    }
}

/// <summary>
/// Every test gets its own data folder, disks in memory (no real disk is ever listed or opened), a system that answers for "Sicher anschließen" and no machine
/// policies. Nothing a test does touches real disks, settings or the registry, no file is opened or moved to the trash by the system
/// (<see cref="FileSystemActions.ForTests"/>), and no address or folder opens (<see cref="Ui.OpenExternalForTests"/>).
/// </summary>
internal sealed class TestData : IDisposable
{
    private readonly Dictionary<string, (IBlockSource Data, HealthReport Health)> _contents = [];

    public TestData()
    {
        UiTestApp.BeginTest();
        Folder = Path.Combine(Path.GetTempPath(), "thixrescue-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        RescueStore.Close();
        AppPaths.UseDirectoryForTests(Folder);
        SettingsStore.Reset();
        AccessPolicy.UsePolicyReaderForTests(_ => false);
        Ui.OpenExternalForTests = path => Opened.Add(path); // never a real browser or folder
        FileSystemActions.ForTests = (action, path) => Actions.Add((action, path));
        // never the real diskutil, ioreg or diskpart: every program answers "done"; the disks are the ones a test gives
        ProcessRunner.ForTests = (_, _) => new ProcessResult(0, "", "");
        SafeAttachService.ReadForTests = () => SafeAttach;
        SafeAttachService.ApplyForTests = state =>
        {
            SafeAttach = state;
            return true;
        };
        GuardService.SetForTests = (device, isHeldBack) =>
        {
            var index = Disks.FindIndex(disk => disk.Id == device.Id);
            Disks[index] = Disks[index] with { IsHeldBack = isHeldBack };
            Guarded.Add((device.Id, isHeldBack));
            return true;
        };
        SmartService.Reset();
        SmartService.ReadForTests = device => ReadSmart?.Invoke(device) ?? (_contents.TryGetValue(device.Id, out var content) ? content.Health : new HealthReport());
        DiskService.Reset();
        DiskService.ListForTests = () => [.. Disks];
        DiskAccess.OpenForTests = device => device.IsFile ? new ImageFileDisk(device.Id) : _contents.TryGetValue(device.Id, out var content) ? new MemoryDisk(content.Data, content.Health, offset => BeforeRead?.Invoke(device.Id, offset)) : throw new IOException("not in the test");
        DiskService.Refresh();
    }

    public string Folder { get; }

    /// <summary>The connected disks (add with <see cref="Connect"/>, take away with <see cref="Disconnect"/>).</summary>
    public List<DiskDevice> Disks { get; } = [];

    /// <summary>Called with the disk and the place before every read; may wait, or throw what the disk would.</summary>
    public Action<string, long>? BeforeRead { get; set; }

    /// <summary>What a disk tells the SMART service (<see cref="SmartService.Start"/>); null: the values it was connected with.</summary>
    public Func<DiskDevice, HealthReport?>? ReadSmart { get; set; }

    /// <summary>How the system treats new disks in this test.</summary>
    public SafeAttachService.State SafeAttach { get; set; } = new(1, true);

    /// <summary>The disks Windows was told to hold back (true) or to let go (false).</summary>
    public List<(string Id, bool IsHeldBack)> Guarded { get; } = [];

    /// <summary>What the system would have done (open, reveal, trash, delete) with which path.</summary>
    public List<(string Action, string Path)> Actions { get; } = [];

    /// <summary>The addresses and files that would have been opened.</summary>
    public List<string> Opened { get; } = [];

    public DiskDevice Connect(string serial, byte[] data, string model = "Testplatte", DiskBus bus = DiskBus.Sata, HealthReport? health = null, string? mountPoint = null) =>
        Connect(serial, new MemorySource(data), model, bus, health, mountPoint);

    public DiskDevice Connect(string serial, IBlockSource data, string model = "Testplatte", DiskBus bus = DiskBus.Sata, HealthReport? health = null, string? mountPoint = null)
    {
        var number = Enumerable.Range(1, 100).First(candidate => Disks.All(disk => disk.Number != candidate));
        var device = new DiskDevice
        {
            Id = $@"\\.\PhysicalDrive{number}", Number = number, Model = model, Serial = serial, Size = data.Length, Bus = bus,
            SectorSize = data.SectorSize, Volumes = mountPoint is null ? [] : [new DiskVolume(mountPoint, "", "NTFS", data.Length)], Port = new DiskPort(1, number, 0, 0),
        };
        Disks.Add(device);
        _contents[device.Id] = (data, health ?? new HealthReport { PowerOnHours = 100, ReallocatedSectors = 0 }.Judge());
        DiskService.Refresh();
        return device;
    }

    public void Disconnect(DiskDevice device)
    {
        Disks.Remove(device);
        DiskService.Refresh();
    }

    public void Dispose()
    {
        try
        {
            UiTestApp.CloseWindows();
        }
        finally
        {
            Restore();
        }
    }

    private void Restore()
    {
        BeforeRead = null;
        SmartService.Reset();
        SmartService.ReadForTests = null;
        SmartAccess.ConnectForTests = () => throw new IOException("No test asks a disk directly.");
        ImagingService.StopAll(TimeSpan.FromSeconds(10));
        DiskService.Stop();
        DiskService.ListForTests = null;
        DiskService.Reset();
        DiskAccess.OpenForTests = null;
        TableService.ConnectForTests = () => throw new IOException("No test writes a partition table.");
        ImagingService.ShowSample(null);
        RescueService.Close(TimeSpan.FromSeconds(10));
        DiskImage.ExistsForTests = null;
        SafeAttachService.ReadForTests = null;
        SafeAttachService.ApplyForTests = null;
        GuardService.SetForTests = (_, _) => throw new IOException("No test changes the protection of a real disk.");
        ProcessRunner.ForTests = null;
        RescueStore.Close();
        Ui.OpenExternalForTests = null;
        FileSystemActions.ForTests = null;
        AccessPolicy.UsePolicyReaderForTests(null);
        SettingsStore.Reset();
        AppPaths.UseDirectoryForTests(TestSandbox.Outside); // never null: that is the person's folder
        AppClock.Pin(null);
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>An image file, read as the app reads it.</summary>
    private sealed class ImageFileDisk(string path) : IOpenDisk
    {
        private readonly IBlockSource _source = Core.Imaging.ImageSources.Open(path);

        public long Length => _source.Length;

        public int SectorSize => _source.SectorSize;

        public byte[] Read(long offset, int count) => _source.Read(offset, count);

        public HealthReport ReadHealth() => new();

        public void Dispose() => (_source as IDisposable)?.Dispose();
    }

    private sealed class MemoryDisk(IBlockSource data, HealthReport health, Action<long> beforeRead) : IOpenDisk
    {
        public long Length => data.Length;

        public int SectorSize => 512;

        public byte[] Read(long offset, int count)
        {
            beforeRead(offset);
            return data.Read(offset, count);
        }

        public HealthReport ReadHealth() => health;

        public void Dispose()
        {
        }
    }
}

/// <summary>Arrays as their members carry them: contents of a file server (a quarter empty, a quarter text, the rest packed) spread over the disks.</summary>
internal static class Arrays
{
    public const int DiskSize = 24 * 1024 * 1024;

    public static byte[] Content(int size, int seed)
    {
        var random = new Random(seed);
        var data = new byte[size];
        for (var position = 0; position < size;)
        {
            var length = Math.Min(size - position, random.Next(1, 65) * 16384);
            var kind = random.Next(4);
            if (kind >= 2)
            {
                random.NextBytes(data.AsSpan(position, length));
            }
            else if (kind == 1)
            {
                for (var index = position; index < position + length; index++)
                {
                    data[index] = (byte)" etaoinshrdlucmf\nwypvbgkjqxz"[random.Next(28)];
                }
            }

            position += length;
        }

        return data;
    }

    /// <summary>Left symmetric like Linux md. <paramref name="parity"/>: 0 = RAID 0, 1 = RAID 5, 2 = RAID 6.</summary>
    public static List<byte[]> Raid(int disks, int parity, int seed, int chunk = 65536, double outdated = 0, byte[]? content = null)
    {
        var dataDisks = disks - parity;
        content ??= Content(DiskSize * dataDisks, seed);
        var random = new Random(seed);
        var members = Enumerable.Range(0, disks).Select(_ => new byte[DiskSize]).ToList();
        for (var stripe = 0; stripe < DiskSize / chunk; stripe++)
        {
            var p = disks - 1 - stripe % disks;
            var q = parity == 2 ? (p + 1) % disks : p;
            for (var block = 0; block < dataDisks; block++)
            {
                var disk = parity == 0 ? block : (q + 1 + block) % disks;
                Buffer.BlockCopy(content, (stripe * dataDisks + block) * chunk, members[disk], stripe * chunk, chunk);
            }

            for (var index = 0; parity > 0 && index < chunk; index++)
            {
                byte sum = 0, weighted = 0;
                for (var block = dataDisks - 1; block >= 0; block--)
                {
                    var value = content[(stripe * dataDisks + block) * chunk + index];
                    sum ^= value;
                    weighted = (byte)((weighted << 1) ^ ((weighted & 0x80) != 0 ? 0x1D : 0) ^ value);
                }

                members[p][stripe * chunk + index] = sum;
                if (parity == 2)
                {
                    members[q][stripe * chunk + index] = weighted;
                }
            }

            if (random.NextDouble() < outdated)
            {
                random.NextBytes(members[random.Next(disks)].AsSpan(stripe * chunk, chunk));
            }
        }

        return members;
    }
}
