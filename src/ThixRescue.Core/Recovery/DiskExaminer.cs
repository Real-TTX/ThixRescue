using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery.Metadata;
using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.Recovery;

/// <summary>What reading a disk has shown (everything but who the disk is).</summary>
public sealed record Examination(PartitionTable Table, IReadOnlyList<ContentInfo> Contents, IReadOnlyList<Membership> Memberships, IReadOnlyList<Trace> Traces, Fingerprint Fingerprint, int UnreadableSamples);

/// <summary>
/// Examines one disk: its partition table and file systems, the metadata of RAIDs, the end of the disk (the copy of a foreign partition table) and the samples
/// for the fingerprint. Reads about 60 MB, whatever the size of the disk.
/// </summary>
public static class DiskExaminer
{
    private const int TailSize = 16 * 1024 * 1024;
    private const int ReadSize = 1024 * 1024;

    /// <summary>After so many defects the rest of the samples is left out: a dying disk is not worn out for a fingerprint.</summary>
    private const int MaximumDefects = 100;

    /// <param name="serial">The serial number of the disk: the metadata of Intel names its members by it.</param>
    public static Examination Examine(IBlockSource disk, IProgress<double>? progress, CancellationToken cancellationToken, string serial = "")
    {
        var table = PartitionReader.Read(disk);
        cancellationToken.ThrowIfCancellationRequested();
        var partitions = table.Partitions.Where(partition => partition.Start < disk.Length).ToList();
        var memberships = MetadataScanner.Scan(disk, [.. partitions.Select(partition => (partition.Start, Math.Min(partition.Length, disk.Length - partition.Start)))], serial);
        if (memberships.Count == 0 && PartitionFinder.UsualMembers(disk, table) is { Count: > 0 } lost)
        {
            // the table is gone, the parts of the arrays are not
            memberships = [.. MetadataScanner.Scan(disk, [.. lost.Select(member => (member.Start, member.Size))], serial).Where(membership => lost.Any(member => member.Start == membership.AreaStart)).Select(membership => membership with { IsLost = true })];
        }

        var contents = Contents(disk, partitions);
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(0.05);

        var traces = new List<Trace>();
        if (FindForeignBackup(disk, table, cancellationToken) is { } backup)
        {
            traces.Add(backup);
        }

        progress?.Report(0.1);
        var collector = new TraceCollector();
        var (fingerprint, unreadable) = Sample(disk, collector, progress, cancellationToken);
        traces.AddRange(collector.Found);
        return new Examination(table, contents, memberships, traces, fingerprint, unreadable);
    }

    /// <summary>Only the partition table and what begins in its partitions.</summary>
    internal static (PartitionTable Table, IReadOnlyList<ContentInfo> Contents) ReadTable(IBlockSource disk)
    {
        var table = PartitionReader.Read(disk);
        return (table, Contents(disk, [.. table.Partitions.Where(partition => partition.Start < disk.Length)]));
    }

    private static List<ContentInfo> Contents(IBlockSource disk, List<PartitionInfo> partitions)
    {
        var contents = new List<ContentInfo>();
        if (ContentReader.Read(disk, 0) is { } whole)
        {
            contents.Add(whole);
        }

        foreach (var partition in partitions)
        {
            if (ContentReader.Read(new BlockRange(disk, partition.Start, partition.Length), partition.Start) is { } content)
            {
                contents.Add(content);
            }
        }

        return contents;
    }

    /// <summary>
    /// The last member of a striped array ends with the copy of the GPT of the whole array – somewhere in its last megabytes, before the metadata of the
    /// controller.
    /// </summary>
    private static Trace? FindForeignBackup(IBlockSource disk, PartitionTable table, CancellationToken cancellationToken)
    {
        for (var end = disk.Length; end > Math.Max(0, disk.Length - TailSize); end -= ReadSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = Math.Max(0, end - ReadSize);
            byte[] block;
            try
            {
                block = disk.Read(start, (int)(end - start));
            }
            catch (IOException)
            {
                continue;
            }

            for (var at = block.Length - 512; at >= 0; at -= 512)
            {
                if (block[at] != (byte)'E' || PartitionReader.ReadForeignBackup(block.AsSpan(at, 512), table.SectorSize) is not { } found)
                {
                    continue;
                }

                // the copy of the disk's own table lies exactly where it says
                return found.ClaimedSize - table.SectorSize == start + at ? null : new Trace(TraceKind.BackupGpt, found.DiskGuid, 1, found.ClaimedSize);
            }
        }

        return null;
    }

    private static (Fingerprint Fingerprint, int Unreadable) Sample(IBlockSource disk, TraceCollector collector, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var offsets = Fingerprint.OffsetsFor(disk.Length);
        var hashes = new ulong[offsets.Length * Fingerprint.Words];
        var unreadable = 0;
        for (var index = 0; index < offsets.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hash = hashes.AsSpan(index * Fingerprint.Words, Fingerprint.Words);
            if (unreadable >= MaximumDefects)
            {
                Fingerprint.MarkUnknown(hash);
                continue;
            }

            try
            {
                var sample = disk.Read(offsets[index], Fingerprint.SampleSize);
                Fingerprint.Hash(sample, hash);
                collector.Add(sample);
            }
            catch (MissingAreaException)
            {
                Fingerprint.MarkUnknown(hash); // an image that does not have this part yet: no defect, and no wear to ask for the next
            }
            catch (IOException)
            {
                Fingerprint.MarkUnknown(hash);
                unreadable++;
            }

            if (index % 16 == 0)
            {
                progress?.Report(0.1 + 0.9 * index / offsets.Length);
            }
        }

        progress?.Report(1);
        return (Fingerprint.FromHashes(hashes), unreadable);
    }
}
