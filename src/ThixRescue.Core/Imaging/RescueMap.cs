using System.Globalization;
using System.Text;

namespace ThixRescue.Core.Imaging;

/// <summary>What is known of an area of the disk, in the order the passes work it off. The characters are those of a ddrescue mapfile.</summary>
public enum AreaState
{
    /// <summary>Not read yet ('?').</summary>
    Untried = 0,

    /// <summary>A large read failed somewhere in it ('*').</summary>
    Failed = 1,

    /// <summary>Its edges are read, the inside is not ('/').</summary>
    Trimmed = 2,

    /// <summary>Cannot be read ('-').</summary>
    Bad = 3,

    /// <summary>In the image ('+').</summary>
    Done = 4,
}

/// <summary>An area of the disk (bytes) with its state.</summary>
public readonly record struct MapArea(long Start, long Length, AreaState State)
{
    public long End => Start + Length;
}

/// <summary>
/// The map of an image: which part of the disk is in it and which cannot be read. Areas without gaps from the first byte to the last, neighbours with the same
/// state joined. Saved beside the image ("disk.img.map") in the format of a ddrescue mapfile, so an image may be begun here and finished there, or the
/// other way round; who the disk is stands in comment lines. Safe to use from several threads.
/// </summary>
public sealed class RescueMap
{
    private const string FactPrefix = "# ThixRescue ";
    private const string StateCharacters = "?*/-+";

    private readonly object _gate = new();
    private readonly List<MapArea> _areas;

    public RescueMap(long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        Length = length;
        _areas = [new MapArea(0, length, AreaState.Untried)];
    }

    private RescueMap(long length, List<MapArea> areas) => (Length, _areas) = (length, areas);

    /// <summary>The size of the disk.</summary>
    public long Length { get; }

    /// <summary>Who the disk is ("model", "serial" …), saved with the map.</summary>
    public Dictionary<string, string> Facts { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<MapArea> Areas
    {
        get
        {
            lock (_gate)
            {
                return [.. _areas];
            }
        }
    }

    public static string PathFor(string image) => image + ".map";

    /// <summary>The bytes in a state.</summary>
    public long Count(AreaState state)
    {
        lock (_gate)
        {
            return _areas.Where(area => area.State == state).Sum(area => area.Length);
        }
    }

    public bool IsComplete => Count(AreaState.Done) + Count(AreaState.Bad) == Length;

    public void Set(long start, long length, AreaState state)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(start + length, Length);
        if (length <= 0)
        {
            return;
        }

        lock (_gate)
        {
            var end = start + length;
            var first = IndexAt(start);
            var last = IndexAt(end - 1);
            var replacement = new List<MapArea>(3);
            if (_areas[first].Start < start)
            {
                replacement.Add(_areas[first] with { Length = start - _areas[first].Start });
            }

            replacement.Add(new MapArea(start, length, state));
            if (_areas[last].End > end)
            {
                replacement.Add(new MapArea(end, _areas[last].End - end, _areas[last].State));
            }

            // the neighbours outside may join in
            if (first > 0 && _areas[first - 1].State == replacement[0].State)
            {
                first--;
                replacement.Insert(0, _areas[first]);
            }

            if (last + 1 < _areas.Count && _areas[last + 1].State == replacement[^1].State)
            {
                last++;
                replacement.Add(_areas[last]);
            }

            for (var index = replacement.Count - 1; index > 0; index--)
            {
                if (replacement[index].State == replacement[index - 1].State)
                {
                    replacement[index - 1] = replacement[index - 1] with { Length = replacement[index - 1].Length + replacement[index].Length };
                    replacement.RemoveAt(index);
                }
            }

            _areas.RemoveRange(first, last - first + 1);
            _areas.InsertRange(first, replacement);
        }
    }

    /// <summary>The first area in this state that reaches beyond <paramref name="from"/>, cut off at <paramref name="from"/>; null: none.</summary>
    public MapArea? Next(AreaState state, long from)
    {
        lock (_gate)
        {
            if (from >= Length)
            {
                return null;
            }

            for (var index = IndexAt(Math.Max(0, from)); index < _areas.Count; index++)
            {
                if (_areas[index].State == state)
                {
                    var area = _areas[index];
                    var start = Math.Max(area.Start, from);
                    return new MapArea(start, area.End - start, state);
                }
            }

            return null;
        }
    }

    /// <summary>The last area in this state that begins before <paramref name="to"/>, cut off at <paramref name="to"/>; null: none.</summary>
    public MapArea? Previous(AreaState state, long to)
    {
        lock (_gate)
        {
            if (to <= 0)
            {
                return null;
            }

            for (var index = IndexAt(Math.Min(to, Length) - 1); index >= 0; index--)
            {
                if (_areas[index].State == state)
                {
                    var area = _areas[index];
                    return area with { Length = Math.Min(area.End, to) - area.Start };
                }
            }

            return null;
        }
    }

