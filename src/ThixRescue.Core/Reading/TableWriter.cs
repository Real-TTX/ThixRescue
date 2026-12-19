using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Reading;

/// <summary>The disk whose table is to change, as the app knows it: another one may have been plugged in meanwhile.</summary>
/// <param name="Entries">The partitions to enter; empty when an earlier state is put back.</param>
/// <param name="Restore">What was written before: it has to stand there still, then the sectors from before take its place.</param>
internal sealed record TableRequest(string Disk, long Size, string Serial, IReadOnlyList<TableEntry> Entries, IReadOnlyList<TableArea> Restore);

/// <summary>An answer of the writer: the change it has worked out, that it is done, or why not.</summary>
internal sealed record TableAnswer(IReadOnlyList<TableArea>? Areas = null, TableProblem? Problem = null, string Error = "", bool IsDone = false, bool IsUnchanged = true);

/// <summary>A disk that is open for writing its table.</summary>
internal interface ITableDisk : IBlockSource, IDisposable
{
    void Write(long offset, byte[] data);

    /// <summary>Everything is on the disk, and the system reads the table anew.</summary>
    void Finish();
}

/// <summary>
/// The only part of ThixRescue that writes to a disk: "ThixRescue --table-writer &lt;pipe&gt;", started with administrator rights for one single change and gone after it. It works
/// out the table itself from the partitions to enter – or puts back the sectors of an earlier change that stands there still –, and writes nowhere but to the first and last 64 KiB. Before it writes, the app gets the old
/// sectors and confirms that it has saved them. What it wrote it reads again; when that differs, the old sectors go back.
/// </summary>
internal static class TableWriterHost
{
    public const string Argument = "--table-writer";

    /// <summary>The app's word that the old sectors are saved.</summary>
    private const string Go = "go";

    private const int MaximumMessage = 1024 * 1024;

