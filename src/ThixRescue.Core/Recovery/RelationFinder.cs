using System.Numerics;

namespace ThixRescue.Core.Recovery;

/// <summary>Disks (by their index) whose contents depend on each other, with the votes of the samples.</summary>
/// <param name="Disks">The members, ascending.</param>
/// <param name="IsMirror">All of them are equal (RAID 1, a pair of RAID 10).</param>
/// <param name="Windows">The samples at which every member says something.</param>
/// <param name="WholeHits">At how many of them the XOR of all members is zero (a mirror: at how many they are equal).</param>
/// <param name="AllButOneHits">At how many of them the XOR of all members but one is zero (RAID 6: the one holds Q).</param>
/// <param name="Leavers">How many different members were the one that was left out.</param>
/// <param name="Hits">All samples that speak for the group, also those where a member is empty.</param>
public sealed record Relation(IReadOnlyList<int> Disks, bool IsMirror, int Windows, int WholeHits, int AllButOneHits, int Leavers, int Hits);

/// <summary>
/// Finds which disks belong together from their fingerprints alone. Seen over GF(2), the samples of all disks at one place are vectors; every redundancy is a
/// set of them whose XOR is zero: two equal disks (RAID 1), all members (RAID 5), all but the one with Q (RAID 6). Those sets are the null space, and one
/// elimination per place finds them – for any number of mixed disks, without trying combinations. Many places vote.
/// </summary>
public static class RelationFinder
{
    /// <summary>The largest pile that is compared at once (a set of disks is one 128-bit number; the hash has 256 bits).</summary>
    public const int MaximumDisks = 128;

    /// <summary>Below this place lie the partition tables and, on a NAS disk, the system partitions: equal on disks of different arrays.</summary>
    private const long SystemArea = 16L << 30;

    private const long LargeDisk = 64L << 30;

    private const int MinimumVotes = 6;

    /// <summary>A mirror is equal at nearly every place; below that it may as well be a clone.</summary>
    public const double NearlyEverywhere = 0.9;

    public static IReadOnlyList<Relation> Find(IReadOnlyList<(Fingerprint Fingerprint, long Size)> disks)
    {
        if (disks.Count < 2)
        {
            return [];
        }

        if (disks.Count > MaximumDisks)
        {
            throw new ArgumentOutOfRangeException(nameof(disks), $"At most {MaximumDisks} disks can be compared at once.");
        }

        // large disks first without their system area; what stays alone there (an array with little data) is compared over the whole disk
        var found = Find(disks, index => disks[index].Size >= LargeDisk ? SystemArea : 0);
        var placed = found.SelectMany(relation => relation.Disks).ToHashSet();
        if (disks.All(disk => disk.Size < LargeDisk))
        {
            return found;
        }

        var rest = Enumerable.Range(0, disks.Count).Where(index => !placed.Contains(index)).ToList();
        var late = rest.Count < 2 ? [] : Find([.. rest.Select(index => disks[index])], _ => 1L << 30);
        return [.. found, .. late.Select(relation => relation with { Disks = [.. relation.Disks.Select(index => rest[index])] })];
    }

    private static List<Relation> Find(IReadOnlyList<(Fingerprint Fingerprint, long Size)> disks, Func<int, long> startOf)
    {
        var offsets = Fingerprint.OffsetsFor(disks.Max(disk => disk.Size));
        var votes = new Dictionary<UInt128, List<int>>();
        var speaking = new List<UInt128>();
        var starts = Enumerable.Range(0, disks.Count).Select(startOf).ToArray();
        var pairs = ComparePairs(disks, starts);
        var mirrors = pairs.Where(IsStrict).Select(pair => (pair.Left, pair.Right)).ToHashSet();
        for (var sample = 0; sample < offsets.Length; sample++)
        {
            UInt128 alive = 0;
            for (var disk = 0; disk < disks.Count; disk++)
            {
                if (offsets[sample] >= starts[disk] && !disks[disk].Fingerprint.IsBlank(sample) && !disks[disk].Fingerprint.IsUnknown(sample))
                {
                    alive |= UInt128.One << disk;
                }
            }

            if (UInt128.PopCount(alive) < 2)
            {
                continue;
            }

            speaking.Add(alive);
            var ambiguous = Ambiguous(disks, sample, alive, mirrors);
            foreach (var set in Eliminate(disks, sample, alive).Where(set => (set & ambiguous) == 0))
            {
                if (!votes.TryGetValue(set, out var places))
                {
                    votes[set] = places = [];
                }

                places.Add(speaking.Count - 1);
            }
        }

        var parities = Group(votes, speaking);
        return [.. parities, .. FindMirrors(pairs, parities)];
    }

