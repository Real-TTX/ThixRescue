using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Search;

/// <summary>Documents, databases and texts that begin in a way of their own.</summary>
internal static class Documents
{
    private const long LongestText = 64L << 20;

    // ---- PDF ----------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A PDF ends with "%%EOF" and, before it, the place of its table. Every change adds another such end; one made for the web has its first end near the beginning, and says its length
    /// there.
    /// </summary>
    public static FoundContent? Pdf(SearchContent content, long start)
    {
        const long Longest = 4L << 30;
        var head = content.Text(start, 1024);
        if (!char.IsAsciiDigit(head.ElementAtOrDefault(5)))
        {
            return null;
        }

        if (head.IndexOf("/Linearized", StringComparison.Ordinal) is > 0 and var mark && head.IndexOf("/L ", mark, StringComparison.Ordinal) is > 0 and var place
            && long.TryParse(new string([.. head[(place + 3)..].TakeWhile(char.IsAsciiDigit)]), out var length) && length > 1000 && start + length <= content.Length && EndsHere(content, start + length))
        {
            return Found(start + length);
        }

        long end = -1;
        for (var position = start; position < Math.Min(content.Length, start + Longest);)
        {
            var found = content.Find(position, Math.Min(content.Length, start + Longest), "%%EOF"u8);
            if (found < 0)
            {
                break;
            }

            var next = found + 5;
            next += content.HasAt(next, "\r\n"u8) ? 2 : content.HasAt(next, "\n"u8) || content.HasAt(next, "\r"u8) ? 1 : 0;
            if (HasTable(content, start, found))
            {
                end = next;
                if (!GoesOn(content, next))
                {
                    return Found(end);
                }
            }
            else if (end >= 0)
            {
                break; // that one belongs to another file
            }

            position = next;
        }

        return end >= 0 ? Found(end) : null;

        FoundContent Found(long last) => new(start, last - start, ".pdf", FoundGroup.Document) { Title = TitleOf(content, start, last) };
    }

    private static bool EndsHere(SearchContent content, long end) => content.Text(end - 16, 16).Contains("%%EOF", StringComparison.Ordinal);

    /// <summary>In front of the end stands where the table begins: it must really be there, or the end is that of another file.</summary>
    private static bool HasTable(SearchContent content, long start, long end)
    {
        var tail = content.Text(Math.Max(start, end - 64), (int)Math.Min(64, end - start));
        var mark = tail.LastIndexOf("startxref", StringComparison.Ordinal);
        if (mark < 0 || !long.TryParse(tail[(mark + 9)..].Trim(), out var offset))
        {
            return false;
        }

        var table = content.Text(start + offset, 24).TrimStart();
        return offset == 0 || table.StartsWith("xref", StringComparison.Ordinal) || table.Length > 3 && char.IsAsciiDigit(table[0]) && table.Contains(" obj", StringComparison.Ordinal);
    }

    /// <summary>A change that was added: the next object, or the next table.</summary>
    private static bool GoesOn(SearchContent content, long position)
    {
        var next = content.Text(position, 32).TrimStart('\r', '\n', ' ');
        return next.StartsWith("xref", StringComparison.Ordinal) || next.StartsWith('%') && !next.StartsWith("%PDF", StringComparison.Ordinal) || next.Length > 0 && char.IsAsciiDigit(next[0]) && next.Contains(" obj", StringComparison.Ordinal);
    }

