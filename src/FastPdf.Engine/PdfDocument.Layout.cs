using System.Runtime.InteropServices;

namespace FastPdf.Engine;

/// <summary>How letters look. Size is in points as displayed.</summary>
public sealed record TextLook(string Font, double Size, bool Bold, bool Italic, PdfColor Color, FontKind Kind = FontKind.Plain)
{
    /// <summary>What is behind light letters, which could not be seen on white paper.</summary>
    public PdfColor? Back { get; init; }
}

/// <summary>What to use when a computer does not have the font.</summary>
public enum FontKind { Plain, Serif, Fixed }

/// <summary>One character of a page, in displayed points. Baseline is how far down the page it stands.</summary>
public readonly record struct Glyph(string Text, double X, double Right, double Baseline, TextLook Look)
{
    public double Size => Look.Size;
}

/// <summary>A straight line that is level or upright, with X1 &lt;= X2 and Y1 &lt;= Y2.</summary>
public readonly record struct Rule(double X1, double Y1, double X2, double Y2, double Width, PdfColor Color)
{
    public bool IsLevel => X2 - X1 >= Y2 - Y1;
}

/// <summary>A picture that is part of the page.</summary>
public sealed record LayoutImage(PageRect Bounds, int Index);

/// <summary>Everything on a page that matters for turning it into another kind of document.</summary>
public sealed record PageLayout(PageSize Size, IReadOnlyList<Glyph> Glyphs, IReadOnlyList<Rule> Rules, IReadOnlyList<(PageRect Area, PdfColor Color)> Fills,
    IReadOnlyList<LayoutImage> Images, IReadOnlyList<PageRect> Drawings, int Unreadable);

public sealed partial class PdfDocument
{
    private const int MaxFormDepth = 8, MaxRules = 50_000, SegmentLine = 0, SegmentCurve = 1, SegmentMove = 2;
    private const double ThinnestArea = 3;

    private static readonly string[] HeavyNames = ["Bold", "Black", "Heavy", "Demi", "粗"];
    // Their thin and thick letters have different names, so the thickness that a file states adds nothing. It is often wrong.
    private static readonly string[] KnownNames = ["TimesNewRoman", "Times-", "Arial", "Helvetica", "Calibri", "Cambria", "Georgia", "Verdana", "Tahoma", "Courier", "Garamond", "Regular", "Roman", "Light", "Book"];

