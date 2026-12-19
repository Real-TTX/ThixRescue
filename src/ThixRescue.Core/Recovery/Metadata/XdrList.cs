using System.Diagnostics.CodeAnalysis;

namespace ThixRescue.Core.Recovery.Metadata;

/// <summary>
/// A list of names and values ("nvlist") in the XDR encoding ZFS keeps its configuration in: big endian, everything padded to four bytes, lists inside of
/// lists. Only numbers, rows of numbers, texts and lists are kept.
/// </summary>
internal sealed class XdrList
{
    private const int MaximumDepth = 10;
    private const int MaximumValues = 8192;

    private const int TypeNumber = 8;
    private const int TypeText = 9;
    private const int TypeNumbers = 16;
    private const int TypeList = 19;
    private const int TypeListArray = 20;

    private const byte EncodingXdr = 1;

    private readonly Dictionary<string, ulong> _numbers = [];
    private readonly Dictionary<string, ulong[]> _rows = [];
    private readonly Dictionary<string, string> _texts = [];
    private readonly Dictionary<string, List<XdrList>> _lists = [];

    private XdrList()
    {
    }

    public static bool CanParse([NotNullWhen(true)] byte[]? data) => data is [EncodingXdr, 0 or 1, 0, 0, _, _, _, _, _, _, _, _, ..];

    /// <summary>The list that begins with the header of four bytes (encoding, byte order); null when it is none or breaks off.</summary>
    public static XdrList? Parse(byte[] data)
    {
        if (!CanParse(data))
        {
            return null;
        }

        var position = 4;
        var budget = MaximumValues;
        return Read(new Fields(data, isBigEndian: true), ref position, data.Length, 0, ref budget);
    }

    public ulong Number(string name) => _numbers.GetValueOrDefault(name);

    public IReadOnlyList<ulong> Numbers(string name) => _rows.GetValueOrDefault(name) ?? [];

    public string Text(string name) => _texts.GetValueOrDefault(name, "");

    public XdrList? List(string name) => _lists.GetValueOrDefault(name)?.FirstOrDefault();

    public IReadOnlyList<XdrList> Lists(string name) => _lists.GetValueOrDefault(name) ?? [];

    private static XdrList? Read(Fields data, ref int position, int limit, int depth, ref int budget)
    {
        if (depth > MaximumDepth)
        {
            return null;
        }

        position += 8; // version and flags
        var list = new XdrList();
        while (budget-- > 0)
        {
            var start = position;
            var size = data.UInt32(start);
            if (size == 0)
            {
                position = start + 8; // the end: two zeros
                return list;
            }

            if (size < 20 || size > limit - start)
            {
                return null;
            }

            var end = start + (int)size;
            if (!list.ReadValue(data, start + 8, end, depth, ref budget))
            {
                return null;
            }

            position = end;
        }

        return null;
    }

    private bool ReadValue(Fields data, int position, int end, int depth, ref int budget)
    {
        if (ReadText(data, ref position, end) is not { } name)
        {
            return false;
        }

        var type = data.UInt32(position);
        var count = data.UInt32(position + 4);
        position += 8;
        switch (type)
        {
            case TypeNumber when position + 8 <= end:
                _numbers[name] = data.UInt64(position);
                return true;
            case TypeNumbers when data.UInt32(position) is var length && length <= (end - position) / 8:
                _rows[name] = [.. Enumerable.Range(0, (int)length).Select(index => data.UInt64(position + 4 + index * 8))];
                return true;
            case TypeText:
                _texts[name] = ReadText(data, ref position, end) ?? "";
                return true;
            case TypeList or TypeListArray:
                var lists = new List<XdrList>();
                for (var index = 0; index < (type == TypeList ? 1 : count); index++)
                {
                    if (position >= end || Read(data, ref position, end, depth + 1, ref budget) is not { } inner)
                    {
                        return false;
                    }

                    lists.Add(inner);
                }

                _lists[name] = lists;
                return true;
            default:
                return true; // nothing that is needed; the size of the pair leads to the next one
        }
    }

    private static string? ReadText(Fields data, ref int position, int end)
    {
        var length = data.UInt32(position);
        if (length > end - position - 4)
        {
            return null;
        }

        var text = data.Text(position + 4, (int)length);
        position += 4 + ((int)length + 3) / 4 * 4;
        return text;
    }
}
