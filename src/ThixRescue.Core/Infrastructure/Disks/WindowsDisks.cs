using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>
/// The disks of a Windows computer: every \\.\PhysicalDriveN with what the storage stack says of it (bus, model, serial number, size) and the volumes
/// Windows mounted from it. Listing only asks (no administrator rights); <see cref="Open"/> needs them and opens for reading only.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsDisks
{
    private const string DevicePrefix = @"\\.\PhysicalDrive";

    public static bool IsDevice(string id) => id.StartsWith(DevicePrefix, StringComparison.OrdinalIgnoreCase);

    public static int NumberOf(string id) => int.Parse(id[DevicePrefix.Length..], System.Globalization.CultureInfo.InvariantCulture);

    public static List<DiskDevice> List()
    {
        var volumesByDisk = VolumesByDisk(out var systemDisks);
        var drives = new List<DiskDevice>();
        var misses = 0;
        for (var number = 0; number < 64 && misses < 12; number++)
        {
            using var handle = WindowsNative.OpenForQuery(DevicePrefix + number);
            if (handle.IsInvalid)
            {
                misses++;
                continue;
            }

            misses = 0;
            if (Describe(handle, number, volumesByDisk.GetValueOrDefault(number) ?? [], systemDisks.Contains(number)) is { } drive)
            {
                drives.Add(drive);
            }
        }

        return drives;
    }

    private static DiskDevice? Describe(SafeFileHandle handle, int number, List<DiskVolume> volumes, bool isSystem)
    {
        // STORAGE_PROPERTY_QUERY { StorageDeviceProperty, PropertyStandardQuery }
        var descriptor = WindowsNative.Query(handle, WindowsNative.IoctlStorageQueryProperty, 1024, new byte[12]);
        var geometry = WindowsNative.Query(handle, WindowsNative.IoctlDiskGetDriveGeometryEx, 256);
        if (descriptor is null || descriptor.Length < 32 || geometry is null || geometry.Length < 32)
        {
            return null; // a card reader without a card, a drive that went away
        }

        var removable = descriptor[10] != 0;
        var vendor = WindowsNative.AsciiAt(descriptor, BitConverter.ToInt32(descriptor, 12));
        var product = WindowsNative.AsciiAt(descriptor, BitConverter.ToInt32(descriptor, 16));
        var serial = SerialOf(WindowsNative.AsciiAt(descriptor, BitConverter.ToInt32(descriptor, 24)));
        var bus = BitConverter.ToInt32(descriptor, 28) switch
        {
            7 => DiskBus.Usb,
            0x0C or 0x0D => DiskBus.SdCard,
            0x0B or 3 or 2 => DiskBus.Sata,
            0x11 => DiskBus.Nvme,
            0x0A => DiskBus.Sas,
            8 => DiskBus.Raid,
            4 => DiskBus.FireWire,
            0x0E or 0x0F => DiskBus.Virtual,
            0 => DiskBus.Unknown,
            _ => DiskBus.Other,
        };

        var sectorSize = BitConverter.ToInt32(geometry, 20);
        var size = BitConverter.ToInt64(geometry, 24);
        if (size <= 0)
        {
            return null;
        }

        var model = string.Join(' ', new[] { vendor, product }.Where(part => part.Length > 0));
        var (isOffline, isReadOnly) = WindowsGuard.Read(handle);
        return new DiskDevice
        {
            Id = DevicePrefix + number,
            Number = number,
            Model = model,
            Serial = serial,
            Size = size,
            SectorSize = sectorSize is 512 or 4096 ? sectorSize : 512,
            Bus = bus,
            IsRemovable = removable,
            IsSolidState = bus == DiskBus.Nvme ? true : IsSolidState(handle),
            IsHeldBack = isOffline || isReadOnly,
            Port = WindowsGuard.PortOf(handle),
            IsSystem = isSystem,
            Volumes = volumes,
        };
    }

    /// <summary>Whether the disk has no moving parts (it says that seeking costs nothing); null: it does not tell.</summary>
    private static bool? IsSolidState(SafeFileHandle handle)
    {
        // STORAGE_PROPERTY_QUERY { StorageDeviceSeekPenaltyProperty = 7, PropertyStandardQuery } → DEVICE_SEEK_PENALTY_DESCRIPTOR { Version, Size, IncursSeekPenalty }
        var query = new byte[12];
        query[0] = 7;
        return WindowsNative.Query(handle, WindowsNative.IoctlStorageQueryProperty, 12, query) is { Length: >= 9 } answer ? answer[8] == 0 : null;
    }

    /// <summary>
    /// For <see cref="Business.GuardService"/> only, in its elevated process: makes Windows hold the disk back (offline, read-only) or lets it go. The disk is asked who it is through the very handle that
    /// changes it; not a byte is written to it.
    /// </summary>
    public static bool SetHeldBack(string id, long size, string serial, bool isHeldBack)
    {
        if (!IsDevice(id) || List().FirstOrDefault(drive => drive.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is not { IsSystem: false })
        {
            return false;
        }

        using var handle = WindowsNative.CreateFileW(id, WindowsNative.GenericRead | WindowsNative.GenericWrite, WindowsNative.FileShareRead | WindowsNative.FileShareWrite, IntPtr.Zero, WindowsNative.OpenExisting, 0, IntPtr.Zero);
        return !handle.IsInvalid && Describe(handle, NumberOf(id), [], isSystem: false) is { } found && found.Size == size && found.Serial == serial && WindowsGuard.Set(handle, isHeldBack);
    }

    /// <summary>The mounted volumes per disk number, and the disks that hold Windows, its boot volume or a page file.</summary>
    private static Dictionary<int, List<DiskVolume>> VolumesByDisk(out HashSet<int> systemDisks)
    {
        var result = new Dictionary<int, List<DiskVolume>>();
        systemDisks = [];
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var systemVolume = WindowsNative.VolumeOf(systemRoot);
        foreach (var volume in WindowsNative.Volumes())
        {
            var disks = WindowsNative.DiskNumbersOf(volume);
            if (disks.Count == 0)
            {
                continue;
            }

            var mountPoints = WindowsNative.MountPointsOf(volume);
            var root = mountPoints.FirstOrDefault() ?? volume;
            var (label, fileSystem, size) = WindowsNative.InformationOf(root);
            var holdsSystem = string.Equals(volume, systemVolume, StringComparison.OrdinalIgnoreCase)
                              || mountPoints.Any(point => File.Exists(Path.Combine(point, "pagefile.sys")) || File.Exists(Path.Combine(point, "hiberfil.sys")));
            foreach (var disk in disks)
            {
                if (holdsSystem)
                {
                    systemDisks.Add(disk);
                }

                if (!result.TryGetValue(disk, out var list))
                {
                    result[disk] = list = [];
                }

                list.Add(new DiskVolume(mountPoints.FirstOrDefault()?.TrimEnd('\\') ?? "", label, fileSystem, size));
            }
        }

        return result;
    }

    /// <summary>The disk as a source of sectors: opened without the cache and without the right to write.</summary>
    public static DeviceSource Open(string id)
    {
        var handle = WindowsNative.CreateFileW(id, WindowsNative.GenericRead, WindowsNative.FileShareRead | WindowsNative.FileShareWrite, IntPtr.Zero, WindowsNative.OpenExisting,
            WindowsNative.FileFlagNoBuffering, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new IOException($"The disk cannot be opened (error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}).");
        }

        // the length of the disk itself: the geometry rounds down to whole cylinders on old drivers, and the metadata of many RAIDs lies in the last sectors
        var geometry = WindowsNative.Query(handle, WindowsNative.IoctlDiskGetDriveGeometryEx, 256);
        var length = WindowsNative.Query(handle, WindowsNative.IoctlDiskGetLengthInfo, 8);
        if (geometry is null || geometry.Length < 32)
        {
            handle.Dispose();
            throw new IOException("The disk does not answer.");
        }

        var sectorSize = BitConverter.ToInt32(geometry, 20);
        return new DeviceSource(handle, length is { Length: 8 } ? BitConverter.ToInt64(length, 0) : BitConverter.ToInt64(geometry, 24), sectorSize is 512 or 4096 ? sectorSize : 512);
    }

    /// <summary>For the writer of partition tables (Reading/TableWriter.cs), which runs in a process of its own.</summary>
    public static TableDisk OpenForTable(string id)
    {
        var handle = WindowsNative.CreateFileW(id, WindowsNative.GenericRead | WindowsNative.GenericWrite, WindowsNative.FileShareRead | WindowsNative.FileShareWrite, IntPtr.Zero, WindowsNative.OpenExisting,
            WindowsNative.FileFlagNoBuffering | WindowsNative.FileFlagWriteThrough, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            throw new IOException($"The disk cannot be opened for writing (error {error}).", unchecked((int)0x80070000) | error);
        }

        // Windows reads the new table and shows the partitions
        return new TableDisk(Open(id), handle, finished => WindowsNative.DeviceIoControl(finished, WindowsNative.IoctlDiskUpdateProperties, null, 0, null, 0, out _, IntPtr.Zero));
    }

    /// <summary>
    /// The serial number as it is printed on the disk. Old ATA drivers hand it over as hexadecimal text with swapped pairs ("2020202057202d44…"), some end it
    /// with a dot.
    /// </summary>
    internal static string SerialOf(string raw)
    {
        var text = raw.Trim().TrimEnd('.');
        if (text.Length != 40 || !text.All(char.IsAsciiHexDigit))
        {
            return text;
        }

        var bytes = Convert.FromHexString(text);
        for (var index = 0; index + 1 < bytes.Length; index += 2)
        {
            (bytes[index], bytes[index + 1]) = (bytes[index + 1], bytes[index]);
        }

        return bytes.All(value => value is >= 0x20 and < 0x7F) ? System.Text.Encoding.ASCII.GetString(bytes).Trim() : text;
    }
}
