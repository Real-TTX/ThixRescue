using System.Buffers.Binary;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>The health of a SAS disk: it has no table, but log pages (LOG SENSE) and a list of the sectors it replaced (READ DEFECT DATA).</summary>
internal static class SasReader
{
    /// <summary>Null: the disk tells nothing.</summary>
    public static HealthReport? Read(ISmartPort port)
    {
        var values = new List<SmartValue>();
        void Add(int id, long? value)
        {
            if (value is { } number)
            {
                values.Add(new SmartValue(id, number));
            }
        }

        var temperature = Parameters(port, SasPage.Temperature);
        Add(SmartId.ScsiTemperature, Degrees(temperature, 0));
        Add(SmartId.ScsiTemperatureLimit, Degrees(temperature, 1));

        // the background scan counts the minutes the disk was on
        Add(SmartId.ScsiPowerOnHours, Parameters(port, SasPage.BackgroundScan).TryGetValue(0, out var scan) && scan.Length >= 4 ? BinaryPrimitives.ReadUInt32BigEndian(scan) / 60 : null);
        Add(SmartId.ScsiStartStops, Number(Parameters(port, SasPage.StartStops), 4));
        Add(SmartId.ScsiGrownDefects, GrownDefects(port));
        var read = Parameters(port, SasPage.ReadErrors);
        Add(SmartId.ScsiReadCorrected, Number(read, 3));
        Add(SmartId.ScsiRead, Number(read, 5));
        Add(SmartId.ScsiReadUncorrected, Number(read, 6));
        var written = Parameters(port, SasPage.WriteErrors);
        Add(SmartId.ScsiWriteCorrected, Number(written, 3));
        Add(SmartId.ScsiWritten, Number(written, 5));
        Add(SmartId.ScsiWriteUncorrected, Number(written, 6));
        Add(SmartId.ScsiVerifyUncorrected, Number(Parameters(port, SasPage.VerifyErrors), 6));
        if (values.Count == 0)
        {
            return null;
        }

        long? Raw(int id) => values.Find(value => value.Id == id)?.Raw;
        long?[] uncorrected = [Raw(SmartId.ScsiReadUncorrected), Raw(SmartId.ScsiWriteUncorrected), Raw(SmartId.ScsiVerifyUncorrected)];
        return new HealthReport
        {
            Source = SmartSource.Scsi, Values = values, Temperature = (int?)Raw(SmartId.ScsiTemperature), PowerOnHours = Raw(SmartId.ScsiPowerOnHours), ReallocatedSectors = Raw(SmartId.ScsiGrownDefects),
            UncorrectableSectors = uncorrected.Any(count => count is not null) ? uncorrected.Aggregate(0L, (sum, count) => sum + Math.Min(count ?? 0, int.MaxValue)) : null,
        }.Judge();
    }

    /// <summary>The parameters of a log page by their number: page code, length, then for each number (2 bytes), control, length, value.</summary>
    private static Dictionary<int, byte[]> Parameters(ISmartPort port, SasPage page)
    {
        var found = new Dictionary<int, byte[]>();
        if (port.IsStuck || port.ReadScsi(SmartCommand.Log(page)) is not { Length: >= 4 } answer || (answer[0] & 0x3F) != (byte)page)
        {
            return found;
        }

        var end = Math.Min(answer.Length, 4 + BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(2)));
        for (var at = 4; at + 4 <= end;)
        {
            var length = answer[at + 3];
            if (at + 4 + length > end)
            {
                break;
            }

            found[BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(at))] = answer[(at + 4)..(at + 4 + length)];
            at += 4 + length;
        }

        return found;
    }

    private static long? Number(Dictionary<int, byte[]> parameters, int number) =>
        !parameters.TryGetValue(number, out var bytes) || bytes.Length is 0 or > 8 || bytes.All(value => value == 0xFF) ? null : Math.Max(0, bytes.Aggregate(0L, (sum, value) => (sum << 8) | value));

    /// <summary>Two bytes, the second is the temperature; FFh: the disk does not know.</summary>
    private static long? Degrees(Dictionary<int, byte[]> parameters, int number) => parameters.TryGetValue(number, out var bytes) && bytes is [_, > 0 and < 120, ..] ? bytes[1] : null;

    /// <summary>How many sectors the disk replaced since it left the factory: only the length of the list matters.</summary>
    private static long? GrownDefects(ISmartPort port)
    {
        const byte grown = 0x08, factory = 0x10, format = 0x07;
        foreach (var isByBlock in (bool[])[false, true])
        {
            // the second byte of the answer names the list and the format the disk really gives
            if (!port.IsStuck && port.ReadScsi(SmartCommand.GrownDefects(isByBlock)) is { Length: 4 } head && (head[1] & (grown | factory)) == grown)
            {
                return BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(2)) / ((head[1] & format) == 0 ? 4 : 8);
            }
        }

        return null;
    }
}
