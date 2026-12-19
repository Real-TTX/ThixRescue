using System.Text;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Search;

/// <summary>Music and recordings.</summary>
internal static class Sounds
{
    private const int FewestFrames = 8;

    private static readonly int[][] Rates =
    [
        [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448], // version 1, layer I, II, III
        [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384],
        [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320],
        [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256], // version 2, layer I, then II and III
        [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160],
    ];

    // ---- MP3 and AAC ------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Perhaps a description (ID3), then frames one behind the other, each with its length in its head.</summary>
    public static FoundContent? Mpeg(SearchContent content, long start)
    {
        var position = start;
        var title = "";
        var head = content.Read(start, 10);
        var hasTag = head.AsSpan().StartsWith("ID3"u8) && head is [_, _, _, < 10, _, _, < 128, < 128, < 128, < 128];
        if (head.AsSpan().StartsWith("ID3"u8))
        {
            if (!hasTag)
            {
                return null;
            }

            var size = head[6] << 21 | head[7] << 14 | head[8] << 7 | head[9];
            title = TitleOf(content, start, size);
            position += 10 + size + ((head[5] & 0x10) != 0 ? 10 : 0);
        }

        var (frames, ending) = (0, "");
        while (position + 7 <= content.Length)
        {
            var part = content.From(position);
            var (length, kind) = FrameOf(part.Length >= 7 ? part : content.Read(position, 7));
            if (length == 0 || ending.Length > 0 && kind != ending || position + length > content.Length)
            {
                break;
            }

            ending = kind;
            position += length;
            frames++;
        }

        if (frames < (hasTag ? 2 : FewestFrames))
        {
            return null;
        }

        if (content.HasAt(position, "TAG"u8) && position + 128 <= content.Length)
        {
            title = title.Length > 0 ? title : Joined(Clean(content.Text(position + 33, 30)), Clean(content.Text(position + 3, 30)));
            position += 128;
        }

        return new FoundContent(start, position - start, ending, FoundGroup.Sound) { Title = title };
    }

    private static (int Length, string Kind) FrameOf(ReadOnlySpan<byte> head)
    {
        if (head[0] != 0xFF || (head[1] & 0xE0) != 0xE0)
        {
            return default;
        }

        var layer = head[1] >> 1 & 3; // 3 for I, 2 for II, 1 for III, 0 for AAC
        if (layer == 0)
        {
            var size = (head[3] & 3) << 11 | head[4] << 3 | head[5] >> 5;
            return (head[1] & 0xF0) == 0xF0 && size > 7 && (head[2] >> 2 & 15) < 13 ? (size, ".aac") : default;
        }

        var version = head[1] >> 3 & 3; // 3 for 1, 2 for 2, 0 for 2.5
        var (rate, frequency) = (head[2] >> 4, head[2] >> 2 & 3);
        if (version == 1 || rate is 0 or 15 || frequency == 3 || (head[3] & 3) == 2)
        {
            return default;
        }

        var bits = Rates[version == 3 ? 3 - layer : layer == 3 ? 3 : 4][rate] * 1000;
        var samples = (frequency switch { 0 => 44100, 1 => 48000, _ => 32000 }) / (version switch { 3 => 1, 2 => 2, _ => 4 });
        var padding = head[2] >> 1 & 1;
        var length = layer == 3 ? (12 * bits / samples + padding) * 4 : (version != 3 && layer == 1 ? 72 : 144) * bits / samples + padding;
        return (length, layer == 1 ? ".mp3" : layer == 2 ? ".mp2" : ".mp1");
    }

    /// <summary>"Performer - title".</summary>
    private static string TitleOf(SearchContent content, long start, int size)
    {
        var tag = content.Fields(start, Math.Min(size + 10, 1 << 18), isBigEndian: true);
        var version = tag.UInt8(3);
        var (title, performer) = ("", "");
        for (var at = 10; version is 3 or 4 && at + 10 < tag.Length && tag.UInt8(at) != 0;)
        {
            var length = version == 3 ? (int)Math.Min(tag.UInt32(at + 4), 1 << 24) : tag.UInt8(at + 4) << 21 | tag.UInt8(at + 5) << 14 | tag.UInt8(at + 6) << 7 | tag.UInt8(at + 7);
            if (length is > 1 and < 1000)
            {
                var name = tag.Slice(at, 4);
                var text = tag.Slice(at + 11, length - 1);
                string Value(ReadOnlySpan<byte> bytes) => Clean(tag.UInt8(at + 10) switch
                {
                    1 => bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) ? Encoding.BigEndianUnicode.GetString(bytes[2..]) : Encoding.Unicode.GetString(bytes[Math.Min(2, bytes.Length)..]),
                    2 => Encoding.BigEndianUnicode.GetString(bytes),
                    3 => Encoding.UTF8.GetString(bytes),
                    _ => Encoding.Latin1.GetString(bytes),
                });
                title = name.SequenceEqual("TIT2"u8) ? Value(text) : title;
                performer = name.SequenceEqual("TPE1"u8) ? Value(text) : performer;
            }

            at += 10 + length;
        }