    private static string TitleOf(SearchContent content, long start, long end)
    {
        const int Near = 256 * 1024;
        foreach (var (from, to) in new[] { (Math.Max(start, end - Near), end), (start, Math.Min(end, start + Near)) })
        {
            var place = content.Find(from, to, "/Title"u8);
            if (place < 0)
            {
                continue;
            }

            var data = content.Read(place + 6, 600);
            var first = data.AsSpan().IndexOfAnyExcept((byte)' ', (byte)'\r', (byte)'\n');
            if (first < 0)
            {
                continue;
            }

            byte[] text = [];
            if (data[first] == '(')
            {
                var value = new List<byte>();
                for (var index = first + 1; index < data.Length && data[index] != ')'; index++)
                {
                    if (data[index] != '\\' || index + 1 >= data.Length)
                    {
                        value.Add(data[index]);
                    }
                    else if (data[index + 1] is >= (byte)'0' and <= (byte)'7' && index + 3 < data.Length)
                    {
                        value.Add((byte)((data[index + 1] - '0') * 64 + (data[index + 2] - '0') * 8 + data[index + 3] - '0'));
                        index += 3;
                    }
                    else
                    {
                        value.Add(data[++index]);
                    }
                }

                text = [.. value];
            }
            else if (data[first] == '<' && data[first + 1] != '<')
            {
                var digits = new string([.. Encoding.Latin1.GetString(data, first + 1, data.Length - first - 1).TakeWhile(char.IsAsciiHexDigit)]);
                text = Convert.FromHexString(digits[..(digits.Length / 2 * 2)]);
            }

            var title = text is [0xFE, 0xFF, ..] ? Encoding.BigEndianUnicode.GetString(text, 2, text.Length - 2) : text is [0xEF, 0xBB, 0xBF, ..] ? Encoding.UTF8.GetString(text, 3, text.Length - 3) : Encoding.Latin1.GetString(text);
            if (title.Trim() is { Length: > 1 } clean && clean.All(character => !char.IsControl(character) && character != '\uFFFD'))
            {
                return clean;
            }
        }

        return "";
    }

    // ---- Office of before 2007, and everything else in its containers ---------------------------------------------------------------------------------------

    /// <summary>A small file system of its own: a table says which sectors are in use, so the last one is the end.</summary>
    public static FoundContent? Office(SearchContent content, long start)
    {
        const uint Last = 0xFFFFFFFA;
        var head = content.Fields(start, 512);
        var shift = head.UInt16(30);
        if (head.UInt64(0) != 0xE11AB1A1E011CFD0 || shift is not (9 or 12) || head.UInt16(28) != 0xFFFE)
        {
            return null;
        }

        var sector = 1 << shift;
        long PlaceOf(uint number) => start + ((long)number + 1) * sector;
        var tables = new List<uint>();
        for (var index = 0; index < 109; index++)
        {
            tables.Add(head.UInt32(76 + index * 4));
        }

        var more = head.UInt32(68);
        for (var count = 0; more < Last && count < Math.Min(head.UInt32(72), 4096) && PlaceOf(more) + sector <= content.Length; count++)
        {
            var list = content.Fields(PlaceOf(more), sector);
            for (var index = 0; index < sector / 4 - 1; index++)
            {
                tables.Add(list.UInt32(index * 4));
            }

            more = list.UInt32(sector - 4);
        }

        tables = [.. tables.Take((int)Math.Min(head.UInt32(44), 1 << 20)).Where(table => table < Last)];
        if (tables.Count == 0 || tables.Exists(table => PlaceOf(table) + sector > content.Length))
        {
            return null;
        }

        long highest = -1;
        for (var table = tables.Count - 1; table >= 0 && highest < 0; table--)
        {
            var entries = content.Fields(PlaceOf(tables[table]), sector);
            for (var index = sector / 4 - 1; index >= 0; index--)
            {
                if (entries.UInt32(index * 4) != 0xFFFFFFFF)
                {
                    highest = (long)table * (sector / 4) + index;
                    break;
                }
            }
        }

        if (highest < 0)
        {
            return null;
        }

        var end = start + (highest + 2) * sector;
        var names = NamesIn(content, head.UInt32(48), tables, sector, PlaceOf);
        var ending = names.Contains("WordDocument") ? ".doc" : names.Contains("Workbook") || names.Contains("Book") ? ".xls" : names.Contains("PowerPoint Document") ? ".ppt" : names.Contains("VisioDocument") ? ".vsd"
            : names.Any(name => name.StartsWith("__substg1.0_", StringComparison.Ordinal)) ? ".msg" : names.Contains("Catalog") ? ".db" : names.Any(name => name.Length > 0 && name[0] >= 0x3800 && name[0] < 0x4840) ? ".msi" : ".ole";
        var group = ending is ".doc" or ".xls" or ".ppt" or ".vsd" or ".msg" ? FoundGroup.Document : FoundGroup.Other;
        return new FoundContent(start, Math.Min(end, content.Length) - start, ending, group, end > content.Length) { IsProven = false };
    }