    private static bool Heavy(string font) => HeavyNames.Any(n => font.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static bool Known(string font) => font.Replace(" ", "", StringComparison.Ordinal) is var name && KnownNames.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase));

    /// <summary>Reads what is on a page and where, for turning it into another kind of document.</summary>
    public Task<PageLayout> ReadLayoutAsync(int pageIndex, CancellationToken ct = default) =>
        PdfWorker.Shared.RunAsync(PdfPriority.Print, () => WithText(pageIndex, (page, text) => ReadLayout(page, text, pageIndex)), ct);

    private PageLayout ReadLayout(nint page, nint text, int pageIndex)
    {
        var toDisplay = Invert(DisplayMatrix(page, pageIndex));
        var (rules, fills, images, drawings) = (new List<Rule>(), new List<(PageRect, PdfColor)>(), new List<LayoutImage>(), new List<PageRect>());
        var (glyphs, unreadable) = ReadGlyphs(text, toDisplay, drawings);
        var index = -1;
        foreach (var obj in ObjectsOf(page))
        {
            index++;
            Visit(obj, toDisplay, 0, index);
        }
        // What lies outside the visible page must not appear in the new document.
        var size = PageSizes[pageIndex];
        bool Shown(PageRect r) => r.X < size.Width && r.Y < size.Height && r.X + r.Width > 0 && r.Y + r.Height > 0;
        glyphs.RemoveAll(g => (g.X + g.Right) / 2 is var middle && (middle < 0 || middle > size.Width) || g.Baseline < 0 || g.Baseline - g.Size * 0.4 > size.Height);
        rules.RemoveAll(r => !Shown(new PageRect(r.X1, r.Y1, r.X2 - r.X1 + 0.01, r.Y2 - r.Y1 + 0.01)));
        fills.RemoveAll(f => !Shown(f.Item1));
        images.RemoveAll(i => !Shown(i.Bounds));
        drawings.RemoveAll(d => !Shown(d));
        return new PageLayout(size, glyphs, rules, fills, images, drawings, unreadable);

        void Visit(nint obj, Affine outer, int depth, int top)
        {
            switch (Native.FPDFPageObj_GetType(obj))
            {
                case Native.ObjectForm when depth < MaxFormDepth:
                    var inner = MatrixOf(obj).Then(outer);
                    var count = Math.Min(Native.FPDFFormObj_CountObjects(obj), MaxObjects);
                    for (var i = 0; i < count; i++) Visit(Native.FPDFFormObj_GetObject(obj, new CULong((uint)i)), inner, depth + 1, top);
                    break;
                case Native.ObjectImage:
                    if (BoundsOf(obj, outer) is { Width: > 2, Height: > 2 } area) images.Add(new LayoutImage(area, depth == 0 ? top : -1));
                    break;
                case Native.ObjectPath:
                    ReadPath(obj, outer, rules, fills, drawings);
                    break;
            }
        }
    }

    private static PageRect? BoundsOf(nint obj, Affine outer)
    {
        if (Native.FPDFPageObj_GetBounds(obj, out var left, out var bottom, out var right, out var top) == 0) return null;
        return Around([outer.Map(left, bottom), outer.Map(left, top), outer.Map(right, bottom), outer.Map(right, top)]);
    }

    private static PageRect Around(IReadOnlyList<(double X, double Y)> points)
    {
        double left = points.Min(p => p.X), top = points.Min(p => p.Y);
        return new PageRect(left, top, points.Max(p => p.X) - left, points.Max(p => p.Y) - top);
    }

    private static (List<Glyph> Glyphs, int Unreadable) ReadGlyphs(nint text, Affine toDisplay, List<PageRect> drawings)
    {
        var glyphs = new List<Glyph>();
        var unreadable = 0;
        // PDFium knows better than a fixed distance where words end.
        var space = false;
        var looks = new Dictionary<(nint, double, uint, bool), TextLook>();
        var known = new HashSet<TextLook>();
        var count = CountChars(text);
        for (var i = 0; i < count; i++)
        {
            var unicode = Native.FPDFText_GetUnicode(text, i);
            if (Native.FPDFText_IsGenerated(text, i) == 1)
            {
                space |= unicode == ' ';
                continue;
            }
            // PDFium's sign for a hyphen that only divides a word at the end of a line.
            const int divider = 2;
            if (unicode == divider) unicode = 0xAD;
            if (unicode is 0 or 0xFFFE or 0xFFFF or 0xFEFF) continue;
            // Some files do not say which letters their fonts show.
            if (unicode is < 32 and not (9 or 10 or 13) or >= 0xE100 and < 0xF000) unreadable++;
            var obj = Native.FPDFText_GetTextObject(text, i);
            if (obj == 0 || Native.FPDFText_GetMatrix(text, i, out var m) == 0) continue;
            if (Native.FPDFText_GetCharOrigin(text, i, out var x, out var y) == 0 || Native.FPDFText_GetLooseCharBox(text, i, out var box) == 0) continue;
            var matrix = new Affine(m.A, m.B, m.C, m.D, 0, 0).Then(toDisplay with { E = 0, F = 0 });
            var size = Native.FPDFText_GetFontSize(text, i) * Math.Sqrt(matrix.C * matrix.C + matrix.D * matrix.D);
            // Nobody can read smaller letters. Some programs hide their name that way.
            const double least = 2;
            if (size < least) continue;
            var start = toDisplay.Map(x, y);
            var area = Around([toDisplay.Map(box.Left, box.Bottom), toDisplay.Map(box.Right, box.Top)]);
            // Only level writing becomes text. Anything else stays a picture.
            if (Math.Abs(matrix.B) > 0.05 * Math.Abs(matrix.A) || matrix.A <= 0)
            {
                if (unicode > 32) drawings.Add(area);
                continue;
            }
            Native.FPDFPageObj_GetFillColor(obj, out var r, out var g, out var b, out _);
            var font = Native.FPDFTextObj_GetFont(obj);
            // Letters with an outline in their own colour are how some programs make bold.
            var mode = Native.FPDFTextObj_GetTextRenderMode(obj);
            const int filledAndOutlined = 2;
            var thick = mode == filledAndOutlined;
            size = Math.Round(size * 2) / 2;
            if (!looks.TryGetValue((font, size, r << 16 | g << 8 | b, thick), out var look))
            {
                var name = FontNameOf(font);
                Native.FPDFFont_GetItalicAngle(font, out var angle);
                look = new TextLook(name, size, thick || Heavy(name) || Native.FPDFFont_GetWeight(font) >= 600 && !Known(name),
                    angle != 0 || name.Contains("Italic", StringComparison.OrdinalIgnoreCase) || name.Contains("Oblique", StringComparison.OrdinalIgnoreCase),
                    new PdfColor((byte)r, (byte)g, (byte)b), Native.FPDFFont_GetFlags(font) is var flags && (flags & 1) != 0 ? FontKind.Fixed : (flags & 2) != 0 ? FontKind.Serif : FontKind.Plain);
                look = known.TryGetValue(look, out var same) ? same : look;
                known.Add(look);
                looks[(font, size, r << 16 | g << 8 | b, thick)] = look;
            }
            var glyph = new Glyph(Readable(unicode), start.X, Math.Max(start.X, area.X + area.Width), start.Y, look);
            if (space && glyphs.Count > 0 && glyphs[^1] is var last && Math.Abs(last.Baseline - glyph.Baseline) < size * 0.3 && glyph.X >= last.Right - size * 0.1
                && glyph.X - last.Right > size * ((Word.Letters.IsAsian(last.Text), Word.Letters.IsAsian(glyph.Text)) switch { (true, true) => 0.9, (false, false) => 0.05, _ => 0.35 }))
                glyphs.Add(new Glyph(" ", last.Right, glyph.X, glyph.Baseline, last.Look));
            space = false;
            glyphs.Add(glyph);
        }
        return (glyphs, unreadable);
    }

    private static void ReadPath(nint path, Affine outer, List<Rule> rules, List<(PageRect, PdfColor)> fills, List<PageRect> drawings)
    {
        if (rules.Count > MaxRules || Native.FPDFPath_GetDrawMode(path, out var fill, out var stroke) == 0 || fill == 0 && stroke == 0) return;
        var matrix = MatrixOf(path).Then(outer);
        Native.FPDFPageObj_GetFillColor(path, out var r, out var g, out var b, out var alpha);
        var inside = new PdfColor((byte)r, (byte)g, (byte)b);
        Native.FPDFPageObj_GetStrokeColor(path, out r, out g, out b, out var strokeAlpha);
        var outline = new PdfColor((byte)r, (byte)g, (byte)b);
        Native.FPDFPageObj_GetStrokeWidth(path, out var width);
        var thickness = Math.Max(0.25, width * Math.Sqrt(Math.Abs(matrix.A * matrix.D - matrix.B * matrix.C)));
        if (fill != 0 && alpha == 0) fill = 0;
        if (stroke != 0 && strokeAlpha == 0) stroke = 0;
        if (fill == 0 && stroke == 0) return;

        var parts = new List<List<(double X, double Y)>>();
        var straight = true;
        var count = Math.Min(Native.FPDFPath_CountSegments(path), MaxObjects);
        for (var i = 0; i < count; i++)
        {
            var segment = Native.FPDFPath_GetPathSegment(path, i);
            if (Native.FPDFPathSegment_GetPoint(segment, out var x, out var y) == 0) continue;
            var type = Native.FPDFPathSegment_GetType(segment);
            if (type == SegmentCurve) straight = false;
            if (type == SegmentMove || parts.Count == 0) parts.Add([]);
            parts[^1].Add(matrix.Map(x, y));
            if (Native.FPDFPathSegment_GetClose(segment) != 0 && parts[^1].Count > 1) parts[^1].Add(parts[^1][0]);
        }
        var points = parts.SelectMany(p => p).ToArray();
        if (points.Length < 2) return;
        foreach (var part in parts)
            for (var i = 1; i < part.Count && straight; i++)
                straight = Math.Abs(part[i].X - part[i - 1].X) < 0.5 || Math.Abs(part[i].Y - part[i - 1].Y) < 0.5;
        if (!straight)
        {
            if (Around(points) is { Width: > 1 } or { Height: > 1 }) drawings.Add(Around(points));
            return;
        }
        foreach (var part in parts)
        {
            if (part.Count < 2) continue;
            if (fill != 0)
            {
                var area = Around(part);
                if (Math.Min(area.Width, area.Height) > ThinnestArea) fills.Add((area, inside));
                else if (area.Width >= area.Height)
                    rules.Add(new Rule(area.X, area.Y + area.Height / 2, area.X + area.Width, area.Y + area.Height / 2, area.Height, inside));
                else rules.Add(new Rule(area.X + area.Width / 2, area.Y, area.X + area.Width / 2, area.Y + area.Height, area.Width, inside));
            }
            if (stroke == 0) continue;
            for (var i = 1; i < part.Count; i++)
            {
                var (p, q) = (part[i - 1], part[i]);
                if (Math.Abs(p.X - q.X) < 0.01 && Math.Abs(p.Y - q.Y) < 0.01) continue;
                rules.Add(new Rule(Math.Min(p.X, q.X), Math.Min(p.Y, q.Y), Math.Max(p.X, q.X), Math.Max(p.Y, q.Y), thickness, outline));
            }
        }
    }

    /// <summary>A part of a page as a picture, with or without the text on it, as rows of blue, green, red and alpha.</summary>
    public Task<WatermarkImage> ReadPictureAsync(int pageIndex, PageRect area, double dotsPerPoint, bool withText = true, CancellationToken ct = default) =>
        PdfWorker.Shared.RunAsync(PdfPriority.Print, () => WithPage(pageIndex, page =>
        {
            int width = Math.Max(1, (int)Math.Ceiling(area.Width * dotsPerPoint)), height = Math.Max(1, (int)Math.Ceiling(area.Height * dotsPerPoint));
            var pixels = new byte[width * height * 4];
            // The page is loaded only for this picture, so taking things away changes nothing in the document.
            if (!withText)
                foreach (var obj in ObjectsOf(page).ToArray())
                    if (Native.FPDFPageObj_GetType(obj) == Native.ObjectText && Native.FPDFPage_RemoveObject(page, obj) != 0) Native.FPDFPageObj_Destroy(obj);
            unsafe
            {
                fixed (byte* p = pixels)
                {
                    var bitmap = Native.FPDFBitmap_CreateEx(width, height, Native.BitmapBgra, p, width * 4);
                    if (bitmap == 0) throw new InvalidOperationException("The picture could not be made.");
                    try
                    {
                        Native.FPDFBitmap_FillRect(bitmap, 0, 0, width, height, 0xFFFFFFFF);
                        var size = PageSizes[pageIndex];
                        Native.FPDF_RenderPageBitmap(bitmap, page, -(int)(area.X * dotsPerPoint), -(int)(area.Y * dotsPerPoint),
                            (int)Math.Round(size.Width * dotsPerPoint), (int)Math.Round(size.Height * dotsPerPoint), 0, 0);
                    }
                    finally { Native.FPDFBitmap_Destroy(bitmap); }
                }
            }
            return new WatermarkImage(pixels, width, height);
        }), ct);
}
