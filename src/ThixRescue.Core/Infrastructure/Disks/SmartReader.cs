using System.Buffers.Binary;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>
/// What the SMART answers of a disk mean (how to ask for them: <see cref="WindowsHealth"/>). What a disk says is not trusted: every length is checked, and nonsense means "unknown".
/// </summary>
internal static class SmartReader
{
    /// <summary>The table of a SATA disk and the log of an NVMe disk have this size.</summary>
    public const int Size = 512;

    private const int AttributeCount = 30;
    private const int AttributeSize = 12;

    /// <summary>
    /// The attribute table of a SATA disk (SMART READ DATA): 30 entries of 12 bytes from offset 2 – number, flags, mark now, worst mark, raw value in 6 bytes. Null: the disk tells nothing.
    /// </summary>
    public static HealthReport? ParseAta(bool predictsFailure, ReadOnlySpan<byte> table)
    {
        var values = new List<SmartValue>();
        for (var offset = 2; offset + AttributeSize <= Math.Min(table.Length, 2 + AttributeCount * AttributeSize); offset += AttributeSize)
        {
            var entry = table.Slice(offset, AttributeSize);
            var id = entry[0];
            if (id != 0 && values.TrueForAll(value => value.Id != id))
            {
                var raw = BinaryPrimitives.ReadUInt32LittleEndian(entry[5..]) | ((long)BinaryPrimitives.ReadUInt16LittleEndian(entry[9..]) << 32);
                values.Add(new SmartValue(id, raw, entry[3], entry[4]));
            }
        }

        if (values.Count == 0)
        {
            return predictsFailure ? new HealthReport { PredictsFailure = true } : null;
        }

        long? Raw(int id) => values.Find(value => value.Id == id)?.Raw;

        // some makers keep more than the counter in the raw value (minimum and maximum temperature, minutes): only the low part counts
        var temperature = (int?)((Raw(SmartId.Temperature) ?? Raw(SmartId.AirflowTemperature)) & 0xFF);
        return new HealthReport
        {
            Source = SmartSource.Ata,
            Values = values,
            PredictsFailure = predictsFailure,
            PowerOnHours = Raw(SmartId.PowerOnHours) & 0xFFFFFF,
            Temperature = temperature is > 0 and < 120 ? temperature : null,
            ReallocatedSectors = Raw(SmartId.Reallocated) & 0xFFFFFFFF,
            PendingSectors = Raw(SmartId.Pending) & 0xFFFFFFFF,
            UncorrectableSectors = Raw(SmartId.Uncorrectable) & 0xFFFFFFFF,
        };
    }

    /// <summary>The SMART / health log page of an NVMe disk (NVM Express base specification, log 02h). Its counters have 16 bytes; nobody needs more than 8. Null: the log is empty.</summary>
    public static HealthReport? ParseNvme(ReadOnlySpan<byte> log)
    {
        if (log.Length < Size || log[..Size].IndexOfAnyExcept((byte)0) < 0)
        {
            return null;
        }

        const long unit = 512_000; // data is counted in thousands of 512 bytes
        var kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log[1..]);
        int? temperature = kelvin is > 273 and < 423 ? kelvin - 273 : null;
        var values = new List<SmartValue> { new(SmartId.NvmeWarning, log[0]) };
        if (temperature is { } degrees)
        {
            values.Add(new SmartValue(SmartId.NvmeTemperature, degrees));
        }

        values.Add(new SmartValue(SmartId.NvmeSpare, log[3], log[3], null, log[4]));
        values.Add(new SmartValue(SmartId.NvmeSpareLimit, log[4]));
        values.Add(new SmartValue(SmartId.NvmeUsed, log[5]));
        values.Add(new SmartValue(SmartId.NvmeRead, Times(Counter(log, 32), unit)));
        values.Add(new SmartValue(SmartId.NvmeWritten, Times(Counter(log, 48), unit)));
        (int Id, int Offset)[] counters =
        [
            (SmartId.NvmeReadCommands, 64), (SmartId.NvmeWriteCommands, 80), (SmartId.NvmeBusyMinutes, 96), (SmartId.NvmePowerCycles, 112), (SmartId.NvmePowerOnHours, 128),
            (SmartId.NvmeUnsafeShutdowns, 144), (SmartId.NvmeMediaErrors, 160), (SmartId.NvmeErrorEntries, 176),
        ];
        foreach (var (id, offset) in counters)
        {
            values.Add(new SmartValue(id, Counter(log, offset)));
        }

        return new HealthReport
        {
            Source = SmartSource.Nvme,
            Values = values,
            // the temperature is no failure; the spare is also compared here, some SSDs forget the warning
            PredictsFailure = (log[0] & HealthReport.FailureWarnings) != 0 || log[3] < log[4],
            Temperature = temperature,
            WearPercent = log[5],
            PowerOnHours = Counter(log, 128),
            UncorrectableSectors = Counter(log, 160),
        };
    }

    private static long Counter(ReadOnlySpan<byte> log, int offset) => Math.Max(0, BinaryPrimitives.ReadInt64LittleEndian(log[offset..]));

    private static long Times(long count, long unit) => count > long.MaxValue / unit ? long.MaxValue : count * unit;
}
