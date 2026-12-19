using ThixRescue.Core.Models;
using ThixRescue.Core.Recovery;

namespace ThixRescue.Core.Volumes;

/// <summary>
/// Compares the parities of a build with its data at some places. In a RAID 5 that shows whether these disks belong together at all, in a RAID 6 also which rotation it is:
/// several put the data on the same disks and differ only in P and Q.
/// </summary>
internal static class ParityCheck
{
    private const int Size = 4096;
    private const int Places = 48;

    /// <summary>The part of the places at which the parity fits; null when nothing can be compared (no parity, or too many disks are missing).</summary>
    public static double? Score(ArrayBuild build, IReadOnlyList<VolumeDisk> disks)
    {
        var parities = build.Level switch { RaidLevel.Raid5 or RaidLevel.Raid50 => 1, RaidLevel.Raid6 or RaidLevel.Raid60 => 2, _ => 0 };
        var sources = build.Disks.Select(id => disks.FirstOrDefault(disk => disk.Id == id)?.Source).ToList();
        if (parities == 0 || sources.Count(source => source is null) >= parities || ArrayGeometry.ParityPatterns(parities + 4, build.MdLayout, build.Places / Math.Max(1, build.Groups)) is not { } patterns)
        {
            return null;
        }

        var members = build.Places / Math.Max(1, build.Groups);
        var (right, wrong) = (0, 0);
        var length = sources.OfType<IBlockSource>().Min(source => source.Length) - build.DataStart;
        for (var round = 0; round < Places * 12 && right + wrong < Places; round++)
        {
            // close to the start of the data most often: the rest of a young array is empty
            var row = round * (long)(1 + round / 24);
            var offset = row * build.ChunkSize + round * Size % build.ChunkSize / Size * Size;
            if (offset + Size > length)
            {
                break;
            }

            var group = round % Math.Max(1, build.Groups);
            if (Test(sources.GetRange(group * members, members), patterns[row % patterns.Length], build.DataStart + offset) is { } isRight)
            {
                (right, wrong) = isRight ? (right + 1, wrong) : (right, wrong + 1);
            }
        }

        return right + wrong == 0 ? null : (double)right / (right + wrong);
    }

    private static bool? Test(List<IBlockSource?> sources, ParityRow row, long offset)
    {
        var data = new byte[sources.Count][];
        try
        {
            for (var place = 0; place < sources.Count; place++)
            {
                data[place] = sources[place]?.Read(offset, Size) ?? [];
            }
        }
        catch (IOException exception) when (exception is not SourceLostException)
        {
            return null;
        }

        var missing = data.Count(block => block.Length == 0);
        if (missing > 1 || data.Count(block => block.AsSpan().IndexOfAnyExcept((byte)0) >= 0) < 2)
        {
            return null;
        }

        if (missing == 1)
        {
            // the missing chunk from P, then Q must fit; when P or Q itself is missing nothing can be said
            var place = Array.FindIndex(data, block => block.Length == 0);
            if (place == row.P || place == row.Q || row.Q < 0)
            {
                return null;
            }

            var sum = (byte[])data[row.P].Clone();
            foreach (var other in row.Data.Where(other => other != place))
            {
                ParityMath.Xor(sum, data[other]);
            }

            data[place] = sum;
        }

        var p = (byte[])data[row.P].Clone();
        var q = row.Q < 0 ? [] : (byte[])data[row.Q].Clone();
        for (var index = 0; index < row.Data.Length; index++)
        {
            ParityMath.Xor(p, data[row.Data[index]]);
            if (row.Q >= 0)
            {
                ParityMath.AddProduct(q, data[row.Data[index]], ParityMath.PowerOfTwo(row.Powers[index]));
            }
        }

        return p.AsSpan().IndexOfAnyExcept((byte)0) < 0 && q.AsSpan().IndexOfAnyExcept((byte)0) < 0;
    }
}
