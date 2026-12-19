using System.Buffers.Binary;

namespace ThixRescue.Core.Search;

/// <summary>Where a file that was found by its content is listed.</summary>
public enum FoundGroup
{
    /// <summary>A picture a camera or phone took: it knows when.</summary>
    Photo = 0,

    Picture = 1,

    /// <summary>An icon, a preview, a picture of a web page.</summary>
    SmallPicture = 2,

    Film = 3,

    Sound = 4,

    Document = 5,

    Archive = 6,

    Other = 7,
}

/// <summary>A file that was found by its content alone.</summary>
/// <param name="Start">Where it begins, in the space that is searched.</param>
/// <param name="Ending">".jpg" and so on.</param>
/// <param name="IsCut">Its structure breaks off: the rest lay elsewhere, or was overwritten.</param>
internal sealed record FoundContent(long Start, long Length, string Ending, FoundGroup Group, bool IsCut = false)
{
    /// <summary>The title it carries, or the camera.</summary>
    public string Title { get; init; } = "";

    public DateTimeOffset? Time { get; init; }

    /// <summary>It was followed up to its end, so nothing else begins inside of it. Else only its head says how long it is.</summary>
    public bool IsProven { get; init; } = true;
}

/// <summary>
/// The kinds of files that are known by their beginning. Each is followed through its own structure: that tells where it ends, and whether it is whole. A beginning alone is never enough.
/// </summary>
internal static class FileKinds
{
    /// <summary>Every file begins with a sector.</summary>
    public const int Step = 512;

    private delegate FoundContent? Reader(SearchContent content, long start);

    /// <summary>Only for these first bytes a closer look is worth it: the others are passed over at full speed.</summary>
    private static readonly bool[] FirstBytes = new bool[256];

    static FileKinds()
    {
        foreach (var value in new byte[]
        {
            0x00, 0xFF, 0x89, (byte)'G', (byte)'B', (byte)'I', (byte)'M', 0x25, (byte)'R', (byte)'P', 0x1A, (byte)'f', (byte)'O', (byte)'F', 0x30, (byte)'i', 0xD0, (byte)'7', 0x1F, 0xFD, 0x28, (byte)'S', (byte)'{', (byte)'<', (byte)'8', 0xEF, (byte)'D', (byte)'!', (byte)'w',
        })
        {
            FirstBytes[value] = true;
        }
    }

    /// <summary>The file that begins at a sector, or null.</summary>
    /// <param name="sector">The first bytes there (512 at least, unless it is the end).</param>
    public static FoundContent? Examine(SearchContent content, long start, ReadOnlySpan<byte> sector)
    {
        if (sector.Length < 64)
        {
            return null;
        }

        var reader = FirstBytes[sector[0]] ? ReaderOf(sector) : null;
        reader ??= sector.Length >= 512 && sector[257] == (byte)'u' && sector[257..].StartsWith("ustar"u8) ? Archives.Tar
            : sector.Length >= 512 && sector[4] == 0x47 && sector[196] == 0x47 && sector[388] == 0x47 ? Films.Transport : null;
        return reader?.Invoke(content, start);
    }

    private static Reader? ReaderOf(ReadOnlySpan<byte> head)
    {
        var first = BinaryPrimitives.ReadUInt32BigEndian(head);
        switch (first)
        {
            case 0:
                return null;
            case 0x89504E47:
                return Pictures.Png;
            case 0x47494638:
                return Pictures.Gif;
            case 0x49492A00 or 0x4D4D002A or 0x4949524F or 0x49495253:
                return Pictures.Tiff;
            case 0x38425053:
                return Pictures.Photoshop;
            case 0x46554A49 when head.StartsWith("FUJIFILMCCD-RAW"u8):
                return Pictures.Fuji;
            case 0x52494646 or 0x52463634:
                return Films.Riff;
            case 0x464F524D:
                return Films.Aiff;
            case 0x1A45DFA3:
                return Films.Matroska;
            case 0x000001BA:
                return Films.Program;
            case 0x3026B275:
                return Films.Asf;
            case 0x464C5601:
                return Films.Flash;
            case 0x664C6143:
                return Sounds.Flac;
            case 0x4F676753:
                return Sounds.Ogg;
            case 0x4D546864:
                return Sounds.Midi;
            case 0x25504446:
                return Documents.Pdf;
            case 0xD0CF11E0:
                return Documents.Office;
            case 0x7B5C7274:
                return Documents.Rtf;
            case 0x2142444E:
                return Documents.Outlook;
            case 0x504B0304:
                return Archives.Zip;
            case 0x377ABCAF:
                return Archives.SevenZip;
            case 0x52617221:
                return Archives.Rar;
            case 0xFD377A58:
                return Archives.Xz;
            case 0x28B52FFD:
                return Archives.Zstandard;
            case 0x53514C69 when head.StartsWith("SQLite format 3\0"u8):
                return Documents.Sqlite;
        }

        return (first >> 8) switch
        {
            0xFFD8FF => Pictures.Jpeg,
            0x494433 => Sounds.Mpeg,
            0x1F8B08 => Archives.Gzip,
            0x425A68 => Archives.Bzip,
            _ => (first >> 16) switch
            {
                0x424D => Pictures.Bitmap,
                >= 0xFFE0 => Sounds.Mpeg,
                _ => head[4..].StartsWith("ftyp"u8) || head[0] == 0 && (head[4..].StartsWith("moov"u8) || head[4..].StartsWith("mdat"u8) || head[4..].StartsWith("wide"u8) || head[4..].StartsWith("free"u8) || head[4..].StartsWith("jP  "u8)) ? Films.Boxes
                    : head[0] == 0x47 && head.Length >= 377 && head[188] == 0x47 && head[376] == 0x47 ? Films.Transport
                    : head[0] is (byte)'<' or 0xEF or (byte)'B' or (byte)'R' or (byte)'D' or (byte)'F' ? Documents.Text : null,
            },
        };
    }
}