    private static HashSet<string> NamesIn(SearchContent content, uint first, List<uint> tables, int sector, Func<uint, long> placeOf)
    {
        var names = new HashSet<string>();
        for (var (number, count) = (first, 0); number < 0xFFFFFFFA && count < 64 && number / (sector / 4) < tables.Count; count++)
        {
            var folder = content.Fields(placeOf(number), sector);
            for (var at = 0; at + 128 <= folder.Length; at += 128)
            {
                if (folder.UInt16(at + 64) is >= 4 and <= 64 and var length)
                {
                    names.Add(Encoding.Unicode.GetString(folder.Slice(at, length - 2)));
                }
            }

            number = content.Fields(placeOf(tables[(int)(number / (sector / 4))]) + number % (sector / 4) * 4, 4).UInt32(0);
        }

        return names;
    }

    // ---- Databases, mail ------------------------------------------------------------------------------------------------------------------------------------

    public static FoundContent? Sqlite(SearchContent content, long start)
    {
        var head = content.Fields(start, 100, isBigEndian: true);
        var page = head.UInt16(16) is 1 ? 65536 : head.UInt16(16);
        var length = (long)page * head.UInt32(28);
        return page < 512 || (page & page - 1) != 0 || length == 0 ? null
            : new FoundContent(start, Math.Min(length, content.Length - start), ".sqlite", FoundGroup.Other, start + length > content.Length) { IsProven = false };
    }

    /// <summary>The mailbox of Outlook says how long it is.</summary>
    public static FoundContent? Outlook(SearchContent content, long start)
    {
        var head = content.Fields(start, 240);
        if (head.UInt16(8) is not (0x4D53 or 0x4F53 or 0x5341))
        {
            return null;
        }

        var length = head.UInt16(10) >= 23 ? (long)Math.Min(head.UInt64(184), 1UL << 50) : head.UInt32(168);
        return length < 1024 ? null : new FoundContent(start, Math.Min(length, content.Length - start), head.UInt16(8) == 0x4F53 ? ".ost" : ".pst", FoundGroup.Other, start + length > content.Length) { IsProven = false };
    }

    // ---- Texts ------------------------------------------------------------------------------------------------------------------------------------------------

    public static FoundContent? Rtf(SearchContent content, long start)
    {
        var depth = 0;
        for (var position = start; position < Math.Min(content.Length, start + LongestText);)
        {
            var part = content.From(position);
            for (var index = 0; index < part.Length; index++)
            {
                switch (part[index])
                {
                    case (byte)'\\':
                        index++;
                        break;
                    case (byte)'{':
                        depth++;
                        break;
                    case (byte)'}' when --depth == 0:
                        return new FoundContent(start, EndOfLine(content, position + index + 1) - start, ".rtf", FoundGroup.Document);
                    case 0:
                        return null;
                }
            }

            position += part.Length;
        }

        return null;
    }

