using ThixRescue.Core.Models;

namespace ThixRescue.Core.Volumes;

/// <summary>
/// One row of chunks of a RAID 4, 5 or 6: the places of its data in their order, of P and of Q (-1: none), and with which power of two every data chunk goes into
/// Q. The row lies at the same position of every member.
/// </summary>
public sealed record ParityRow(int[] Data, int P, int Q, int[] Powers);

/// <summary>Where a piece of the array lies: so many bytes on one member, its copies (the usual one first), and for a RAID with parity the row that can compute it.</summary>
internal readonly record struct ArrayPiece(int Length, (int Place, long Offset)[] Copies, ParityRow? Row);

/// <summary>
/// Which byte of an array lies where on its members. The arrangements are those of Linux md, whose numbers (<see cref="Membership.MdLayout"/>) tell all known ones
/// apart; DDF, Intel and the old controllers use a part of them. Only arithmetic: nothing is read.
/// </summary>
internal abstract class ArrayGeometry
{
    public const int MaximumPlaces = 128;
    public const int MaximumChunk = 64 * 1024 * 1024;

    /// <summary>The usable bytes of the array.</summary>
    public long Size { get; protected init; }

    public int Places { get; protected init; }

    /// <summary>Where the byte at <paramref name="offset"/> lies, and how many follow it there.</summary>
    public abstract ArrayPiece Locate(long offset);

    /// <summary>The disk holds a parity at this position of its data.</summary>
    public virtual bool IsParity(int place, long offset) => false;

    /// <summary>Levels that can be put together at all.</summary>
    public static bool IsKnown(RaidLevel level) => level is RaidLevel.Linear or RaidLevel.Raid0 or RaidLevel.Raid1 or RaidLevel.Raid1E or RaidLevel.Raid4 or RaidLevel.Raid5 or RaidLevel.Raid6
        or RaidLevel.Raid10 or RaidLevel.Raid50 or RaidLevel.Raid60;

