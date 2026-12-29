using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Models;

namespace ThixRescue.Core.Reading;

/// <summary>
/// The process that asks disks behind docks and SAS controllers for their SMART values: "ThixRescue --smart-reader &lt;pipe&gt;", started with administrator rights when the person wants it, gone with the app.
/// It stands apart from the reader (<see cref="ReaderHost"/>), because Windows only passes such questions on through a handle that may write. It can do this one thing: it takes the name of a disk, never a
/// command, and sends nothing but the reading commands of <see cref="SmartCommand"/>.
/// </summary>
internal static class SmartHost
{
    public const string Argument = "--smart-reader";

    public static int Run(string pipeName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 1;
        }

        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(30_000);
        return Serve(pipe, SystemDisks.List, Ask);
    }

    /// <summary>Answers until the pipe closes. Every question has a thread of its own, so a disk that hangs holds no other up.</summary>
    internal static int Serve(Stream pipe, Func<IReadOnlyList<DiskDevice>> list, Func<DiskDevice, HealthReport> ask)
    {
        using var reader = new BinaryReader(pipe, Encoding.UTF8, leaveOpen: true);
        using var writer = new BinaryWriter(new BufferedStream(pipe, 1 << 16), Encoding.UTF8, leaveOpen: true);
        try
        {
            while (true)
            {
                var request = ReaderProtocol.ReadRequest(reader);
                new Thread(() => Answer(request)) { IsBackground = true, Name = $"SMART {request.Disk}" }.Start();
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException)
        {
            // the app ended, or somebody sent nonsense
        }

        return 0;

        void Answer(ReaderRequest request)
        {
            ReaderResponse response;
            try
            {
                response = new ReaderResponse(request.Id, true, JsonSerializer.SerializeToUtf8Bytes(ask(Find(request, list())), RescueStore.Json));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                response = new ReaderResponse(request.Id, false, Encoding.UTF8.GetBytes(exception.Message));
            }

            lock (writer)
            {
                try
                {
                    ReaderProtocol.Write(writer, response);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException)
                {
                    // the app went away
                }
            }
        }
    }

    /// <summary>Only a disk the system lists, only the one that was meant, and only one whose connection hides its values.</summary>
    private static DiskDevice Find(ReaderRequest request, IReadOnlyList<DiskDevice> disks)
    {
        if (request.Operation != ReaderOperation.Health)
        {
            throw new InvalidOperationException("This process only asks for SMART values.");
        }

        var device = disks.FirstOrDefault(candidate => string.Equals(candidate.Id, request.Disk, StringComparison.OrdinalIgnoreCase)) ?? throw new IOException("The disk is no longer there.");
        return device.Size != request.Offset ? throw new IOException("Another disk was plugged in meanwhile.")
            : SmartReader.MayAskDirectly(device) ? device : throw new IOException("This disk is not asked directly.");
    }

    private static HealthReport Ask(DiskDevice device)
    {
        if (OperatingSystem.IsLinux())
        {
            using var linux = LinuxSmartPort.Open(device.Id);
            return linux is null ? new HealthReport() : SmartReader.ReadDirectly(linux, device.Bus);
        }

        if (!OperatingSystem.IsWindows() || WindowsSmartPort.Open(device.Id) is not { } port)
        {
            return new HealthReport();
        }

        using (port)
        {
            return SmartReader.ReadDirectly(port, device.Bus);
        }
    }
}

/// <summary>The app's way to <see cref="SmartHost"/>: started once the window is on the screen (or by "SMART neu lesen"), then it serves every disk until ThixRescue ends.</summary>
internal static class SmartAccess
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static ReaderClient? _client;

    /// <summary>Tests: the pipe to a host of their own. No test starts the real one.</summary>
    internal static Func<Stream>? ConnectForTests { get; set; }

    /// <summary>The snapshots and the self test: the person says no (true), and the real process never starts there.</summary>
    internal static Func<bool>? DeclineForTests { get; set; }

    /// <summary>macOS has no such questions for a program.</summary>
    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || ConnectForTests is not null;

    public static bool IsRunning => _client is { IsClosed: false };

    /// <summary>Starts the process if it does not run yet (one question of Windows).</summary>
    public static async Task ConnectAsync(CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (DeclineForTests?.Invoke() == true)
            {
                throw new BusinessException(WithoutRights);
            }

            if (!IsRunning)
            {
                _client = new ReaderClient(ConnectForTests?.Invoke() ?? await DiskAccess.StartHelperAsync(SmartHost.Argument, "", WithoutRights, cancellationToken));
            }
        }
        catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new BusinessException(F("Der Hilfsprozess ließ sich nicht starten: {0}", "The helper process could not be started: {0}", exception.Message));
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Asks a disk; the process has to run.</summary>
    public static HealthReport Ask(DiskDevice device) => (_client ?? throw new ReaderLostException()).AskHealth(device);

    public static void Close()
    {
        _client?.Dispose();
        _client = null;
    }

    private static string WithoutRights => T("Ohne Administratorrechte kann ThixRescue die Platten nicht direkt fragen.", "Without administrator rights ThixRescue cannot ask the disks directly.");
}
