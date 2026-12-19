using ThixRescue.Core.Infrastructure;
using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Business;

/// <summary>
/// The arrays of the known disks, with their letters. Found anew whenever a disk was examined, forgotten or assigned by hand; the letter of an array stays
/// (<see cref="ArrayLabel"/>), because it is printed on labels.
/// </summary>
public static class ArrayService
{
    private static readonly object Gate = new();
    private static IReadOnlyList<FoundArray>? _arrays;
    private static string _signature = "";

    public static IReadOnlyList<FoundArray> List()
    {
        lock (Gate)
        {
            var disks = DiskService.Known;
            var signature = $"{AppPaths.DatabaseFile};{LayoutService.Version};" + string.Join("|", disks.Select(disk => $"{disk.Id:N};{disk.Examined.UtcTicks};{disk.ManualArray};{disk.ManualPlace}"));
            if (_arrays is null || signature != _signature)
            {
                _arrays = Find(disks);
                _signature = signature;
            }

            return _arrays;
        }
    }

    public static FoundArray? Find(string letter) => List().FirstOrDefault(array => array.Letter == letter);

    /// <summary>The array a disk belongs to, and its place in it.</summary>
    public static (FoundArray Array, ArrayMember Member)? Of(Guid diskId)
    {
        foreach (var array in List())
        {
            if (array.Members.FirstOrDefault(member => member.DiskId == diskId) is { } member)
            {
                return (array, member);
            }
        }

        return null;
    }

    /// <summary>
    /// Nothing is ever saved onto a disk that is being rescued: refuses a path on a connected disk that belongs to an array or has defects.
    /// </summary>
    public static void EnsureNoSource(string path, string field = "Target")
    {
        var full = Path.GetFullPath(path);
        var target = DiskService.Entries()
            .Where(entry => entry.Device is { IsFile: false })
            .SelectMany(entry => entry.Device!.Volumes.Where(volume => volume.MountPoint.Length > 0 && IsBelow(full, volume.MountPoint)).Select(volume => (Entry: entry, volume.MountPoint)))
            .OrderByDescending(found => found.MountPoint.Length).Select(found => found.Entry).FirstOrDefault();
        if (target?.Known is { } known && !target.Device!.IsSystem && (Of(known.Id) is not null || known.Verdict == DiskHealth.Bad))
        {
            throw new BusinessException(F("„{0}“ gehört zu den untersuchten Platten. Bitte ein anderes Laufwerk wählen, damit dort nichts überschrieben wird.",
                "“{0}” is one of the examined disks. Please choose another drive, so nothing on it is overwritten.", known.Model), field);
        }
    }

