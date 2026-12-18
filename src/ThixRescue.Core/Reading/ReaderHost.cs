using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Reading;

/// <summary>
/// The elevated reader: "ThixRescue --disk-reader &lt;pipe&gt;", started by the app with administrator rights (UAC on Windows, the password dialog of macOS). It
/// connects to the pipe of the app and answers until the app goes away. It can only read: it opens disks without the right to write, knows no other
/// operation, and hands the bytes over as they are – what they mean is worked out in the app, without rights.
/// </summary>
internal static class ReaderHost
{
    public const string Argument = "--disk-reader";

    public static int Run(string pipeName)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(30_000);
        return Serve(pipe, SystemDisks.List, SystemDisks.Open, SystemDisks.ReadHealth);
    }

    /// <summary>Answers the requests on the pipe until it closes. Every disk has a worker of its own, so a slow one holds nobody up.</summary>
    internal static int Serve(Stream pipe, Func<IReadOnlyList<DiskDevice>> list, Func<string, Recovery.IBlockSource> open, Func<string, HealthReport> readHealth)
    {
        using var reader = new BinaryReader(pipe, Encoding.UTF8, leaveOpen: true);
        using var writer = new BinaryWriter(new BufferedStream(pipe, 1 << 16), Encoding.UTF8, leaveOpen: true);
        var disks = new Dictionary<string, DiskWorker>(StringComparer.OrdinalIgnoreCase);
        void Answer(ReaderResponse response)
        {
            lock (writer)
            {
                try
                {
                    ReaderProtocol.Write(writer, response);
                }
                catch (IOException)
                {
                    // the app went away: the loop below ends
                }
            }
        }

        try
        {
            while (true)
            {
                var request = ReaderProtocol.ReadRequest(reader);
                if (!disks.TryGetValue(request.Disk, out var worker))
                {
                    disks[request.Disk] = worker = new DiskWorker(request.Disk, list, open, readHealth, Answer);
                }

                worker.Add(request);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException)
        {
            // the pipe closed (the app ended) or somebody sent nonsense: the reader ends
        }

        foreach (var worker in disks.Values)
        {
            worker.Dispose();
        }

        return 0;
    }

    /// <summary>One disk: its requests one after the other on a thread of its own.</summary>
    private sealed class DiskWorker : IDisposable
    {
        private readonly BlockingCollection<ReaderRequest> _requests = [];
        private readonly string _disk;
        private readonly Func<IReadOnlyList<DiskDevice>> _list;
        private readonly Func<string, Recovery.IBlockSource> _open;
        private readonly Func<string, HealthReport> _readHealth;
        private readonly Action<ReaderResponse> _answer;
        private Recovery.IBlockSource? _source;
        private int _users;

        public DiskWorker(string disk, Func<IReadOnlyList<DiskDevice>> list, Func<string, Recovery.IBlockSource> open, Func<string, HealthReport> readHealth, Action<ReaderResponse> answer)
        {
            (_disk, _list, _open, _readHealth, _answer) = (disk, list, open, readHealth, answer);
            new Thread(Work) { IsBackground = true, Name = $"Reader {disk}" }.Start();
        }

        public void Add(ReaderRequest request) => _requests.Add(request);

        public void Dispose() => _requests.CompleteAdding();

        private void Work()
        {
            foreach (var request in _requests.GetConsumingEnumerable())
            {
                try
                {
                    _answer(new ReaderResponse(request.Id, true, Do(request)));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException)
                {
                    _answer(new ReaderResponse(request.Id, false, Encoding.UTF8.GetBytes(exception.Message)));
                }
            }

            (_source as IDisposable)?.Dispose();
        }

        private byte[] Do(ReaderRequest request)
        {
            switch (request.Operation)
            {
                case ReaderOperation.Open:
                    Open(request.Offset);
                    var answer = new byte[12];
                    BitConverter.TryWriteBytes(answer.AsSpan(0), _source!.Length);
                    BitConverter.TryWriteBytes(answer.AsSpan(8), _source.SectorSize);
                    return answer;
                case ReaderOperation.Read:
                    return (_source ?? throw new InvalidOperationException("The disk is not open.")).Read(request.Offset, request.Count);
                case ReaderOperation.Health:
                    return JsonSerializer.SerializeToUtf8Bytes(_readHealth(_disk), RescueStore.Json);
                default:
                    if (_users > 0 && --_users == 0)
                    {
                        (_source as IDisposable)?.Dispose();
                        _source = null;
                    }

                    return [];
            }
        }

        /// <summary>Only a disk the system lists, and only the one that was meant: another one may have been plugged in meanwhile.</summary>
        private void Open(long expectedSize)
        {
            var device = _list().FirstOrDefault(candidate => string.Equals(candidate.Id, _disk, StringComparison.OrdinalIgnoreCase)) ?? throw new IOException("The disk is no longer there.");
            if (device.Size != expectedSize)
            {
                throw new IOException("Another disk was plugged in meanwhile.");
            }

            _source ??= _open(_disk);
            _users++;
        }
    }
}
