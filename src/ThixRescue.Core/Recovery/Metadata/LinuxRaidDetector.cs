using ThixRescue.Core.Models;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>A superblock of md and when its array was created (seconds since 1970).</summary>
internal readonly record struct LinuxRaidFind(Membership Membership, ulong Created);

/// <summary>
/// Linux md in an area. The versions of the superblock lie at different places, so one of an earlier array may have survived: like mdadm, the array that was
/// created last counts.
/// </summary>
internal static class LinuxRaidDetector
{
    public static IEnumerable<Membership> Detect(MetadataArea area) =>
        LinuxRaidSuperblock1.Find(area).Concat(LinuxRaidSuperblock0.Find(area)).OrderByDescending(find => find.Created).Select(find => find.Membership).Take(1);
}