    /// <summary>The path lies on the volume that is mounted there.</summary>
    internal static bool IsBelow(string path, string mountPoint)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = mountPoint.TrimEnd('/', '\\');
        return root.Length == 0 || (path.StartsWith(root, comparison) && (path.Length == root.Length || path[root.Length] is '/' or '\\'));
    }

    private static List<FoundArray> Find(IReadOnlyList<KnownDisk> disks)
    {
        var found = ArrayFinder.Find(disks);
        var labels = RescueStore.LoadLabels();
        var lettered = WithLetters(found, labels, disks);
        var changed = ApplyManual(lettered, disks);
        var next = changed.Select(array => new ArrayLabel(array.Letter, array.Key, [.. array.Members.Select(member => member.DiskId).Order()])).ToList();
        if (!IsEqual(labels, next))
        {
            RescueStore.SaveLabels(next);
        }

        var builds = RescueStore.LoadBuilds();
        return [.. changed.Select(array => LayoutService.Apply(array, builds)).OrderBy(array => array.Letter.Length).ThenBy(array => array.Letter, StringComparer.Ordinal)];
    }

    private static bool IsEqual(List<ArrayLabel> left, List<ArrayLabel> right) =>
        left.Count == right.Count && left.Zip(right).All(pair => pair.First.Letter == pair.Second.Letter && pair.First.Key == pair.Second.Key && pair.First.DiskIds.SequenceEqual(pair.Second.DiskIds));

    /// <summary>The letter an array had – by the id of its metadata, else by most of its disks –, else the next free one, the surest arrays first.</summary>
    private static List<FoundArray> WithLetters(IReadOnlyList<FoundArray> arrays, List<ArrayLabel> labels, IReadOnlyList<KnownDisk> disks)
    {
        var free = labels.ToList();
        var letters = new Dictionary<FoundArray, string>(ReferenceEqualityComparer.Instance);
        void Take(FoundArray array, ArrayLabel? label)
        {
            if (label is not null)
            {
                letters[array] = label.Letter;
                free.Remove(label);
            }
        }

        foreach (var array in arrays.Where(array => array.Key.Length > 0))
        {
            Take(array, free.FirstOrDefault(label => label.Key == array.Key));
        }

        int Common(FoundArray array, ArrayLabel label) => array.Members.Count(member => label.DiskIds.Contains(member.DiskId));
        foreach (var array in arrays.Where(array => !letters.ContainsKey(array)).OrderByDescending(array => free.Select(label => Common(array, label)).DefaultIfEmpty().Max()))
        {
            Take(array, free.Where(label => Common(array, label) > 0).MaxBy(label => Common(array, label)));
        }

        // a letter the person gave by hand is taken, too
        var taken = letters.Values.Concat(disks.Select(disk => disk.ManualArray ?? "")).ToHashSet();
        foreach (var array in arrays.Where(array => !letters.ContainsKey(array)).OrderByDescending(array => array.Certainty).ThenBy(array => array.Name, StringComparer.CurrentCultureIgnoreCase).ThenByDescending(array => array.Size))
        {
            var letter = AllLetters().First(candidate => !taken.Contains(candidate));
            taken.Add(letter);
            letters[array] = letter;
        }

        return [.. arrays.Select(array => array with { Letter = letters[array] })];
    }

    /// <summary>What the person decided goes before everything found.</summary>
    private static List<FoundArray> ApplyManual(List<FoundArray> arrays, IReadOnlyList<KnownDisk> disks)
    {
        foreach (var disk in disks.Where(disk => disk.ManualArray is { Length: > 0 }))
        {
            for (var index = 0; index < arrays.Count; index++)
            {
                arrays[index] = arrays[index] with { Members = [.. arrays[index].Members.Where(member => member.DiskId != disk.Id)] };
            }

            if (disk.ManualArray == KnownDisk.NoArray)
            {
                continue;
            }

            var member = new ArrayMember { DiskId = disk.Id, Place = disk.ManualPlace ?? -1, Certainty = Certainty.Sure, Evidence = EvidenceKind.Manual };
            var target = arrays.FindIndex(array => array.Letter == disk.ManualArray);
            if (target < 0)
            {
                arrays.Add(new FoundArray { Letter = disk.ManualArray!, Certainty = Certainty.Sure, Evidence = EvidenceKind.Manual, Members = [member] });
            }
            else
            {
                arrays[target] = arrays[target] with
                {
                    Members = [.. arrays[target].Members.Append(member).OrderBy(other => other.Role is MemberRole.Active or MemberRole.Failed ? 0 : 1).ThenBy(other => other.Place < 0 ? int.MaxValue : other.Place)],
                };
            }
        }

        arrays.RemoveAll(array => array.Members.Count == 0);
        return arrays;
    }

    private static IEnumerable<string> AllLetters()
    {
        for (var letter = 'A'; letter <= 'Z'; letter++)
        {
            yield return letter.ToString();
        }

        for (var first = 'A'; first <= 'Z'; first++)
        {
            for (var second = 'A'; second <= 'Z'; second++)
            {
                yield return $"{first}{second}";
            }
        }
    }
}
