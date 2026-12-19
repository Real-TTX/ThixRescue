using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Search;

/// <summary>Films, and pictures that are packed like films (HEIC).</summary>
internal static class Films
{
    private const long Seconds1904 = 2_082_844_800;

    // ---- Boxes: MP4, MOV, HEIC … ---------------------------------------------------------------------------------------------------------------

    private static readonly HashSet<string> KnownBoxes =
    [
        "ftyp", "moov", "mdat", "free", "skip", "wide", "pnot", "PICT", "moof", "mfra", "uuid", "meta", "sidx", "ssix", "styp", "udta", "emsg", "prft", "junk", "jp2h", "jp2c", "jp2i", "jP  ", "idat", "thum", "pict",
    ];

    /// <summary>One box behind the other, each with its length and kind.</summary>
    public static FoundContent? Boxes(SearchContent content, long start)
    {
        var position = start;
        var kinds = new HashSet<string>();
        var brand = "";
        DateTimeOffset? time = null;
        while (position + 8 <= content.Length)
        {
            var head = content.Fields(position, 16, isBigEndian: true);
            var kind = System.Text.Encoding.Latin1.GetString(head.Slice(4, 4));
            if (!KnownBoxes.Contains(kind))
            {
                break;
            }

            var length = head.UInt32(0) switch { 1 => (long)Math.Min(head.UInt64(8), long.MaxValue / 2), 0 => kind == "jp2c" ? EndOfJpeg2000(content, position) - position : 0, var size => size };
            if (length < 8 || length > content.Length - position)
            {
                kinds.Add(kind);
                return Found(content.Length, isCut: true);
            }

            if (kind == "ftyp")
            {
                if (kinds.Count > 0 && !kinds.SetEquals(["jP  "]))
                {
                    break; // the next film begins here
                }

                brand = content.Text(position + 8, (int)Math.Min(length - 8, 64));
            }
            else if (kind == "moov")
            {
                time ??= TimeOfFilm(content, position + 8, position + length);
            }

            kinds.Add(kind);
            position += length;
        }

        return Found(position, isCut: false);

        FoundContent? Found(long end, bool isCut)
        {
            var ending = EndingOf(brand, kinds);
            var isPicture = ending is ".heic" or ".avif" or ".cr3" or ".jp2";
            var isWhole = isPicture ? kinds.Overlaps(["meta", "moov", "jp2c"]) && (ending == ".jp2" || kinds.Contains("mdat")) : kinds.Contains("moov") && (kinds.Contains("mdat") || kinds.Contains("moof"));
            if (!isWhole && !(kinds.Contains("ftyp") && (kinds.Contains("mdat") || kinds.Contains("moov"))))
            {
                return null;
            }

            var taken = isPicture && ending != ".jp2" ? TakenWithIn(content, start, end) : null;
            return new FoundContent(start, (isCut ? Math.Min(end, position + 8) : end) - start, ending, taken is { Camera.Length: > 0 } ? FoundGroup.Photo : isPicture ? FoundGroup.Picture : ending == ".m4a" ? FoundGroup.Sound : FoundGroup.Film, isCut || !isWhole)
            {
                Title = taken?.Camera ?? "", Time = taken?.Time ?? time, IsProven = isWhole && !isCut,
            };
        }
    }

    private static string EndingOf(string brand, HashSet<string> kinds)
    {
        var main = brand.Length >= 4 ? brand[..4] : "";
        return main switch
        {
            "heic" or "heix" or "heim" or "heis" => ".heic",
            "avif" or "avis" => ".avif",
            "mif1" or "msf1" => brand.Contains("avif", StringComparison.Ordinal) ? ".avif" : ".heic",
            "crx " => ".cr3",
            "jp2 " or "jpx " => ".jp2",
            "qt  " => ".mov",
            "M4A " or "M4B " => ".m4a",
            "M4V " => ".m4v",
            _ when main.StartsWith("3g", StringComparison.Ordinal) => ".3gp",
            "" => kinds.Contains("jP  ") ? ".jp2" : ".mov",
            _ => ".mp4",
        };
    }

    private static long EndOfJpeg2000(SearchContent content, long position) => content.Find(position + 8, Math.Min(content.Length, position + (1L << 30)), [0xFF, 0xD9]) is >= 0 and var end ? end + 2 : content.Length;

    private static DateTimeOffset? TimeOfFilm(SearchContent content, long position, long end)
    {
        for (var count = 0; position + 8 <= end && count < 64; count++)
        {
            var box = content.Fields(position, 32, isBigEndian: true);
            if (box.Slice(4, 4).SequenceEqual("mvhd"u8))
            {
                var seconds = box.UInt8(8) == 1 ? (long)Math.Min(box.UInt64(12), long.MaxValue) : box.UInt32(12);
                return seconds > Seconds1904 && seconds < Seconds1904 + 4_102_444_800 ? DateTimeOffset.FromUnixTimeSeconds(seconds - Seconds1904) : null;
            }

            position += Math.Max(8, box.UInt32(0));
        }

        return null;
    }

