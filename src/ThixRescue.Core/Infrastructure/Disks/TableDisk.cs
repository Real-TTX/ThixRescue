using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ThixRescue.Core.Reading;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Infrastructure.Disks;

/// <summary>
/// A disk whose partition table is written (only in the process of <see cref="TableWriterHost"/>): read through the ordinary source, written through a handle of its own that takes
/// nothing but whole sectors at the places of a table.
/// </summary>
internal sealed unsafe class TableDisk(DeviceSource source, SafeFileHandle handle, Action<SafeFileHandle> finish) : ITableDisk
{
    public long Length => source.Length;

    public int SectorSize => source.SectorSize;

    public byte[] Read(long offset, int count) => source.Read(offset, count);

    public void Write(long offset, byte[] data)
    {
        if (!TableBuilder.IsTableArea(offset, data.Length, Length) || offset % SectorSize != 0 || data.Length % SectorSize != 0)
        {
            throw new IOException("Only the partition table is ever written.");
        }

        // a raw device wants memory aligned to a page
        var buffer = (byte*)NativeMemory.AlignedAlloc((nuint)data.Length, 4096);
        try
        {
            data.CopyTo(new Span<byte>(buffer, data.Length));
            RandomAccess.Write(handle, new ReadOnlySpan<byte>(buffer, data.Length), offset);
        }
        finally
        {
            NativeMemory.AlignedFree(buffer);
        }
    }

    public void Finish() => finish(handle);

    public void Dispose()
    {
        handle.Dispose();
        source.Dispose();
    }
}