    /// <summary>The whole area is in the image.</summary>
    public bool IsDone(long start, long length)
    {
        lock (_gate)
        {
            if (start < 0 || length <= 0 || start + length > Length)
            {
                return false;
            }

            var area = _areas[IndexAt(start)];
            return area.State == AreaState.Done && area.End >= start + length;
        }
    }

    /// <summary>
    /// The disk as a row of cells for a picture: a cell that holds something unreadable shows that, however small it is; else something that is still to be read;
    /// else it is done.
    /// </summary>
    public AreaState[] Cells(int count)
    {
        var cells = new AreaState[count];
        Array.Fill(cells, AreaState.Done);
        lock (_gate)
        {
            foreach (var area in _areas.Where(area => area.State != AreaState.Done))
            {
                var first = (int)(area.Start * (double)count / Length);
                var last = Math.Min(count - 1, (int)((area.End - 1) * (double)count / Length));
                var state = area.State == AreaState.Untried ? AreaState.Untried : AreaState.Bad;
                for (var cell = first; cell <= last; cell++)
                {
                    cells[cell] = cells[cell] == AreaState.Bad ? AreaState.Bad : state;
                }
            }
        }

        return cells;
    }

    // ---- The file ----------------------------------------------------------------------------------------------------

    /// <summary>Writes the map beside the old one and then in its place: a crash in between leaves the old one whole.</summary>
    public void Save(string path)
    {
        var text = new StringBuilder("# Mapfile. Created by ThixRescue, readable by GNU ddrescue\n");
        foreach (var (name, value) in Facts.Where(fact => fact.Value.Length > 0).OrderBy(fact => fact.Key, StringComparer.Ordinal))
        {
            text.Append(CultureInfo.InvariantCulture, $"{FactPrefix}{name}: {value.ReplaceLineEndings(" ")}\n");
        }

        var areas = Areas;
        var current = areas.FirstOrDefault(area => area.State is not (AreaState.Done or AreaState.Bad));
        text.Append("# current_pos  current_status  current_pass\n");
        text.Append(CultureInfo.InvariantCulture, $"0x{current.Start:X8}     {(current.Length == 0 ? '+' : StateCharacters[(int)current.State])}               1\n#      pos        size  status\n");
        foreach (var area in areas)
        {
            text.Append(CultureInfo.InvariantCulture, $"0x{area.Start:X8}  0x{area.Length:X8}  {StateCharacters[(int)area.State]}\n");
        }

        var temporary = path + ".new";
        File.WriteAllText(temporary, text.ToString());
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>
    /// Reads a map, also one of ddrescue; what the file does not mention up to <paramref name="length"/> was not tried. Null when it is none or does not fit to
    /// the image.
    /// </summary>
    public static RescueMap? Load(string path, long length)
    {
        string[] lines;
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 256 * 1024 * 1024)
            {
                return null;
            }

            lines = File.ReadAllLines(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        var areas = new List<MapArea>();
        var hasStatus = false;
        long position = 0;
        foreach (var line in lines)
        {
            if (line.StartsWith(FactPrefix, StringComparison.Ordinal) && line.IndexOf(": ", StringComparison.Ordinal) is var colon and > 0)
            {
                facts[line[FactPrefix.Length..colon]] = line[(colon + 2)..].Trim();
            }

            var parts = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[0].StartsWith('#'))
            {
                continue;
            }

            if (!hasStatus)
            {
                // the line with the current position
                if (!TryNumber(parts[0], out _) || parts[1].Length != 1)
                {
                    return null;
                }

                hasStatus = true;
                continue;
            }

            if (parts.Length < 3 || !TryNumber(parts[0], out var start) || !TryNumber(parts[1], out var size) || parts[2].Length != 1 || StateCharacters.IndexOf(parts[2][0]) is var state && state < 0
                || start != position || size <= 0 || size > length - start)
            {
                return null;
            }

            areas.Add(new MapArea(start, size, (AreaState)state));
            position = start + size;
        }

        if (!hasStatus)
        {
            return null;
        }

        if (position < length)
        {
            areas.Add(new MapArea(position, length - position, AreaState.Untried));
        }

        // joined the way Set leaves them
        var map = new RescueMap(length, Join(areas));
        foreach (var (name, value) in facts)
        {
            map.Facts[name] = value;
        }

        return map;
    }

    private static List<MapArea> Join(List<MapArea> areas)
    {
        var joined = new List<MapArea>(areas.Count);
        foreach (var area in areas)
        {
            if (joined.Count > 0 && joined[^1].State == area.State)
            {
                joined[^1] = joined[^1] with { Length = joined[^1].Length + area.Length };
            }
            else
            {
                joined.Add(area);
            }
        }

        return joined;
    }

    private static bool TryNumber(string text, out long value) => text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? long.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value) && value >= 0
        : long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private int IndexAt(long position)
    {
        int low = 0, high = _areas.Count - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (_areas[middle].Start <= position)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return low;
    }
}
