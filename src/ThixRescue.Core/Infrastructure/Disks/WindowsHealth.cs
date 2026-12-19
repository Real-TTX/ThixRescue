using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>
/// SMART under Windows through questions that need no right to write (and none at all): the failure prediction of the storage stack, whose answer carries the attribute table of a SATA disk, and the
/// health log of an NVMe disk. Most USB docks and controllers pass neither on; asking the disk behind them takes a handle that may write, and there is none of those here.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsHealth
{
    private const uint IoctlStoragePredictFailure = 0x002D1100;

    public static HealthReport Read(string id)
    {
        using var handle = WindowsNative.OpenForQuery(id);
        if (handle.IsInvalid)
        {
            return new HealthReport();
        }

        return (ReadNvme(handle) ?? ReadAta(handle) ?? new HealthReport()).Judge();
    }

    private static HealthReport? ReadAta(SafeFileHandle handle) =>
        WindowsNative.Query(handle, IoctlStoragePredictFailure, 4 + SmartReader.Size) is { Length: 4 + SmartReader.Size } answer
            ? SmartReader.ParseAta(BitConverter.ToUInt32(answer, 0) != 0, answer.AsSpan(4))
            : null;

    private static HealthReport? ReadNvme(SafeFileHandle handle)
    {
        // STORAGE_PROPERTY_QUERY { StorageDeviceProtocolSpecificProperty = 50, PropertyStandardQuery = 0 } + STORAGE_PROTOCOL_SPECIFIC_DATA
        // { ProtocolTypeNvme = 3, NVMeDataTypeLogPage = 2, log 2 (health), 0, offset 40, length 512 }
        const int header = 8;
        const int specific = 40;
        var query = new byte[header + specific + SmartReader.Size];
        BitConverter.TryWriteBytes(query.AsSpan(0), 50);
        BitConverter.TryWriteBytes(query.AsSpan(header), 3);
        BitConverter.TryWriteBytes(query.AsSpan(header + 4), 2);
        BitConverter.TryWriteBytes(query.AsSpan(header + 8), 2);
        BitConverter.TryWriteBytes(query.AsSpan(header + 16), specific);
        BitConverter.TryWriteBytes(query.AsSpan(header + 20), SmartReader.Size);
        var answer = WindowsNative.Query(handle, WindowsNative.IoctlStorageQueryProperty, query.Length, query);
        return answer is { Length: header + specific + SmartReader.Size } ? SmartReader.ParseNvme(answer.AsSpan(header + specific)) : null;
    }
}
