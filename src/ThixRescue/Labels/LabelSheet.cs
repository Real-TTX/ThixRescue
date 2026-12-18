using SkiaSharp;
using ThixRescue.Core.Business;
using ThixRescue.Core.Models;

namespace ThixRescue.Labels;

/// <summary>What stands on the label of one disk.</summary>
public sealed record DiskLabel(string Mark, string Place, string Disk, string Serial, string Note);

/// <summary>
/// The "Plattenkarte": a label for every real disk – array, place, serial number – as a PDF on A4, 2 × 7 labels of 99,1 × 38,1 mm (the usual sheet), so they can be
/// printed on sticky labels or cut out.
/// </summary>
public static class LabelSheet
{
    private const float PointsPerMillimetre = 72 / 25.4f;
    private const float PageWidth = 210;
    private const float PageHeight = 297;
    private const float LabelWidth = 99.1f;
    private const float LabelHeight = 38.1f;
    private const float Left = 4.65f;
    private const float Top = 15.15f;
    private const float ColumnStep = 101.6f;
    private const int Columns = 2;
    private const int Rows = 7;

    /// <summary>The labels of every examined disk, or of one array.</summary>
    public static IReadOnlyList<DiskLabel> For(string? letter = null)
    {
        var arrays = ArrayService.List();
        var labels = new List<DiskLabel>();
        foreach (var array in arrays.Where(array => letter is null || array.Letter == letter))
        {
            foreach (var member in array.Members)
            {
                if (DiskService.Find(member.DiskId)?.Known is { } disk)
                {
                    labels.Add(Create(array, member, disk));
                }
            }
        }

        if (letter is null)
        {
            labels.AddRange(DiskService.Known.Where(disk => ArrayService.Of(disk.Id) is null)
                .Select(disk => new DiskLabel("–", T("Kein Verbund", "No array"), Name(disk), disk.Serial, disk.Verdict == DiskHealth.Bad ? T("Defekt", "Defective") : "")));
        }

        return labels;
    }

    public static void Save(IReadOnlyList<DiskLabel> labels, string path)
    {
        ArrayService.EnsureNoSource(path);
        using var stream = File.Create(path);
        Write(labels, stream);
    }

    public static void Write(IReadOnlyList<DiskLabel> labels, Stream stream)
    {
        using var document = SKDocument.CreatePdf(stream, new SKDocumentPdfMetadata { Title = T("Plattenkarte", "Disk labels"), Creator = "ThixRescue" });
        using var regular = SKTypeface.FromFamilyName(OperatingSystem.IsMacOS() ? "Helvetica" : "Segoe UI");
        using var bold = SKTypeface.FromFamilyName(OperatingSystem.IsMacOS() ? "Helvetica" : "Segoe UI", SKFontStyle.Bold);
        using var mono = SKTypeface.FromFamilyName(OperatingSystem.IsMacOS() ? "Menlo" : "Consolas");
        for (var first = 0; first < Math.Max(1, labels.Count); first += Columns * Rows)
        {
            var canvas = document.BeginPage(PageWidth * PointsPerMillimetre, PageHeight * PointsPerMillimetre);
            canvas.Scale(PointsPerMillimetre);
            for (var index = first; index < Math.Min(labels.Count, first + Columns * Rows); index++)
            {
                var slot = index - first;
                Draw(canvas, labels[index], Left + slot % Columns * ColumnStep, Top + slot / Columns * LabelHeight, regular, bold, mono);
            }

            document.EndPage();
        }

        document.Close();
    }

    private static DiskLabel Create(FoundArray array, ArrayMember member, KnownDisk disk)
    {
        var place = member.Place >= 0
            ? array.Places > 0 ? F("{0}, Platz {1} von {2}", "{0}, slot {1} of {2}", Texts.Level(array), member.Place + 1, array.Places) : F("{0}, Platz {1}", "{0}, slot {1}", Texts.Level(array), member.Place + 1)
            : array.Places > 0 ? F("{0}, eine von {1} Platten", "{0}, one of {1} disks", Texts.Level(array), array.Places) : Texts.Level(array);
        var note = Texts.Role(member) is { Length: > 0 } role ? role : disk.Verdict == DiskHealth.Bad ? T("Defekt", "Defective") : member.Certainty == Core.Models.Certainty.Guess ? T("Vermutung", "A guess") : array.Name;
        return new DiskLabel(array.Letter + (member.Place >= 0 && member.Role is MemberRole.Active or MemberRole.Failed ? $"{member.Place + 1}" : ""), place, Name(disk), disk.Serial, note);
    }

    private static string Name(KnownDisk disk) => $"{disk.Model}, {Texts.DiskSize(disk.Size)}";

    private static void Draw(SKCanvas canvas, DiskLabel label, float x, float y, SKTypeface regular, SKTypeface bold, SKTypeface mono)
    {
        using var line = new SKPaint { Color = SKColors.Gray, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 0.15f };
        canvas.DrawRoundRect(x + 1, y + 1, LabelWidth - 2, LabelHeight - 2, 2, 2, line);
        using var mark = new SKPaint { Color = SKColors.Black, IsAntialias = true, Typeface = bold, TextSize = 57f / Math.Max(3, label.Mark.Length), TextAlign = SKTextAlign.Center };
        canvas.DrawText(label.Mark, x + 18, y + LabelHeight / 2 + mark.TextSize * 0.36f, mark);
        const float textX = 35;
        Text(canvas, label.Place, x + textX, y + 10, bold, 4);
        Text(canvas, label.Disk, x + textX, y + 16.5f, regular, 3.8f);
        Text(canvas, label.Serial, x + textX, y + 23, mono, 4);
        Text(canvas, label.Note, x + textX, y + 29.5f, regular, 3.8f);
    }

    /// <summary>A line of text, smaller when it is too long for its place.</summary>
    private static void Text(SKCanvas canvas, string text, float x, float y, SKTypeface typeface, float size)
    {
        const float width = LabelWidth - 39;
        using var ink = new SKPaint { Color = SKColors.Black, IsAntialias = true, Typeface = typeface, TextSize = size };
        var measured = ink.MeasureText(text);
        if (measured > width)
        {
            ink.TextSize = size * width / measured;
        }

        canvas.DrawText(text, x, y, ink);
    }
}