    /// <summary>The description of the camera lies anywhere near the beginning or end of the picture.</summary>
    private static TakenWith? TakenWithIn(SearchContent content, long start, long end)
    {
        const int Near = 1 << 20;
        foreach (var (from, to) in new[] { (start, Math.Min(end, start + Near)), (Math.Max(start + Near, end - Near), end) })
        {
            for (var place = content.Find(from, to, "Exif\0\0"u8); place >= 0; place = content.Find(place + 6, to, "Exif\0\0"u8))
            {
                if (content.Fields(place + 6, 2).UInt16(0) is 0x4D4D or 0x4949 && Tiffs.ReadTaken(content, place + 6) is { } taken)
                {
                    return taken;
                }
            }
        }

        return null;
    }

    // ---- Pieces with a length in front: WAV, AVI, WebP, AIFF ------------------------------------------------------------------------------------------

    public static FoundContent? Riff(SearchContent content, long start)
    {
        var head = content.Fields(start, 48);
        var kind = head.Text(8, 4);
        long length = head.UInt32(4) + 8L;
        if (head.StartsWith("RF64"u8) && head.Slice(12, 4).SequenceEqual("ds64"u8))
        {
            length = (long)Math.Min(head.UInt64(20), 1UL << 50) + 8;
        }

        var (ending, group) = kind switch { "WAVE" => (".wav", FoundGroup.Sound), "AVI" => (".avi", FoundGroup.Film), "WEBP" => (".webp", FoundGroup.Picture), _ => ("", FoundGroup.Other) };
        if (ending.Length == 0 || length < 20 || !Pictures.IsName(head.Slice(12, 4)))
        {
            return null;
        }

        if (kind == "WEBP" && head.Slice(12, 4).SequenceEqual("VP8X"u8) && Numbers24(head, 24) < 200 && Numbers24(head, 27) < 200)
        {
            group = FoundGroup.SmallPicture;
        }

        // an AVI of more than a gigabyte goes on in further parts
        while (kind == "AVI" && start + length + 12 <= content.Length && content.Fields(start + length, 12) is var next && next.StartsWith("RIFF"u8) && next.Slice(8, 4).SequenceEqual("AVIX"u8))
        {
            length += next.UInt32(4) + 8L;
        }

        var isCut = start + length > content.Length;
        return new FoundContent(start, Math.Min(length, content.Length - start), ending, group, isCut) { IsProven = false };
    }

    private static int Numbers24(Fields fields, int offset) => fields.UInt16(offset) | fields.UInt8(offset + 2) << 16;

    public static FoundContent? Aiff(SearchContent content, long start)
    {
        var head = content.Fields(start, 12, isBigEndian: true);
        var length = head.UInt32(4) + 8L;
        return head.Text(8, 4) is "AIFF" or "AIFC" && start + length <= content.Length ? new FoundContent(start, length, ".aiff", FoundGroup.Sound) { IsProven = false } : null;
    }

    // ---- Matroska ---------------------------------------------------------------------------------------------------------------------------------

    public static FoundContent? Matroska(SearchContent content, long start)
    {
        const uint Segment = 0x18538067;
        var position = start;
        var (_, size, length) = Element(content, position);
        if (size is < 8 or > 4096)
        {
            return null;
        }

        var kind = content.Text(position + length, (int)size);
        var isWeb = kind.Contains("webm", StringComparison.Ordinal);
        if (!isWeb && !kind.Contains("matroska", StringComparison.Ordinal))
        {
            return null;
        }

        position += length + size;
        (var id, size, length) = Element(content, position);
        if (id != Segment)
        {
            return null;
        }

        position += length;
        var isCut = false;
        if (size >= 0)
        {
            position += size;
            isCut = position > content.Length;
        }
        else
        {
            // recorded live: the length was never written, the parts have theirs
            while (position < content.Length && Element(content, position) is { Id: 0x114D9B74 or 0x1549A966 or 0x1654AE6B or 0x1F43B675 or 0x1C53BB6B or 0x1941A469 or 0x1043A770 or 0x1254C367 or 0xEC } part && part.Size >= 0)
            {
                position += part.Length + part.Size;
            }
        }

        return new FoundContent(start, Math.Min(position, content.Length) - start, isWeb ? ".webm" : ".mkv", FoundGroup.Film, isCut) { IsProven = !isCut };
    }

