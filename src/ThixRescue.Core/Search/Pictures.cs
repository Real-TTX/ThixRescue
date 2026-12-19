using System.Buffers.Binary;
using System.Globalization;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Search;

/// <summary>Pictures: how long they are, when and with what they were taken.</summary>
internal static class Pictures
{
    private const int SmallSide = 200;
    private const long LargestPicture = 4L << 30;

    private static FoundGroup GroupOf(long width, long height, TakenWith? taken) => taken is { Camera.Length: > 0 } ? FoundGroup.Photo : width < SmallSide && height < SmallSide ? FoundGroup.SmallPicture : FoundGroup.Picture;

    // ---- JPEG ---------------------------------------------------------------------------------------------------------------------------------

    public static FoundContent? Jpeg(SearchContent content, long start)
    {
        var position = start + 2;
        var hasFrame = false;
        long drawn = 0; // behind the last lines of the picture
        var (width, height) = (0, 0);
        TakenWith? taken = null;
        while (position < content.Length)
        {
            var head = content.Fields(position, 10, isBigEndian: true);
            if (head.UInt8(0) != 0xFF)
            {
                return Cut();
            }

            var marker = head.UInt8(1);
            var length = head.UInt16(2);
            switch (marker)
            {
                case 0xFF:
                    position++;
                    continue;
                case 0xD9:
                    return hasFrame ? Whole(position + 2) : null;
                case 0x01:
                    position += 2;
                    continue;
                case < 0xC0 or (>= 0xD0 and <= 0xD8):
                    return Cut();
                case 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF:
                    (hasFrame, height, width) = (true, head.UInt16(5), head.UInt16(7));
                    break;
                case 0xE1 when content.HasAt(position + 4, "Exif\0\0"u8):
                    taken ??= Tiffs.ReadTaken(content, position + 10);
                    break;
            }

            if (length < 2 || drawn > 0 && marker is not (0xC4 or 0xDA or 0xDB or 0xDC or 0xDD or 0xFE))
            {
                return Cut();
            }

            position += 2 + length;
            if (marker == 0xDA)
            {
                if (!hasFrame)
                {
                    return null;
                }

                position = drawn = EndOfScan(content, position);
            }
        }

        return Cut();

        FoundContent Whole(long end) => new(start, end - start, ".jpg", GroupOf(width, height, taken)) { Title = taken?.Camera ?? "", Time = taken?.Time };

        // what comes before the first lines of the picture is worth nothing
        FoundContent? Cut() => hasFrame && drawn - start > 4096 ? Whole(Math.Min(drawn, content.Length)) with { IsCut = true, IsProven = false } : null;
    }

    /// <summary>The packed picture runs to the next marker; a byte FF inside of it is followed by a zero.</summary>
    private static long EndOfScan(SearchContent content, long position)
    {
        while (position < content.Length)
        {
            var part = content.From(position);
            var found = part.IndexOf((byte)0xFF);
            if (found < 0)
            {
                position += part.Length;
                continue;
            }

            position += found;
            var next = found + 1 < part.Length ? part[found + 1] : content.Fields(position, 2).UInt8(1);
            if (next is 0 or (>= 0xD0 and <= 0xD7))
            {
                position += 2;
            }
            else
            {
                return position;
            }
        }

        return content.Length;
    }

    // ---- PNG, GIF, BMP ----------------------------------------------------------------------------------------------------------------------------

    /// <summary>Pieces with a length, a kind and a checksum.</summary>
    public static FoundContent? Png(SearchContent content, long start)
    {
        var head = content.Fields(start, 33, isBigEndian: true);
        if (head.UInt32(4) != 0x0D0A1A0A || !head.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return null;
        }

        var group = GroupOf(head.UInt32(16), head.UInt32(20), null);
        for (var position = start + 8; position < content.Length;)
        {
            var piece = content.Fields(position, 8, isBigEndian: true);
            var length = piece.UInt32(0);
            if (length > int.MaxValue || piece.Slice(4, 4) is var kind && !IsName(kind) || !IsChecksumRight(content, position + 4, length + 4))
            {
                return position - start > 1024 ? new FoundContent(start, position - start, ".png", group, IsCut: true) { IsProven = false } : null;
            }

            position += 12 + (long)length;
            if (kind.SequenceEqual("IEND"u8))
            {
                return new FoundContent(start, position - start, ".png", group);
            }
        }

        return null;
    }

