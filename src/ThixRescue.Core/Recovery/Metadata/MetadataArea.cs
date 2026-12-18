namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// The part of a disk a detector looks at: the whole disk or one partition. Offsets count from its start. What cannot be read (a defect, past the end) is
/// null, never an exception: the detector then tries the next copy of the metadata.
/// </summary>
internal sealed class MetadataArea(IBlockSource disk, long start, long length)
{
    public const int Sector = 512;

    public long Start { get; } = start;

    public long Length { get; } = length;

    /// <summary>The whole disk: controllers write their metadata only there, never into a partition.</summary>
    public bool IsDisk { get; } = start == 0 && length == disk.Length;

    public int SectorSize { get; } = disk.SectorSize is >= 512 and <= 65536 ? disk.SectorSize : 512;

    /// <summary>The length in whole sectors of 512 bytes (an image may end with a broken one): formats count back from here.</summary>
    public long EvenLength => Length / Sector * Sector;

    /// <summary>Exactly <paramref name="count"/> bytes, or null.</summary>
    public byte[]? Read(long offset, int count)
    {
        if (offset < 0 || count <= 0 || offset > Length - count)
        {
            return null;
        }

        try
        {
            var data = disk.Read(Start + offset, count);
            return data.Length == count ? data : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>The fields of <paramref name="count"/> bytes; without the bytes every field reads as zero.</summary>
    public Fields ReadFields(long offset, int count, bool isBigEndian = false) => new(Read(offset, count) ?? [], isBigEndian);

    /// <summary>The position on the disk (bytes) of an offset in this area; the start of the area when the offset makes no sense.</summary>
    public long ToDisk(long offset) => offset < 0 || offset > long.MaxValue - Start ? Start : Start + offset;
}