    /// <summary>Texts whose beginning says what they are: web pages, XML, address books, calendars, messages.</summary>
    public static FoundContent? Text(SearchContent content, long start)
    {
        var begin = start + (content.HasAt(start, [0xEF, 0xBB, 0xBF]) ? 3 : 0);
        var head = content.Text(begin, 2048);
        if (head.StartsWith("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
        {
            return Until("END:VCARD"u8, "BEGIN:VCARD", ".vcf", "");
        }

        if (head.StartsWith("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
        {
            return Until("END:VCALENDAR"u8, "BEGIN:VCALENDAR", ".ics", "");
        }

        if (head.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) || head.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
        {
            var title = head.IndexOf("<title>", StringComparison.OrdinalIgnoreCase) is > 0 and var from && head.IndexOf("</title>", from, StringComparison.OrdinalIgnoreCase) is > 0 and var to
                ? System.Net.WebUtility.HtmlDecode(Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(head[(from + 7)..to]))).Trim() : "";
            return Until("</html>"u8, null, ".html", title) ?? Until("</HTML>"u8, null, ".html", title);
        }

        if (head.StartsWith("<?xml", StringComparison.Ordinal))
        {
            return Xml(head);
        }

        if (head.StartsWith("Received: ", StringComparison.Ordinal) || head.StartsWith("Return-Path: ", StringComparison.Ordinal) || head.StartsWith("Delivered-To: ", StringComparison.Ordinal) || head.StartsWith("From: ", StringComparison.Ordinal))
        {
            var lines = head.Split('\n').Select(line => line.TrimEnd('\r')).TakeWhile(line => line.Length > 0).ToList();
            string Value(string name) => lines.Find(line => line.StartsWith(name, StringComparison.OrdinalIgnoreCase))?[name.Length..].Trim() ?? "";
            if (Value("Subject:").Length == 0 && Value("Date:").Length == 0)
            {
                return null;
            }

            var time = DateTimeOffset.TryParse(Value("Date:").Split('(')[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : (DateTimeOffset?)null;
            return new FoundContent(start, EndOfText(content, begin) - start, ".eml", FoundGroup.Document) { Title = Value("Subject:"), Time = time, IsProven = false };
        }

        return null;

        FoundContent? Until(ReadOnlySpan<byte> last, string? again, string ending, string title)
        {
            var limit = EndOfText(content, begin);
            var end = content.Find(begin, limit, last);
            while (end >= 0)
            {
                var next = EndOfLine(content, end + last.Length);
                if (again is null || !content.Text(next, again.Length + 2).TrimStart().StartsWith(again, StringComparison.OrdinalIgnoreCase))
                {
                    return new FoundContent(start, next - start, ending, FoundGroup.Document) { Title = title };
                }

                end = content.Find(next, limit, last);
            }

            return null;
        }

        FoundContent? Xml(string text)
        {
            // the first element is the last one to be closed
            for (var at = text.IndexOf('<', 5); at >= 0 && at + 1 < text.Length; at = text.IndexOf('<', at + 1))
            {
                if (text[at + 1] is '!' or '?')
                {
                    continue;
                }

                var name = new string([.. text[(at + 1)..].TakeWhile(character => char.IsLetterOrDigit(character) || character is ':' or '_' or '-' or '.')]);
                var ending = name switch { "svg" => ".svg", "gpx" => ".gpx", "kml" => ".kml", "html" => ".html", "plist" => ".plist", "FictionBook" => ".fb2", "TrainingCenterDatabase" => ".tcx", _ => ".xml" };
                return name.Length == 0 ? null : Until(Encoding.Latin1.GetBytes($"</{name}>"), null, ending, "");
            }

            return null;
        }
    }

    private static long EndOfLine(SearchContent content, long position) => position + (content.HasAt(position, "\r\n"u8) ? 2 : content.HasAt(position, "\n"u8) ? 1 : 0);

    /// <summary>Up to the first byte no text has: behind the end of a file the sector is filled with zeros.</summary>
    private static long EndOfText(SearchContent content, long position)
    {
        var limit = Math.Min(content.Length, position + LongestText);
        while (position < limit)
        {
            var part = content.From(position);
            var end = part.IndexOfAny(NoText);
            if (end >= 0)
            {
                return Math.Min(position + end, limit);
            }

            position += part.Length;
        }

        return limit;
    }

    private static readonly System.Buffers.SearchValues<byte> NoText = System.Buffers.SearchValues.Create([0, 1, 2, 3, 4, 5, 6, 7, 8, 11, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 28, 29, 30, 31]);
}
