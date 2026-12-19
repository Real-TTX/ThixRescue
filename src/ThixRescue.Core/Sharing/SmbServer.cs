using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Sharing;

/// <summary>
/// A network drive for this computer alone: SMB 2.1, read-only, on an address nobody outside can reach, for one user with a password made anew every time. Windows and macOS bring the other side
/// along, so no driver is needed to show a volume in the Explorer or Finder that the system itself cannot read.
/// </summary>
internal sealed class SmbServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<SharedFolder> _shares = [];
    private readonly HashSet<SmbConnection> _connections = [];

    public SmbServer(IPAddress address, string user, string password)
    {
        if (!IPAddress.IsLoopback(address))
        {
            throw new ArgumentException("Only this computer may see the files.", nameof(address));
        }

        (User, Password) = (user, password);
        _listener = new TcpListener(address, 0);
        _listener.Start();
        _ = AcceptAsync();
    }

    public string User { get; }

    public string Password { get; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>The clients that are connected right now.</summary>
    public int Connections
    {
        get
        {
            lock (_connections)
            {
                return _connections.Count;
            }
        }
    }

    public void Add(SharedFolder share)
    {
        lock (_shares)
        {
            _shares.Add(share);
        }
    }

    public void Remove(string name)
    {
        lock (_shares)
        {
            _shares.RemoveAll(share => share.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
    }

    public SharedFolder? Find(string name)
    {
        lock (_shares)
        {
            return _shares.Find(share => share.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        lock (_connections)
        {
            foreach (var connection in _connections)
            {
                connection.Dispose();
            }

            _connections.Clear();
        }
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var connection = new SmbConnection(this, await _listener.AcceptTcpClientAsync(_stop.Token));
                lock (_connections)
                {
                    _connections.Add(connection);
                }

                _ = Task.Run(async () =>
                {
                    await connection.RunAsync(_stop.Token);
                    lock (_connections)
                    {
                        _connections.Remove(connection);
                    }

                    connection.Dispose();
                });
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                if (_stop.IsCancellationRequested)
                {
                    return;
                }

                Log.Warning($"A connection to the shared volume failed: {exception.Message}");
            }
        }
    }
}

/// <summary>The states a server answers with.</summary>
internal static class SmbStatus
{
    public const uint Success = 0;
    public const uint BufferOverflow = 0x80000005;
    public const uint NoMoreFiles = 0x80000006;
    public const uint InvalidParameter = 0xC000000D;
    public const uint NoSuchFile = 0xC000000F;
    public const uint InvalidDeviceRequest = 0xC0000010;
    public const uint EndOfFile = 0xC0000011;
    public const uint MoreProcessingRequired = 0xC0000016;
    public const uint AccessDenied = 0xC0000022;
    public const uint ObjectNameNotFound = 0xC0000034;
    public const uint ObjectPathNotFound = 0xC000003A;
    public const uint LogonFailure = 0xC000006D;
    public const uint DeviceDataError = 0xC000009C;
    public const uint MediaWriteProtected = 0xC00000A2;
    public const uint FileIsADirectory = 0xC00000BA;
    public const uint NotSupported = 0xC00000BB;
    public const uint NetworkNameDeleted = 0xC00000C9;
    public const uint BadNetworkName = 0xC00000CC;
    public const uint NotADirectory = 0xC0000103;
    public const uint FileClosed = 0xC0000128;
    public const uint UserSessionDeleted = 0xC0000203;
    public const uint NotFound = 0xC0000225;
}

/// <summary>Writes numbers and texts one behind the other, as the messages of SMB have them.</summary>
internal sealed class SmbWriter
{
    private readonly MemoryStream _stream = new();

    public int Length => (int)_stream.Length;

    public SmbWriter U8(byte value)
    {
        _stream.WriteByte(value);
        return this;
    }

    public SmbWriter U16(int value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)value);
        _stream.Write(bytes);
        return this;
    }

    public SmbWriter U32(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        _stream.Write(bytes);
        return this;
    }

    public SmbWriter U64(long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        _stream.Write(bytes);
        return this;
    }

    public SmbWriter Bytes(ReadOnlySpan<byte> value)
    {
        _stream.Write(value);
        return this;
    }

    public SmbWriter Zeros(int count)
    {
        _stream.Write(new byte[count]);
        return this;
    }

    /// <summary>Up to a multiple of this size.</summary>
    public SmbWriter Align(int size) => Zeros((size - Length % size) % size);

    public byte[] ToArray() => _stream.ToArray();

    public static byte[] Text(string text) => Encoding.Unicode.GetBytes(text);
}

/// <summary>The head of a message of SMB 2.</summary>
internal readonly record struct SmbHead(ushort Charge, ushort Command, ushort Credits, uint Flags, uint Next, ulong Message, uint Tree, ulong Session)
{
    public const int Size = 64;
    public const uint Magic = 0x424D53FE;
    public const uint FlagResponse = 1;
    public const uint FlagRelated = 4;
    public const uint FlagSigned = 8;

    public static SmbHead Read(Fields message) =>
        new(message.UInt16(6), message.UInt16(12), message.UInt16(14), message.UInt32(16), message.UInt32(20), message.UInt64(24), message.UInt32(36), message.UInt64(40));

    public byte[] Write(uint status) => new SmbWriter().U32(Magic).U16(Size).U16(Charge).U32(status).U16(Command).U16(Credits).U32(Flags).U32(Next).U64((long)Message).U32(0xFEFF).U32(Tree).U64((long)Session).Zeros(16).ToArray();
}
