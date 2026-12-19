using ThixRescue.Core.Models;

namespace ThixRescue.Core.Volumes;

/// <summary>What one chunk of a disk holds: the number of a piece of the data, or a parity.</summary>
public readonly record struct StripeCell(long Data, bool IsP, bool IsQ)
{
    public static StripeCell Empty { get; } = new(-1, false, false);
}

/// <summary>The first rows of an array as a table, a column per place: how its data lies on the disks.</summary>
public static class StripePicture
{
    /// <summary>The cells by row and place; empty when the level has no chunks or the values do not make an array.</summary>
    public static IReadOnlyList<StripeCell[]> Rows(ArrayBuild build, int count)
    {
        const int chunk = 512; // only the order matters here
        if (build.Level is RaidLevel.Raid1 or RaidLevel.Linear or RaidLevel.Unraid
            || ArrayGeometry.Create(build.Level, build.MdLayout, chunk, build.Groups, [.. Enumerable.Repeat((long)chunk * count, build.Places)]) is not { } geometry)
        {
            return [];
        }

        var rows = Enumerable.Range(0, count).Select(_ => Enumerable.Repeat(StripeCell.Empty, build.Places).ToArray()).ToList();
        for (long number = 0; number * chunk < geometry.Size; number++)
        {
            var piece = geometry.Locate(number * chunk);
            foreach (var (place, offset) in piece.Copies)
            {
                rows[(int)(offset / chunk)][place] = new StripeCell(number, false, false);
            }

            if (piece.Row is { } row)
            {
                var line = rows[(int)(piece.Copies[0].Offset / chunk)];
                line[row.P] = new StripeCell(-1, true, false);
                if (row.Q >= 0)
                {
                    line[row.Q] = new StripeCell(-1, false, true);
                }
            }
        }

        return rows;
    }
}
