using System.Globalization;
using System.Text;

namespace FastPdf.Engine;

/// <summary>A line drawn by hand. Points and width are in points of the page as it is stored, from its top left corner.</summary>
public sealed record InkStroke(PdfColor Color, double Width, IReadOnlyList<(double X, double Y)> Points);

public sealed partial class PdfDocument
{
    private const int MaxInkPoints = 200_000;

    /// <summary>Validate the whole page before separating it into the units that can be kept and undone.</summary>
    public static IEnumerable<IGrouping<(PdfColor Color, double Width), InkStroke>> InkGroups(IReadOnlyList<InkStroke> strokes)
    {
        if (strokes.Sum(s => (long)s.Points.Count) > MaxInkPoints) throw new InvalidOperationException("這一頁畫的線條太多，無法存進 PDF。");
        return strokes.Where(s => s.Points.Count > 0).GroupBy(s => (s.Color, s.Width));
    }

    /// <summary>Puts lines that were drawn by hand on a page, as one annotation for every color and width.</summary>
    public async Task AddInkAsync(int pageIndex, IReadOnlyList<InkStroke> strokes, string author)
    {
        foreach (var group in InkGroups(strokes))
            await EditAsync(pageIndex, page =>
            {
                var lines = group.Select(s => s.Points.Select(p => ToPage(page, pageIndex, p)).Select(p => new FsPointF { X = (float)p.X, Y = (float)p.Y }).ToArray()).ToArray();
                var width = (float)group.Key.Width;
                var all = lines.SelectMany(l => l).ToArray();
                var bounds = new FsRectF
                {
                    Left = all.Min(p => p.X) - width, Right = all.Max(p => p.X) + width, Bottom = all.Min(p => p.Y) - width, Top = all.Max(p => p.Y) + width,
                };
                return Create(page, pageIndex, Native.AnnotInk, [], bounds, group.Key.Color, "", author, annot => WriteInk(annot, lines, width, group.Key.Color));
            }).ConfigureAwait(false);
    }

    private static unsafe bool WriteInk(nint annot, FsPointF[][] lines, float width, PdfColor color)
    {
        var ok = Native.FPDFAnnot_SetBorder(annot, 0, 0, width) != 0;
        foreach (var line in lines)
            fixed (FsPointF* points = line) ok &= Native.FPDFAnnot_AddInkStroke(annot, points, (nuint)line.Length) >= 0;
        fixed (char* drawing = InkDrawing(lines, width, color)) ok &= Native.FPDFAnnot_SetAP(annot, 0, drawing) != 0;
        return ok;
    }

    /// <summary>Null when this is not a drawing from <see cref="InkDrawing"/>.</summary>
    private static string? Recolored(string drawing, PdfColor color)
    {
        const string end = " RG ";
        var at = drawing.IndexOf(end, StringComparison.Ordinal);
        return drawing.StartsWith("q ", StringComparison.Ordinal) && drawing.EndsWith('Q') && at is > 0 and < 40 ? StartOfInk(color) + drawing[(at + end.Length)..] : null;
    }

    private static string StartOfInk(PdfColor color) => string.Create(CultureInfo.InvariantCulture, $"q {color.R / 255.0:0.###} {color.G / 255.0:0.###} {color.B / 255.0:0.###} RG ");

    /// <summary>Other readers draw exactly this. A line with one point is a dot.</summary>
    private static string InkDrawing(FsPointF[][] lines, float width, PdfColor color)
    {
        var text = new StringBuilder();
        text.Append(StartOfInk(color)).Append(CultureInfo.InvariantCulture, $"{width:0.###} w 1 J 1 j\n");
        foreach (var line in lines)
        {
            text.Append(CultureInfo.InvariantCulture, $"{line[0].X:0.##} {line[0].Y:0.##} m\n");
            foreach (var point in line.Length == 1 ? line : line[1..]) text.Append(CultureInfo.InvariantCulture, $"{point.X:0.##} {point.Y:0.##} l\n");
            text.Append("S\n");
        }
        return text.Append('Q').ToString();
    }
}
