using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Search;

/// <summary>Archives, and the documents that are archives (Word, Excel, OpenOffice).</summary>
internal static partial class Archives
{
    // ---- ZIP ----------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Every file with a head in front, then a list of all of them, then the end. A program that did not know the length beforehand wrote it behind the file.</summary>
    public static FoundContent? Zip(SearchContent content, long start)
    {
        var position = start;
        var names = new List<string>();
        (long Place, long Size, int Packing) description = default;
        while (position + 22 <= content.Length)
        {
            var head = content.Fields(position, 46);
            switch (head.UInt32(0))
            {
                case 0x04034B50:
                    var (flags, packing, size) = (head.UInt16(6), head.UInt16(8), (long)head.UInt32(18));
                    var (nameLength, extraLength) = (head.UInt16(26), head.UInt16(28));
                    var name = content.Text(position + 30, Math.Min((int)nameLength, 512));
                    var data = position + 30 + nameLength + extraLength;
                    if (nameLength == 0 || name.Any(char.IsControl))
                    {
                        return Cut();
                    }

                    size = size == uint.MaxValue ? LargeSize(content.Fields(position + 30 + nameLength, extraLength), head.UInt32(22) == uint.MaxValue) : size;
                    if ((flags & 8) != 0 && size == 0)
                    {
                        if (EndOfStream(content, data) is not { } end)
                        {
                            position = data;
                            return Cut();
                        }

                        size = end.Size;
                        position = end.Next;
                    }
                    else
                    {
                        position = data + size;
                        position += (flags & 8) == 0 ? 0 : content.UInt32(position) == 0x08074B50 ? 16 : 0;
                    }

                    if (name is "docProps/core.xml" or "meta.xml")
                    {
                        description = (data, size, packing);
                    }

                    if (names.Count < 200)
                    {
                        names.Add(name == "mimetype" && size < 200 && packing == 0 ? "mimetype:" + content.Text(data, (int)size) : name);
                    }

                    break;
                case 0x02014B50:
                    position += 46 + head.UInt16(28) + head.UInt16(30) + head.UInt16(32);
                    break;
                case 0x06064B50:
                    position += 12 + (long)Math.Min(head.UInt64(4), 1UL << 32);
                    break;
                case 0x07064B50:
                    position += 20;
                    break;
                case 0x05054B50:
                    position += 6 + head.UInt16(4);
                    break;
                case 0x06054B50:
                    var last = position + 22 + head.UInt16(20);
                    return last > content.Length ? Cut() : Whole(last);
                default:
                    return Cut();
            }
        }

        return Cut();

        FoundContent Whole(long end)
        {
            var (ending, group) = KindOf(names);
            var (title, time) = description.Size is > 0 and < 1 << 20 ? Describe(content, description) : ("", null);
            return new FoundContent(start, end - start, ending, group) { Title = title, Time = time };
        }

        // the files in front of the break can still be taken out with a repair program
        FoundContent? Cut() => names.Count == 0 || position - start < 1024 ? null : Whole(Math.Min(position, content.Length)) with { IsCut = true, IsProven = false };
    }

    private static long LargeSize(Fields extra, bool hasBoth)
    {
        for (var at = 0; at + 4 <= extra.Length; at += 4 + extra.UInt16(at + 2))
        {
            if (extra.UInt16(at) == 1)
            {
                return (long)Math.Min(extra.UInt64(at + (hasBoth ? 12 : 4)), 1UL << 50);
            }
        }

        return uint.MaxValue;
    }

    /// <summary>Behind a file without a length in front stands a mark, and the length that shows whether it is the right one.</summary>
    private static (long Size, long Next)? EndOfStream(SearchContent content, long data)
    {
        var limit = Math.Min(content.Length, data + (8L << 30));
        for (var place = content.Find(data, limit, "PK"u8); place >= 0; place = content.Find(place + 2, limit, "PK"u8))
        {
            var mark = content.Fields(place, 24);
            if (mark.UInt32(0) == 0x08074B50)
            {
                if (mark.UInt32(8) == place - data)
                {
                    return (place - data, place + 16);
                }

                if (mark.UInt64(8) == (ulong)(place - data))
                {
                    return (place - data, place + 24);
                }
            }
        }

        return null;
    }

