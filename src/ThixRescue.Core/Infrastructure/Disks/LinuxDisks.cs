// LinuxDisks 1 – a copy from MatLauncher tools/linux/LinuxDisks.cs (docs/LINUX.md); the same in every app, only the namespace differs
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>A whole disk of a Linux computer. <paramref name="IsNeeded"/>: the running system, the person's folder or this program lies on it.</summary>
internal sealed record LinuxDisk(string Id, int Number, string Model, string Serial, long Size, int SectorSize, string Bus, bool IsRemovable, bool? IsRotational, bool IsReadOnly, bool IsNeeded, string Table)
{
    public IReadOnlyList<LinuxVolume> Volumes { get; init; } = [];

    /// <summary>The port of a SATA controller, counted from 1, and which controller it is; null elsewhere.</summary>
    public (int Controller, int Port)? AtaPort { get; init; }
}

/// <summary>What lies on a disk: a partition, or a RAID, LVM or encrypted volume on top of one (<paramref name="Kind"/>: "part", "raid1", "lvm", "crypt" …).</summary>
internal sealed record LinuxVolume(string Device, string Kind, string FileSystem, string Label, long Size, IReadOnlyList<string> MountPoints, int Depth);

/// <summary>
/// The disks of Linux: listed by lsblk (no rights needed); opened, taken from the system and given back by a helper process with administrator rights (pkexec). In doubt a disk counts as needed.
/// </summary>
internal static partial class LinuxDisks
{
    private const string Columns = "NAME,TYPE,SIZE,VENDOR,MODEL,SERIAL,TRAN,RM,RO,ROTA,LOG-SEC,FSTYPE,LABEL,UUID,MOUNTPOINT,PTTYPE";
    private const int ReadOnly = 0, ReadWrite = 2, Exclusive = 0x80, Direct = 0x4000, CloseOnExec = 0x80000;
    private const uint RereadTable = 0x125F, ScsiCommand = 0x2285, NvmeAdmin = 0xC0484E41;

    /// <summary>Where a running system may keep its own things, besides "/".</summary>
    private static readonly string[] SystemFolders = ["/", "/boot", "/boot/efi", "/efi", "/usr", "/var", "/opt", "/home", "/root"];

    /// <summary>Tests: the answers of "lsblk" and "mounts" instead of those of this computer.</summary>
    internal static Func<string, string>? AnswerForTests { get; set; }

    /// <summary>The checks with a loop device; the app itself never lists one.</summary>
    internal static bool ListsLoopsForTests { get; set; }

    /// <summary>"/dev/sda", "/dev/nvme0n1", "/dev/mmcblk0": a whole disk, never a partition.</summary>
    public static bool IsDevice(string id) => WholeDisk().IsMatch(id) || (ListsLoopsForTests && LoopDevice().IsMatch(id));

    public static IReadOnlyList<LinuxDisk> List(params string[] neededFolders)
    {
        var listing = Answer("lsblk", ["--json", "--bytes", "--paths", "--output", Columns]);
        var mounts = AnswerForTests is { } answer ? answer("mounts") : File.ReadAllText("/proc/self/mounts");
        return Parse(listing, mounts, neededFolders);
    }

