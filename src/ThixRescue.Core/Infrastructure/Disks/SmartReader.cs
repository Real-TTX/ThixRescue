using System.Buffers.Binary;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>
/// What the SMART answers of a disk mean (how to ask for them: <see cref="WindowsHealth"/>, and <see cref="WindowsSmartPort"/> past docks and controllers). What a disk says is not trusted: every
/// length is checked, and nonsense means "unknown".
/// </summary>
internal static class SmartReader
{
    /// <summary>The table of a SATA disk and the log of an NVMe disk have this size.</summary>
    public const int Size = 512;

    private const int AttributeCount = 30;
    private const int AttributeSize = 12;

    /// <summary>An NVMe disk tells everything without it, a virtual one has nothing to tell, and the disk of the running system is left in peace.</summary>
    public static bool MayAskDirectly(DiskDevice device) => !device.IsSystem && device.Bus is DiskBus.Sata or DiskBus.Usb or DiskBus.Sas or DiskBus.Raid or DiskBus.Thunderbolt or DiskBus.FireWire or DiskBus.Other or DiskBus.Unknown;

    /// <summary>
    /// Asks a disk directly: as a SATA disk, as one behind a dock or a SAS controller (SAT: the ATA command packed into a SCSI one, in two forms), and as a SAS disk. It ends at the first answer, and when
    /// the disk hangs.
    /// </summary>
    public static HealthReport ReadDirectly(ISmartPort port, DiskBus bus)
    {
        if (Tables(port.ReadAta) is { } sata)
        {
            return sata;
        }

        // only a disk is asked any further: 0 is an ordinary one, 14h one with zones
        if (port.IsStuck || port.ReadScsi(SmartCommand.Identity) is not { Length: > 0 } identity || (identity[0] & 0x1F) is not (0 or 0x14))
        {
            return new HealthReport();
        }

        return Tables(table => port.ReadScsi(SmartCommand.Packed(table))) ?? Tables(table => port.ReadScsi(SmartCommand.PackedShort(table)))
            ?? (bus is DiskBus.Sas or DiskBus.Other ? SasReader.Read(port) : null) ?? new HealthReport();

        HealthReport? Tables(Func<SmartTable, byte[]?> ask) =>
            !port.IsStuck && ask(SmartTable.Values) is { } values && IsIntact(values) ? ParseAta(false, values, port.IsStuck ? null : ask(SmartTable.Limits))?.Judge() : null;
    }

    /// <summary>The bytes of a SMART table add up to zero; a dock that answers with something else is found out.</summary>
    internal static bool IsIntact(ReadOnlySpan<byte> table)
    {
        byte sum = 0;
        foreach (var value in table)
        {
            sum += value;
        }

        return table.Length == Size && sum == 0 && table.IndexOfAnyExcept((byte)0) >= 0;
    }

    /// <summary>
    /// The attribute table of a SATA disk (SMART READ DATA): 30 entries of 12 bytes from offset 2 – number, flags, mark now, worst mark, raw value in 6 bytes. The limits stand in a table of their own
    /// (number, limit). Null: the disk tells nothing.
    /// </summary>
    public static HealthReport? ParseAta(bool predictsFailure, ReadOnlySpan<byte> table, ReadOnlySpan<byte> limits = default)
    {
        var thresholds = new Dictionary<byte, int>();
        for (var offset = 2; IsIntact(limits) && offset < 2 + AttributeCount * AttributeSize; offset += AttributeSize)
        {
            thresholds.TryAdd(limits[offset], limits[offset + 1]);
        }

        var values = new List<SmartValue>();
        for (var offset = 2; offset + AttributeSize <= Math.Min(table.Length, 2 + AttributeCount * AttributeSize); offset += AttributeSize)
        {
            var entry = table.Slice(offset, AttributeSize);
            var id = entry[0];
            if (id != 0 && values.TrueForAll(value => value.Id != id))
            {
                var raw = BinaryPrimitives.ReadUInt32LittleEndian(entry[5..]) | ((long)BinaryPrimitives.ReadUInt16LittleEndian(entry[9..]) << 32);
                values.Add(new SmartValue(id, raw, entry[3], entry[4], thresholds.TryGetValue(id, out var limit) ? limit : null, IsPrefailure: (entry[1] & 1) != 0));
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
