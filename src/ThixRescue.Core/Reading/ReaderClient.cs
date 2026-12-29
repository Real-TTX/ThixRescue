using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Reading;

/// <summary>An open disk: its sectors and its SMART values. Dispose closes it.</summary>
internal interface IOpenDisk : IBlockSource, IDisposable
{
    HealthReport ReadHealth();
}

/// <summary>
/// The app's end of the pipe to the elevated reader (<see cref="ReaderHost"/>) or to <see cref="SmartHost"/>: many requests may be on their way at once, the answers find them by their id.
/// </summary>
internal sealed class ReaderClient : IDisposable
{
    private readonly ConcurrentDictionary<int, TaskCompletionSource<ReaderResponse>> _waiting = new();
    private readonly Stream _pipe;
    private readonly BinaryWriter _writer;
    private int _lastId;
    private volatile bool _isClosed;

    public ReaderClient(Stream pipe)
    {
        _pipe = pipe;
        _writer = new BinaryWriter(new BufferedStream(pipe, 4096), Encoding.UTF8, leaveOpen: true);
        new Thread(Listen) { IsBackground = true, Name = "ThixRescue reader pipe" }.Start();
    }

    public bool IsClosed => _isClosed;

    public IOpenDisk Open(DiskDevice device)
    {
        var answer = Ask(ReaderOperation.Open, device.Id, device.Size);
        return new RemoteDisk(this, device.Id, BitConverter.ToInt64(answer, 0), BitConverter.ToInt32(answer, 8));
    }

    /// <summary>The SMART values from the process that asks disks directly (<see cref="SmartHost"/>); nothing is opened before.</summary>
    public HealthReport AskHealth(DiskDevice device) => JsonSerializer.Deserialize<HealthReport>(Ask(ReaderOperation.Health, device.Id, device.Size), RescueStore.Json) ?? new HealthReport();

    public void Dispose()
    {
        _isClosed = true;
        _pipe.Dispose();
    }

    private byte[] Ask(ReaderOperation operation, string disk, long offset = 0, int count = 0)
    {
        var id = Interlocked.Increment(ref _lastId);
        var completion = new TaskCompletionSource<ReaderResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = completion;
        try
        {
            lock (_writer)
            {
                ObjectDisposedException.ThrowIf(_isClosed, this);
                ReaderProtocol.Write(_writer, new ReaderRequest(id, operation, disk, offset, count));
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            _waiting.TryRemove(id, out _);
            throw new ReaderLostException();
        }

        if (_isClosed)
        {
            FailAll(); // the pipe closed between the check and the question
        }

        var response = completion.Task.GetAwaiter().GetResult();
        return response.IsSuccess ? response.Data : throw new IOException(response.Error);
    }

    private void Listen()
    {
        try
        {
            using var reader = new BinaryReader(_pipe, Encoding.UTF8, leaveOpen: true);
            while (true)
            {
                var response = ReaderProtocol.ReadResponse(reader);
                if (_waiting.TryRemove(response.Id, out var completion))
                {
                    completion.TrySetResult(response);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException or OperationCanceledException)
        {
            _isClosed = true;
            FailAll();
        }
    }

    private void FailAll()
    {
        foreach (var id in _waiting.Keys)
        {
            if (_waiting.TryRemove(id, out var completion))
            {
                completion.TrySetException(new ReaderLostException());
            }
        }
    }

    private sealed class RemoteDisk(ReaderClient client, string id, long length, int sectorSize) : IOpenDisk
    {
        public long Length => length;

        public int SectorSize => sectorSize;

        public byte[] Read(long offset, int count)
        {
            if (offset < 0 || offset >= length || count <= 0)
            {
                return [];
            }

            var wanted = (int)Math.Min(count, length - offset);
            if (wanted <= ReaderProtocol.MaximumRead)
            {
                return client.Ask(ReaderOperation.Read, id, offset, wanted);
            }

            var result = new byte[wanted];
            for (var done = 0; done < wanted; done += ReaderProtocol.MaximumRead)
            {
                client.Ask(ReaderOperation.Read, id, offset + done, Math.Min(ReaderProtocol.MaximumRead, wanted - done)).CopyTo(result, done);
            }

            return result;
        }

        public HealthReport ReadHealth() => JsonSerializer.Deserialize<HealthReport>(client.Ask(ReaderOperation.Health, id), RescueStore.Json) ?? new HealthReport();

        public void Dispose()
        {
            try
            {
                client.Ask(ReaderOperation.Close, id);
            }
            catch (IOException)
            {
                // the reader is gone, and the disk is closed with it
            }
        }
    }
}

/// <summary>The elevated reader ended (or was ended) while it was needed.</summary>
internal sealed class ReaderLostException() : IOException("The reader process ended.");

/// <summary>
/// Opens disks for the app. An image file is read directly; a real disk needs administrator rights: the first one starts the elevated reader – one question
/// of Windows or macOS –, which then serves every further disk until ThixRescue ends.
/// </summary>
internal static class DiskAccess
{
    /// <summary>The time the person has to confirm UAC or type the password.</summary>
    private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromMinutes(3);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static ReaderClient? _client;

    /// <summary>Tests: the disks instead of those of the system.</summary>
    internal static Func<DiskDevice, IOpenDisk>? OpenForTests { get; set; }

    /// <summary>Opening a real disk will ask for administrator rights.</summary>
    public static bool NeedsRights => _client is not { IsClosed: false } && !IsElevated && OpenForTests is null;

    public static bool IsElevated
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }

            return geteuid() == 0;
        }
    }

