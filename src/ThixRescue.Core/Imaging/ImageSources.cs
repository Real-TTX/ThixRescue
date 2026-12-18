using DiscUtils.Streams;
using ThixRescue.Core.Infrastructure.Disks;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Imaging;

/// <summary>
/// Opens an image file as a source of sectors: a raw image with its map (what is missing in it says so instead of pretending to be empty), or the virtual disk of
/// a machine (VHDX, VHD, VMDK). Only reads.
/// </summary>
public static class ImageSources
{
    /// <summary>The extensions offered when an image is opened.</summary>
    public static IReadOnlyList<string> Patterns { get; } = ["*.img", "*.dd", "*.raw", "*.bin", "*.001", "*.vhdx", "*.vhd", "*.vmdk"];

    /// <summary>A virtual disk: its file is smaller or larger than the disk in it.</summary>
    public static bool IsVirtual(string path) => Path.GetExtension(path).ToLowerInvariant() is ".vhdx" or ".vhd" or ".vmdk";

    /// <summary>The image as a source; dispose it. An <see cref="IOException"/> means it cannot be read.</summary>
    public static IBlockSource Open(string path)
    {
        if (IsVirtual(path))
        {
            return new VirtualDiskSource(path);
        }

        var file = new FileSource(path);
        return RescueMap.Load(RescueMap.PathFor(path), file.Length) is { } map ? new MappedSource(file, map) : file;
    }

    /// <summary>The size of the disk in the image; 0 when it cannot be read.</summary>
    public static long SizeOf(string path)
    {
        if (!IsVirtual(path))
        {
            return new FileInfo(path).Length;
        }

        try
        {
            using var disk = new VirtualDiskSource(path);
            return disk.Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>A raw image that knows its gaps.</summary>
    private sealed class MappedSource(FileSource file, RescueMap map) : IBlockSource, IDisposable
    {
        private readonly int _sectorSize = map.Facts.TryGetValue("sector", out var text) && text == "4096" ? 4096 : 512;

        public long Length => file.Length;

        public int SectorSize => _sectorSize;

        public byte[] Read(long offset, int count)
        {
            var length = Math.Min(count, Length - offset);
            if (offset < 0 || length <= 0 || map.IsDone(offset, length))
            {
                return file.Read(offset, count);
            }

            // a defect anywhere in it is a defect, as on the disk; else this part was just not read yet
            var bad = map.Next(AreaState.Bad, offset);
            throw bad is { } area && area.Start < offset + length ? new IOException("This part of the disk could not be read.") : new MissingAreaException();
        }

        public void Dispose() => file.Dispose();
    }

    /// <summary>The disk inside a VHDX, VHD or VMDK.</summary>
    private sealed class VirtualDiskSource : IBlockSource, IDisposable
    {
        private readonly DiscUtils.VirtualDisk _disk;
        private readonly SparseStream _content;
        private readonly object _gate = new();

        public VirtualDiskSource(string path)
        {
            DiscUtils.VirtualDisk? disk = null;
            try
            {
                disk = Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".vhdx" => new DiscUtils.Vhdx.Disk(path, FileAccess.Read),
                    ".vhd" => new DiscUtils.Vhd.Disk(path, FileAccess.Read),
                    _ => new DiscUtils.Vmdk.Disk(path, FileAccess.Read),
                };
                _disk = disk;
                _content = disk.Content;
                Length = _content.Length;
                SectorSize = disk.SectorSize is 4096 ? 4096 : 512;
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or UnauthorizedAccessException))
            {
                disk?.Dispose();
                throw new IOException($"The virtual disk cannot be read: {exception.Message}", exception);
            }
        }

        public long Length { get; }

        public int SectorSize { get; }

        public byte[] Read(long offset, int count)
        {
            if (offset < 0 || offset >= Length || count <= 0)
            {
                return [];
            }

            var data = new byte[Math.Min(count, Length - offset)];
            lock (_gate)
            {
                try
                {
                    _content.Position = offset;
                    _content.ReadExactly(data);
                }
                catch (Exception exception) when (exception is not (IOException or OutOfMemoryException))
                {
                    throw new IOException($"The virtual disk is damaged: {exception.Message}", exception);
                }
            }

            return data;
        }

        public void Dispose() => _disk.Dispose();
    }
}
