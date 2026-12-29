using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace ThixRescue.Reports;

/// <summary>How a text stands on paper.</summary>
public enum PaperStyle
{
    Title = 0,
    Heading = 1,
    Strong = 2,
    Body = 3,
    Small = 4,
    Mono = 5,
}

/// <param name="Share">The part of the width.</param>
public sealed record PaperColumn(string Header, float Share, PaperStyle Style = PaperStyle.Body);

/// <summary>
/// A4 pages that fill up from the top: texts, tables, the number of the page at the foot. The same drawing goes into a PDF and onto the screen, so the preview is what comes out of the printer. Black
/// on white: it is paper.
/// </summary>
public sealed class PaperPages : IDisposable
{
    private const float Width = 595.28f;
    private const float Height = 841.89f;
    private const float Side = 48;
    private const float Top = 48;
    private const float Bottom = 58;
    private const float Gap = 10;
    private const float Inner = Width - 2 * Side;

    /// <summary>What the widths of two fonts are compared with: words, capitals and digits as they stand on these pages.</summary>
    private const string Sample = "Festplatte ST4000NM0035, Seriennummer ZC1B4547, 30.11.2026, 14:08";

    /// <summary>The sizes in which the pages were measured; what is drawn is <see cref="ScaleOf"/> of them.</summary>
    private static readonly Dictionary<PaperStyle, float> Sizes = new()
    {
        [PaperStyle.Title] = 21, [PaperStyle.Heading] = 13, [PaperStyle.Strong] = 9.5f, [PaperStyle.Body] = 9.5f, [PaperStyle.Small] = 8.5f, [PaperStyle.Mono] = 8.8f,
    };

    private readonly List<List<Action<SKCanvas>>> _pages = [[]];
    private readonly Dictionary<PaperStyle, SKPaint> _paints;
    private readonly Dictionary<int, SKTypeface?> _others = [];
    private readonly List<SKPaint> _more = [];
    private readonly SKPaint _line = new() { Color = SKColors.LightGray, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 0.6f };
    private float _y = Top;

    /// <summary>The fonts of what is printed: the text and what needs a fixed width.</summary>
    internal static (string Sans, string Mono) Fonts =>
        OperatingSystem.IsMacOS() ? ("Helvetica", "Menlo") : OperatingSystem.IsLinux() ? (MatDesktop.MatFonts.Sans, MatDesktop.MatFonts.Mono) : ("Segoe UI", "Consolas");

    public PaperPages()
    {
        var (sans, mono) = Fonts;
        var (body, bold, code) = (SKTypeface.FromFamilyName(sans, SKFontStyle.Normal), SKTypeface.FromFamilyName(sans, SKFontStyle.Bold), SKTypeface.FromFamilyName(mono, SKFontStyle.Normal));
        var (bodyScale, boldScale, codeScale) = (ScaleOf(body, 31.4f), ScaleOf(bold, 33.8f), ScaleOf(code, 35.8f));
        SKPaint Paint(PaperStyle style, SKTypeface face, float scale, bool isMuted = false) =>
            new() { Color = isMuted ? SKColors.DimGray : SKColors.Black, IsAntialias = true, TextSize = Sizes[style] * scale, Typeface = face };
        _paints = new Dictionary<PaperStyle, SKPaint>
        {
            [PaperStyle.Title] = Paint(PaperStyle.Title, bold, boldScale),
            [PaperStyle.Heading] = Paint(PaperStyle.Heading, bold, boldScale),
            [PaperStyle.Strong] = Paint(PaperStyle.Strong, bold, boldScale),
            [PaperStyle.Body] = Paint(PaperStyle.Body, body, bodyScale),
            [PaperStyle.Small] = Paint(PaperStyle.Small, body, bodyScale, isMuted: true),
            [PaperStyle.Mono] = Paint(PaperStyle.Mono, code, codeScale),
        };
    }