    /// <summary>
    /// The disks that equal another one at this sample without being its mirror: cloned arrays hold the same files at the same places, and the parity of one
    /// would fit to the data of the other. Such a place has no vote on them.
    /// </summary>
    private static UInt128 Ambiguous(IReadOnlyList<(Fingerprint Fingerprint, long Size)> disks, int sample, UInt128 alive, HashSet<(int Left, int Right)> mirrors)
    {
        var seen = new Dictionary<ulong, List<int>>();
        UInt128 ambiguous = 0;
        for (var disk = 0; disk < disks.Count; disk++)
        {
            if ((alive >> disk & 1) == 0)
            {
                continue;
            }

            var hash = disks[disk].Fingerprint[sample][0];
            if (!seen.TryGetValue(hash, out var same))
            {
                seen[hash] = same = [];
            }

            foreach (var other in same.Where(other => !mirrors.Contains((other, disk))))
            {
                ambiguous |= UInt128.One << disk | UInt128.One << other;
            }

            same.Add(disk);
        }

        return ambiguous;
    }

    /// <summary>Gaussian elimination over GF(2): the combinations of disks that cancel out at this sample.</summary>
    private static List<UInt128> Eliminate(IReadOnlyList<(Fingerprint Fingerprint, long Size)> disks, int sample, UInt128 alive)
    {
        var sets = new List<UInt128>();
        var pivots = new List<(ulong[] Row, UInt128 Combination, int Word, ulong Bit)>();
        for (var disk = 0; disk < disks.Count; disk++)
        {
            if ((alive >> disk & 1) == 0)
            {
                continue;
            }

            var row = disks[disk].Fingerprint[sample].ToArray();
            var combination = UInt128.One << disk;
            foreach (var pivot in pivots)
            {
                if ((row[pivot.Word] & pivot.Bit) != 0)
                {
                    for (var word = 0; word < row.Length; word++)
                    {
                        row[word] ^= pivot.Row[word];
                    }

                    combination ^= pivot.Combination;
                }
            }

            var first = Array.FindIndex(row, value => value != 0);
            if (first < 0)
            {
                sets.Add(combination);
            }
            else
            {
                pivots.Add((row, combination, first, row[first] & (~row[first] + 1)));
            }
        }

        return sets;
    }

    private static List<Relation> Group(Dictionary<UInt128, List<int>> votes, List<UInt128> speaking)
    {
        // a pair only shows that two disks are equal at this place; three and more never cancel out by chance
        var groups = new List<UInt128>();
        foreach (var (set, places) in votes.Where(vote => UInt128.PopCount(vote.Key) > 2).OrderByDescending(vote => vote.Value.Count))
        {
            if (places.Count < 2)
            {
                continue;
            }

            var merged = set;
            foreach (var other in groups.Where(group => (group & set) != 0).ToList())
            {
                merged |= other;
                groups.Remove(other);
            }

            groups.Add(merged);
        }

        // the sets of one array count together: in a RAID 6 every member is left out in turn, so each of them alone is seldom
        return [.. groups.Select(group => Describe(group, votes, speaking)).Where(relation => relation.Hits >= Math.Max(MinimumVotes, speaking.Count / 400))];
    }