    public static int Run(string pipeName)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(30_000);
        Serve(pipe, SystemDisks.List, SystemDisks.OpenForTable);
        return 0;
    }

    /// <summary>One change, then it is over.</summary>
    internal static void Serve(Stream pipe, Func<IReadOnlyList<DiskDevice>> list, Func<string, ITableDisk> open)
    {
        try
        {
            using var reader = new BinaryReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var writer = new BinaryWriter(pipe, Encoding.UTF8, leaveOpen: true);
            var request = JsonSerializer.Deserialize<TableRequest>(Receive(reader), Json) ?? throw new InvalidDataException();
            Send(writer, Change(request, list, open, areas =>
            {
                Send(writer, new TableAnswer(areas));
                return Encoding.UTF8.GetString(Receive(reader)) == Go;
            }));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or ObjectDisposedException)
        {
            // the app went away or sent nonsense: nothing more is done
        }
    }

    /// <summary>The app's side: sends the request, hands over the change that is planned, and waits for the end.</summary>
    /// <param name="save">Keeps the old sectors; only when it returns they are overwritten.</param>
    internal static TableAnswer Ask(Stream pipe, TableRequest request, Action<IReadOnlyList<TableArea>> save)
    {
        using var reader = new BinaryReader(pipe, Encoding.UTF8, leaveOpen: true);
        using var writer = new BinaryWriter(pipe, Encoding.UTF8, leaveOpen: true);
        Send(writer, request);
        var answer = Answer();
        if (answer.Areas is not { } areas)
        {
            return answer;
        }

        save(areas);
        Send(writer, Encoding.UTF8.GetBytes(Go));
        return Answer();

        TableAnswer Answer() => JsonSerializer.Deserialize<TableAnswer>(Receive(reader), Json) ?? throw new InvalidDataException();
    }

    private static JsonSerializerOptions Json => Infrastructure.RescueStore.Json;

    private static TableAnswer Change(TableRequest request, Func<IReadOnlyList<DiskDevice>> list, Func<string, ITableDisk> open, Func<IReadOnlyList<TableArea>, bool> isSaved)
    {
        var isUnchanged = true;
        try
        {
            var device = list().FirstOrDefault(candidate => string.Equals(candidate.Id, request.Disk, StringComparison.OrdinalIgnoreCase));
            if (device is null || device.Size != request.Size || device.Serial != request.Serial)
            {
                return new TableAnswer(Error: "Another disk was plugged in meanwhile.");
            }

            if (device.IsSystem || device.IsFile)
            {
                return new TableAnswer(Error: "The table of this disk is never written.");
            }

            using var disk = open(request.Disk);
            var areas = request.Restore.Count > 0 ? Back(disk, request.Restore) : TableBuilder.Add(disk, request.Entries);
            if (areas.Any(area => area.Before.Length != area.After.Length || area.Offset % disk.SectorSize != 0 || area.After.Length % disk.SectorSize != 0 || !TableBuilder.IsTableArea(area.Offset, area.After.Length, disk.Length)))
            {
                return new TableAnswer(Problem: TableProblem.Damaged);
            }

            if (!isSaved(areas))
            {
                return new TableAnswer(Error: "Canceled.");
            }

            isUnchanged = false;
            try
            {
                foreach (var area in areas)
                {
                    disk.Write(area.Offset, area.After);
                }

                if (areas.Any(area => !disk.Read(area.Offset, area.After.Length).AsSpan().SequenceEqual(area.After)))
                {
                    throw new IOException("The disk does not keep what is written.");
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                isUnchanged = TryPutBack(disk, areas);
                return new TableAnswer(Problem: ProblemOf(exception), Error: exception.Message, IsUnchanged: isUnchanged);
            }

            disk.Finish();
            return new TableAnswer(IsDone: true, IsUnchanged: false);
        }
        catch (TableException exception)
        {
            return new TableAnswer(Problem: exception.Problem);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return new TableAnswer(Problem: ProblemOf(exception), Error: exception.Message, IsUnchanged: isUnchanged);
        }
    }

    /// <summary>Windows refuses with ERROR_WRITE_PROTECT when the disk is read-only.</summary>
    private static TableProblem? ProblemOf(Exception exception) => OperatingSystem.IsWindows() && exception.HResult == unchecked((int)0x80070013) ? TableProblem.ReadOnly : null;

    /// <summary>The way back: only when nothing else has changed the table since.</summary>
    private static List<TableArea> Back(IBlockSource disk, IReadOnlyList<TableArea> written)
    {
        foreach (var area in written)
        {
            if (!TableBuilder.IsTableArea(area.Offset, area.After.Length, disk.Length) || !disk.Read(area.Offset, area.After.Length).AsSpan().SequenceEqual(area.After))
            {
                throw new IOException("The table was changed since.");
            }
        }

        return [.. written.Select(area => new TableArea(area.Offset, area.After, area.Before))];
    }

    private static bool TryPutBack(ITableDisk disk, IReadOnlyList<TableArea> areas)
    {
        var isWhole = true;
        foreach (var area in areas)
        {
            try
            {
                if (!disk.Read(area.Offset, area.Before.Length).AsSpan().SequenceEqual(area.Before))
                {
                    disk.Write(area.Offset, area.Before);
                    isWhole &= disk.Read(area.Offset, area.Before.Length).AsSpan().SequenceEqual(area.Before);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                isWhole = false;
            }
        }

        return isWhole;
    }

    // ---- The pipe --------------------------------------------------------------------------------------------------------------------------

    private static void Send<T>(BinaryWriter writer, T message) => Send(writer, JsonSerializer.SerializeToUtf8Bytes(message, Json));

    private static void Send(BinaryWriter writer, byte[] message)
    {
        writer.Write(message.Length);
        writer.Write(message);
        writer.Flush();
    }

    private static byte[] Receive(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        var message = length is > 0 and <= MaximumMessage ? reader.ReadBytes(length) : throw new InvalidDataException("A broken message.");
        return message.Length == length ? message : throw new EndOfStreamException();
    }
}
