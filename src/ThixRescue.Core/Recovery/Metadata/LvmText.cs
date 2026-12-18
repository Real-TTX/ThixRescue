using System.Globalization;
using System.Text;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>A physical volume as the metadata of its volume group names it.</summary>
internal sealed class LvmPhysicalVolume
{
    public string Id { get; set; } = "";

    /// <summary>Where the extents begin (sectors).</summary>
    public ulong ExtentStart { get; set; }

    public ulong ExtentCount { get; set; }
}

/// <summary>What the text metadata of LVM2 says about a volume group.</summary>
internal sealed class LvmVolumeGroup
{
    public string Name { get; set; } = "";

    public string Id { get; set; } = "";

    /// <summary>Grows with every change of the group.</summary>
    public ulong Sequence { get; set; }

    /// <summary>Sectors.</summary>
    public ulong ExtentSize { get; set; }

    /// <summary>When this version was written (seconds since 1970).</summary>
    public ulong Created { get; set; }

    public List<LvmPhysicalVolume> PhysicalVolumes { get; } = [];
}

/// <summary>
/// Reads the text LVM2 keeps its metadata in (<c>vg1 { id = "…" seqno = 5 physical_volumes { pv0 { id = "…" } } }</c>): one pass over the bytes that picks
/// what is needed and skips the rest.
/// </summary>
internal sealed class LvmText
{
    private const int MaximumDepth = 32;
    private const int MaximumWord = 256;
    private const int MaximumPhysicalVolumes = 4096;

    private readonly byte[] _text;
    private readonly int _end;
    private readonly List<string> _path = [];
    private readonly LvmVolumeGroup _group = new();
    private int _position;
    private LvmPhysicalVolume? _volume;

    private LvmText(byte[] text)
    {
        _text = text;
        var zero = Array.IndexOf(text, (byte)0);
        _end = zero < 0 ? text.Length : zero;
    }

    /// <summary>The volume group, or null when the text does not describe one (whatever its end looks like).</summary>
    public static LvmVolumeGroup? Parse(byte[] text)
    {
        var parser = new LvmText(text);
        parser.Run();
        return parser._group is { Name.Length: > 0, Id.Length: > 0 } group ? group : null;
    }

    private void Run()
    {
        var name = "";
        while (Next() is { } token)
        {
            switch (token)
            {
                case "{" when _path.Count >= MaximumDepth || _path.Count == 0 && _group.Name.Length > 0:
                    return; // broken, or the next text begins
                case "{":
                    Enter(name);
                    break;
                case "}" when _path.Count == 0:
                    return;
                case "}":
                    _path.RemoveAt(_path.Count - 1);
                    break;
                case "=":
                    Set(name, Value());
                    break;
                default:
                    name = token;
                    break;
            }
        }
    }

    private void Enter(string name)
    {
        _path.Add(name);
        if (_path.Count == 1 && _group.Name.Length == 0)
        {
            _group.Name = name;
        }

        _volume = null;
        if (_path.Count == 3 && _path[1] == "physical_volumes" && _group.PhysicalVolumes.Count < MaximumPhysicalVolumes)
        {
            _volume = new LvmPhysicalVolume();
            _group.PhysicalVolumes.Add(_volume);
        }
    }

    private void Set(string key, string value)
    {
        switch (_path.Count)
        {
            case 0 when key == "creation_time":
                _group.Created = Number(value);
                break;
            case 1 when _path[0] == _group.Name:
                SetGroup(key, value);
                break;
            case 3 when _volume is not null:
                SetVolume(_volume, key, value);
                break;
        }
    }

    private void SetGroup(string key, string value)
    {
        switch (key)
        {
            case "id":
                _group.Id = value;
                break;
            case "seqno":
                _group.Sequence = Number(value);
                break;
            case "extent_size":
                _group.ExtentSize = Number(value);
                break;
        }
    }

    private static void SetVolume(LvmPhysicalVolume volume, string key, string value)
    {
        switch (key)
        {
            case "id":
                volume.Id = value;
                break;
            case "pe_start":
                volume.ExtentStart = Number(value);
                break;
            case "pe_count":
                volume.ExtentCount = Number(value);
                break;
        }
    }

    private static ulong Number(string text) => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    /// <summary>The value after "="; a list is read over and counts as empty.</summary>
    private string Value()
    {
        var token = Next() ?? "";
        if (token != "[")
        {
            return token;
        }

        while (Next() is not (null or "]"))
        {
        }

        return "";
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