    private static (string Ending, FoundGroup Group) KindOf(List<string> names)
    {
        bool Has(string start) => names.Exists(name => name.StartsWith(start, StringComparison.Ordinal));
        var kind = names.FirstOrDefault(name => name.StartsWith("mimetype:", StringComparison.Ordinal)) ?? "";
        return kind.Contains("opendocument.text", StringComparison.Ordinal) ? (".odt", FoundGroup.Document)
            : kind.Contains("opendocument.spreadsheet", StringComparison.Ordinal) ? (".ods", FoundGroup.Document)
            : kind.Contains("opendocument.presentation", StringComparison.Ordinal) ? (".odp", FoundGroup.Document)
            : kind.Contains("opendocument.graphics", StringComparison.Ordinal) ? (".odg", FoundGroup.Document)
            : kind.Contains("epub", StringComparison.Ordinal) ? (".epub", FoundGroup.Document)
            : Has("word/") ? (".docx", FoundGroup.Document)
            : Has("xl/") ? (".xlsx", FoundGroup.Document)
            : Has("ppt/") ? (".pptx", FoundGroup.Document)
            : Has("visio/") ? (".vsdx", FoundGroup.Document)
            : Has("AndroidManifest.xml") ? (".apk", FoundGroup.Archive)
            : Has("META-INF/MANIFEST.MF") ? (".jar", FoundGroup.Archive)
            : Has("Index/Presentation") || Has("Index/Slide") ? (".key", FoundGroup.Document)
            : Has("Index/CalculationEngine") && Has("Index/Tables") && !Has("Index/Section") ? (".numbers", FoundGroup.Document)
            : Has("Index/Document.iwa") ? (".pages", FoundGroup.Document)
            : (".zip", FoundGroup.Archive);
    }

    /// <summary>Title and time from the description inside of a document.</summary>
    private static (string, DateTimeOffset?) Describe(SearchContent content, (long Place, long Size, int Packing) part)
    {
        try
        {
            var packed = content.Read(part.Place, (int)part.Size);
            using Stream stream = part.Packing == 8 ? new DeflateStream(new MemoryStream(packed), CompressionMode.Decompress) : new MemoryStream(packed);
            var text = new StreamReader(stream, Encoding.UTF8).ReadToEnd();
            var time = DateTimeOffset.TryParse(ChangedPattern().Match(text).Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var value) ? value : (DateTimeOffset?)null;
            return (System.Net.WebUtility.HtmlDecode(TitlePattern().Match(text).Groups[1].Value).Trim(), time);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            return ("", null);
        }
    }

    [GeneratedRegex("<dc:title[^>]*>([^<]{1,200})</dc:title>")]
    private static partial Regex TitlePattern();

    [GeneratedRegex("<(?:dcterms:modified|dc:date)[^>]*>([^<]{10,40})</")]
    private static partial Regex ChangedPattern();

    // ---- 7z, RAR ------------------------------------------------------------------------------------------------------------------------------------

    public static FoundContent? SevenZip(SearchContent content, long start)
    {
        var head = content.Read(start, 32);
        var fields = new Fields(head);
        if (head.Length < 32 || fields.UInt16(4) != 0x1C27 || Checksums.Crc32(head.AsSpan(12, 20)) != fields.UInt32(8))
        {
            return null;
        }

        var length = 32 + (long)Math.Min(fields.UInt64(12), 1UL << 50) + (long)Math.Min(fields.UInt64(20), 1UL << 40);
        return new FoundContent(start, Math.Min(length, content.Length - start), ".7z", FoundGroup.Archive, start + length > content.Length) { IsProven = false };
    }