    /// <summary>The disks out of the answer of lsblk and the table of mounts.</summary>
    internal static IReadOnlyList<LinuxDisk> Parse(string lsblk, string mounts, params string[] neededFolders)
    {
        var table = mounts.Split('\n').Select(line => line.Split(' ')).Where(parts => parts.Length > 2).Select(parts => (Device: Plain(parts[0]), Folder: Plain(parts[1]))).ToList();
        var needed = SystemFolders.Concat(neededFolders.Where(folder => folder.Length > 0).Select(folder =>
            table.Select(mount => mount.Folder).Where(mount => mount == "/" || folder == mount || folder.StartsWith(mount + "/", StringComparison.Ordinal)).MaxBy(mount => mount.Length) ?? "/")).ToHashSet();
        using var document = JsonDocument.Parse(lsblk);
        var found = new List<(JsonElement Disk, List<LinuxVolume> Volumes, HashSet<string> Ids, bool IsNeeded)>();
        foreach (var disk in Items(document.RootElement, "blockdevices"))
        {
            var id = Text(disk, "name");
            if (!IsDevice(id) || Number(disk, "size") <= 0)
            {
                continue; // a reader without a card, a CD drive, zram …
            }

            var (volumes, ids) = (new List<LinuxVolume>(), new HashSet<string>());
            Collect(disk, 0);
            found.Add((disk, volumes, ids, volumes.Any(volume => volume.MountPoints.Any(point => point == "[SWAP]" || needed.Contains(point)))));

            void Collect(JsonElement device, int depth)
            {
                var name = Text(device, "name");
                var points = table.Where(mount => mount.Device == name).Select(mount => mount.Folder).ToList();
                if (Text(device, "mountpoint") is { Length: > 0 } point && !points.Contains(point))
                {
                    points.Insert(0, point);
                }

                if (depth > 0 || points.Count > 0 || Text(device, "fstype").Length > 0)
                {
                    volumes.Add(new LinuxVolume(name, Text(device, "type"), Text(device, "fstype"), Text(device, "label"), Number(device, "size"), points, depth));
                }

                if (Text(device, "uuid") is { Length: > 0 } uuid)
                {
                    ids.Add(uuid);
                }

                foreach (var child in Items(device, "children"))
                {
                    Collect(child, depth + 1);
                }
            }
        }

        // a file system over several disks (btrfs) is mounted from one of them only: the others have the same id
        var neededIds = found.Where(disk => disk.IsNeeded).SelectMany(disk => disk.Ids).ToHashSet();
        var knowsRoot = found.Any(disk => disk.Volumes.Any(volume => volume.MountPoints.Contains("/")));
        var controllers = new List<string>();
        return [.. found.OrderBy(disk => Text(disk.Disk, "name").Length).ThenBy(disk => Text(disk.Disk, "name"), StringComparer.Ordinal).Select((disk, index) =>
        {
            var id = Text(disk.Disk, "name");
            var bus = BusOf(id, Text(disk.Disk, "tran"));
            var isRemovable = bus == "sd" || (Flag(disk.Disk, "rm") == true && bus is "usb" or "");
            var (vendor, model) = (Text(disk.Disk, "vendor"), Text(disk.Disk, "model"));
            return new LinuxDisk(id, index, vendor is "" or "ATA" || model.StartsWith(vendor, StringComparison.OrdinalIgnoreCase) ? model : $"{vendor} {model}".Trim(), Text(disk.Disk, "serial"),
                Number(disk.Disk, "size"), Number(disk.Disk, "log-sec") is 4096 ? 4096 : 512, bus, isRemovable, bus is "usb" or "sd" or "virtual" ? null : Flag(disk.Disk, "rota"), Flag(disk.Disk, "ro") == true,
                disk.IsNeeded || disk.Ids.Overlaps(neededIds) || (!knowsRoot && bus is not ("usb" or "sd")), Text(disk.Disk, "pttype"))
            {
                Volumes = disk.Volumes,
                AtaPort = bus == "sata" ? PortOf(id, controllers) : null,
            };
        })];
    }

    /// <summary>
    /// Opens a disk (rights needed). Everything goes past the cache of the system: memory, position and length have to be whole sectors. <paramref name="isExclusive"/>: only when nothing else uses the
    /// disk – no mounted volume, no RAID, no other program that asked for the same.
    /// </summary>
    public static SafeFileHandle Open(string id, bool write, bool isExclusive)
    {
        if (!IsDevice(id))
        {
            throw new IOException($"{id} is no disk.");
        }

        var number = OpenFile(id, (write ? ReadWrite : ReadOnly) | (isExclusive ? Exclusive : 0) | Direct | CloseOnExec);
        return number >= 0 ? new SafeFileHandle(number, ownsHandle: true) : throw Failure($"{id} cannot be opened");
    }

    /// <summary>
    /// Takes a disk from the system: its volumes are unmounted, and a RAID, LVM or encrypted volume that Linux put together from it by itself is taken apart again (nothing is written for that). Never
    /// done with a disk that is needed. What stays in use shows when the disk is opened exclusively.
    /// </summary>
    public static void TakeApart(string id)
    {
        var disk = List().FirstOrDefault(candidate => candidate.Id == id) ?? throw new IOException($"{id} is no longer there.");
        if (disk.IsNeeded)
        {
            throw new IOException($"{id} is needed by the system.");
        }

        foreach (var volume in disk.Volumes.OrderByDescending(volume => volume.Depth))
        {
            foreach (var folder in volume.MountPoints.OrderByDescending(folder => folder.Length))
            {
                Run("umount", folder);
            }

            if (volume.Kind.StartsWith("raid", StringComparison.Ordinal) || volume.Kind == "linear")
            {
                Run("mdadm", "--stop", volume.Device);
            }
            else if (volume.Kind is "lvm" or "crypt" or "dm" or "mpath")
            {
                Run("dmsetup", "remove", volume.Device);
            }
        }
    }

