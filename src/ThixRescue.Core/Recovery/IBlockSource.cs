namespace ThixRescue.Core.Recovery;

/// <summary>
/// Something with sectors that can be read and never written: a disk behind the elevated reader, an image file, a part of one of them. Any position and
/// length may be asked for; the source reads whole sectors by itself.
/// </summary>
public interface IBlockSource
{
    long Length { get; }

    int SectorSize { get; }

    /// <summary>
    /// The bytes from <paramref name="offset"/>; fewer than asked for at the end of the source, none outside of it (also for a negative offset).
    /// An <see cref="IOException"/> means the sectors cannot be read (a defect).
    /// </summary>
    byte[] Read(long offset, int count);
}

/// <summary>This part of an image was not read from its disk yet.</summary>
public sealed class MissingAreaException() : IOException("This part of the image is missing.");

/// <summary>A part of a source (a partition): its bytes count from 0.</summary>
public sealed class BlockRange(IBlockSource source, long start, long length) : IBlockSource
{
    public long Start { get; } = start;

    public long Length { get; } = Math.Max(0, Math.Min(length, source.Length - start));

    public int SectorSize => source.SectorSize;

    public byte[] Read(long offset, int count) =>
        offset < 0 || offset >= Length || count <= 0 ? [] : source.Read(Start + offset, (int)Math.Min(count, Length - offset));
}

/// <summary>Bytes in memory as a source (tests, the sample disks).</summary>
public sealed class MemorySource(byte[] data, int sectorSize = 512) : IBlockSource
{
    public long Length => data.Length;

    public int SectorSize => sectorSize;

    public byte[] Read(long offset, int count) =>
        offset < 0 || offset >= data.Length || count <= 0 ? [] : data.AsSpan((int)offset, (int)Math.Min(count, data.Length - offset)).ToArray();
}