    /// <summary>Blocks with their length in front; the last one is marked.</summary>
    public static FoundContent? Rar(SearchContent content, long start)
    {
        var version = content.Read(start + 4, 4);
        if (version is not [0x1A, 0x07, _, ..] || version[2] > 1)
        {
            return null;
        }

        var isNew = version[2] == 1;
        var position = start + (isNew ? 8 : 7);
        for (var blocks = 0; position + 7 <= content.Length; blocks++)
        {
            var (length, isLast) = isNew ? NewBlock(content.Read(position, 40)) : OldBlock(content.Fields(position, 11));
            if (length == 0)
            {
                return blocks < 2 ? null : new FoundContent(start, position - start, ".rar", FoundGroup.Archive, IsCut: true) { IsProven = false };
            }

            position += length;
            if (isLast)
            {
                return position > content.Length ? null : new FoundContent(start, position - start, ".rar", FoundGroup.Archive);
            }
        }

        return new FoundContent(start, content.Length - start, ".rar", FoundGroup.Archive, IsCut: true) { IsProven = false };
    }

    private static (long Length, bool IsLast) OldBlock(Fields head)
    {
        var (kind, flags, size) = (head.UInt8(2), head.UInt16(3), head.UInt16(5));
        return kind is < 0x72 or > 0x7B || size < 7 ? default : (size + ((flags & 0x8000) != 0 ? (long)head.UInt32(7) : 0), kind == 0x7B);
    }

    private static (long Length, bool IsLast) NewBlock(byte[] data)
    {
        var at = 4;
        long Number()
        {
            long value = 0;
            for (var shift = 0; shift < 63 && at < data.Length; shift += 7)
            {
                value |= (long)(data[at] & 0x7F) << shift;
                if ((data[at++] & 0x80) == 0)
                {
                    break;
                }
            }

            return value;
        }

        var size = Number();
        var front = at;
        var (kind, flags) = (Number(), Number());
        var extra = (flags & 1) != 0 ? Number() : 0;
        var content = (flags & 2) != 0 ? Number() : 0;
        return kind is < 1 or > 5 || size is < 2 or > 1 << 21 || extra > size || content < 0 ? default : (front + size + content, kind == 5);
    }

    // ---- What packs a single file -------------------------------------------------------------------------------------------------------------------------

    public static FoundContent? Gzip(SearchContent content, long start)
    {
        var head = content.Fields(start, 10);
        var flags = head.UInt8(3);
        if ((flags & 0xE0) != 0 || head.UInt8(9) is > 13 and not 255)
        {
            return null;
        }

        var position = start + 10;
        position += (flags & 4) != 0 ? 2 + content.Fields(position, 2).UInt16(0) : 0;
        var name = "";
        if ((flags & 8) != 0)
        {
            name = content.Text(position, 255).Split('\0')[0];
            position += name.Length + 1;
        }

        position += (flags & 16) != 0 ? content.Text(position, 255).Split('\0')[0].Length + 1 : 0;
        position += (flags & 2) != 0 ? 2 : 0;
        var inflated = Inflater.Measure(content, position, out var beginning);
        var isTar = beginning.Length >= 262 && beginning.AsSpan(257, 5).SequenceEqual("ustar"u8);
        var title = name.Any(char.IsControl) ? "" : name;
        var ending = isTar ? ".tar.gz" : Path.GetExtension(title) is { Length: > 1 and < 8 } inner ? inner + ".gz" : ".gz";
        title = isTar || ending != ".gz" ? Path.GetFileNameWithoutExtension(title) : title;
        if (!inflated.IsWhole)
        {
            return inflated.End - start < 4096 ? null : new FoundContent(start, inflated.End - start, ending, FoundGroup.Archive, IsCut: true) { Title = title, IsProven = false };
        }

        var end = inflated.End + 8;
        return end > content.Length || content.UInt32(inflated.End + 4) != (uint)inflated.Size ? null : new FoundContent(start, end - start, ending, FoundGroup.Archive) { Title = title, Time = Units.FromUnixSeconds(head.UInt32(4)) };
    }

