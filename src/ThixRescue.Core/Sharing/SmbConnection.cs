using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Sharing;

/// <summary>One client of the <see cref="SmbServer"/>: who it is, what it has opened. Every answer is signed. Nothing can be written: there is no code for it.</summary>
internal sealed class SmbConnection(SmbServer server, TcpClient client) : IDisposable
{
    private const int MaximumMessage = 16 * 1024 * 1024;
    private const int LargestRead = 1024 * 1024;
    private const int MaximumOpen = 100_000;
    private const int MaximumContents = 64;
    private const int AtOnce = 8;
    private const uint PipeTree = 1;
    private const string PipeShare = "IPC$";

    private readonly NetworkStream _stream = client.GetStream();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly SemaphoreSlim _working = new(AtOnce, AtOnce);
    private readonly ConcurrentDictionary<ulong, Session> _sessions = new();
    private readonly ConcurrentDictionary<uint, SharedFolder?> _trees = new();
    private readonly ConcurrentDictionary<ulong, OpenFile> _files = new();
    private readonly ConcurrentQueue<OpenFile> _contents = new();
    private long _nextId = 1;
    private ushort _dialect = 0x0210;

    private sealed class Session(Ntlm ntlm)
    {
        public Ntlm Ntlm => ntlm;

        /// <summary>Known when the password was proved: from then on messages are signed with it.</summary>
        public byte[]? Key { get; set; }
    }

    private sealed class OpenFile(SharedFolder share, string path, SharedEntry entry) : IDisposable
    {
        public SharedFolder Share => share;

        public string Path => path;

        public SharedEntry Entry => entry;

        public object Gate { get; } = new();

        public Stream? Content { get; set; }

        /// <summary>The entries of a folder that were not asked for yet.</summary>
        public Queue<SharedEntry>? Rest { get; set; }

        public void Dispose() => Content?.Dispose();
    }

    /// <summary>An answer: its state and what stands behind the head.</summary>
    private readonly record struct Answer(uint Status, byte[] Body)
    {
        public static implicit operator Answer(uint status) => new(status, ErrorBody);

        private static readonly byte[] ErrorBody = [9, 0, 0, 0, 0, 0, 0, 0, 0];
    }

    public void Dispose()
    {
        client.Dispose();
        foreach (var file in _files.Values)
        {
            file.Dispose();
        }

        _files.Clear();
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        client.NoDelay = true;
        var head = new byte[4];
        try
        {
            while (true)
            {
                await _stream.ReadExactlyAsync(head, cancellationToken);
                var length = head[1] << 16 | head[2] << 8 | head[3];
                if (head[0] != 0 || length is < 4 or > MaximumMessage)
                {
                    return;
                }

                var message = new byte[length];
                await _stream.ReadExactlyAsync(message, cancellationToken);

                // a slow disk must not hold up what the Explorer asks in between
                await _working.WaitAsync(cancellationToken);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await HandleAsync(message, cancellationToken);
                    }
                    catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
                    {
                        client.Close(); // nobody is there any more
                    }
                    catch (Exception exception)
                    {
                        Log.Error($"The shared volume could not answer ({exception.Message}).", exception);
                        client.Close();
                    }
                    finally
                    {
                        _working.Release();
                    }
                }, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
        {
            // the client has gone
        }
    }

    // ---- Messages ---------------------------------------------------------------------------------------------------------------------------------

