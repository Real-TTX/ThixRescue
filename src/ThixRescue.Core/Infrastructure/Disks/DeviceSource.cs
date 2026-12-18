using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>
/// A whole disk opened for reading (\\.\PhysicalDriveN without the cache of Windows, /dev/rdiskN). A raw device only takes reads whose position and
/// length are whole sectors, into memory aligned to a page: every read goes through a buffer of its own and may start anywhere. There is no way to write:
/// the handle is opened without the right to.
/// </summary>
internal sealed unsafe class DeviceSource : IBlockSource, IDisposable
{
    private const int BufferSize = 1024 * 1024;

    private readonly SafeFileHandle _handle;
    private readonly object _gate = new();
    private readonly byte* _buffer;
    private bool _isDisposed;

    public DeviceSource(SafeFileHandle handle, long length, int sectorSize)
    {
        _handle = handle;
        Length = length;
        SectorSize = sectorSize;
        _buffer = (byte*)NativeMemory.AlignedAlloc(BufferSize, 4096);
    }

    public long Length { get; }

    public int SectorSize { get; }

    public byte[] Read(long offset, int count)
    {
        if (offset < 0 || offset >= Length || count <= 0)
        {
            return [];
        }

        var result = new byte[Math.Min(count, Length - offset)];
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            var done = 0;
            while (done < result.Length)
            {
                var position = offset + done;
                var start = position / SectorSize * SectorSize;
                var skip = (int)(position - start);
                var wanted = Math.Min(BufferSize, (skip + result.Length - done + SectorSize - 1) / SectorSize * SectorSize);
                var read = RandomAccess.Read(_handle, new Span<byte>(_buffer, (int)Math.Min(wanted, Length - start)), start);
                var usable = Math.Min(read - skip, result.Length - done);
                if (usable <= 0)
                {
                    throw new IOException($"The disk ends early at {position}.");
                }

                new ReadOnlySpan<byte>(_buffer + skip, usable).CopyTo(result.AsSpan(done));
                done += usable;
            }
        }

        return result;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            NativeMemory.AlignedFree(_buffer);
            _handle.Dispose();
        }
    }
}

/// <summary>An image file read like a disk.</summary>
internal sealed class FileSource(string path) : IBlockSource, IDisposable
{
    private readonly SafeFileHandle _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

    public long Length { get; } = new FileInfo(path).Length;

    public int SectorSize => 512;

    public byte[] Read(long offset, int count)
    {
        if (offset < 0 || offset >= Length || count <= 0)
        {
            return [];
        }

        var result = new byte[Math.Min(count, Length - offset)];
        var done = 0;
        while (done < result.Length)
        {
            var read = RandomAccess.Read(_handle, result.AsSpan(done), offset + done);
            if (read <= 0)
            {
                return result[..done];
            }

            done += read;
        }

        return result;
    }

    public void Dispose() => _handle.Dispose();
}