    internal static bool IsName(ReadOnlySpan<byte> kind) => kind.Length > 0 && kind.IndexOfAnyExceptInRange((byte)' ', (byte)'z') < 0;

    private static bool IsChecksumRight(SearchContent content, long position, long length)
    {
        var sum = 0xFFFFFFFF;
        var end = position + length;
        if (end + 4 > content.Length)
        {
            return false;
        }

        while (position < end)
        {
            var part = content.From(position);
            part = part[..(int)Math.Min(part.Length, end - position)];
            sum = Checksums.Crc32(sum, part);
            position += part.Length;
        }

        return ~sum == content.UInt32(end, isBigEndian: true);
    }

    public static FoundContent? Gif(SearchContent content, long start)
    {
        var head = content.Fields(start, 13);
        if (head.UInt8(4) is not ((byte)'7' or (byte)'9') || head.UInt8(5) != 'a')
        {
            return null;
        }

        var group = GroupOf(head.UInt16(6), head.UInt16(8), null);
        var position = start + 13 + ColoursOf(head.UInt8(10));
        while (position < content.Length)
        {
            var block = content.Fields(position, 10);
            switch (block.UInt8(0))
            {
                case 0x3B:
                    return new FoundContent(start, position + 1 - start, ".gif", group);
                case 0x21:
                    position = EndOfBlocks(content, position + 2);
                    break;
                case 0x2C:
                    position = EndOfBlocks(content, position + 11 + ColoursOf(block.UInt8(9)));
                    break;
                default:
                    return position - start > 1024 ? new FoundContent(start, position - start, ".gif", group, IsCut: true) { IsProven = false } : null;
            }
        }

        return null;

        static int ColoursOf(byte flags) => (flags & 0x80) != 0 ? 3 << ((flags & 7) + 1) : 0;
    }

    /// <summary>Blocks of up to 255 bytes, the last one is empty.</summary>
    private static long EndOfBlocks(SearchContent content, long position)
    {
        while (content.From(position) is { Length: > 0 } part)
        {
            position += part[0] + 1;
            if (part[0] == 0)
            {
                break;
            }
        }

        return position;
    }

    public static FoundContent? Bitmap(SearchContent content, long start)
    {
        var head = content.Fields(start, 54);
        var (size, offset, rest) = (head.UInt32(2), head.UInt32(10), head.UInt32(14));
        var (width, height, bits) = ((int)head.UInt32(18), Math.Abs((long)(int)head.UInt32(22)), head.UInt16(28));
        if (rest is not (40 or 52 or 56 or 64 or 108 or 124) || head.UInt16(26) != 1 || bits is not (1 or 4 or 8 or 16 or 24 or 32) || width is <= 0 or > 100_000 || height is 0 or > 100_000 || offset < 14 + rest || offset > size
            || head.UInt32(30) == 0 && (width * (long)bits + 31) / 32 * 4 * height + offset is var expected && (size < expected || size > expected + 4096) || start + size > content.Length)
        {
            return null;
        }

        return new FoundContent(start, size, ".bmp", GroupOf(width, height, null)) { IsProven = false };
    }

    // ---- TIFF and what cameras make of it ------------------------------------------------------------------------------------------------------------

    public static FoundContent? Tiff(SearchContent content, long start)
    {
        if (Tiffs.Walk(content, start) is not { } found || found.End - start < 100)
        {
            return null;
        }

        var ending = found.Ending(content.Fields(start, 12));
        var isCut = found.End > content.Length;
        return new FoundContent(start, Math.Min(found.End, content.Length) - start, ending, ending != ".tif" ? FoundGroup.Photo : GroupOf(found.Width, found.Height, null), isCut) { Title = found.Camera, Time = found.Time };
    }

    /// <summary>Fuji: a head with the places of the preview, the description and the raw picture.</summary>
    public static FoundContent? Fuji(SearchContent content, long start)
    {
        var head = content.Fields(start, 160, isBigEndian: true);
        long end = 0;
        for (var at = 84; at < 132; at += 8)
        {
            end = Math.Max(end, (long)head.UInt32(at) + head.UInt32(at + 4));
        }

        if (end < 4096 || end > LargestPicture || start + end > content.Length)
        {
            return null;
        }

        // the preview is a JPEG and knows when it was taken
        var preview = Jpeg(content, start + head.UInt32(84));
        return new FoundContent(start, end, ".raf", FoundGroup.Photo) { Title = preview?.Title is { Length: > 0 } camera ? camera : head.Text(28, 32), Time = preview?.Time };
    }

