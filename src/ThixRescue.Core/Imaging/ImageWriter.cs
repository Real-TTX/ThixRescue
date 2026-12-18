using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace ThixRescue.Core.Imaging;

/// <summary>The image file could not be written (the drive is full, the network is gone) – not a defect of the disk.</summary>
internal sealed class TargetException(IOException inner) : Exception(inner.Message, inner)
{
    /// <summary>ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL, ENOSPC.</summary>
    public bool IsFull => (inner.HResult & 0xFFFF) is 112 or 39 or 28 && (OperatingSystem.IsWindows() ? (inner.HResult & 0xFFFF) != 28 : (inner.HResult & 0xFFFF) == 28);
}

/// <summary>
/// Writes the image on a thread of its own, so the disk goes on reading meanwhile. Empty blocks are left out: the file is as large as the disk from the start
/// and reads as zeros there, and on NTFS and APFS it only takes the space of what was written. A block counts as done in the map when it is written; the map
/// is only saved after the file was flushed, so it never promises more than is there.
/// </summary>
internal sealed class ImageWriter : IDisposable
{
    private const int QueuedBlocks = 32;

    /// <summary>Tests: the error of writing at a place, null for none.</summary>
    internal static Func<long, IOException?>? FailWriteForTests { get; set; }

    private readonly Channel<(long Offset, byte[] Data)> _queue = Channel.CreateBounded<(long, byte[])>(QueuedBlocks);
    private readonly SafeFileHandle _file;
    private readonly RescueMap _map;
    private readonly string _path;
    private readonly Task _work;
    private long _queued;
    private long _written;
    private volatile TargetException? _failure;

    public ImageWriter(string path, RescueMap map)
    {
        (_path, _map) = (path, map);
        try
        {
            _file = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            if (RandomAccess.GetLength(_file) != map.Length)
            {
                MakeSparse(_file);
                RandomAccess.SetLength(_file, map.Length);
            }
        }
        catch (IOException exception)
        {
            _file?.Dispose();
            throw new TargetException(exception);
        }

        _work = Task.Factory.StartNew(WorkAsync, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    public void Write(long offset, byte[] data)
    {
        Check();
        Interlocked.Increment(ref _queued);
        if (!_queue.Writer.TryWrite((offset, data)))
        {
            _queue.Writer.WriteAsync((offset, data)).AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>Waits until everything handed over is in the file and in the map.</summary>
    public void Drain()
    {
        while (Interlocked.Read(ref _written) < Interlocked.Read(ref _queued))
        {
            Thread.Sleep(1);
        }

        Check();
    }

    /// <summary>Everything to the drive, then the map that says so. After a failed write, too: what is in the map was written before.</summary>
    public void SaveMap()
    {
        TargetException? failure = null;
        try
        {
            Drain();
        }
        catch (TargetException exception)
        {
            failure = exception;
        }

        try
        {
            RandomAccess.FlushToDisk(_file);
            _map.Save(RescueMap.PathFor(_path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            failure ??= new TargetException(exception as IOException ?? new IOException(exception.Message, exception));
        }

        if (failure is not null)
        {
            throw failure;
        }
    }

    public byte[] Read(long offset, int count)
    {
        var data = new byte[count];
        var done = 0;
        while (done < count && RandomAccess.Read(_file, data.AsSpan(done), offset + done) is var read and > 0)
        {
            done += read;
        }

        return data;
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _work.Wait();
        _file.Dispose();
    }

    private void Check()
    {
        if (_failure is { } failure)
        {
            throw failure;
        }
    }

    private async Task WorkAsync()
    {
        await foreach (var (offset, data) in _queue.Reader.ReadAllAsync())
        {
            if (_failure is null)
            {
                try
                {
                    if (FailWriteForTests?.Invoke(offset) is { } failure)
                    {
                        throw failure;
                    }

                    if (data.AsSpan().IndexOfAnyExcept((byte)0) >= 0)
                    {
                        RandomAccess.Write(_file, data, offset);
                    }

                    _map.Set(offset, data.Length, AreaState.Done);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _failure = new TargetException(exception as IOException ?? new IOException(exception.Message, exception));
                }
            }

            Interlocked.Increment(ref _written);
        }
    }

    /// <summary>NTFS only leaves out what was never written when the file is marked; elsewhere the mark is refused, which changes nothing but the space.</summary>
    private static void MakeSparse(SafeFileHandle file)
    {
        if (OperatingSystem.IsWindows())
        {
            SetSparse(file);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void SetSparse(SafeFileHandle file) => DeviceIoControl(file, 0x000900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);
}
