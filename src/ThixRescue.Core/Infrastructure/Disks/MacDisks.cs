using System.Text.RegularExpressions;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>
/// The disks of a Mac, from diskutil ("list -plist physical" for the whole disks and their partitions, "info -plist diskN" for bus, model, block size and the
/// SMART status) and ioreg (the serial numbers). Opening the raw device needs administrator rights; it is opened for reading only.
/// </summary>
internal static partial class MacDisks
{
    private const string DevicePrefix = "/dev/disk";

    /// <summary>Tests and the demo run answer diskutil themselves (arguments → plist).</summary>
    internal static Func<string[], string?>? DiskutilForTests { get; set; }

    public static bool IsDevice(string id) => id.StartsWith(DevicePrefix, StringComparison.Ordinal) && WholeDisk().IsMatch(id);

    public static int NumberOf(string id) => int.Parse(id[DevicePrefix.Length..], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>"/dev/disk4" → "/dev/rdisk4": the raw device, much faster for whole-disk copies.</summary>
    public static string RawDeviceOf(string id) => "/dev/rdisk" + NumberOf(id);

    public static List<DiskDevice> List()
    {
        var listing = Diskutil("list", "-plist", "physical");
        if (listing is null)
        {
            return [];
        }

        var serials = Serials();
        var drives = new List<DiskDevice>();
        foreach (var disk in Plist.ParseDictionary(listing).Items("AllDisksAndPartitions"))
        {
            var identifier = disk.Text("DeviceIdentifier");
            if (!WholeDisk().IsMatch(DevicePrefix + identifier[4..]) || Diskutil("info", "-plist", identifier) is not { } infoText)
            {
                continue;
            }

            var info = Plist.ParseDictionary(infoText);
            var volumes = disk.Items("Partitions")
                .Select(partition => new DiskVolume(partition.Text("MountPoint"), partition.Text("VolumeName"), ContentName(partition.Text("Content")), partition.Number("Size")))
                .ToList();
            if (disk.Text("MountPoint").Length > 0)
            {
                volumes.Insert(0, new DiskVolume(disk.Text("MountPoint"), disk.Text("VolumeName"), ContentName(disk.Text("Content")), disk.Number("Size")));
            }

            var internalDisk = info.Flag("Internal") || info.Flag("OSInternalMedia");
            var removable = info.Flag("RemovableMedia") || info.Flag("Removable") || info.Text("RemovableMediaOrExternalDevice") == "Removable";
            var bus = info.Text("BusProtocol") switch
            {
                "USB" => DiskBus.Usb,
                "Secure Digital" or "SD" => DiskBus.SdCard,
                "SATA" => DiskBus.Sata,
                "PCI-Express" or "PCI" or "Apple Fabric" => DiskBus.Nvme,
                "Thunderbolt" => DiskBus.Thunderbolt,
                "FireWire" => DiskBus.FireWire,
                "SAS" => DiskBus.Sas,
                "Disk Image" or "Virtual Interface" => DiskBus.Virtual,
                "" => DiskBus.Unknown,
                _ => DiskBus.Other,
            };
            var size = info.Number("TotalSize") > 0 ? info.Number("TotalSize") : info.Number("Size");
            drives.Add(new DiskDevice
            {
                Id = DevicePrefix + identifier[4..],
                Number = NumberOf(DevicePrefix + identifier[4..]),
                Model = info.Text("MediaName").Length > 0 ? info.Text("MediaName") : info.Text("IORegistryEntryName"),
                Serial = serials.GetValueOrDefault(identifier, ""),
                Size = size > 0 ? size : disk.Number("Size"),
                SectorSize = info.Number("DeviceBlockSize") is 512 or 4096 ? (int)info.Number("DeviceBlockSize") : 512,
                Bus = bus,
                IsRemovable = removable && !internalDisk,
                IsSystem = (internalDisk && bus == DiskBus.Nvme) || volumes.Any(volume => volume.MountPoint == "/"),
                Volumes = volumes,
            });
        }

        return drives;
    }

    /// <summary>The raw device (/dev/rdiskN) as a source of sectors, opened without the right to write.</summary>
    public static DeviceSource Open(string id)
    {
        var info = Diskutil("info", "-plist", id[5..]) is { } text ? Plist.ParseDictionary(text) : throw new IOException("The disk is no longer there.");
        var length = info.Number("TotalSize") > 0 ? info.Number("TotalSize") : info.Number("Size");
        var sectorSize = info.Number("DeviceBlockSize") is 512 or 4096 ? (int)info.Number("DeviceBlockSize") : 512;
        return new DeviceSource(File.OpenHandle(RawDeviceOf(id), FileMode.Open, FileAccess.Read, FileShare.ReadWrite), length, sectorSize);
    }

    /// <summary>For the writer of partition tables (Reading/TableWriter.cs). macOS lets nobody write to a disk with mounted volumes, and reads the table anew when it is closed.</summary>
    public static TableDisk OpenForTable(string id)
    {
        Diskutil("unmountDisk", id);
        return new TableDisk(Open(id), File.OpenHandle(RawDeviceOf(id), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite), _ => { });
    }

    /// <summary>macOS only tells the verdict of the disk ("Verified", "Failing", "Not Supported"), not its values.</summary>
    public static HealthReport ReadHealth(string id)
    {
        var status = Diskutil("info", "-plist", id[5..]) is { } text ? Plist.ParseDictionary(text).Text("SMARTStatus") : "";
        return status switch
        {
            "Verified" => new HealthReport { Source = SmartSource.System, Verdict = DiskHealth.Good },
            "Failing" or "About to Fail" => new HealthReport { Source = SmartSource.System, Verdict = DiskHealth.Bad, PredictsFailure = true },
            _ => new HealthReport(),
        };
    }

    /// <summary>
    /// The serial number per disk ("disk4"): ioreg lists every storage device with its characteristics, and somewhere below it the whole disk with its BSD
    /// name.
    /// </summary>
    private static Dictionary<string, string> Serials()
    {
        var serials = new Dictionary<string, string>();
        string? listing;
        if (DiskutilForTests is { } answer)
        {
            listing = answer(["ioreg"]);
        }
        else
        {
            var result = ProcessRunner.Run("/usr/sbin/ioreg", ["-a", "-r", "-l", "-w", "0", "-c", "IOBlockStorageDevice"], TimeSpan.FromSeconds(20));
            listing = result.ExitCode == 0 ? result.Output : null;
        }

        if (string.IsNullOrWhiteSpace(listing))
        {
            return serials;
        }

        foreach (var device in Plist.ParseArray(listing))
        {
            var serial = device.Child("Device Characteristics")?.Text("Serial Number").Trim() ?? "";
            if (serial.Length > 0 && WholeDiskBelow(device) is { } name)
            {
                serials[name] = serial;
            }
        }

        return serials;
    }

    private static string? WholeDiskBelow(Dictionary<string, object?> device)
    {
        if (device.Flag("Whole") && device.Text("BSD Name") is { Length: > 0 } name)
        {
            return name;
        }

        return device.Items("IORegistryEntryChildren").Select(WholeDiskBelow).FirstOrDefault(found => found is not null);
    }

    private static string? Diskutil(params string[] arguments)
    {
        if (DiskutilForTests is { } answer)
        {
            return answer(arguments);
        }

        var result = ProcessRunner.Run("/usr/sbin/diskutil", arguments, TimeSpan.FromSeconds(20));
        return result.ExitCode == 0 ? result.Output : null;
    }

    /// <summary>"Windows_FAT_32" → "FAT32", "Linux" → "Linux".</summary>
    private static string ContentName(string content) => content switch
    {
        "DOS_FAT_32" or "Windows_FAT_32" or "Microsoft Basic Data" => "FAT32",
        "Windows_NTFS" => "NTFS",
        "Apple_APFS" => "APFS",
        "Apple_HFS" => "HFS+",
        "EFI" => "EFI",
        _ => content,
    };

    [GeneratedRegex(@"^/dev/disk\d+$")]
    private static partial Regex WholeDisk();
}