        return Joined(performer, title);
    }

    private static string Joined(string performer, string title) => title.Length == 0 ? "" : performer.Length == 0 ? title : $"{performer} - {title}";

    private static string Clean(string text) => string.Concat(text.Split('\0')[0].Where(character => !char.IsControl(character))).Trim();

    // ---- FLAC -------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Descriptions, then frames whose heads are numbered and have a checksum. The last frame is unpacked to see where it ends.</summary>
    public static FoundContent? Flac(SearchContent content, long start)
    {
        var position = start + 4;
        var info = content.Fields(position, 38, isBigEndian: true);
        if ((info.UInt8(0) & 0x7F) != 0 || Numbers.BigInt24(content.Read(position + 1, 3)) != 34)
        {
            return null;
        }

        var (blockSize, sizeBits) = (info.UInt16(6), info.UInt32(14));
        var (channels, bits, samples) = ((int)(sizeBits >> 9 & 7) + 1, (int)(sizeBits >> 4 & 31) + 1, (long)(sizeBits & 15) << 32 | info.UInt32(18));
        for (var isLast = false; !isLast && position + 4 <= content.Length;)
        {
            var head = content.Read(position, 4);
            isLast = (head[0] & 0x80) != 0;
            if ((head[0] & 0x7F) > 6)
            {
                return null;
            }

            position += 4 + Numbers.BigInt24(head.AsSpan(1));
        }

        var description = position;
        var frames = blockSize > 0 && samples > 0 ? (samples + blockSize - 1) / blockSize : 0;
        for (long frame = 0; position + 16 < content.Length; frame++)
        {
            // the head of the next one, else the end of this one
            if (FlacFrame.HeadLength(content.Read(position, 16)) == 0)
            {
                break;
            }

            var next = frame == frames - 1 ? -1 : FlacFrame.FindNext(content, position + 16, Math.Min(content.Length, position + 1 + Math.Max(blockSize, (ushort)4096) * (long)channels * 5));
            if (next < 0)
            {
                position += FlacFrame.Measure(content.Read(position, Math.Max(65536, blockSize * channels * 5)), channels, bits, blockSize);
                break;
            }

            position = next;
        }

        return position <= description ? null : new FoundContent(start, position - start, ".flac", FoundGroup.Sound) { Title = "" };
    }

    // ---- Ogg --------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Pages with a table of their parts; the last page of every stream says so.</summary>
    public static FoundContent? Ogg(SearchContent content, long start)
    {
        var position = start;
        var open = new HashSet<uint>();
        var (pages, ending) = (0, ".ogg");
        while (position + 27 <= content.Length)
        {
            var head = content.Fields(position, 27 + 255 + 64);
            if (!head.StartsWith("OggS"u8) || head.UInt8(4) != 0)
            {
                break;
            }

            var (flags, stream, parts) = (head.UInt8(5), head.UInt32(14), head.UInt8(26));
            var size = 27 + parts;
            if (pages > 0 && open.Count == 0 && (flags & 2) != 0)
            {
                break; // the next file
            }

            if (pages == 0)
            {
                ending = head.Slice(size, 8).SequenceEqual("OpusHead"u8) ? ".opus" : head.Slice(size + 1, 6).SequenceEqual("theora"u8) ? ".ogv" : ".ogg";
            }

            foreach (var part in head.Slice(27, parts))
            {
                size += part;
            }

            open.Add(stream);
            if ((flags & 4) != 0)
            {
                open.Remove(stream);
            }

            position += size;
            pages++;
        }

        return pages < 2 ? null : new FoundContent(start, Math.Min(position, content.Length) - start, ending, ending == ".ogv" ? FoundGroup.Film : FoundGroup.Sound, open.Count > 0) { IsProven = open.Count == 0 };
    }

    public static FoundContent? Midi(SearchContent content, long start)
    {
        var head = content.Fields(start, 14, isBigEndian: true);
        if (head.UInt32(4) != 6 || head.UInt16(8) > 2)
        {
            return null;
        }

        var position = start + 14;
        for (var track = 0; track < head.UInt16(10); track++)
        {
            var part = content.Fields(position, 8, isBigEndian: true);
            if (!part.StartsWith("MTrk"u8))
            {
                return null;
            }

            position += 8 + part.UInt32(4);
        }

        return position == start + 14 || position > content.Length ? null : new FoundContent(start, position - start, ".mid", FoundGroup.Sound);
    }
}

/// <summary>One frame of FLAC: its head with a checksum, then every channel packed by itself.</summary>
internal static class FlacFrame
{
    private static readonly byte[] Table = [.. Enumerable.Range(0, 256).Select(value =>
    {
        for (var bit = 0; bit < 8; bit++)
        {
            value = (value << 1 ^ ((value & 0x80) != 0 ? 0x07 : 0)) & 0xFF;
        }

        return (byte)value;
    })];