    /// <summary>
    /// How much smaller a font is set, so that a line holds what it holds on Windows, where the pages were measured: DejaVu Sans, the usual one of Ubuntu, is a sixth wider than Segoe UI, its bold face a
    /// fifth, the fonts of a fixed width of macOS and Linux a tenth: long serial numbers were torn apart at the end of their column. Never larger.
    /// </summary>
    /// <param name="usual">The width of <see cref="Sample"/> in the font of Windows at a size of one.</param>
    private static float ScaleOf(SKTypeface face, float usual)
    {
        using var paint = new SKPaint { Typeface = face, TextSize = 100 };
        return Math.Min(1, usual * 100 / paint.MeasureText(Sample));
    }

    public int Count => _pages.Count;

    /// <summary>Every text that was set, in its order (tests).</summary>
    public List<string> Texts { get; } = [];

    /// <summary>The cells of the tables, line by line as they stand on the page (tests).</summary>
    public List<string> CellLines { get; } = [];

    public void Dispose()
    {
        foreach (var paint in _paints.Values.Concat(_more))
        {
            paint.Dispose();
        }

        _line.Dispose();
    }

    // ---- Filling ------------------------------------------------------------------------------------------------------------------------

    public void Space(float height) => _y += height;

    /// <summary>The next lines begin on a new page when there is less room than this: a heading never stands alone at the foot.</summary>
    public void Need(float height)
    {
        if (_y + height > Height - Bottom && _y > Top)
        {
            _pages.Add([]);
            _y = Top;
        }
    }

    public void Text(string text, PaperStyle style, float after = 4)
    {
        Texts.Add(text);
        foreach (var line in Wrap(text, style, Inner))
        {
            Need(LineOf(style));
            Draw(line, Side, _y, style);
            _y += LineOf(style);
        }

        _y += after;
    }

    public void Heading(string text)
    {
        _y += _y > Top ? 14 : 0;
        Need(90);
        Text(text, PaperStyle.Heading, 5);
    }

    /// <summary>A table; its head stands again on every page, and no row is torn apart.</summary>
    public void Table(IReadOnlyList<PaperColumn> columns, IEnumerable<IReadOnlyList<string>> rows)
    {
        var room = Inner - Gap * (columns.Count - 1);
        var total = columns.Sum(column => column.Share);
        var widths = columns.Select(column => room * column.Share / total).ToList();
        Need(LineOf(PaperStyle.Small) + 3 * LineOf(PaperStyle.Body));
        Head();
        foreach (var row in rows)
        {
            Texts.AddRange(row);
            var cells = row.Select((cell, index) => Wrap(cell, columns[index].Style, widths[index]).ToList()).ToList();
            cells.ForEach(CellLines.AddRange);
            var height = cells.Select((lines, index) => lines.Count * LineOf(columns[index].Style)).DefaultIfEmpty().Max() + 7;
            if (_y + height > Height - Bottom && _y > Top)
            {
                _pages.Add([]);
                _y = Top;
                Head();
            }

            var x = Side;
            for (var index = 0; index < cells.Count; index++)
            {
                for (var line = 0; line < cells[index].Count; line++)
                {
                    Draw(cells[index][line], x, _y + 3 + line * LineOf(columns[index].Style), columns[index].Style);
                }

                x += widths[index] + Gap;
            }

            _y += height;
            Rule();
        }

        _y += 6;

        void Head()
        {
            var x = Side;
            for (var index = 0; index < columns.Count; index++)
            {
                Draw(columns[index].Header, x, _y, PaperStyle.Small);
                x += widths[index] + Gap;
            }

            _y += LineOf(PaperStyle.Small) + 2;
            Rule();
        }
    }

    /// <summary>What stands at the foot of every page, with its number.</summary>
    public void Foot(string text)
    {
        for (var page = 0; page < _pages.Count; page++)
        {
            var number = F("Seite {0} von {1}", "Page {0} of {1}", page + 1, _pages.Count);
            _pages[page].Add(canvas =>
            {
                var paint = _paints[PaperStyle.Small];
                canvas.DrawText(text, Side, Height - 32, paint);
                canvas.DrawText(number, Width - Side - paint.MeasureText(number), Height - 32, paint);
            });
        }
    }

    private void Rule()
    {
        var y = _y;
        _pages[^1].Add(canvas => canvas.DrawLine(Side, y, Width - Side, y, _line));
    }