    /// <summary>The end is a mark of six bytes that may begin at any bit.</summary>
    public static FoundContent? Bzip(SearchContent content, long start)
    {
        const ulong Block = 0x314159265359;
        const ulong End = 0x177245385090;
        const ulong Mask = (1UL << 48) - 1;
        var head = content.Read(start, 10);
        if (head.Length < 10 || head[3] is < (byte)'1' or > (byte)'9' || (new Fields(head, isBigEndian: true).UInt64(2) & Mask) is var first && first != Block && first != End)
        {
            return null;
        }

        ulong window = 0;
        var limit = Math.Min(content.Length, start + (4L << 30));
        for (var position = start + 4; position < limit;)
        {
            var part = content.From(position);
            for (var index = 0; index < part.Length; index++)
            {
                window = window << 8 | part[index];
                for (var bit = 7; bit >= 0; bit--)
                {
                    if ((window >> bit & Mask) == End)
                    {
                        // behind it a checksum of 32 bits, filled up to a whole byte
                        var end = position + index + 1 + (32 - bit + 7) / 8;
                        return new FoundContent(start, end - start, ".bz2", FoundGroup.Archive);
                    }
                }
            }

            position += part.Length;
        }

        return null;
    }

    public static FoundContent? Xz(SearchContent content, long start)
    {
        if (content.Fields(start, 6).UInt16(4) != 0x005A)
        {
            return null;
        }

        var limit = Math.Min(content.Length, start + (16L << 30));
        for (var place = content.Find(start + 20, limit, "YZ"u8); place >= 0; place = content.Find(place + 1, limit, "YZ"u8))
        {
            // twelve bytes with a checksum, and everything in steps of four
            var tail = content.Read(place - 10, 12);
            if ((place + 2 - start) % 4 == 0 && Checksums.Crc32(tail.AsSpan(4, 6)) == new Fields(tail).UInt32(0))
            {
                return new FoundContent(start, place + 2 - start, ".xz", FoundGroup.Archive);
            }
        }

        return null;
    }

    public static FoundContent? Zstandard(SearchContent content, long start)
    {
        var flags = content.Fields(start + 4, 1).UInt8(0);
        if ((flags & 8) != 0)
        {
            return null;
        }

        var position = start + 5 + ((flags & 0x20) != 0 ? 0 : 1) + (flags & 3) switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 } + (flags >> 6) switch { 0 => (flags & 0x20) != 0 ? 1 : 0, 1 => 2, 2 => 4, _ => 8 };
        for (var isLast = false; !isLast; )
        {
            var head = content.Fields(position, 4).UInt32(0) & 0xFFFFFF;
            var (kind, size) = (head >> 1 & 3, (long)(head >> 3));
            if (kind == 3 || size > 1 << 18 || position + 3 > content.Length)
            {
                return null;
            }

            isLast = (head & 1) != 0;
            position += 3 + (kind == 1 ? 1 : size);
        }

        position += (flags & 4) != 0 ? 4 : 0;
        return position > content.Length ? null : new FoundContent(start, position - start, ".zst", FoundGroup.Archive);
    }

    /// <summary>A head of 512 bytes for every file with its length in octal digits; two empty ones at the end.</summary>
    public static FoundContent? Tar(SearchContent content, long start)
    {
        var position = start;
        var files = 0;
        while (position + 512 <= content.Length)
        {
            var head = content.Read(position, 512);
            if (!head.AsSpan().ContainsAnyExcept((byte)0))
            {
                // filled up to twenty blocks by most programs
                var end = position + 1024;
                var filled = start + (end - start + 10239) / 10240 * 10240;
                end = filled <= content.Length && !content.Read(position, (int)(filled - position)).AsSpan().ContainsAnyExcept((byte)0) ? filled : end;
                return files == 0 ? null : new FoundContent(start, Math.Min(end, content.Length) - start, ".tar", FoundGroup.Archive);
            }

            if (!head.AsSpan(257).StartsWith("ustar"u8) || !IsSumRight(head))
            {
                break;
            }

            files++;
            position += 512 + (Number(head.AsSpan(124, 12)) + 511) / 512 * 512;
        }

        return files < 2 ? null : new FoundContent(start, Math.Min(position, content.Length) - start, ".tar", FoundGroup.Archive, IsCut: true) { IsProven = false };
    }

    private static bool IsSumRight(byte[] head)
    {
        var expected = Number(head.AsSpan(148, 8));
        long sum = 0;
        for (var index = 0; index < 512; index++)
        {
            sum += index is >= 148 and < 156 ? ' ' : head[index];
        }

        return sum == expected;
    }

    private static long Number(ReadOnlySpan<byte> digits)
    {
        long value = 0;
        if ((digits[0] & 0x80) != 0)
        {
            foreach (var part in digits[4..])
            {
                value = value << 8 | part;
            }

            return Math.Clamp(value, 0, 1L << 50);
        }

        foreach (var digit in digits)
        {
            if (digit is >= (byte)'0' and <= (byte)'7')
            {
                value = value << 3 | (uint)(digit - '0');
            }
            else if (digit != ' ')
            {
                break;
            }
        }

        return value;
    }
}

