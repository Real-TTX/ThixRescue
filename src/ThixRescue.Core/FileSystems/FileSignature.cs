using ThixRescue.Core.Volumes;

namespace ThixRescue.Core.FileSystems;

/// <summary>The first bytes by which the kinds of files are known.</summary>
internal static class FileSignature
{
    private static readonly Dictionary<string, byte[][]> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = [[0xFF, 0xD8, 0xFF]], [".jpeg"] = [[0xFF, 0xD8, 0xFF]], [".png"] = [[0x89, 0x50, 0x4E, 0x47]], [".gif"] = ["GIF8"u8.ToArray()], [".bmp"] = ["BM"u8.ToArray()],
        [".tif"] = [[0x49, 0x49, 0x2A, 0], [0x4D, 0x4D, 0, 0x2A]], [".cr2"] = [[0x49, 0x49, 0x2A, 0]], [".nef"] = [[0x4D, 0x4D, 0, 0x2A], [0x49, 0x49, 0x2A, 0]], [".arw"] = [[0x49, 0x49, 0x2A, 0]],
        [".dng"] = [[0x49, 0x49, 0x2A, 0], [0x4D, 0x4D, 0, 0x2A]], [".pdf"] = ["%PDF"u8.ToArray()], [".zip"] = ["PK"u8.ToArray()], [".docx"] = ["PK"u8.ToArray()], [".xlsx"] = ["PK"u8.ToArray()],
        [".pptx"] = ["PK"u8.ToArray()], [".odt"] = ["PK"u8.ToArray()], [".doc"] = [[0xD0, 0xCF, 0x11, 0xE0]], [".xls"] = [[0xD0, 0xCF, 0x11, 0xE0]], [".ppt"] = [[0xD0, 0xCF, 0x11, 0xE0]],
        [".msg"] = [[0xD0, 0xCF, 0x11, 0xE0]], [".mp3"] = ["ID3"u8.ToArray(), [0xFF, 0xFB], [0xFF, 0xF3]], [".wav"] = ["RIFF"u8.ToArray()], [".avi"] = ["RIFF"u8.ToArray()], [".webp"] = ["RIFF"u8.ToArray()],
        [".flac"] = ["fLaC"u8.ToArray()], [".mkv"] = [[0x1A, 0x45, 0xDF, 0xA3]], [".rar"] = ["Rar!"u8.ToArray()], [".7z"] = [[0x37, 0x7A, 0xBC, 0xAF]], [".gz"] = [[0x1F, 0x8B]], [".exe"] = ["MZ"u8.ToArray()],
        [".dll"] = ["MZ"u8.ToArray()], [".rtf"] = ["{\\rtf"u8.ToArray()], [".psd"] = ["8BPS"u8.ToArray()], [".sqlite"] = ["SQLite"u8.ToArray()],
    };

    /// <summary>Kinds whose beginning belongs to no other one.</summary>
    private static readonly string[] Telling = [".jpg", ".png", ".gif", ".tif", ".pdf", ".zip", ".doc", ".flac", ".mkv", ".rar", ".7z", ".gz", ".rtf", ".psd", ".sqlite"];

    /// <summary>Films and pictures of phones: a size, then "ftyp".</summary>
    private static readonly HashSet<string> Boxes = new([".mp4", ".mov", ".m4v", ".m4a", ".heic", ".3gp"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The ending for a content (".jpg"); empty when its beginning says nothing, or not enough.</summary>
    public static string EndingOf(ReadOnlySpan<byte> start)
    {
        if (start.Length >= 12 && start[4..].StartsWith("ftyp"u8))
        {
            return start[8..].StartsWith("heic"u8) || start[8..].StartsWith("mif1"u8) ? ".heic" : start[8..].StartsWith("qt"u8) ? ".mov" : start[8..].StartsWith("M4A"u8) ? ".m4a" : ".mp4";
        }

        if (start.Length >= 12 && start.StartsWith("RIFF"u8))
        {
            return start[8..].StartsWith("WAVE"u8) ? ".wav" : start[8..].StartsWith("AVI "u8) ? ".avi" : start[8..].StartsWith("WEBP"u8) ? ".webp" : "";
        }

        foreach (var ending in Telling)
        {
            foreach (var known in Known[ending])
            {
                if (start.StartsWith(known))
                {
                    return ending;
                }
            }
        }

        return "";
    }

    /// <summary>Whether the beginning is that of the kind its name says; null when the kind has no known beginning, or nothing can be read.</summary>
    public static bool? Fits(string name, Func<byte[]> read)
    {
        var kind = Path.GetExtension(name);
        if (!Known.TryGetValue(kind, out var starts) && !Boxes.Contains(kind))
        {
            return null;
        }

        try
        {
            var start = read();
            return starts is null ? start.AsSpan(4).StartsWith("ftyp"u8) || start.AsSpan(4).StartsWith("moov"u8) || start.AsSpan(4).StartsWith("mdat"u8) || start.AsSpan(4).StartsWith("wide"u8) : starts.Any(known => start.AsSpan().StartsWith(known));
        }
        catch (Exception exception) when (exception is IOException or ArgumentOutOfRangeException && exception is not SourceLostException)
        {
            return null;
        }
    }
}