    /// <summary>A number whose first bits say how long it is, then the size written the same way; -1 for a size nobody knew.</summary>
    private static (uint Id, long Size, int Length) Element(SearchContent content, long position)
    {
        var data = content.Read(position, 12);
        var first = data.Length == 0 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)data[0]) - 23;
        if (first is < 1 or > 4 || data.Length < 12)
        {
            return (0, 0, 0);
        }

        uint id = 0;
        for (var index = 0; index < first; index++)
        {
            id = id << 8 | data[index];
        }

        var width = System.Numerics.BitOperations.LeadingZeroCount((uint)data[first]) - 23;
        if (width > 8)
        {
            return (0, 0, 0);
        }

        long size = data[first] & (1 << 8 - width) - 1;
        var isUnknown = size == (1 << 8 - width) - 1;
        for (var index = 1; index < width; index++)
        {
            size = size << 8 | data[first + index];
            isUnknown &= data[first + index] == 0xFF;
        }

        return (id, isUnknown ? -1 : size, first + width);
    }

    // ---- MPEG -------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Packets of 188 bytes that begin with 0x47 – in cameras with four bytes in front of each.</summary>
    public static FoundContent? Transport(SearchContent content, long start)
    {
        const int Fewest = 100;
        var head = content.Read(start, 5);
        var (size, sync) = head.Length == 5 && head[0] == 0x47 ? (188, 0) : (192, 4);
        long packets = 0;
        for (var position = start; position + size <= content.Length;)
        {
            var part = content.From(position);
            if (part.Length < size)
            {
                part = content.Read(position, size);
            }

            var count = 0;
            while ((count + 1) * size <= part.Length && part[count * size + sync] == 0x47)
            {
                count++;
            }

            packets += count;
            position += (long)count * size;
            if (count == 0 || (count + 1) * size <= part.Length)
            {
                break;
            }
        }

        // it begins with the table of its programs
        var pid = content.Fields(start + sync + 1, 2, isBigEndian: true).UInt16(0) & 0x1FFF;
        return packets < Fewest ? null : new FoundContent(start, packets * size, size == 188 ? ".ts" : ".mts", FoundGroup.Film, pid is not (0 or 17));
    }

    /// <summary>DVD and older cameras: packs, each with packets that say their length.</summary>
    public static FoundContent? Program(SearchContent content, long start)
    {
        var position = start;
        long packs = 0;
        while (position + 14 <= content.Length)
        {
            var head = content.Fields(position, 14, isBigEndian: true);
            var mark = head.UInt32(0);
            if (mark == 0x1BA)
            {
                position += (head.UInt8(4) & 0xC0) == 0x40 ? 14 + (head.UInt8(13) & 7) : 12;
                packs++;
            }
            else if (mark == 0x1B9)
            {
                position += 4;
                break;
            }
            else if (mark is >= 0x1BB and <= 0x1FF)
            {
                position += 6 + head.UInt16(4);
            }
            else
            {
                break;
            }
        }

        return packs < 8 ? null : new FoundContent(start, Math.Min(position, content.Length) - start, ".mpg", FoundGroup.Film);
    }

    // ---- Windows Media, Flash -----------------------------------------------------------------------------------------------------------------------

    public static FoundContent? Asf(SearchContent content, long start)
    {
        var head = content.Fields(start, 30);
        if (head.UInt64(0) != 0x11CF668E75B22630 || head.UInt64(16) is < 100 or > 1 << 20)
        {
            return null;
        }

        var position = start + 30;
        var isFilm = false;
        long size = 0;
        for (var index = 0; index < Math.Min(head.UInt32(24), 100); index++)
        {
            var part = content.Fields(position, 80);
            if (part.UInt64(0) == 0x11CFA9478CABDCA1)
            {
                size = (long)Math.Min(part.UInt64(40), long.MaxValue);
            }

            // the kind of a stream
            isFilm |= part.UInt64(0) == 0x11CFA9B7B7DC0791 && part.UInt64(24) == 0x11CF5B4DBC19EFC0;
            position += (long)Math.Clamp(part.UInt64(16), 24, 1 << 24);
        }

        return size < 100 ? null : new FoundContent(start, Math.Min(size, content.Length - start), isFilm ? ".wmv" : ".wma", isFilm ? FoundGroup.Film : FoundGroup.Sound, start + size > content.Length);
    }

    public static FoundContent? Flash(SearchContent content, long start)
    {
        var position = start + 13;
        var count = 0;
        while (position + 11 <= content.Length)
        {
            var tag = content.Read(position, 11);
            var size = Numbers.BigInt24(tag.AsSpan(1)) + 11;
            if (tag[0] is not (8 or 9 or 18) || content.UInt32(position + size, isBigEndian: true) != size)
            {
                break;
            }

            position += size + 4;
            count++;
        }

        return count < 3 ? null : new FoundContent(start, position - start, ".flv", FoundGroup.Film);
    }
}