/// <summary>Goes through a deflate stream only to see where it ends and how much comes out. What .NET has does not tell how much it has read.</summary>
internal sealed class Inflater
{
    private const int MaximumBits = 15;
    private const int KeptBeginning = 512;

    private static readonly int[] Order = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];
    private static readonly int[] LengthBase = [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258];
    private static readonly int[] LengthBits = [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];

    private readonly SearchContent _content;
    private readonly byte[] _beginning = new byte[KeptBeginning];
    private long _position;
    private ulong _waiting;
    private int _count;
    private long _size;
    private bool _isDamaged;

    private Inflater(SearchContent content, long position) => (_content, _position) = (content, position);

    /// <param name="beginning">The first bytes that came out.</param>
    /// <returns>Where it ends or breaks off, how much came out.</returns>
    public static (long End, long Size, bool IsWhole) Measure(SearchContent content, long position, out byte[] beginning)
    {
        var inflater = new Inflater(content, position);
        var isLast = false;
        while (!isLast && !inflater._isDamaged)
        {
            isLast = inflater.Bits(1) == 1;
            switch (inflater.Bits(2))
            {
                case 0:
                    inflater.Stored();
                    break;
                case 1:
                    inflater.Packed(Table([.. Enumerable.Range(0, 288).Select(code => code < 144 ? 8 : code < 256 ? 9 : code < 280 ? 7 : 8)])!, Table([.. Enumerable.Repeat(5, 30)], isComplete: false)!);
                    break;
                case 2:
                    inflater.Dynamic();
                    break;
                default:
                    inflater._isDamaged = true;
                    break;
            }
        }

        beginning = inflater._beginning.AsSpan(0, (int)Math.Min(inflater._size, KeptBeginning)).ToArray();
        return (inflater._position - inflater._count / 8, inflater._size, isLast && !inflater._isDamaged);
    }

    private void Fill()
    {
        while (_count <= 56)
        {
            var part = _content.From(_position);
            if (part.IsEmpty)
            {
                _isDamaged |= _count <= 0;
                return;
            }

            for (var index = 0; index < part.Length && _count <= 56; index++, _position++)
            {
                _waiting |= (ulong)part[index] << _count;
                _count += 8;
            }
        }
    }

    private int Bits(int count)
    {
        if (_count < count)
        {
            Fill();
        }

        var value = (int)(_waiting & (1UL << count) - 1);
        _waiting >>= count;
        _count -= count;
        _isDamaged |= _count < 0;
        return value;
    }

    private void Out(int value)
    {
        if (_size < KeptBeginning)
        {
            _beginning[_size] = (byte)value;
        }

        _size++;
    }

    private void Stored()
    {
        Bits(_count % 8);
        var (length, check) = (Bits(16), Bits(16));
        if ((length ^ 0xFFFF) != check)
        {
            _isDamaged = true;
            return;
        }

        for (; length > 0 && _size < KeptBeginning && !_isDamaged; length--)
        {
            Out(Bits(8));
        }

        // the rest is passed over
        for (; length > 0 && _count > 0; length--)
        {
            Out(Bits(8));
        }

        _position += length;
        _size += length;
        _isDamaged |= _position > _content.Length;
    }

    private void Dynamic()
    {
        var (literals, distances, lengths) = (Bits(5) + 257, Bits(5) + 1, Bits(4) + 4);
        var sizes = new int[19];
        for (var index = 0; index < lengths; index++)
        {
            sizes[Order[index]] = Bits(3);
        }

        if (literals > 286 || distances > 30 || Table(sizes) is not { } codes)
        {
            _isDamaged = true;
            return;
        }

        var all = new int[literals + distances];
        for (var index = 0; index < all.Length && !_isDamaged;)
        {
            var code = Symbol(codes);
            if (code < 16)
            {
                all[index++] = code;
                continue;
            }

            var (value, repeat) = code switch { 16 => (index > 0 ? all[index - 1] : -1, 3 + Bits(2)), 17 => (0, 3 + Bits(3)), _ => (0, 11 + Bits(7)) };
            if (value < 0 || index + repeat > all.Length)
            {
                _isDamaged = true;
                return;
            }

            all.AsSpan(index, repeat).Fill(value);
            index += repeat;
        }

        if (_isDamaged || all[256] == 0 || Table(all[..literals]) is not { } literalTable || Table(all[literals..], isComplete: false) is not { } distanceTable)
        {
            _isDamaged = true;
            return;
        }

        Packed(literalTable, distanceTable);
    }

    private void Packed(short[] literals, short[] distances)
    {
        while (!_isDamaged)
        {
            var symbol = Symbol(literals);
            if (symbol < 256)
            {
                Out(symbol);
                continue;
            }

            if (symbol == 256)
            {
                return;
            }

            if (symbol > 285)
            {
                _isDamaged = true;
                return;
            }

            var length = LengthBase[symbol - 257] + Bits(LengthBits[symbol - 257]);
            var code = Symbol(distances);
            var distance = code < 4 ? code + 1 : ((2 + (code & 1)) << (code >> 1) - 1) + 1 + Bits((code >> 1) - 1);
            if (code > 29 || distance > _size)
            {
                _isDamaged = true;
                return;
            }

            for (; length > 0 && _size < KeptBeginning; length--)
            {
                Out(_beginning[_size - distance]);
            }

            _size += length;
        }
    }

    /// <summary>The symbol for every beginning of 15 bits, with the number of its bits in the upper part; null when the lengths make no code.</summary>
    private static short[]? Table(int[] lengths, bool isComplete = true)
    {
        Span<int> count = stackalloc int[MaximumBits + 1];
        foreach (var length in lengths)
        {
            count[length]++;
        }

        count[0] = 0;
        Span<int> next = stackalloc int[MaximumBits + 2];
        var left = 1;
        for (var bits = 1; bits <= MaximumBits; bits++)
        {
            left = (left << 1) - count[bits];
            next[bits + 1] = next[bits] + count[bits] << 1;
            if (left < 0)
            {
                return null;
            }
        }

        if (left > 0 && isComplete && lengths.Count(length => length > 0) > 1)
        {
            return null;
        }

        var table = new short[1 << MaximumBits];
        Array.Fill(table, (short)-1);
        for (var symbol = 0; symbol < lengths.Length; symbol++)
        {
            if (lengths[symbol] is > 0 and var length)
            {
                // the bits of a code come in reverse
                var code = next[length]++;
                var reversed = 0;
                for (var bit = 0; bit < length; bit++)
                {
                    reversed |= (code >> bit & 1) << length - 1 - bit;
                }

                for (var place = reversed; place < table.Length; place += 1 << length)
                {
                    table[place] = (short)(symbol | length << 9);
                }
            }
        }

        // nine bits for the symbol leave six for the length: the sign is never set
        return table;
    }

    private int Symbol(short[] table)
    {
        if (_count < MaximumBits)
        {
            Fill();
        }

        var entry = table[_waiting & (1 << MaximumBits) - 1];
        if (entry < 0)
        {
            _isDamaged = true;
            return 256;
        }

        var length = entry >> 9;
        _waiting >>= length;
        _count -= length;
        _isDamaged |= _count < 0;
        return entry & 511;
    }
}