    private async Task HandleAsync(byte[] message, CancellationToken cancellationToken)
    {
        if (message[0] == 0xFF)
        {
            // the question of old clients which language the server speaks: "SMB 2"
            var head = new SmbHead(0, 0, 1, SmbHead.FlagResponse, 0, 0, 0, 0);
            await SendAsync([.. head.Write(SmbStatus.Success), .. Negotiated(0x02FF)], cancellationToken);
            return;
        }

        // several requests in one message: each may mean the file the one before has opened
        var answers = new List<byte[]>();
        Session? signer = null;
        (uint Tree, ulong Session, ulong File, uint Status) before = default;
        for (var start = 0; start + SmbHead.Size <= message.Length;)
        {
            var fields = new Fields(message).At(start);
            if (fields.UInt32(0) != SmbHead.Magic)
            {
                throw new IOException("This is no message of SMB.");
            }

            var head = SmbHead.Read(fields);
            var length = head.Next == 0 ? message.Length - start : (int)Math.Min(head.Next, message.Length - start);
            var isRelated = (head.Flags & SmbHead.FlagRelated) != 0;
            head = isRelated ? head with { Tree = before.Tree, Session = before.Session } : head;
            var session = _sessions.GetValueOrDefault(head.Session);
            signer = session?.Key is not null ? session : signer;
            if (head.Command == CommandCancel)
            {
                return; // nothing here waits
            }

            var answer = IsForged(message.AsSpan(start, length), head, session) ? SmbStatus.AccessDenied
                : isRelated && before.Status is not (SmbStatus.Success or SmbStatus.BufferOverflow) ? before.Status
                : Handle(ref head, fields.At(SmbHead.Size), session, isRelated, ref before.File);
            (before.Tree, before.Session, before.Status) = (head.Tree, head.Session, answer.Status);
            var isLast = head.Next == 0 || head.Next < SmbHead.Size;
            byte[] body = [.. answer.Body, .. new byte[isLast ? 0 : (8 - answer.Body.Length % 8) % 8]];
            var response = head with
            {
                Credits = (ushort)Math.Clamp((int)head.Credits, 1, 256), Flags = SmbHead.FlagResponse | head.Flags & SmbHead.FlagRelated, Next = isLast ? 0 : (uint)(SmbHead.Size + body.Length),
            };
            byte[] whole = [.. response.Write(answer.Status), .. body];
            var key = (_sessions.GetValueOrDefault(head.Session) ?? signer)?.Key;
            if (key is not null)
            {
                Sign(whole, key);
            }

            answers.Add(whole);
            if (isLast)
            {
                break;
            }

            start += (int)head.Next;
        }

        if (answers.Count > 0)
        {
            await SendAsync([.. answers.SelectMany(answer => answer)], cancellationToken);
        }
    }

    private async Task SendAsync(byte[] message, CancellationToken cancellationToken)
    {
        // in one piece: a length that travels alone makes the other side wait
        var whole = new byte[4 + message.Length];
        BinaryPrimitives.WriteInt32BigEndian(whole, message.Length);
        message.CopyTo(whole, 4);
        await _writing.WaitAsync(cancellationToken);
        try
        {
            await _stream.WriteAsync(whole, cancellationToken);
        }
        finally
        {
            _writing.Release();
        }
    }