    public static async Task<IOpenDisk> OpenAsync(DiskDevice device, CancellationToken cancellationToken)
    {
        if (OpenForTests is { } open)
        {
            return open(device);
        }

        if (device.IsFile)
        {
            return new LocalDisk(Imaging.ImageSources.Open(device.Id), () => new HealthReport());
        }

        if (IsElevated)
        {
            return new LocalDisk(SystemDisks.Open(device.Id), () => SystemDisks.ReadHealth(device.Id));
        }

        var client = await ConnectAsync(cancellationToken);
        return await Task.Run(() => client.Open(device), cancellationToken);
    }

    /// <summary>Ends the reader (ThixRescue ends).</summary>
    public static void Close()
    {
        _client?.Dispose();
        _client = null;
    }

    private static async Task<ReaderClient> ConnectAsync(CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            return _client is { IsClosed: false } ? _client : _client = await StartAsync(cancellationToken);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<ReaderClient> StartAsync(CancellationToken cancellationToken) =>
        new(await StartHelperAsync(ReaderHost.Argument, T("ThixRescue möchte Platten lesen. Geschrieben wird nichts.", "ThixRescue wants to read disks. Nothing is written."), WithoutRights, cancellationToken));

    /// <summary>Starts this program with administrator rights as a helper and waits until it has connected to a pipe of its own.</summary>
    /// <param name="prompt">What macOS says above the password (Windows shows its own text).</param>
    /// <param name="refusal">The message when the person says no.</param>
    internal static async Task<Stream> StartHelperAsync(string argument, string prompt, string refusal, CancellationToken cancellationToken)
    {
        var pipeName = OperatingSystem.IsWindows() ? $"thixrescue-{Guid.NewGuid():N}" : Path.Combine("/tmp", $"thixrescue-{Guid.NewGuid():N}");
        var options = PipeOptions.Asynchronous | (OperatingSystem.IsWindows() ? PipeOptions.CurrentUserOnly : PipeOptions.None);
        var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, options, 1 << 20, 1 << 16);
        try
        {
            using var starter = StartElevated(prompt, argument, pipeName);
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waiting.CancelAfter(ConfirmTimeout);
            var connect = server.WaitForConnectionAsync(waiting.Token);
            var exit = starter is null ? Task.Delay(Timeout.Infinite, waiting.Token) : starter.WaitForExitAsync(waiting.Token);
            if (await Task.WhenAny(connect, exit) != connect || !connect.IsCompletedSuccessfully)
            {
                await waiting.CancelAsync();
                cancellationToken.ThrowIfCancellationRequested();
                throw new BusinessException(refusal);
            }

            return server;
        }
        catch (Exception exception)
        {
            await server.DisposeAsync();
            if (exception is System.ComponentModel.Win32Exception { NativeErrorCode: 1223 })
            {
                throw new BusinessException(refusal);
            }

            throw;
        }
    }

    internal static string WithoutRights => T("Ohne Administratorrechte kann ThixRescue keine Platten lesen. Es wurde nichts untersucht.",
        "Without administrator rights ThixRescue cannot read disks. Nothing was examined.");

    /// <summary>This program once more with administrator rights: Windows asks (UAC), macOS and Linux want the password. Throws Win32Exception 1223 when declined.</summary>
    internal static Process? StartElevated(string prompt, params string[] arguments)
    {
        var program = Environment.ProcessPath ?? throw new InvalidOperationException("The program path is unknown.");
        if (OperatingSystem.IsWindows())
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            // a development run with "dotnet ThixRescue.dll": then the dll is the first argument
            if (Path.GetFileNameWithoutExtension(program).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "ThixRescue.dll"));
            }

            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            return Process.Start(start);
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxDisks.StartAsRoot(arguments);
        }

        var command = $"{ShellQuote(program)} {string.Join(' ', arguments.Select(ShellQuote))} >/dev/null 2>&1";
        var script = $"do shell script \"{AppleScriptEscape(command)}\" with prompt \"{AppleScriptEscape(prompt)}\" with administrator privileges";
        var osascript = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        osascript.ArgumentList.Add("-e");
        osascript.ArgumentList.Add(script);
        return Process.Start(osascript);
    }

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string AppleScriptEscape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    [DllImport("libc")]
    private static extern uint geteuid();

    private sealed class LocalDisk(IBlockSource source, Func<HealthReport> readHealth) : IOpenDisk
    {
        public long Length => source.Length;

        public int SectorSize => source.SectorSize;

        public byte[] Read(long offset, int count) => source.Read(offset, count);

        public HealthReport ReadHealth() => readHealth();

        public void Dispose() => (source as IDisposable)?.Dispose();
    }
}
