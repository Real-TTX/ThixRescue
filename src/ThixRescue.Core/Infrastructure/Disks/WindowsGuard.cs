using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>
/// How Windows holds a disk back: "offline" and "read-only" of its Disk Management. Windows keeps both for a disk in its own registry, never on the disk. They come from the SAN policy – "Sicher
/// anschließen" of ThixRescue sets it, Windows Server has it for SAS disks from the start – and stay with a disk until somebody takes them away. Also the address a controller gives a disk.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsGuard
{
    private const uint IoctlDiskGetDiskAttributes = 0x000700F0;
    private const uint IoctlDiskSetDiskAttributes = 0x0007C0F4;
    private const uint IoctlScsiGetAddress = 0x00041018;
    private const ulong Offline = 1;
    private const ulong ReadOnly = 2;

    /// <summary>Asks Windows, not the disk (no rights needed).</summary>
    public static (bool IsOffline, bool IsReadOnly) Read(SafeFileHandle handle)
    {
        // GET_DISK_ATTRIBUTES { Version, Reserved, Attributes : 8 }
        var attributes = WindowsNative.Query(handle, IoctlDiskGetDiskAttributes, 16) is { Length: 16 } answer ? BitConverter.ToUInt64(answer, 8) : 0;
        return ((attributes & Offline) != 0, (attributes & ReadOnly) != 0);
    }

    /// <summary>Takes both away, or sets both; Windows keeps it over a restart. The handle must be allowed to write.</summary>
    public static bool Set(SafeFileHandle handle, bool isHeldBack)
    {
        // SET_DISK_ATTRIBUTES { Version, Persist, Reserved : 3, Attributes : 8, AttributesMask : 8, Reserved : 16 }
        const int size = 40;
        var request = new byte[size];
        BitConverter.TryWriteBytes(request.AsSpan(0), size);
        request[4] = 1;
        BitConverter.TryWriteBytes(request.AsSpan(8), isHeldBack ? Offline | ReadOnly : 0);
        BitConverter.TryWriteBytes(request.AsSpan(16), Offline | ReadOnly);
        if (!WindowsNative.DeviceIoControl(handle, IoctlDiskSetDiskAttributes, request, size, null, 0, out _, IntPtr.Zero))
        {
            return false;
        }

        // the partition manager looks at the disk again: its volumes come or go
        WindowsNative.DeviceIoControl(handle, WindowsNative.IoctlDiskUpdateProperties, null, 0, null, 0, out _, IntPtr.Zero);
        return Read(handle) is var (isOffline, isReadOnly) && isOffline == isHeldBack && isReadOnly == isHeldBack;
    }

    /// <summary>Where the disk hangs, as its controller counts; null: the driver does not tell.</summary>
    public static DiskPort? PortOf(SafeFileHandle handle) =>
        // SCSI_ADDRESS { Length, PortNumber, PathId, TargetId, Lun }
        WindowsNative.Query(handle, IoctlScsiGetAddress, 8) is { Length: 8 } answer ? new DiskPort(answer[4], answer[5], answer[6], answer[7]) : null;
}