    private void Draw(string line, float x, float y, PaperStyle style)
    {
        var paint = _paints[style];
        var parts = Parts(line, paint).ToList();
        _pages[^1].Add(canvas =>
        {
            var at = x;
            foreach (var (text, ink) in parts)
            {
                canvas.DrawText(text, at, y + Sizes[style] * 1.05f, ink);
                at += ink.MeasureText(text);
            }
        });
    }

    // ---- Measuring ----------------------------------------------------------------------------------------------------------------------

    private static float LineOf(PaperStyle style) => Sizes[style] * 1.4f;

    private float Measure(string text, PaperStyle style) => Parts(text, _paints[style]).Sum(part => part.Paint.MeasureText(part.Text));

    /// <summary>The text in lines that fit; a word that is too long (a path) is cut where the line ends.</summary>
    private IEnumerable<string> Wrap(string text, PaperStyle style, float width)
    {
        foreach (var paragraph in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = "";
            foreach (var word in paragraph.Split(' '))
            {
                var longer = line.Length == 0 ? word : $"{line} {word}";
                if (Measure(longer, style) <= width)
                {
                    line = longer;
                    continue;
                }

                if (line.Length > 0)
                {
                    yield return line;
                }

                line = word;
                while (line.Length > 1 && Measure(line, style) > width)
                {
                    var length = line.Length - 1;
                    while (length > 1 && Measure(line[..length], style) > width)
                    {
                        length--;
                    }

                    length -= length > 1 && char.IsHighSurrogate(line[length - 1]) ? 1 : 0;
                    yield return line[..length];
                    line = line[length..];
                }
            }

            yield return line;
        }
    }

    /// <summary>A text in pieces, each with a font that knows its characters.</summary>
    private IEnumerable<(string Text, SKPaint Paint)> Parts(string text, SKPaint paint)
    {
        if (text.Length == 0)
        {
            yield break;
        }

        var start = 0;
        SKTypeface? current = null;
        for (var at = 0; at < text.Length;)
        {
            var rune = System.Text.Rune.TryGetRuneAt(text, at, out var found) ? found : System.Text.Rune.ReplacementChar;
            var face = paint.Typeface.ContainsGlyph(rune.Value) ? null : Other(rune.Value);
            if (face != current && at > start)
            {
                yield return (text[start..at], With(paint, current));
                start = at;
            }

            current = face;
            at += char.IsHighSurrogate(text[at]) && at + 1 < text.Length ? 2 : 1;
        }

        yield return (text[start..], With(paint, current));
    }

    private SKTypeface? Other(int character)
    {
        if (!_others.TryGetValue(character, out var face))
        {
            face = _others[character] = SKFontManager.Default.MatchCharacter(character);
        }

        return face;
    }

    private SKPaint With(SKPaint paint, SKTypeface? face)
    {
        if (face is null)
        {
            return paint;
        }

        if (_more.Find(other => other.Typeface == face && other.TextSize == paint.TextSize && other.Color == paint.Color) is { } known)
        {
            return known;
        }

        var made = paint.Clone();
        made.Typeface = face;
        _more.Add(made);
        return made;
    }

    // ---- Giving out ---------------------------------------------------------------------------------------------------------------------

    public void Write(Stream stream, string title)
    {
        using var document = SKDocument.CreatePdf(stream, new SKDocumentPdfMetadata { Title = title, Creator = "ThixRescue" });
        foreach (var page in _pages)
        {
            var canvas = document.BeginPage(Width, Height);
            page.ForEach(draw => draw(canvas));
            document.EndPage();
        }

        document.Close();
    }

    /// <summary>A page as a picture for the screen.</summary>
    public Bitmap Picture(int page, float scale)
    {
        var size = new PixelSize((int)Math.Round(Width * scale), (int)Math.Round(Height * scale));
        var picture = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var buffer = picture.Lock();
        using var surface = SKSurface.Create(new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul), buffer.Address, buffer.RowBytes);
        surface.Canvas.Clear(SKColors.White);
        surface.Canvas.Scale(scale);
        _pages[page].ForEach(draw => draw(surface.Canvas));
        surface.Canvas.Flush();
        return picture;
    }
}
