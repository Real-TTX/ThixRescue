using System.Text;

namespace ThixRescue.Core.Reading;

/// <summary>What the app may ask the elevated reader for. There is no operation that writes to a disk.</summary>
internal enum ReaderOperation : byte
{
    /// <summary>Open a disk: the path as text, its expected size as the offset. Answer: length (8 bytes), sector size (4 bytes).</summary>
    Open = 1,

    /// <summary>Read bytes of an open disk.</summary>
    Read = 2,

    /// <summary>The SMART values of an open disk. Answer: JSON.</summary>
    Health = 3,

    Close = 4,
}

/// <summary>A question to the reader. <see cref="Disk"/> is the path of the device.</summary>
internal sealed record ReaderRequest(int Id, ReaderOperation Operation, string Disk, long Offset = 0, int Count = 0);

/// <summary>The answer to the request with the same id: the bytes asked for, or the reason why there are none.</summary>
internal sealed record ReaderResponse(int Id, bool IsSuccess, byte[] Data)
{
    public string Error => IsSuccess ? "" : Encoding.UTF8.GetString(Data);
}

/// <summary>
/// The frames on the pipe between the app and the reader (little endian): a request is id, operation, offset, count, length of the path, path; an answer is
/// id, success, length, data. Both sides check every length: a broken frame ends the connection.
/// </summary>
internal static class ReaderProtocol
{
    /// <summary>The most bytes of one read.</summary>
    public const int MaximumRead = 4 * 1024 * 1024;

    private const int MaximumPath = 1024;

    public static void Write(BinaryWriter writer, ReaderRequest request)
    {
        var path = Encoding.UTF8.GetBytes(request.Disk);
        writer.Write(request.Id);
        writer.Write((byte)request.Operation);
        writer.Write(request.Offset);
        writer.Write(request.Count);
        writer.Write((ushort)path.Length);
        writer.Write(path);
        writer.Flush();
    }

    public static ReaderRequest ReadRequest(BinaryReader reader)
    {
        var id = reader.ReadInt32();
        var operation = (ReaderOperation)reader.ReadByte();
        var offset = reader.ReadInt64();
        var count = reader.ReadInt32();
        var length = reader.ReadUInt16();
        if (!Enum.IsDefined(operation) || count is < 0 or > MaximumRead || length > MaximumPath)
        {
            throw new InvalidDataException("A broken request.");
        }

        return new ReaderRequest(id, operation, Encoding.UTF8.GetString(ReadExactly(reader, length)), offset, count);
    }

    public static void Write(BinaryWriter writer, ReaderResponse response)
    {
        writer.Write(response.Id);
        writer.Write(response.IsSuccess);
        writer.Write(response.Data.Length);
        writer.Write(response.Data);
        writer.Flush();
    }

    public static ReaderResponse ReadResponse(BinaryReader reader)
    {
        var id = reader.ReadInt32();
        var isSuccess = reader.ReadBoolean();
        var length = reader.ReadInt32();
        if (length is < 0 or > MaximumRead)
        {
            throw new InvalidDataException("A broken answer.");
        }

        return new ReaderResponse(id, isSuccess, ReadExactly(reader, length));
    }

    private static byte[] ReadExactly(BinaryReader reader, int length)
    {
        var data = reader.ReadBytes(length);
        return data.Length == length ? data : throw new EndOfStreamException();
    }
}
