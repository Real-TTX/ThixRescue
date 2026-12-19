using System.Text.RegularExpressions;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>The disks of this computer, whatever the system: list them (no rights needed), open one for reading and ask its SMART values (with rights).</summary>
internal static partial class SystemDisks
{
    public static IReadOnlyList<DiskDevice> List()
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsDisks.List();
        }

        return OperatingSystem.IsMacOS() ? MacDisks.List() : [];
    }

    /// <summary>A device of the system; anything else is an image file.</summary>
    public static bool IsDeviceId(string id) => WindowsDevice().IsMatch(id) || MacDevice().IsMatch(id);

    /// <summary>Opens a disk for reading – never with the right to write.</summary>
    public static DeviceSource Open(string id)
    {
        if (!IsDeviceId(id))
        {
            throw new IOException($"{id} is no disk.");
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsDisks.Open(id);
        }

        if (OperatingSystem.IsMacOS())
        {
            return MacDisks.Open(id);
        }

        throw new PlatformNotSupportedException();
    }

    /// <summary>Opens a disk to change its partition table; only the process of <see cref="Reading.TableWriterHost"/> does so.</summary>
    public static TableDisk OpenForTable(string id)
    {
        if (!IsDeviceId(id))
        {
            throw new IOException($"{id} is no disk.");
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsDisks.OpenForTable(id);
        }

        return OperatingSystem.IsMacOS() ? MacDisks.OpenForTable(id) : throw new PlatformNotSupportedException();
    }

    public static HealthReport ReadHealth(string id)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsHealth.Read(id);
        }

        return OperatingSystem.IsMacOS() ? MacDisks.ReadHealth(id) : new HealthReport();
    }

    [GeneratedRegex(@"^\\\\\.\\PhysicalDrive\d{1,3}$", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsDevice();

    [GeneratedRegex(@"^/dev/disk\d{1,3}$")]
    private static partial Regex MacDevice();
}
