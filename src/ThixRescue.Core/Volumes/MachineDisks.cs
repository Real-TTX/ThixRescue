using System.Text.RegularExpressions;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Volumes;

/// <summary>A disk inside of a pool or volume group that is no volume itself: it has partitions, or is a part of something larger. Mostly that of a virtual machine.</summary>
/// <param name="Path">Where it lies, with its own name at the end: "tank/vm-100-disk-0".</param>
public sealed record VirtualDisk(string Path, long Size)
{
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];

    internal IBlockSource? Source { get; init; }
}

/// <summary>The disk of a virtual machine that carries a volume group, a pool or a part of an array.</summary>
internal sealed record MachineDisk(VirtualDisk Disk, PartitionTable Table, IReadOnlyList<Membership> Memberships);

/// <summary>
/// Tells which of these disks belong to one machine. The ids in the metadata alone do not: a machine that was made as a copy of another has the same ones, and the files of the two
/// must never be mixed.
/// </summary>
internal static partial class MachineDisks
{
    /// <summary>"vm-118-disk-1": Proxmox names the disks by the number of the machine.</summary>
    [GeneratedRegex(@"^(?:vm|base)-\d{1,10}(?=-)")]
    private static partial Regex MachineName();

    /// <summary>The disks that are put together with each other. Those of one machine are joined first, then whatever there is only once.</summary>
    public static IReadOnlyList<IReadOnlyList<MachineDisk>> Group(IReadOnlyList<MachineDisk> disks)
    {
        var groups = disks.Select(disk => new List<MachineDisk> { disk }).ToList();
        foreach (var machine in disks.GroupBy(disk => MachineOf(disk.Disk)))
        {
            Join(groups, [.. machine]);
        }

        Join(groups, disks);
        return groups;
    }

    /// <summary>What to call a group: its only disk, the machine, or all of its disks.</summary>
    public static string NameOf(IReadOnlyList<MachineDisk> group) =>
        group.Count > 1 && group.Select(disk => MachineOf(disk.Disk)).Distinct().ToList() is [var machine] ? machine : string.Join(" + ", group.Select(disk => disk.Disk.Path));

    private static string MachineOf(VirtualDisk disk) => MachineName().Match(disk.Name) is { Success: true } match ? disk.Path[..^disk.Name.Length] + match.Value : disk.Path;

    private static void Join(List<List<MachineDisk>> groups, IReadOnlyList<MachineDisk> among)
    {
        foreach (var array in among.SelectMany(disk => MembersOf(disk, among).Select(member => (member.Array, member.Member, Disk: disk))).GroupBy(item => item.Array).ToList())
        {

            var joined = groups.Where(group => array.Any(item => group.Contains(item.Disk))).ToList();
            var members = joined.SelectMany(group => group).SelectMany(disk => MembersOf(disk, among)).ToList();
            if (joined.Count < 2 || members.Distinct().Count() < members.Count)
            {
                continue; // nothing to join, or copies: which part belongs to which cannot be told
            }

            foreach (var other in joined.Skip(1))
            {
                joined[0].AddRange(other);
                groups.Remove(other);
            }
        }
    }

    /// <summary>What a disk is a part of, and which part.</summary>
    private static IEnumerable<(string Array, string Member)> MembersOf(MachineDisk disk, IReadOnlyList<MachineDisk> among)
    {
        foreach (var membership in disk.Memberships)
        {
            var id = membership.ArrayId;
            if (membership.Kind == MetadataKind.Zfs)
            {
                id = id.StartsWith("single:", StringComparison.Ordinal) ? "" : id.Split(':')[0]; // the pool, not the part of it
            }
            else if (membership is { Kind: MetadataKind.Lvm, Role: MemberRole.Unknown })
            {
                // a physical volume without the text of its group: the others name it
                id = among.SelectMany(other => other.Memberships).FirstOrDefault(other => other is { Kind: MetadataKind.Lvm, Role: MemberRole.Active } && other.MemberIds.Contains(membership.MemberId))?.ArrayId ?? "";
            }

            if (id.Length > 0)
            {
                yield return ($"{membership.Kind}:{id}", membership.MemberId.Length > 0 ? membership.MemberId : $"{membership.Place}");
            }
        }
    }
}
