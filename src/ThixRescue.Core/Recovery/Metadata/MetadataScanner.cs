using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// Looks for the metadata with which RAID systems, NAS and volume managers mark their member disks, and tells what it says. Only reads, a few MB in all (32 MB
/// more at the end of a disk without DDF), and takes damaged content as "not there".
/// </summary>
public static class MetadataScanner
{
    /// <summary>
    /// The memberships of the disk and of its partitions, in the order of their position. A volume group or file system that lies inside of an array is
    /// reported next to the array: it shows through on some of the members.
    /// </summary>
    /// <param name="disk">The disk or image.</param>
    /// <param name="partitions">Its partitions (bytes); without them only the disk itself is looked at.</param>
    /// <param name="serial">The serial number of the disk. Intel RST stores the same on all members: only the serial number tells the place of this one.</param>
    public static IReadOnlyList<Membership> Scan(IBlockSource disk, IReadOnlyList<(long Start, long Length)> partitions, string serial = "") => Scan(disk, partitions, area => Detect(area, serial));

    /// <summary>The same for the disk of a virtual machine: it never hung on a RAID controller, so only what systems write themselves is looked for – a few KB instead of megabytes.</summary>
    internal static IReadOnlyList<Membership> ScanVirtual(IBlockSource disk, IReadOnlyList<(long Start, long Length)> partitions) => Scan(disk, partitions, DetectSoftware);

    private static IReadOnlyList<Membership> Scan(IBlockSource disk, IReadOnlyList<(long Start, long Length)> partitions, Func<MetadataArea, IEnumerable<Membership>> detect)
    {
        var found = new List<Membership>();

        // What lies at the end of the last partition may lie at the end of the disk, too. The smallest area that fits has it, so the disk comes last.
        foreach (var area in Areas(disk, partitions))
        {
            foreach (var membership in detect(area))
            {
                if (!found.Exists(known => IsSame(known, membership)))
                {
                    found.Add(membership);
                }
            }
        }

        return [.. found.OrderBy(membership => membership.AreaStart).ThenByDescending(membership => membership.AreaLength)];
    }

    private static List<MetadataArea> Areas(IBlockSource disk, IReadOnlyList<(long Start, long Length)> partitions)
    {
        var areas = partitions
            .Where(partition => partition.Start >= 0 && partition.Start < disk.Length && partition.Length > 0)
            .Select(partition => (partition.Start, Length: Math.Min(partition.Length, disk.Length - partition.Start)))
            .Distinct()
            .OrderBy(partition => partition.Length)
            .Select(partition => new MetadataArea(disk, partition.Start, partition.Length))
            .Where(area => !area.IsDisk);
        return [.. areas, new MetadataArea(disk, 0, disk.Length)];
    }

    private static IEnumerable<Membership> Detect(MetadataArea area, string serial) =>
    [
        .. LinuxRaidDetector.Detect(area),
        .. LvmDetector.Detect(area),
        .. DdfDetector.Detect(area),
        .. IntelRstDetector.Detect(area, serial),
        .. ZfsDetector.Detect(area),
        .. BtrfsDetector.Detect(area),
        .. AppleFusionDetector.Detect(area),
        .. DynamicDiskDetector.Detect(area),
        .. StorageSpacesDetector.Detect(area),
        .. AdaptecDetector.Detect(area),
        .. HighpointDetector.Detect(area),
        .. JMicronDetector.Detect(area),
        .. LsiMegaRaidDetector.Detect(area),
        .. NvidiaDetector.Detect(area),
        .. PromiseDetector.Detect(area),
        .. SiliconImageDetector.Detect(area),
        .. ViaDetector.Detect(area),
    ];

    private static IEnumerable<Membership> DetectSoftware(MetadataArea area) =>
        [.. LinuxRaidDetector.Detect(area), .. LvmDetector.Detect(area), .. ZfsDetector.Detect(area), .. BtrfsDetector.Detect(area), .. DynamicDiskDetector.Detect(area), .. StorageSpacesDetector.Detect(area)];

    /// <summary>Found before in a smaller area that lies in this one.</summary>
    private static bool IsSame(Membership known, Membership found) =>
        known.Kind == found.Kind && known.ArrayId == found.ArrayId && known.MemberId == found.MemberId
        && known.AreaStart >= found.AreaStart && known.AreaStart + known.AreaLength <= found.AreaStart + found.AreaLength;
}