    /// <summary>The system reads the partition table again.</summary>
    public static bool Reread(SafeFileHandle handle) => ioctl(handle, RereadTable, IntPtr.Zero) == 0;

    /// <summary>Unmounts what lies on the disk and turns a USB disk off, so that it can be pulled out (udisks; the person needs no rights for a disk that was plugged in). Null: it worked.</summary>
    public static string? Eject(LinuxDisk disk)
    {
        foreach (var volume in disk.Volumes.Where(volume => volume.MountPoints.Count > 0))
        {
            if (Run("udisksctl", "unmount", "--no-user-interaction", "--block-device", volume.Device) is { } problem)
            {
                return problem;
            }
        }

        return disk.Bus == "usb" ? Run("udisksctl", "power-off", "--no-user-interaction", "--block-device", disk.Id) : null;
    }

    /// <summary>
    /// This program once more with administrator rights: the desktop asks for the password (polkit). It ends with 126 when the person says no. Win32Exception 1223 when there is nothing that could ask.
    /// </summary>
    public static Process StartAsRoot(params string[] arguments)
    {
        var program = Environment.ProcessPath ?? throw new InvalidOperationException("The program path is unknown.");
        var start = new ProcessStartInfo("pkexec") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(program);
        if (Path.GetFileName(program) == "dotnet")
        {
            start.ArgumentList.Add(System.Reflection.Assembly.GetEntryAssembly()!.Location); // a development run
        }

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            return StartAndStay(start);
        }
        catch (Win32Exception exception)
        {
            throw new Win32Exception(1223, $"pkexec is missing: {exception.Message}");
        }
    }

    /// <summary>
    /// Until the password is there, pkexec ends together with the thread that started it (PR_SET_PDEATHSIG), and a thread of the pool ends after 20 idle seconds: this one stays as long as the program.
    /// </summary>
    internal static Process StartAndStay(ProcessStartInfo start)
    {
        var started = new TaskCompletionSource<Process>();
        new Thread(() =>
        {
            int id;
            try
            {
                var process = Process.Start(start)!;
                id = process.Id;
                started.SetResult(process);
            }
            catch (Exception exception)
            {
                started.SetException(exception);
                return;
            }

            try
            {
                using var same = Process.GetProcessById(id); // the caller may have thrown its own object away
                same.WaitForExit();
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // it has ended already
            }
        }) { IsBackground = true, Name = start.FileName }.Start();
        return started.Task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// A SCSI command that only reads (SG_IO). Null: it did not get through; the answer is empty when the disk refused it. <paramref name="isStuck"/>: no answer in all its time.
    /// </summary>
    public static unsafe byte[]? Send(SafeFileHandle handle, byte[] command, int length, TimeSpan timeout, out byte[] sense, out bool isStuck)
    {
        var (data, told) = (new byte[length], new byte[32]);
        var header = stackalloc byte[88]; // sg_io_hdr of 64 bit
        new Span<byte>(header, 88).Clear();
        fixed (byte* commandAt = command, dataAt = data, senseAt = told)
        {
            *(int*)header = 'S';
            *(int*)(header + 4) = length > 0 ? -3 : -1; // from the disk, or no data
            header[8] = (byte)command.Length;
            header[9] = (byte)told.Length;
            *(uint*)(header + 12) = (uint)length;
            *(byte**)(header + 16) = dataAt;
            *(byte**)(header + 24) = commandAt;
            *(byte**)(header + 32) = senseAt;
            *(uint*)(header + 40) = (uint)timeout.TotalMilliseconds;
            var watch = Stopwatch.StartNew();
            var isSent = ioctl(handle, ScsiCommand, (IntPtr)header) == 0;
            isStuck = *(ushort*)(header + 68) == 3 || (!isSent && watch.Elapsed > timeout - TimeSpan.FromSeconds(2)); // DID_TIME_OUT
            sense = told[..Math.Min(told.Length, (int)header[67])];
            if (!isSent || *(ushort*)(header + 68) != 0)
            {
                return null;
            }

            return header[64] == 0 ? data[..Math.Clamp(length - *(int*)(header + 72), 0, length)] : [];
        }
    }

    /// <summary>The health log of an NVMe disk (512 bytes); null when it is none.</summary>
    public static unsafe byte[]? ReadNvmeLog(SafeFileHandle handle)
    {
        var log = new byte[512];
        var command = stackalloc byte[72]; // nvme_admin_cmd
        new Span<byte>(command, 72).Clear();
        fixed (byte* logAt = log)
        {
            command[0] = 0x02; // Get Log Page
            *(uint*)(command + 4) = uint.MaxValue; // all of the disk
            *(byte**)(command + 24) = logAt;
            *(uint*)(command + 36) = (uint)log.Length;
            *(uint*)(command + 40) = (uint)(log.Length / 4 - 1) << 16 | 0x02; // health
            *(uint*)(command + 64) = 10_000;
            return ioctl(handle, NvmeAdmin, (IntPtr)command) == 0 ? log : null;
        }
    }

    private static string BusOf(string id, string transport) => id[5..] switch
    {
        ['n', 'v', 'm', 'e', ..] => "nvme",
        ['v' or 'x', ..] or ['l', 'o', ..] => "virtual",
        ['m', 'm', 'c', ..] => ReadText($"/sys/block/{id[5..]}/device/type") == "SD" ? "sd" : "mmc",
        _ => transport is "ata" ? "sata" : transport,
    };

    private static (int, int)? PortOf(string id, List<string> controllers)
    {
        // /sys/block/sda → ../devices/pci0000:00/0000:00:17.0/ata3/host2/…
        if (AnswerForTests is not null || new DirectoryInfo($"/sys/block/{id[5..]}").LinkTarget is not { } place || AtaPlace().Match(place) is not { Success: true } match
            || !int.TryParse(ReadText($"/sys/class/ata_port/{match.Groups[2].Value}/port_no"), out var port))
        {
            return null;
        }

        var controller = controllers.IndexOf(match.Groups[1].Value);
        if (controller < 0)
        {
            controllers.Add(match.Groups[1].Value);
            controller = controllers.Count - 1;
        }

        return (controller, port);
    }

    private static string ReadText(string file)
    {
        try
        {
            return File.ReadAllText(file).Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>"/media/anna/My\040Stick" → "/media/anna/My Stick".</summary>
    private static string Plain(string text) => Octal().Replace(text, match => ((char)Convert.ToInt32(match.Groups[1].Value, 8)).ToString());

    private static IEnumerable<JsonElement> Items(JsonElement element, string name) => element.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ValueKind switch { JsonValueKind.String => value.GetString()!.Trim(), JsonValueKind.Number => value.GetRawText(), _ => "" } : "";

    // before version 2.33 lsblk writes every number and every yes or no as a text
    private static long Number(JsonElement element, string name) => long.TryParse(Text(element, name), out var number) ? number : 0;

    private static bool? Flag(JsonElement element, string name) => !element.TryGetProperty(name, out var value) ? null
        : value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.String => value.GetString() == "1", _ => null };

    private static string Answer(string program, string[] arguments)
    {
        if (AnswerForTests is { } answer)
        {
            return answer(program);
        }

        using var process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, RedirectStandardOutput = true })!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : throw new IOException($"{program} ended with {process.ExitCode}.");
    }

    /// <summary>Null when it worked, else what the program said.</summary>
    internal static string? Run(string program, params string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? null : $"{program}: {(error.Trim() is { Length: > 0 } text ? text : output.Result.Trim())}";
        }
        catch (Win32Exception exception)
        {
            return $"{program}: {exception.Message}";
        }
    }

    private static IOException Failure(string what)
    {
        var error = Marshal.GetLastPInvokeError();
        return new IOException($"{what}: {Marshal.GetPInvokeErrorMessage(error)}", error);
    }

    [GeneratedRegex(@"^/dev/((sd|vd|hd|xvd)[a-z]{1,3}|nvme\d{1,3}n\d{1,3}|mmcblk\d{1,3})$")]
    private static partial Regex WholeDisk();

    [GeneratedRegex(@"^/dev/loop\d{1,3}$")]
    private static partial Regex LoopDevice();

    [GeneratedRegex(@"/([^/]+)/(ata\d+)/")]
    private static partial Regex AtaPlace();

    [GeneratedRegex(@"\\([0-7]{3})")]
    private static partial Regex Octal();

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenFile([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(SafeFileHandle handle, nuint request, IntPtr argument);
}