    /// <summary>Photoshop: a head, then four parts with their lengths, then the picture – every line packed by itself.</summary>
    public static FoundContent? Photoshop(SearchContent content, long start)
    {
        var head = content.Fields(start, 26, isBigEndian: true);
        var (version, channels, height, width, depth) = (head.UInt16(4), head.UInt16(12), (long)head.UInt32(14), (long)head.UInt32(18), head.UInt16(22));
        if (version is not (1 or 2) || channels is 0 or > 56 || height is 0 or > 300_000 || width is 0 or > 300_000 || depth is not (1 or 8 or 16 or 32))
        {
            return null;
        }

        var position = start + 26;
        for (var part = 0; part < 3; part++)
        {
            var isLong = version == 2 && part == 2;
            var fields = content.Fields(position, 8, isBigEndian: true);
            position += isLong ? 8 + (long)Math.Min(fields.UInt64(0), 1UL << 50) : 4 + (long)fields.UInt32(0);
        }

        var packing = content.Fields(position, 2, isBigEndian: true).UInt16(0);
        position += 2;
        if (packing == 0)
        {
            position += (width * depth + 7) / 8 * height * channels;
        }
        else if (packing == 1)
        {
            var size = version == 2 ? 4 : 2;
            var lines = channels * height;
            long sum = 0;
            for (long line = 0; line < lines && position + line * size < content.Length; line += 4096)
            {
                var lengths = content.Fields(position + line * size, (int)Math.Min(4096, lines - line) * size, isBigEndian: true);
                for (var index = 0; index * size < lengths.Length; index++)
                {
                    sum += size == 4 ? lengths.UInt32(index * 4) : lengths.UInt16(index * 2);
                }
            }

            position += lines * size + sum;
        }
        else
        {
            return null;
        }

        return position > content.Length ? null : new FoundContent(start, position - start, version == 2 ? ".psb" : ".psd", FoundGroup.Picture) { IsProven = false };
    }
}

/// <summary>When and with what a picture was taken.</summary>
internal sealed record TakenWith(string Camera, DateTimeOffset? Time);

/// <summary>What a walk through the lists of a TIFF has shown.</summary>
internal sealed class TiffWalk
{
    /// <summary>Behind the last byte anything points to.</summary>
    public long End { get; set; }

    public long Width { get; set; }

    public long Height { get; set; }

    public string Make { get; set; } = "";

    public string Model { get; set; } = "";

    public DateTimeOffset? Time { get; set; }

    public DateTimeOffset? Changed { get; set; }

    public bool IsRaw { get; set; }

    public bool IsDng { get; set; }

    public string Camera => Model.StartsWith(Make.Split(' ')[0], StringComparison.OrdinalIgnoreCase) ? Model : $"{Make} {Model}".Trim();

    public string Ending(Fields head) =>
        head.UInt16(8) == 0x5243 ? ".cr2"
        : head.UInt16(2) is 0x4F52 or 0x5352 || head.Slice(0, 4).SequenceEqual("IIRO"u8) || head.Slice(0, 4).SequenceEqual("IIRS"u8) ? ".orf"
        : IsDng ? ".dng"
        : !IsRaw ? ".tif"
        : Make.ToUpperInvariant() switch
        {
            var make when make.StartsWith("NIKON", StringComparison.Ordinal) => ".nef",
            var make when make.StartsWith("SONY", StringComparison.Ordinal) => ".arw",
            var make when make.StartsWith("PENTAX", StringComparison.Ordinal) || make.StartsWith("RICOH", StringComparison.Ordinal) => ".pef",
            var make when make.StartsWith("SAMSUNG", StringComparison.Ordinal) => ".srw",
            _ => ".tif",
        };
}

/// <summary>The lists of TIFF: pictures, raw pictures and the description inside of a JPEG are made of them.</summary>
internal static class Tiffs
{
    private const int MaximumLists = 64;
    private const int MaximumEntries = 4096;

    public static TakenWith? ReadTaken(SearchContent content, long start) => Walk(content, start, isInside: true) is { } found ? new TakenWith(found.Camera, found.Time ?? found.Changed) : null;

