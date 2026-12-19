using System.Buffers.Binary;
using System.IO.Compression;
using ThixRescue.Core.FileSystems;
using ThixRescue.Core.Recovery.Metadata;

namespace ThixRescue.Core.Volumes;

/// <summary>
/// Tells whether the content of a file is whole, for the kinds of files that allow it: archives and Office documents, PNG and gzip carry checksums, pictures and PDF end in
/// a certain way, a text has no binary parts. A chunk from the wrong disk shows in all of them.
/// </summary>
internal static class FileTest
{
    public const int MaximumRead = 6 * 1024 * 1024;

    private static readonly HashSet<string> Archives = [".zip", ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".jar", ".epub", ".apk"];
    private static readonly HashSet<string> Texts = [".txt", ".csv", ".log", ".xml", ".html", ".htm", ".json", ".md", ".css", ".js", ".ini", ".svg", ".sql", ".cs", ".java", ".py", ".php", ".yml", ".yaml", ".srt"];

    /// <summary>Kinds with a checksum: one whole file says more than many others.</summary>
    public static bool IsStrong(string name) => Path.GetExtension(name).ToLowerInvariant() is var kind && (Archives.Contains(kind) || kind is ".png" or ".gz" or ".tgz");

    /// <summary>Null: nothing can be said about this file.</summary>
    /// <param name="hasChecksums">The file system checks the contents by itself (Btrfs): being read is enough.</param>
    public static bool? Check(IFileTree tree, FileEntry file, bool hasChecksums)
    {
        var kind = Path.GetExtension(file.Name).ToLowerInvariant();
        var isText = Texts.Contains(kind);
        if (!hasChecksums && !isText && !IsStrong(file.Name) && kind is not (".jpg" or ".jpeg" or ".pdf" or ".gif"))
        {
            return null;
        }

        try
        {
            using var content = tree.Open(file);
            if (file.Size > MaximumRead && !hasChecksums && !isText)
            {
                return CheckEnds(kind, content);
            }

            var data = new byte[Math.Min(file.Size, MaximumRead)];
            content.ReadExactly(data);
            return hasChecksums ? true
                : isText ? CheckText(data)
                : Archives.Contains(kind) ? CheckArchive(data)
                : kind switch { ".png" => CheckPng(data), ".gz" or ".tgz" => CheckGzip(data), _ => CheckEnds(kind, content) };
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException && exception is not SourceLostException)
        {
            return false;
        }
    }

    private static bool? CheckArchive(byte[] data)
    {
        using var archive = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
        var buffer = new byte[65536];
        foreach (var entry in archive.Entries.Where(entry => entry.Length is > 0 and < 64 << 20).Take(40))
        {
            using var content = entry.Open();
            var crc = 0xFFFFFFFF;
            while (content.Read(buffer) is var count and > 0)
            {
                crc = Checksums.Crc32(crc, buffer.AsSpan(0, count));
            }

            if (~crc != entry.Crc32)
            {
                return false;
            }
        }

        return true;
    }

    private static bool? CheckGzip(byte[] data)
    {
        using var content = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        var buffer = new byte[65536];
        var crc = 0xFFFFFFFF;
        while (content.Read(buffer) is var count and > 0)
        {
            crc = Checksums.Crc32(crc, buffer.AsSpan(0, count));
        }

        return ~crc == BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(data.Length - 8));
    }

    private static bool? CheckPng(byte[] data)
    {
        if (data is not [0x89, 0x50, 0x4E, 0x47, ..])
        {
            return false;
        }

        for (var position = 8L; position + 12 <= data.Length;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)position));
            if (length > data.Length - position - 12)
            {
                return false;
            }

            var part = data.AsSpan((int)position + 4, (int)length + 4);
            if (~Checksums.Crc32(0xFFFFFFFF, part) != BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)(position + 8 + length))))
            {
                return false;
            }

            if (part.StartsWith("IEND"u8))
            {
                return true;
            }

            position += 12 + length;
        }

        return false;
    }

    /// <summary>A text whose first page is one stays one: pages full of control characters come from elsewhere (parity, another file).</summary>
    private static bool? CheckText(byte[] data)
    {
        if (data.Length < 64 || data.AsSpan(0, Math.Min(data.Length, 4096)).IndexOf((byte)0) >= 0)
        {
            return null; // too short, or UTF-16
        }

        for (var start = 0; start < data.Length; start += 4096)
        {
            var page = data.AsSpan(start, Math.Min(4096, data.Length - start));
            var strange = 0;
            foreach (var value in page)
            {
                strange += value < 32 && value is not (9 or 10 or 13 or 12) ? 1 : 0;
            }

            if (strange > page.Length / 50)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The beginning and the end: in a file of some size they lie on different disks.</summary>
    private static bool? CheckEnds(string kind, Stream content)
    {
        (byte[] Start, byte[] End)? signature = kind switch
        {
            ".jpg" or ".jpeg" => ([0xFF, 0xD8, 0xFF], [0xFF, 0xD9]),
            ".pdf" => ("%PDF"u8.ToArray(), "%%EOF"u8.ToArray()),
            ".gif" => ("GIF8"u8.ToArray(), [0x3B]),
            ".png" => ([0x89, 0x50, 0x4E, 0x47], "IEND"u8.ToArray()),
            _ when Archives.Contains(kind) => ("PK"u8.ToArray(), "PK\u0005\u0006"u8.ToArray()),
            _ => null,
        };
        if (signature is not { } ends)
        {
            return null;
        }

        var start = new byte[Math.Min(content.Length, ends.Start.Length)];
        content.Position = 0;
        content.ReadExactly(start);
        var tail = new byte[Math.Min(content.Length, 1024)];
        content.Position = content.Length - tail.Length;
        content.ReadExactly(tail);
        return start.AsSpan().SequenceEqual(ends.Start) && tail.AsSpan().IndexOf(ends.End) >= 0;
    }
}