    /// <summary>With these disks everything can be read or computed.</summary>
    public bool IsReadable(IReadOnlyList<bool> present)
    {
        // every arrangement repeats itself after at most this many pieces, the zones of a RAID 0 begin where a member ends
        foreach (var offset in Samples())
        {
            var piece = Locate(offset);
            if (piece.Copies.Any(copy => present[copy.Place]))
            {
                continue;
            }

            if (piece.Row is not { } row || row.Data.Append(row.P).Append(row.Q).Count(place => place >= 0 && !present[place]) > (row.Q < 0 ? 1 : 2))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A place in every piece that matters.</summary>
    protected abstract IEnumerable<long> Samples();

    private IEnumerable<long> FirstPieces(int count)
    {
        for (var offset = 0L; offset < Size && count-- > 0; offset += Locate(offset).Length)
        {
            yield return offset;
        }
    }

    /// <summary>The geometry of an array, or null when the values do not make one (or the level is none that is known here).</summary>
    /// <param name="lengths">The bytes of data on each member; members of a missing disk as long as the others.</param>
    public static ArrayGeometry? Create(RaidLevel level, int layout, int chunk, int groups, IReadOnlyList<long> lengths)
    {
        var places = lengths.Count;
        if (places is < 1 or > MaximumPlaces || lengths.Any(length => length <= 0))
        {
            return null;
        }

        switch (level)
        {
            case RaidLevel.Raid1:
                return new Mirror(lengths);
            case RaidLevel.Linear:
                return new Concatenation(lengths);
        }

        if (chunk is < 512 or > MaximumChunk || chunk % 512 != 0 || lengths.Min() < chunk)
        {
            return null;
        }

        return level switch
        {
            RaidLevel.Raid0 => new Striped(chunk, lengths, isByZone: layout != 1),
            RaidLevel.Raid4 => ParityPatterns(5, layout == 4 ? 4 : 5, places) is { } patterns ? new Parity(patterns, chunk, 1, lengths) : null,
            RaidLevel.Raid5 => ParityPatterns(5, layout, places) is { } patterns ? new Parity(patterns, chunk, 1, lengths) : null,
            RaidLevel.Raid6 => ParityPatterns(6, layout, places) is { } patterns ? new Parity(patterns, chunk, 1, lengths) : null,
            RaidLevel.Raid50 when groups > 1 && places % groups == 0 => ParityPatterns(5, layout, places / groups) is { } patterns ? new Parity(patterns, chunk, groups, lengths) : null,
            RaidLevel.Raid60 when groups > 1 && places % groups == 0 => ParityPatterns(6, layout, places / groups) is { } patterns ? new Parity(patterns, chunk, groups, lengths) : null,
            RaidLevel.Raid10 or RaidLevel.Raid1E => Copies.Create(layout < 0 ? 0x102 : layout, chunk, lengths),
            _ => null,
        };
    }

    /// <summary>
    /// A chunk of Btrfs in RAID 0, 5 or 6: pieces of 64 KiB; the data of every row begins one device further, P and Q follow it.
    /// </summary>
    public static ArrayGeometry? CreateBtrfs(int stripes, int parities, long length)
    {
        const int piece = 64 * 1024;
        if (stripes <= parities || length < piece)
        {
            return null;
        }

        long[] lengths = [.. Enumerable.Repeat(length, stripes)];
        var data = stripes - parities;
        return parities == 0 ? new Striped(piece, lengths, isByZone: true)
            : new Parity([.. Enumerable.Range(0, stripes).Select(row => new ParityRow([.. Enumerable.Range(0, data).Select(index => (index + row) % stripes)], (data + row) % stripes,
                parities == 2 ? (data + 1 + row) % stripes : -1, [.. Enumerable.Range(0, data)]))], piece, 1, lengths);
    }

    /// <summary>The rows of a RAID 5 or 6 until they repeat; null for a layout that does not exist.</summary>
    public static ParityRow[]? ParityPatterns(int level, int layout, int places)
    {
        if (places < level - 2 || layout is < 0 or > 20 or 6 or 7 or (> 10 and < 16) || level == 5 && layout > 5 || places < 4 && layout >= 16)
        {
            return null;
        }

        var isFixed = layout is 4 or 5 or 20;
        var period = isFixed ? 1 : layout >= 16 ? places - 1 : places;
        return [.. Enumerable.Range(0, period).Select(row => level == 5 ? RowOfRaid5(layout, places, row) : RowOfRaid6(layout, places, row))];
    }

    private static ParityRow RowOfRaid5(int layout, int places, int row)
    {
        var p = layout switch { 0 or 2 => places - 1 - row, 1 or 3 => row, 4 => 0, _ => places - 1 };
        var isSymmetric = layout is 2 or 3; // the data goes on behind the parity; else it keeps its order and leaves the parity out
        return new ParityRow([.. Enumerable.Range(0, places - 1).Select(index => isSymmetric ? (p + 1 + index) % places : index < p ? index : index + 1)], p, -1, []);
    }

    private static ParityRow RowOfRaid6(int layout, int places, int row)
    {
        if (layout >= 16) // a RAID 5 with Q on a disk of its own
        {
            var inner = RowOfRaid5(layout - 16, places - 1, row);
            return inner with { Q = places - 1, Powers = PowersOf(inner.Data, inner.P, places - 1, places, isDdf: false) };
        }

        int p, q;
        switch (layout)
        {
            case 0 or 2: // P wanders to the left, Q follows it
                p = places - 1 - row;
                q = (p + 1) % places;
                break;
            case 1 or 3 or 8:
                p = row;
                q = (p + 1) % places;
                break;
            case 4:
                (p, q) = (0, 1);
                break;
            case 5:
                (p, q) = (places - 2, places - 1);
                break;
            case 9: // the first row ends with P Q
                p = places - 1 - (row + 1) % places;
                q = (p + 1) % places;
                break;
            default: // 10: Q before P, the data goes on behind P
                p = places - 1 - row;
                q = (p + places - 1) % places;
                break;
        }

        var data = layout switch
        {
            2 or 3 => Enumerable.Range(0, places - 2).Select(index => (q + 1 + index) % places),
            10 => Enumerable.Range(0, places - 2).Select(index => (p + 1 + index) % places),
            _ => Enumerable.Range(0, places).Where(place => place != p && place != q),
        };
        int[] order = [.. data];
        return new ParityRow(order, p, q, PowersOf(order, p, q, places, layout is 8 or 9 or 10));
    }

    /// <summary>Linux counts the powers of Q from the disk behind Q on and leaves P and Q out; DDF counts all disks from the first one.</summary>
    private static int[] PowersOf(int[] data, int p, int q, int places, bool isDdf)
    {
        var powers = new int[places];
        var count = 0;
        for (var step = 0; step < places; step++)
        {
            var place = isDdf ? step : (q + 1 + step) % places;
            if (isDdf || place != p && place != q)
            {
                powers[place] = count++;
            }
        }

        return [.. data.Select(place => powers[place])];
    }

    // ---- RAID 1 and linear -------------------------------------------------------------------------------------------

    private sealed class Mirror : ArrayGeometry
    {
        public Mirror(IReadOnlyList<long> lengths) => (Size, Places) = (lengths.Min(), lengths.Count);

        public override ArrayPiece Locate(long offset) =>
            new((int)Math.Min(Size - offset, 1 << 20), [.. Enumerable.Range(0, Places).Select(place => (place, offset))], null);

        protected override IEnumerable<long> Samples() => FirstPieces(1);
    }

    /// <summary>One member behind the other.</summary>
    private sealed class Concatenation : ArrayGeometry
    {
        private readonly long[] _ends;

        public Concatenation(IReadOnlyList<long> lengths)
        {
            var end = 0L;
            _ends = [.. lengths.Select(length => end += length)];
            (Size, Places) = (end, lengths.Count);
        }

        public override ArrayPiece Locate(long offset)
        {
            var place = Array.FindIndex(_ends, end => offset < end);
            return new ArrayPiece((int)Math.Min(_ends[place] - offset, 1 << 20), [(place, offset - (place == 0 ? 0 : _ends[place - 1]))], null);
        }

        protected override IEnumerable<long> Samples() => _ends.Select(end => end - 1);
    }

    // ---- RAID 0 --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Striped over all members; where the smaller ones end, the stripes go on over the rest (a zone). Linux before 3.14 chose the member there by the position in the
    /// array instead of the one in the zone (layout 1).
    /// </summary>
    private sealed class Striped : ArrayGeometry
    {
        private readonly int _chunk;
        private readonly bool _isByZone;
        private readonly List<(long Start, long End, long MemberStart, int[] Members)> _zones = [];

        public Striped(int chunk, IReadOnlyList<long> lengths, bool isByZone)
        {
            (_chunk, _isByZone, Places) = (chunk, isByZone, lengths.Count);
            var usable = lengths.Select(length => length / chunk * chunk).ToArray();
            var (position, depth) = (0L, 0L);
            foreach (var end in usable.Distinct().Order())
            {
                int[] members = [.. Enumerable.Range(0, Places).Where(place => usable[place] >= end && usable[place] > depth)];
                var size = (end - depth) * members.Length;
                _zones.Add((position, position + size, depth, members));
                position += size;
                depth = end;
            }

            Size = position;
        }

        public override ArrayPiece Locate(long offset)
        {
            var zone = _zones.Find(candidate => offset < candidate.End);
            var inside = offset - zone.Start;
            var chunk = inside / _chunk;
            var within = (int)(inside % _chunk);
            var member = zone.Members[(_isByZone ? chunk : offset / _chunk) % zone.Members.Length];
            return new ArrayPiece(_chunk - within, [(member, zone.MemberStart + chunk / zone.Members.Length * _chunk + within)], null);
        }

        protected override IEnumerable<long> Samples() => _zones.SelectMany(zone => Enumerable.Range(0, zone.Members.Length).Select(index => zone.Start + (long)index * _chunk));
    }

    // ---- RAID 10 and 1E ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Striped with copies: "near" ones side by side, "far" ones in another half of the members, "offset" ones in the next row – always on other disks.
    /// </summary>
    private sealed class Copies : ArrayGeometry
    {
        private readonly int _chunk;
        private readonly int _near;
        private readonly int _far;
        private readonly bool _isOffset;
        private readonly long _stride;

        private Copies(int chunk, int near, int far, bool isOffset, IReadOnlyList<long> lengths)
        {
            (_chunk, _near, _far, _isOffset, Places) = (chunk, near, far, isOffset, lengths.Count);
            var chunks = lengths.Min() / chunk / far * Places / near;
            var used = (chunks * near * far + Places - 1) / Places;
            _stride = isOffset ? chunk : used / far * chunk;
            Size = chunks * chunk;
        }

        public static Copies? Create(int layout, int chunk, IReadOnlyList<long> lengths)
        {
            var (near, far) = (layout & 0xFF, (layout >> 8) & 0xFF);
            return near < 1 || far < 1 || near * far > lengths.Count || layout >> 17 != 0 ? null : new Copies(chunk, near, far, (layout & 0x10000) != 0, lengths);
        }

        public override ArrayPiece Locate(long offset)
        {
            var within = offset % _chunk;
            var position = offset / _chunk * _near;
            var copies = new (int, long)[_near * _far];
            for (var near = 0; near < _near; near++)
            {
                var place = (int)((position + near) % Places);
                var row = (position + near) / Places * (_isOffset ? _far : 1);
                for (var far = 0; far < _far; far++)
                {
                    copies[far * _near + near] = ((place + far * _near) % Places, row * _chunk + far * _stride + within);
                }
            }

            return new ArrayPiece((int)(_chunk - within), copies, null);
        }

        protected override IEnumerable<long> Samples() => FirstPieces(Places * 2);
    }

    // ---- RAID 4, 5, 6, 50, 60 --------------------------------------------------------------------------------------------

    /// <summary>Rows of chunks with one or two parities. With groups (RAID 50, 60) every row goes to the next group.</summary>
    private sealed class Parity : ArrayGeometry
    {
        private readonly ParityRow[] _patterns;
        private readonly int _chunk;
        private readonly int _groups;
        private readonly int _perRow;

        public Parity(ParityRow[] patterns, int chunk, int groups, IReadOnlyList<long> lengths)
        {
            var members = lengths.Count / groups;
            (_chunk, _groups, Places) = (chunk, groups, lengths.Count);
            _perRow = patterns[0].Data.Length;
            _patterns = groups == 1 ? patterns : [.. Enumerable.Range(0, groups).SelectMany(group => patterns.Select(row => Shift(row, group * members)))];
            Size = lengths.Min() / chunk * _perRow * groups * chunk;
        }

        public override ArrayPiece Locate(long offset)
        {
            var chunk = offset / _chunk;
            var within = (int)(offset % _chunk);
            var line = chunk / _perRow;
            var row = line / _groups;
            var period = _patterns.Length / _groups;
            var pattern = _patterns[(int)(line % _groups) * period + (int)(row % period)];
            return new ArrayPiece(_chunk - within, [(pattern.Data[(int)(chunk % _perRow)], row * _chunk + within)], pattern);
        }

        public override bool IsParity(int place, long offset)
        {
            var period = _patterns.Length / _groups;
            var row = _patterns[place / (Places / _groups) * period + (int)(offset / _chunk % period)];
            return place == row.P || place == row.Q;
        }

        protected override IEnumerable<long> Samples() => FirstPieces(_patterns.Length * _perRow);

        private static ParityRow Shift(ParityRow row, int by) => row with { Data = [.. row.Data.Select(place => place + by)], P = row.P + by, Q = row.Q < 0 ? -1 : row.Q + by };
    }
}