    private static Relation Describe(UInt128 group, Dictionary<UInt128, List<int>> votes, List<UInt128> speaking)
    {
        var members = Enumerable.Range(0, MaximumDisks).Where(disk => (group >> disk & 1) != 0).ToList();
        var inside = votes.Where(vote => (vote.Key & ~group) == 0).ToList();
        // the kind shows where every member says something: an empty disk drops out of the sum, and what is left looks like another level
        bool IsFull(int place) => (speaking[place] & group) == group;
        var windows = Enumerable.Range(0, speaking.Count).Count(IsFull);
        var allButOne = inside.Where(vote => UInt128.PopCount(vote.Key) == (UInt128)(members.Count - 1)).Select(vote => (Left: group & ~vote.Key, Hits: vote.Value.Count(IsFull))).Where(vote => vote.Hits > 0).ToList();
        return new Relation(members, false, windows, votes.GetValueOrDefault(group)?.Count ?? 0, members.Count < 4 ? 0 : allButOne.Sum(vote => vote.Hits), allButOne.Count, inside.Sum(vote => vote.Value.Count));
    }

    // ---- Mirrors ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Disks that are equal, compared pair by pair. A place where only one of two disks is empty counts as a difference: in a nearly empty RAID 5 the parity is
    /// a copy of the only data there is, but the copies wander over all disks. First the disks that are equal nearly everywhere; then what is left and equal at
    /// most places (one half of a mirror that went on alone). Two pairs with much the same content – cloned computers – stay two pairs.
    /// </summary>
    private static List<Relation> FindMirrors(List<Pair> all, IReadOnlyList<Relation> parities)
    {
        var pairs = all.Where(pair => !parities.Any(parity => parity.Disks.Contains(pair.Left) && parity.Disks.Contains(pair.Right))).ToList();
        var groups = new List<(HashSet<int> Disks, int Equal, int Compared)>();
        foreach (var isStrict in new[] { true, false })
        {
            foreach (var pair in pairs.Where(pair => IsStrict(pair) == isStrict).OrderByDescending(pair => (double)pair.Equal / pair.Compared))
            {
                var touched = groups.Where(group => group.Disks.Contains(pair.Left) || group.Disks.Contains(pair.Right)).ToList();
                if (!isStrict && touched.Count > 0)
                {
                    continue;
                }

                groups.RemoveAll(touched.Contains);
                groups.Add(([.. touched.SelectMany(group => group.Disks), pair.Left, pair.Right], touched.Select(group => group.Equal).Append(pair.Equal).Min(), touched.Select(group => group.Compared).Append(pair.Compared).Max()));
            }
        }

        return [.. groups.Select(group => new Relation([.. group.Disks.Order()], true, group.Compared, group.Equal, 0, 0, group.Equal))];
    }

    private sealed record Pair(int Left, int Right, int Equal, int Compared);

    private static bool IsStrict(Pair pair) => pair.Equal >= pair.Compared * NearlyEverywhere;

    private static List<Pair> ComparePairs(IReadOnlyList<(Fingerprint Fingerprint, long Size)> disks, long[] starts)
    {
        var offsets = Fingerprint.OffsetsFor(disks.Max(disk => disk.Size));
        var pairs = new List<Pair>();
        for (var left = 0; left < disks.Count; left++)
        {
            for (var right = left + 1; right < disks.Count; right++)
            {
                if (Compare(disks[left].Fingerprint, disks[right].Fingerprint, offsets, Math.Max(starts[left], starts[right])) is { } found)
                {
                    pairs.Add(new Pair(left, right, found.Equal, found.Compared));
                }
            }
        }

        return pairs;
    }

    /// <summary>
    /// At how many of the places where at least one of two disks says something they are equal; null when that is less than half, overall or in the further half
    /// of the places (the samples are denser at the beginning of a disk, where clones are equal).
    /// </summary>
    private static (int Equal, int Compared)? Compare(Fingerprint left, Fingerprint right, ReadOnlySpan<long> offsets, long start)
    {
        var results = new List<bool>();
        for (var sample = 0; sample < Math.Min(left.Count, right.Count); sample++)
        {
            if (offsets[sample] >= start && !(left.IsBlank(sample) && right.IsBlank(sample)) && !left.IsUnknown(sample) && !right.IsUnknown(sample))
            {
                results.Add(!left.IsBlank(sample) && !right.IsBlank(sample) && left[sample].SequenceEqual(right[sample]));
            }
        }

        var equal = results.Count(isEqual => isEqual);
        var further = results.Skip(results.Count / 2).ToList();
        return equal >= MinimumVotes && equal * 2 >= results.Count && further.Count(isEqual => isEqual) * 2 >= further.Count ? (equal, results.Count) : null;
    }
}
