using System.Buffers.Binary;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>
/// SMART under Windows through questions that need no right to write: the failure prediction of the storage stack (its answer carries the attribute table of
/// an ATA disk) and the health log of an NVMe disk. Most USB docks pass neither on; then the disk stays "unknown".
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsHealth
{
    private const uint IoctlStoragePredictFailure = 0x002D1100;
    private const int AttributeCount = 30;
    private const int AttributeSize = 12;

    public static HealthReport Read(string id)
    {
        using var handle = WindowsNative.OpenForQuery(id);
        if (handle.IsInvalid)
        {
            return new HealthReport();
        }

        return (ReadNvme(handle) ?? ReadAta(handle) ?? new HealthReport()).Judge();
    }

    /// <summary>The attribute table of an ATA disk (SMART READ DATA): 30 entries of 12 bytes from offset 2, the raw value from byte 5.</summary>
    internal static HealthReport? ParseAta(bool predictsFailure, ReadOnlySpan<byte> table)
    {
        var values = new Dictionary<byte, long>();
        for (var index = 0; index < AttributeCount && 2 + (index + 1) * AttributeSize <= table.Length; index++)
        {
            var entry = table.Slice(2 + index * AttributeSize, AttributeSize);
            if (entry[0] != 0)
            {
                values[entry[0]] = BinaryPrimitives.ReadUInt32LittleEndian(entry[5..]) | ((long)BinaryPrimitives.ReadUInt16LittleEndian(entry[9..]) << 32);
            }
        }

        if (values.Count == 0)
        {
            return predictsFailure ? new HealthReport { PredictsFailure = true } : null;
        }

        long? Value(byte attribute) => values.TryGetValue(attribute, out var value) ? value : null;

        // some makers keep more than the counter in the raw value (minimum and maximum temperature, minutes): only the low part counts
        var temperature = (int?)((Value(194) ?? Value(190)) & 0xFF);
        return new HealthReport
        {
            PredictsFailure = predictsFailure,
            PowerOnHours = Value(9) & 0xFFFFFF,
            Temperature = temperature is > 0 and < 120 ? temperature : null,
            ReallocatedSectors = Value(5) & 0xFFFFFFFF,
            PendingSectors = Value(197) & 0xFFFFFFFF,
            UncorrectableSectors = Value(198) & 0xFFFFFFFF,
        };
    }

    /// <summary>The SMART / health log page of NVMe (512 bytes).</summary>
    internal static HealthReport ParseNvme(ReadOnlySpan<byte> log)
    {
        var kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log[1..]);
        var mediaErrors = BinaryPrimitives.ReadInt64LittleEndian(log[160..]);
        return new HealthReport
        {
            PredictsFailure = (log[0] & 0b0001_1101) != 0, // spare used up, unreliable, read only, backup failed – not the temperature
            Temperature = kelvin > 273 ? kelvin - 273 : null,
            WearPercent = log[5],
            PowerOnHours = BinaryPrimitives.ReadInt64LittleEndian(log[128..]),
            UncorrectableSectors = Math.Max(0, mediaErrors),
        };
    }

    private static HealthReport? ReadAta(SafeFileHandle handle) =>
        WindowsNative.Query(handle, IoctlStoragePredictFailure, 516) is { Length: 516 } answer
            ? ParseAta(BitConverter.ToUInt32(answer, 0) != 0, answer.AsSpan(4))
            : null;

    private static HealthReport? ReadNvme(SafeFileHandle handle)
    {
        // STORAGE_PROPERTY_QUERY { StorageDeviceProtocolSpecificProperty = 50, PropertyStandardQuery = 0 } + STORAGE_PROTOCOL_SPECIFIC_DATA
        // { ProtocolTypeNvme = 3, NVMeDataTypeLogPage = 2, log 2 (health), 0, offset 40, length 512 }
        const int header = 8;
        const int specific = 40;
        const int log = 512;
        var query = new byte[header + specific + log];
        BitConverter.TryWriteBytes(query.AsSpan(0), 50);
        BitConverter.TryWriteBytes(query.AsSpan(header), 3);
        BitConverter.TryWriteBytes(query.AsSpan(header + 4), 2);
        BitConverter.TryWriteBytes(query.AsSpan(header + 8), 2);
        BitConverter.TryWriteBytes(query.AsSpan(header + 16), specific);
        BitConverter.TryWriteBytes(query.AsSpan(header + 20), log);
        var answer = WindowsNative.Query(handle, WindowsNative.IoctlStorageQueryProperty, query.Length, query);
        return answer is { Length: header + specific + log } && answer.AsSpan(header + specific).IndexOfAnyExcept((byte)0) >= 0
            ? ParseNvme(answer.AsSpan(header + specific, log))
            : null;
    }
}
