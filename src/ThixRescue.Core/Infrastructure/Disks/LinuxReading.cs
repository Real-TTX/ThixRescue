using Microsoft.Win32.SafeHandles;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>The disks of Linux (<see cref="LinuxDisks"/>) as ThixRescue knows disks: listed, opened for reading, and – only for the writer of partition tables – opened for that.</summary>
internal static class LinuxReading
{
    public static List<DiskDevice> List() =>
        [.. LinuxDisks.List().Select(disk => new DiskDevice
        {
            Id = disk.Id,
            Number = disk.Number,
            Model = disk.Model,
            Serial = disk.Serial,
            Size = disk.Size,
            SectorSize = disk.SectorSize,
            Bus = disk.Bus switch
            {
                "usb" => DiskBus.Usb,
                "sd" => DiskBus.SdCard,
                "sata" => DiskBus.Sata,
                "nvme" => DiskBus.Nvme,
                "sas" => DiskBus.Sas,
                "virtual" => DiskBus.Virtual,
                "" => DiskBus.Unknown,
                _ => DiskBus.Other,
            },
            IsRemovable = disk.IsRemovable,
            IsSolidState = !disk.IsRotational,
            IsSystem = disk.IsNeeded,
            Port = disk.AtaPort is { } place ? new DiskPort(place.Controller, place.Port, 0, 0) : null,
            Volumes = [.. disk.Volumes.Select(volume => new DiskVolume(string.Join(", ", volume.MountPoints), volume.Label, volume.FileSystem, volume.Size))],
        })];

    /// <summary>Opened without the right to write, and past the cache of Linux: a place that cannot be read shows at once and alone.</summary>
    public static DeviceSource Open(string id)
    {
        var disk = LinuxDisks.List().FirstOrDefault(candidate => candidate.Id == id) ?? throw new IOException("The disk is no longer there.");
        return new DeviceSource(LinuxDisks.Open(id, write: false, isExclusive: false), disk.Size, disk.SectorSize);
    }

    /// <summary>For the writer of partition tables (Reading/TableWriter.cs): only when nothing else uses the disk. Linux reads the new table afterwards.</summary>
    public static TableDisk OpenForTable(string id)
    {
        LinuxDisks.TakeApart(id);
        return new TableDisk(Open(id), LinuxDisks.Open(id, write: true, isExclusive: true), handle => LinuxDisks.Reread(handle));
    }

    /// <summary>The health log of an NVMe disk; Linux shows it only with rights. The other disks are asked by the process of <see cref="Reading.SmartHost"/>.</summary>
    public static HealthReport ReadHealth(string id)
    {
        try
        {
            using var handle = LinuxDisks.Open(id, write: false, isExclusive: false);
            return (LinuxDisks.ReadNvmeLog(handle) is { } log ? SmartReader.ParseNvme(log)?.Judge() : null) ?? new HealthReport();
        }
        catch (IOException)
        {
            return new HealthReport();
        }
    }
}

/// <summary>Asks a disk directly under Linux: there is only <see cref="SmartCommand"/> to send, and Linux translates it for a SATA disk. The handle may not even write.</summary>
internal sealed class LinuxSmartPort : ISmartPort, IDisposable
{
    private readonly SafeFileHandle _handle;

    private LinuxSmartPort(SafeFileHandle handle) => _handle = handle;

    public bool IsStuck { get; private set; }

    public static LinuxSmartPort? Open(string id)
    {
        try
        {
            return new LinuxSmartPort(LinuxDisks.Open(id, write: false, isExclusive: false));
        }
        catch (IOException)
        {
            return null;
        }
    }

    public byte[]? ReadAta(SmartTable table) => null; // packed into a SCSI command it is the same question

    public byte[]? ReadScsi(SmartCommand command)
    {
        var answer = LinuxDisks.Send(_handle, command.Bytes.ToArray(), command.Answer, TimeSpan.FromSeconds(15), out _, out var isStuck);
        IsStuck |= isStuck;
        return answer is { Length: > 0 } ? answer : null;
    }

    public void Dispose() => _handle.Dispose();
}