    /// <param name="isInside">The description inside of a JPEG: pictures it points to are not looked at.</param>
    public static TiffWalk? Walk(SearchContent content, long start, bool isInside = false)
    {
        var order = content.Fields(start, 2);
        var isBig = order.UInt16(0) == 0x4D4D;
        if (!isBig && order.UInt16(0) != 0x4949)
        {
            return null;
        }

        var walk = new TiffWalk();
        var open = new Queue<uint>([content.UInt32(start + 4, isBig)]);
        var seen = new HashSet<uint>();
        var good = 0;
        while (open.TryDequeue(out var place) && seen.Count < MaximumLists)
        {
            if (place < 8 || !seen.Add(place) || start + place + 2 > content.Length)
            {
                continue;
            }

            int count = content.Fields(start + place, 2, isBig).UInt16(0);
            var list = content.Fields(start + place + 2, count * 12 + 4, isBig);
            if (count is 0 or > MaximumEntries || list.Length < count * 12)
            {
                continue;
            }

            good++;
            walk.End = Math.Max(walk.End, start + place + 2 + count * 12 + 4);
            ReadList(content, start, list, count, isBig, isInside, walk, open);
            if (seen.Count <= MaximumLists)
            {
                open.Enqueue(list.UInt32(count * 12)); // the next one
            }
        }

        return good > 0 ? walk : null;
    }

    private static void ReadList(SearchContent content, long start, Fields list, int count, bool isBig, bool isInside, TiffWalk walk, Queue<uint> open)
    {
        long[] offsets = [], lengths = [];
        uint previewStart = 0, previewLength = 0;
        for (var index = 0; index < count; index++)
        {
            var entry = list.At(index * 12);
            var (tag, kind, number) = (entry.UInt16(0), entry.UInt16(2), entry.UInt32(4));
            var width = kind switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 4 or 9 or 11 or 13 => 4, 5 or 10 or 12 => 8, _ => 0 };
            var size = (long)number * width;
            if (width == 0 || size > 1L << 32)
            {
                continue;
            }

            var place = size <= 4 ? -1 : start + entry.UInt32(8);
            if (place >= 0)
            {
                walk.End = Math.Max(walk.End, place + size);
            }

            long[] Values(int maximum)
            {
                var data = place < 0 ? new Fields(entry.Slice(8, 4).ToArray(), isBig) : content.Fields(place, (int)Math.Min(size, (long)maximum * width), isBig);
                return [.. Enumerable.Range(0, data.Length / width).Take((int)Math.Min(number, maximum)).Select(value => width == 2 ? data.UInt16(value * 2) : width == 4 ? (long)data.UInt32(value * 4) : data.UInt8(value))];
            }

            string Text() => place < 0 ? Fields.Clean(entry.Slice(8, (int)Math.Min(number, 4))) : Fields.Clean(content.Read(place, (int)Math.Min(size, 64)));
            switch (tag)
            {
                case 256 when Values(1) is [var value]:
                    walk.Width = Math.Max(walk.Width, value);
                    break;
                case 257 when Values(1) is [var value]:
                    walk.Height = Math.Max(walk.Height, value);
                    break;
                case 262 when Values(1) is [32803 or 34892]: // the colours as the sensor has them
                    walk.IsRaw = true;
                    break;
                case 271 when walk.Make.Length == 0:
                    walk.Make = Text();
                    break;
                case 272 when walk.Model.Length == 0:
                    walk.Model = Text();
                    break;
                case 306:
                    walk.Changed ??= TimeOf(Text());
                    break;
                case 36867:
                    walk.Time ??= TimeOf(Text());
                    break;
                case 50706:
                    walk.IsDng = true;
                    break;
                case 273 or 324:
                    offsets = Values(1 << 20);
                    break;
                case 279 or 325:
                    lengths = Values(1 << 20);
                    break;
                case 513:
                    previewStart = entry.UInt32(8);
                    break;
                case 514:
                    previewLength = entry.UInt32(8);
                    break;
                case 330 or 34665 or 34853 or 40965:
                    foreach (var value in Values(16))
                    {
                        open.Enqueue((uint)value);
                    }

                    break;
            }
        }

        if (isInside)
        {
            return;
        }

        for (var index = 0; index < Math.Min(offsets.Length, lengths.Length); index++)
        {
            walk.End = Math.Max(walk.End, start + offsets[index] + lengths[index]);
        }

        if (previewLength > 0)
        {
            walk.End = Math.Max(walk.End, start + previewStart + (long)previewLength);
        }
    }

    /// <summary>"2019:08:14 12:33:05", the clock of the camera.</summary>
    internal static DateTimeOffset? TimeOf(string text) =>
        DateTime.TryParseExact(text, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) && time.Year is > 1980 and < 2100 ? new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Local)) : null;
}