    private static void Sign(byte[] message, byte[] key)
    {
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(16)) | SmbHead.FlagSigned;
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(16), flags);
        message.AsSpan(48, 16).Clear();
        HMACSHA256.HashData(key, message).AsSpan(0, 16).CopyTo(message.AsSpan(48));
    }

    private static bool IsForged(ReadOnlySpan<byte> message, SmbHead head, Session? session)
    {
        if (session?.Key is not { } key || (head.Flags & SmbHead.FlagSigned) == 0)
        {
            return false;
        }

        var copy = message.ToArray();
        copy.AsSpan(48, 16).Clear();
        return !CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key, copy).AsSpan(0, 16), message.Slice(48, 16));
    }

    // ---- Commands ----------------------------------------------------------------------------------------------------------------------------------

    private const ushort CommandNegotiate = 0;
    private const ushort CommandSessionSetup = 1;
    private const ushort CommandLogoff = 2;
    private const ushort CommandTreeConnect = 3;
    private const ushort CommandTreeDisconnect = 4;
    private const ushort CommandCreate = 5;
    private const ushort CommandClose = 6;
    private const ushort CommandFlush = 7;
    private const ushort CommandRead = 8;
    private const ushort CommandWrite = 9;
    private const ushort CommandLock = 10;
    private const ushort CommandControl = 11;
    private const ushort CommandCancel = 12;
    private const ushort CommandEcho = 13;
    private const ushort CommandQueryDirectory = 14;
    private const ushort CommandQueryInfo = 16;
    private const ushort CommandSetInfo = 17;

    private static readonly byte[] Done = [4, 0, 0, 0];

    private Answer Handle(ref SmbHead head, Fields body, Session? session, bool isRelated, ref ulong last)
    {
        switch (head.Command)
        {
            case CommandNegotiate:
                return Negotiate(body);
            case CommandSessionSetup:
                return SetUpSession(ref head, body, session);
            case CommandEcho:
                return new Answer(SmbStatus.Success, Done);
        }

        if (session?.Key is null)
        {
            return SmbStatus.UserSessionDeleted;
        }

        switch (head.Command)
        {
            case CommandLogoff:
                _sessions.TryRemove(head.Session, out _);
                return new Answer(SmbStatus.Success, Done);
            case CommandTreeConnect:
                return ConnectTree(ref head, body);
            case CommandTreeDisconnect:
                return _trees.TryRemove(head.Tree, out _) ? new Answer(SmbStatus.Success, Done) : SmbStatus.NetworkNameDeleted;
            case CommandWrite or CommandSetInfo:
                return SmbStatus.MediaWriteProtected;
        }

        if (!_trees.TryGetValue(head.Tree, out var share))
        {
            return SmbStatus.NetworkNameDeleted;
        }

        if (share is null)
        {
            return head.Command == CommandControl ? SmbStatus.NotFound : SmbStatus.ObjectNameNotFound; // there are no pipes here
        }

        if (server.Find(share.Name) is null)
        {
            return SmbStatus.NetworkNameDeleted; // taken away meanwhile
        }

        if (head.Command == CommandCreate)
        {
            return Create(share, body, ref last);
        }

        if (head.Command == CommandControl)
        {
            return Control(body);
        }

        var at = head.Command switch { CommandClose or CommandFlush or CommandQueryDirectory or CommandLock => 8, CommandRead => 16, CommandQueryInfo => 24, _ => -1 };
        if (at < 0)
        {
            return SmbStatus.NotSupported;
        }

        var id = body.UInt64(at);
        id = isRelated && id == ulong.MaxValue ? last : id;
        last = id;
        if (!_files.TryGetValue(id, out var file))
        {
            return SmbStatus.FileClosed;
        }

        try
        {
            return head.Command switch
            {
                CommandClose => Close(id, body),
                CommandRead => Read(file, body),
                CommandQueryDirectory => QueryDirectory(file, body),
                CommandQueryInfo => QueryInfo(file, body),
                _ => new Answer(SmbStatus.Success, Done), // nothing is written, so there is nothing to flush and nobody to lock out
            };
        }
        catch (IOException)
        {
            return SmbStatus.DeviceDataError;
        }
    }

    // ---- Getting to know each other -------------------------------------------------------------------------------------------------------------------------

    private Answer Negotiate(Fields body)
    {
        var offered = Enumerable.Range(0, Math.Min((int)body.UInt16(2), 64)).Select(index => body.UInt16(36 + index * 2)).ToList();
        _dialect = offered.Contains(0x0210) ? (ushort)0x0210 : offered.Contains(0x0202) ? (ushort)0x0202 : (ushort)0;
        return _dialect == 0 ? SmbStatus.NotSupported : new Answer(SmbStatus.Success, Negotiated(_dialect));
    }

    private const ushort SigningRequired = 3;

    /// <summary>Leases, and reads of more than 64 KB.</summary>
    private uint Capabilities => _dialect == 0x0210 ? 2u | 4u : 0;

    private byte[] Negotiated(ushort dialect)
    {
        // "I speak NTLM", in the words of SPNEGO
        byte[] security = [0x60, 0x1C, 0x06, 0x06, 0x2B, 0x06, 0x01, 0x05, 0x05, 0x02, 0xA0, 0x12, 0x30, 0x10, 0xA0, 0x0E, 0x30, 0x0C, 0x06, 0x0A, 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0A];
        var size = _dialect == 0x0210 ? LargestRead : 65536;
        return new SmbWriter().U16(65).U16(SigningRequired).U16(dialect).U16(0).Bytes(server.Id.ToByteArray()).U32(Capabilities).U32((uint)size).U32((uint)size).U32((uint)size)
            .U64(DateTime.UtcNow.ToFileTimeUtc()).U64(0).U16(SmbHead.Size + 64).U16(security.Length).U32(0).Bytes(security).ToArray();
    }

    private Answer SetUpSession(ref SmbHead head, Fields body, Session? session)
    {
        var message = Ntlm.MessageIn(body.Slice(body.UInt16(12) - SmbHead.Size, body.UInt16(14)));
        if (message is null)
        {
            return SmbStatus.LogonFailure;
        }

        if (Ntlm.KindOf(message) == 1)
        {
            session = new Session(new Ntlm(server.User, server.Password));
            head = head with { Session = (ulong)Interlocked.Increment(ref _nextId) };
            _sessions[head.Session] = session;
            return new Answer(SmbStatus.MoreProcessingRequired, Security(Wrapped(1, session.Ntlm.Challenge(message))));
        }

        if (session is null || session.Ntlm.Verify(message) is not { } key)
        {
            _sessions.TryRemove(head.Session, out _);
            Log.Warning("Somebody tried to open the shared volume without its password.");
            return SmbStatus.LogonFailure;
        }

        session.Key = key;
        return new Answer(SmbStatus.Success, Security(Wrapped(0, null)));

        static byte[] Security(byte[] token) => new SmbWriter().U16(9).U16(0).U16(SmbHead.Size + 8).U16(token.Length).Bytes(token).ToArray();
    }

    /// <summary>The answer of SPNEGO: goes on (1) or done (0), NTLM, and its message.</summary>
    private static byte[] Wrapped(byte state, byte[]? token)
    {
        byte[] parts = [0xA0, 0x03, 0x0A, 0x01, state];
        if (token is not null)
        {
            parts = [.. parts, 0xA1, 0x0C, 0x06, 0x0A, 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0A, .. Part(0xA2, Part(0x04, token))];
        }

        return Part(0xA1, Part(0x30, parts));

        static byte[] Part(byte tag, byte[] content) => [tag, .. content.Length < 128 ? [(byte)content.Length] : content.Length < 256 ? (byte[])[0x81, (byte)content.Length] : [0x82, (byte)(content.Length >> 8), (byte)content.Length], .. content];
    }

    private Answer ConnectTree(ref SmbHead head, Fields body)
    {
        const uint ReadOnly = 0x001200A9;
        var path = Encoding.Unicode.GetString(body.Slice(body.UInt16(4) - SmbHead.Size, body.UInt16(6)));
        var name = path[(path.LastIndexOf('\\') + 1)..];
        var isPipe = name.Equals(PipeShare, StringComparison.OrdinalIgnoreCase);
        var share = server.Find(name);
        if (!isPipe && share is null)
        {
            return SmbStatus.BadNetworkName;
        }

        head = head with { Tree = isPipe ? PipeTree : (uint)Interlocked.Increment(ref _nextId) + 1 };
        _trees[head.Tree] = share;
        return new Answer(SmbStatus.Success, new SmbWriter().U16(16).U8(isPipe ? (byte)2 : (byte)1).U8(0).U32(0).U32(0).U32(ReadOnly).ToArray());
    }

    private Answer Control(Fields body)
    {
        const uint ValidateNegotiate = 0x00140204;
        const uint GetReferrals = 0x00060194;
        var code = body.UInt32(4);
        if (code != ValidateNegotiate)
        {
            return code == GetReferrals ? SmbStatus.NotFound : SmbStatus.InvalidDeviceRequest;
        }

        // nobody in between has talked the two into an older language
        var content = new SmbWriter().U32(Capabilities).Bytes(server.Id.ToByteArray()).U16(SigningRequired).U16(_dialect).ToArray();
        return new Answer(SmbStatus.Success, new SmbWriter().U16(49).U16(0).U32(code).Bytes(body.Slice(8, 16)).U32(SmbHead.Size + 48).U32(0).U32(SmbHead.Size + 48).U32((uint)content.Length).U32(0).U32(0).Bytes(content).ToArray());
    }

    // ---- Files --------------------------------------------------------------------------------------------------------------------------------------------------

    private Answer Create(SharedFolder share, Fields body, ref ulong last)
    {
        const uint Writing = 0x2 | 0x4 | 0x10 | 0x40 | 0x100 | 0x10000 | 0x40000 | 0x80000 | 0x10000000 | 0x40000000;
        const uint MustBeFolder = 1, MustBeFile = 0x40, DeleteOnClose = 0x1000;
        var (access, disposition, options) = (body.UInt32(24), body.UInt32(36), body.UInt32(40));
        var path = Encoding.Unicode.GetString(body.Slice(body.UInt16(44) - SmbHead.Size, body.UInt16(46))).Trim('\\');
        SharedEntry? entry;
        try
        {
            entry = path.Contains(':') ? null : share.Find(path);
        }
        catch (IOException)
        {
            return SmbStatus.DeviceDataError;
        }

        const uint Open = 1, OpenOrCreate = 3;
        if (entry is null)
        {
            return disposition != Open ? SmbStatus.MediaWriteProtected : SmbStatus.ObjectNameNotFound;
        }

        if (disposition is not (Open or OpenOrCreate) || (access & Writing) != 0 || (options & DeleteOnClose) != 0)
        {
            return SmbStatus.MediaWriteProtected;
        }

        if ((options & MustBeFolder) != 0 && !entry.IsFolder)
        {
            return SmbStatus.NotADirectory;
        }

        if ((options & MustBeFile) != 0 && entry.IsFolder)
        {
            return SmbStatus.FileIsADirectory;
        }

        if (_files.Count >= MaximumOpen)
        {
            return SmbStatus.InvalidParameter;
        }

        last = (ulong)Interlocked.Increment(ref _nextId);
        _files[last] = new OpenFile(share, path, entry);
        const uint Opened = 1;
        const byte Leased = 0xFF;
        var lease = body.UInt8(3) == Leased && !entry.IsFolder ? Lease(body) : [];
        return new Answer(SmbStatus.Success, new SmbWriter().U16(89).U8(lease.Length > 0 ? Leased : (byte)0).U8(0).U32(Opened).Bytes(Times(entry)).U64(Allocated(entry)).U64(entry.Size).U32(Attributes(entry)).U32(0)
            .U64((long)last).U64((long)last).U32(lease.Length > 0 ? SmbHead.Size + 88u : 0).U32((uint)lease.Length).Bytes(lease.Length > 0 ? lease : [0]).ToArray());
    }

    /// <summary>
    /// The client may keep what it has read, and the file open: nothing ever changes here, so it never has to be taken back. macOS waits 40 ms at the end of every file without it.
    /// </summary>
    private static byte[] Lease(Fields body)
    {
        const uint ReadAndKeepOpen = 1 | 2;
        for (var (at, left, count) = ((int)Math.Min(body.UInt32(48), int.MaxValue) - SmbHead.Size, (long)body.UInt32(52), 0); left >= 16 && at > 0 && count < 32; count++)
        {
            var context = body.At(at);
            if (context.UInt16(6) == 4 && context.Slice(context.UInt16(4), 4).SequenceEqual("RqLs"u8) && context.UInt32(12) >= 32)
            {
                var key = context.Slice(context.UInt16(10), 16);
                return new SmbWriter().U32(0).U16(16).U16(4).U16(0).U16(24).U32(32).Bytes("RqLs"u8).U32(0).Bytes(key).U32(context.UInt32(context.UInt16(10) + 16) & ReadAndKeepOpen).U32(0).U64(0).ToArray();
            }

            var next = context.UInt32(0);
            if (next < 16 || next > left)
            {
                break;
            }

            (at, left) = (at + (int)next, left - next);
        }

        return [];
    }

    private Answer Close(ulong id, Fields body)
    {
        if (!_files.TryRemove(id, out var file))
        {
            return SmbStatus.FileClosed;
        }

        file.Dispose();
        var isAsked = (body.UInt16(2) & 1) != 0; // whether the client wants to know the attributes once more
        var answer = new SmbWriter().U16(60).U16(isAsked ? 1 : 0).U32(0);
        return new Answer(SmbStatus.Success, (isAsked ? answer.Bytes(Times(file.Entry)).U64(Allocated(file.Entry)).U64(file.Entry.Size).U32(Attributes(file.Entry)) : answer.Zeros(52)).ToArray());
    }

    private Answer Read(OpenFile file, Fields body)
    {
        if (file.Entry.IsFolder)
        {
            return SmbStatus.InvalidDeviceRequest;
        }

        var (length, offset) = ((int)Math.Min(body.UInt32(4), LargestRead), (long)Math.Min(body.UInt64(8), long.MaxValue));
        if (offset >= file.Entry.Size)
        {
            return SmbStatus.EndOfFile;
        }

        var data = new byte[16 + (int)Math.Min(length, file.Entry.Size - offset)];
        lock (file.Gate)
        {
            if (file.Content is null)
            {
                file.Content = file.Share.Open(file.Entry);
                _contents.Enqueue(file);
            }

            file.Content.Position = offset;
            file.Content.ReadExactly(data, 16, data.Length - 16);
        }

        CloseOldest();
        (data[0], data[2]) = (17, SmbHead.Size + 16);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), data.Length - 16);
        return new Answer(SmbStatus.Success, data);
    }

    /// <summary>A client keeps files open long after it has read them: their contents are closed, and opened again when it asks.</summary>
    private void CloseOldest()
    {
        for (var tries = 0; _contents.Count > MaximumContents && tries < MaximumContents && _contents.TryDequeue(out var old); tries++)
        {
            if (!Monitor.TryEnter(old.Gate))
            {
                _contents.Enqueue(old); // somebody is reading it right now
                continue;
            }

            try
            {
                old.Content?.Dispose();
                old.Content = null;
            }
            finally
            {
                Monitor.Exit(old.Gate);
            }
        }
    }

    private static byte[] Times(SharedEntry entry) => new SmbWriter().U64(entry.Time).U64(entry.Time).U64(entry.Time).U64(entry.Time).ToArray();

    private static long Allocated(SharedEntry entry) => (entry.Size + 4095) / 4096 * 4096;

    private static uint Attributes(SharedEntry entry) => entry.IsFolder ? 0x10u : 0x21u; // a folder, or a file that is read-only

    // ---- Folders ----------------------------------------------------------------------------------------------------------------------------------------------------

    private static Answer QueryDirectory(OpenFile file, Fields body)
    {
        const byte Restart = 1, Single = 2, Reopen = 16;
        if (!file.Entry.IsFolder)
        {
            return SmbStatus.InvalidParameter;
        }

        var (kind, flags, limit) = (body.UInt8(2), body.UInt8(3), (int)Math.Min(body.UInt32(28), LargestRead));
        var pattern = Encoding.Unicode.GetString(body.Slice(body.UInt16(24) - SmbHead.Size, body.UInt16(26)));
        lock (file.Gate)
        {
            var isFirst = file.Rest is null || (flags & (Restart | Reopen)) != 0;
            if (isFirst)
            {
                SharedEntry own = new(".", file.Entry.File, file.Entry.Number), above = new("..", file.Entry.File, 1);
                file.Rest = new Queue<SharedEntry>(new[] { own, above }.Concat(file.Share.List(file.Path, file.Entry).Values).Where(entry => pattern.Length == 0 || FileSystemName.MatchesWin32Expression(pattern, entry.Name)));
            }

            var answer = new SmbWriter();
            var last = -1;
            while (file.Rest!.TryPeek(out var entry))
            {
                var described = Describe(kind, entry);
                if (described is null)
                {
                    return SmbStatus.InvalidParameter;
                }

                var start = (answer.Length + 7) / 8 * 8;
                if (start + described.Length > limit)
                {
                    break;
                }

                answer.Align(8).Bytes(described);
                file.Rest.Dequeue();
                last = last < 0 ? 0 : start;
                if ((flags & Single) != 0)
                {
                    break;
                }
            }

            if (last < 0)
            {
                return file.Rest.Count > 0 ? SmbStatus.InvalidParameter : isFirst ? SmbStatus.NoSuchFile : SmbStatus.NoMoreFiles;
            }

            // every entry says how far the next one is
            var list = answer.ToArray();
            for (int at = 0, next; at < last; at = next)
            {
                var name = (int)BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(at + (kind == 12 ? 8 : 60)));
                next = at + (HeadOf(kind) + name + 7) / 8 * 8;
                BinaryPrimitives.WriteInt32LittleEndian(list.AsSpan(at), next - at);
            }

            return new Answer(SmbStatus.Success, new SmbWriter().U16(9).U16(SmbHead.Size + 8).U32((uint)list.Length).Bytes(list).ToArray());
        }
    }

    /// <summary>The bytes in front of the name, for each way a client can ask.</summary>
    private static int HeadOf(byte kind) => kind switch { 1 => 64, 2 => 68, 3 => 94, 12 => 12, 37 => 104, 38 => 80, _ => 0 };

    private static byte[]? Describe(byte kind, SharedEntry entry)
    {
        if (HeadOf(kind) == 0)
        {
            return null;
        }

        var name = SmbWriter.Text(entry.Name);
        var writer = new SmbWriter().U32(0).U32(0);
        if (kind == 12)
        {
            return writer.U32((uint)name.Length).Bytes(name).ToArray();
        }

        writer.Bytes(Times(entry)).U64(entry.Size).U64(Allocated(entry)).U32(Attributes(entry)).U32((uint)name.Length);
        switch (kind)
        {
            case 2:
                writer.U32(0);
                break;
            case 38:
                writer.U32(0).U32(0).U64(entry.Number);
                break;
            case 3:
                writer.U32(0).U16(0).Zeros(24);
                break;
            case 37:
                writer.U32(0).U16(0).Zeros(24).U16(0).U64(entry.Number);
                break;
        }

        return writer.Bytes(name).ToArray();
    }

    // ---- What is known of files and the volume ------------------------------------------------------------------------------------------------------------------------------

    private static Answer QueryInfo(OpenFile file, Fields body)
    {
        var (type, kind, limit) = (body.UInt8(2), body.UInt8(3), (int)Math.Min(body.UInt32(4), LargestRead));
        var content = type switch { 1 => AboutFile(file, kind), 2 => AboutVolume(file.Share, kind), 3 => EverybodyReads, _ => null };
        if (content is null)
        {
            return type == 1 || type == 2 ? SmbStatus.NotSupported : SmbStatus.InvalidParameter;
        }

        var status = SmbStatus.Success;
        if (content.Length > limit)
        {
            (status, content) = (SmbStatus.BufferOverflow, content[..limit]);
        }

        return new Answer(status, new SmbWriter().U16(9).U16(SmbHead.Size + 8).U32((uint)content.Length).Bytes(content).ToArray());
    }

    private static byte[]? AboutFile(OpenFile file, byte kind)
    {
        const uint ReadAccess = 0x00120089;
        var entry = file.Entry;
        byte[] Basic() => new SmbWriter().Bytes(Times(entry)).U32(Attributes(entry)).U32(0).ToArray();
        byte[] Standard() => new SmbWriter().U64(Allocated(entry)).U64(entry.Size).U32(1).U8(0).U8(entry.IsFolder ? (byte)1 : (byte)0).U16(0).ToArray();
        byte[] Name(string text) => SmbWriter.Text(text) is var bytes ? new SmbWriter().U32((uint)bytes.Length).Bytes(bytes).ToArray() : [];
        return kind switch
        {
            4 => Basic(),
            5 => Standard(),
            6 => new SmbWriter().U64(entry.Number).ToArray(),
            7 => new byte[4],
            8 => new SmbWriter().U32(ReadAccess).ToArray(),
            14 => new byte[8],
            16 or 17 => new byte[4],
            18 => new SmbWriter().Bytes(Basic()).Bytes(Standard()).U64(entry.Number).U32(0).U32(ReadAccess).U64(0).U32(0).U32(0).Bytes(Name("\\" + file.Path)).ToArray(),
            22 => entry.IsFolder ? [] : SmbWriter.Text("::$DATA") is var stream ? new SmbWriter().U32(0).U32((uint)stream.Length).U64(entry.Size).U64(Allocated(entry)).Bytes(stream).ToArray() : null,
            34 => new SmbWriter().Bytes(Times(entry)).U64(Allocated(entry)).U64(entry.Size).U32(Attributes(entry)).U32(0).ToArray(),
            35 => new SmbWriter().U32(Attributes(entry)).U32(0).ToArray(),
            48 => Name(file.Path),
            _ => null,
        };
    }

    private static byte[]? AboutVolume(SharedFolder share, byte kind)
    {
        // everything is in use: whoever wants to write sees at once that there is no room
        const long Units = 1L << 28;
        var (label, system) = (SmbWriter.Text(share.Label[..Math.Min(32, share.Label.Length)]), SmbWriter.Text("ThixRescue"));
        const uint ReadOnlyVolume = 0x00080000, KeepsCase = 2, Unicode = 4;
        return kind switch
        {
            1 => new SmbWriter().U64(0).U32(0x54524553).U32((uint)label.Length).U16(0).Bytes(label).ToArray(),
            3 => new SmbWriter().U64(Units).U64(0).U32(8).U32(512).ToArray(),
            4 => new SmbWriter().U32(7).U32(0x32).ToArray(), // a disk, read-only, elsewhere, mounted
            5 => new SmbWriter().U32(ReadOnlyVolume | KeepsCase | Unicode).U32(255).U32((uint)system.Length).Bytes(system).ToArray(),
            7 => new SmbWriter().U64(Units).U64(0).U64(0).U32(8).U32(512).ToArray(),
            11 => new SmbWriter().U32(512).U32(512).U32(512).U32(512).U32(3).U32(0).U32(0).ToArray(),
            _ => null,
        };
    }

    /// <summary>Who may do what: everybody may read. Who is here has proved the password.</summary>
    private static readonly byte[] EverybodyReads =
    [
        1, 0, 0x04, 0x80, 20, 0, 0, 0, 32, 0, 0, 0, 0, 0, 0, 0, 44, 0, 0, 0,
        1, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, // owner: everybody
        1, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0,
        2, 0, 28, 0, 1, 0, 0, 0, 0, 3, 20, 0, 0xA9, 0x00, 0x12, 0x00, 1, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0,
    ];
}
