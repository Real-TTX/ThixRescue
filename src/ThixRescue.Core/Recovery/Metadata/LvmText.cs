using System.Globalization;
using System.Text;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>A physical volume as the metadata of its volume group names it.</summary>
internal sealed record LvmPhysicalVolume(string Name, string Id)
{
    /// <summary>Where the extents begin (sectors).</summary>
    public ulong ExtentStart { get; init; }

    public ulong ExtentCount { get; init; }
}

/// <summary>A part of a logical volume: where it lies in it (extents), and how it is made (<see cref="Type"/> and the values beside it).</summary>
internal sealed record LvmSegment(string Type, ulong Start, ulong Count, LvmSection Values);

internal sealed record LvmLogicalVolume(string Name, bool IsVisible, IReadOnlyList<LvmSegment> Segments);

/// <summary>What the text metadata of LVM2 says about a volume group.</summary>
internal sealed record LvmVolumeGroup(string Name, string Id)
{
    /// <summary>Grows with every change of the group.</summary>
    public ulong Sequence { get; init; }

    /// <summary>Sectors.</summary>
    public ulong ExtentSize { get; init; }

    /// <summary>When this version was written (seconds since 1970).</summary>
    public ulong Created { get; init; }

    public IReadOnlyList<LvmPhysicalVolume> PhysicalVolumes { get; init; } = [];

    public IReadOnlyList<LvmLogicalVolume> LogicalVolumes { get; init; } = [];
}

/// <summary>A section of the text (<c>name { key = value … }</c>); a value is a list, mostly of one element.</summary>
internal sealed class LvmSection(string name)
{
    private readonly Dictionary<string, IReadOnlyList<string>> _values = [];

    public string Name { get; } = name;

    public List<LvmSection> Sections { get; } = [];

    public void Set(string key, IReadOnlyList<string> value) => _values[key] = value;

    public IReadOnlyList<string> List(string key) => _values.GetValueOrDefault(key) ?? [];

    public string Text(string key) => List(key) is [var only, ..] ? only : "";

    public ulong Number(string key) => LvmText.Number(Text(key));

    public LvmSection? Section(string name) => Sections.Find(section => section.Name == name);
}

/// <summary>
/// Reads the text LVM2 keeps its metadata in (<c>vg1 { id = "…" seqno = 5 physical_volumes { pv0 { id = "…" } } }</c>) into sections. Broken text ends where it
/// stops making sense; what was read until then counts.
/// </summary>
internal sealed class LvmText
{
    private const int MaximumDepth = 32;
    private const int MaximumWord = 256;
    private const int MaximumSections = 200_000;
    private const int MaximumListLength = 4096;
    private const int MaximumPhysicalVolumes = 4096;

    private readonly byte[] _text;
    private readonly int _end;
    private int _position;

    private LvmText(byte[] text)
    {
        _text = text;
        var zero = Array.IndexOf(text, (byte)0);
        _end = zero < 0 ? text.Length : zero;
    }

    /// <summary>The volume group, or null when the text does not describe one (whatever its end looks like).</summary>
    public static LvmVolumeGroup? Parse(byte[] text)
    {
        var root = new LvmText(text).Read();
        if (root.Sections.FirstOrDefault() is not { } group || group.Name.Length == 0 || group.Text("id").Length == 0)
        {
            return null;
        }

        return new LvmVolumeGroup(group.Name, group.Text("id"))
        {
            Sequence = group.Number("seqno"),
            ExtentSize = group.Number("extent_size"),
            Created = root.Number("creation_time"),
            PhysicalVolumes = [.. (group.Section("physical_volumes")?.Sections ?? []).Take(MaximumPhysicalVolumes)
                .Select(volume => new LvmPhysicalVolume(volume.Name, volume.Text("id")) { ExtentStart = volume.Number("pe_start"), ExtentCount = volume.Number("pe_count") })],
            LogicalVolumes = [.. (group.Section("logical_volumes")?.Sections ?? []).Select(volume => new LvmLogicalVolume(volume.Name, volume.List("status").Contains("VISIBLE"),
                [.. volume.Sections.Select(segment => new LvmSegment(segment.Text("type"), segment.Number("start_extent"), segment.Number("extent_count"), segment))]))],
        };
    }

    public static ulong Number(string text) => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    private LvmSection Read()
    {
        var root = new LvmSection("");
        var path = new Stack<LvmSection>([root]);
        var name = "";
        var count = 0;
        while (Next() is { } token)
        {
            switch (token)
            {
                case "{" when path.Count > MaximumDepth || ++count > MaximumSections || path.Count == 1 && root.Sections.Count > 0:
                    return root; // broken, or the next text begins
                case "{":
                    var section = new LvmSection(name);
                    path.Peek().Sections.Add(section);
                    path.Push(section);
                    break;
                case "}" when path.Count == 1:
                    return root;
                case "}":
                    path.Pop();
                    break;
                case "=":
                    path.Peek().Set(name, Value());
                    break;
                default:
                    name = token;
                    break;
            }
        }

        return root;
    }

    /// <summary>The value after "=": one word, or the words of a list.</summary>
    private IReadOnlyList<string> Value()
    {
        var token = Next() ?? "";
        if (token != "[")
        {
            return [token];
        }

        var list = new List<string>();
        while (Next() is { } item and not "]")
        {
            if (item != "," && list.Count < MaximumListLength)
            {
                list.Add(item);
            }
        }

        return list;
    }

    /// <summary>The next word, string or sign; null at the end.</summary>
    private string? Next()
    {
        SkipBlanks();
        if (_position >= _end)
        {
            return null;
        }

        var start = _position;
        if (_text[start] == '"')
        {
            return QuotedText();
        }

        if (IsSign(_text[start]))
        {
            _position++;
            return ((char)_text[start]).ToString();
        }

        while (_position < _end && !IsBlank(_text[_position]) && !IsSign(_text[_position]) && _text[_position] != '"')
        {
            _position++;
        }

        return Decode(start, _position);
    }

    private string QuotedText()
    {
        var start = ++_position;
        while (_position < _end && _text[_position] != '"')
        {
            _position += _text[_position] == '\\' ? 2 : 1;
        }

        var end = Math.Min(_position, _end);
        _position = end + 1;
        return Decode(start, end);
    }

    private void SkipBlanks()
    {
        while (_position < _end && (IsBlank(_text[_position]) || _text[_position] == '#'))
        {
            if (_text[_position] == '#')
            {
                while (_position < _end && _text[_position] != '\n')
                {
                    _position++;
                }
            }
            else
            {
                _position++;
            }
        }
    }

    private string Decode(int start, int end) => Encoding.ASCII.GetString(_text, start, Math.Min(end - start, MaximumWord));

    private static bool IsBlank(byte value) => value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static bool IsSign(byte value) => value is (byte)'{' or (byte)'}' or (byte)'[' or (byte)']' or (byte)'=' or (byte)',';
}