    /// <summary>The length of the head; 0 when there is none, or its checksum is wrong.</summary>
    public static int HeadLength(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16 || data[0] != 0xFF || (data[1] & 0xFE) != 0xF8 || data[2] >> 4 == 0 || (data[2] & 15) == 15 || data[3] >> 4 > 10 || (data[3] & 1) != 0)
        {
            return 0;
        }

        var number = data[4] < 0x80 ? 1 : System.Numerics.BitOperations.LeadingZeroCount(~((uint)data[4] << 24));
        if (number is > 7)
        {
            return 0;
        }

        var length = 4 + number + (data[2] >> 4) switch { 6 => 1, 7 => 2, _ => 0 } + (data[2] & 15) switch { 12 => 1, 13 or 14 => 2, _ => 0 };
        byte sum = 0;
        foreach (var value in data[..length])
        {
            sum = Table[sum ^ value];
        }

        return sum == data[length] ? length + 1 : 0;
    }

    public static long FindNext(SearchContent content, long position, long limit)
    {
        while ((position = content.Find(position, limit, [0xFF])) >= 0)
        {
            if (HeadLength(content.Read(position, 16)) > 0)
            {
                return position;
            }

            position++;
        }

        return -1;
    }

    /// <summary>The length of a whole frame: every sample is passed over as it is packed.</summary>
    public static int Measure(byte[] data, int channels, int depth, int usualSize)
    {
        var head = HeadLength(data);
        var size = (data[2] >> 4) switch
        {
            1 => 192, 2 => 576, 3 => 1152, 4 => 2304, 5 => 4608, 6 => data[head - 2] + 1, 7 => (data[head - 3] << 8 | data[head - 2]) + 1, var power and >= 8 => 256 << power - 8, _ => usualSize,
        };
        if ((data[2] & 15) is 12 && data[2] >> 4 is 6 or 7 || (data[2] & 15) is 13 or 14 && data[2] >> 4 is 6 or 7)
        {
            // the rate stands between the size and the checksum
            var back = (data[2] & 15) == 12 ? 1 : 2;
            size = data[2] >> 4 == 6 ? data[head - 2 - back] + 1 : (data[head - 3 - back] << 8 | data[head - 2 - back]) + 1;
        }

        var arrangement = data[3] >> 4;
        channels = arrangement < 8 ? arrangement + 1 : 2;
        depth = (data[3] >> 1 & 7) switch { 1 => 8, 2 => 12, 4 => 16, 5 => 20, 6 => 24, 7 => 32, _ => depth };
        var bits = new BitReader(data, head * 8);
        for (var channel = 0; channel < channels; channel++)
        {
            // the difference of two channels needs one bit more
            var width = depth + (arrangement is 8 or 10 && channel == 1 || arrangement == 9 && channel == 0 ? 1 : 0);
            bits.Skip(1);
            var kind = bits.Read(6);
            if (bits.Read(1) == 1)
            {
                width -= bits.Zeros() + 1;
            }

            if (kind == 0)
            {
                bits.Skip(width);
            }
            else if (kind == 1)
            {
                bits.Skip((long)width * size);
            }
            else
            {
                var order = kind >= 32 ? kind - 31 : kind - 8;
                bits.Skip((long)width * order);
                if (kind >= 32)
                {
                    var precision = bits.Read(4) + 1;
                    bits.Skip(5 + precision * order);
                }

                var parameter = bits.Read(2) == 0 ? 4 : 5;
                var parts = 1 << bits.Read(4);
                for (var part = 0; part < parts && !bits.IsAtEnd; part++)
                {
                    var rice = bits.Read(parameter);
                    var count = size / parts - (part == 0 ? order : 0);
                    if (rice == (1 << parameter) - 1)
                    {
                        bits.Skip((long)bits.Read(5) * count);
                        continue;
                    }

                    for (var sample = 0; sample < count && !bits.IsAtEnd; sample++)
                    {
                        bits.Zeros();
                        bits.Skip(rice);
                    }
                }
            }
        }

        return (int)Math.Min((bits.Position + 7) / 8 + 2, data.Length);
    }

    private ref struct BitReader(ReadOnlySpan<byte> data, long position)
    {
        private readonly ReadOnlySpan<byte> _data = data;

        public long Position { get; private set; } = position;

        public readonly bool IsAtEnd => Position >= _data.Length * 8L;

        public int Read(int count)
        {
            var value = 0;
            for (; count > 0 && !IsAtEnd; count--, Position++)
            {
                value = value << 1 | _data[(int)(Position >> 3)] >> (int)(7 - (Position & 7)) & 1;
            }

            return value;
        }

        public void Skip(long count) => Position += Math.Max(0, count);

        /// <summary>Counts zeros up to the next one, which is passed, too.</summary>
        public int Zeros()
        {
            var count = 0;
            while (!IsAtEnd && Read(1) == 0)
            {
                count++;
            }

            return count;
        }
    }
}
