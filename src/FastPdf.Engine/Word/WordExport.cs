namespace FastPdf.Engine.Word;

/// <summary>What the finished document could not take over.</summary>
public sealed record WordExportResult(int Pages, int ScannedPages, int Pictures);

/// <summary>Turns a PDF document into a Word document that people can edit.</summary>
public static class WordExport
{
    private const double DotsPerPoint = 200 / 72.0;

    public static async Task<WordExportResult> SaveAsync(PdfDocument document, IReadOnlyList<int> pages, Stream target, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        await document.LoadPageSizesAsync(ct);
        var layouts = new List<PageLayout>();
        var pictures = new List<List<Picture>>();
        var (scanned, count) = (0, 0);
        foreach (var index in pages)
        {
            var layout = await document.ReadLayoutAsync(index, ct);
            var found = new List<Picture>();
            foreach (var (area, withText) in PageBuilder.Pictures(layout))
            {
                found.Add(new Picture { Area = area, Png = Png.Write(await document.ReadPictureAsync(index, area, DotsPerPoint, withText, ct)) });
                // Text in a drawing is part of its picture.
                if (withText) layout = layout with { Glyphs = [.. layout.Glyphs.Where(g => !(g.X > area.X && g.X < area.X + area.Width && g.Baseline > area.Y && g.Baseline < area.Y + area.Height + 1))] };
            }
            layout = layout with { Glyphs = [.. layout.Glyphs.Select(g => Behind(g, layout.Fills)).Where(g => g.Look.Back != g.Look.Color)] };
            if (layout.Glyphs.Count < 5 && found.Sum(p => p.Area.Width * p.Area.Height) > layout.Size.Width * layout.Size.Height * 0.4) scanned++;
            count += found.Count;
            layouts.Add(layout);
            pictures.Add(found);
            progress?.Report(layouts.Count);
        }
        await Task.Run(() => Write(layouts, pictures, target), ct);
        return new WordExportResult(pages.Count, scanned, count);
    }

    private static Glyph Behind(Glyph glyph, IReadOnlyList<(PageRect Area, PdfColor Color)> fills)
    {
        const int light = 215;
        double x = (glyph.X + glyph.Right) / 2, y = glyph.Baseline - glyph.Size * 0.3;
        var fill = fills.LastOrDefault(f => f.Area.X <= x && f.Area.X + f.Area.Width >= x && f.Area.Y <= y && f.Area.Y + f.Area.Height >= y);
        // Letters in the colour of what is behind them cannot be seen, and are left out later.
        return fill.Area.Width > 0 && (glyph.Look.Color is { R: > light, G: > light, B: > light } || glyph.Look.Color == fill.Color) ? glyph with { Look = glyph.Look with { Back = fill.Color } } : glyph;
    }

    private static void Write(List<PageLayout> layouts, List<List<Picture>> pictures, Stream target)
    {
        var segments = layouts.Select(l => Letters.Segments(l.Glyphs, l.Rules, Pitch(l.Glyphs))).ToArray();
        var edges = Repeating.Take(layouts, segments);
        var (left, right) = Edges(layouts, segments);
        var result = new List<WordPage>();
        for (var i = 0; i < layouts.Count; i++)
        {
            var page = PageBuilder.Build(layouts[i], segments[i], pictures[i], left, right);
            page.Header.AddRange(Paragraphs.Build(edges[i].Header, left, right));
            page.Footer.AddRange(Paragraphs.Build(edges[i].Footer, left, right));
            result.Add(page);
        }
        var start = Repeating.MarkNumbers([.. result.Select((p, i) => (i, p.Footer))]) ?? Repeating.MarkNumbers([.. result.Select((p, i) => (i, p.Header))]);
        var all = result.SelectMany(p => p.Bands).SelectMany(b => b.Columns).SelectMany(c => c).OfType<Paragraph>().ToList();
        var letters = layouts.SelectMany(l => l.Glyphs).Where(g => g.Text != " ").ToList();
        var body = letters.GroupBy(g => g.Size).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault(12);
        var sizes = Headings(all, body);
        Flow.Connect(result);
        var latin = Common(false) ?? "Calibri";
        new DocxWriter(left, right)
        {
            BodySize = body, HeadingSizes = sizes, FirstNumber = start, BodyFont = latin, BodyAsianFont = Common(true) ?? "新細明體",
        }.Write(target, result);

        string? Common(bool asian) => letters.Where(g => Letters.IsAsian(g.Text) == asian).GroupBy(g => g.Look.Font).OrderByDescending(g => g.Count()).Select(g => FontNames.Find(g.First().Look, asian)).FirstOrDefault();
    }

    /// <summary>The width of the letters when nearly all of them are equally wide, as on the lists of old printers.</summary>
    private static double Pitch(IReadOnlyList<Glyph> glyphs)
    {
        var letters = glyphs.Where(g => g.Text != " ").ToList();
        if (letters.Count < 50 || letters.Count(g => FontNames.Find(g.Look, false) == "Courier New") < letters.Count * 0.9) return 0;
        var widths = letters.Where(g => !Letters.IsAsian(g.Text)).GroupBy(g => Math.Round(g.Right - g.X, 1)).OrderByDescending(g => g.Count()).First();
        return widths.Count() > letters.Count * 0.7 ? widths.Average(g => g.Right - g.X) : 0;
    }

    /// <summary>Short paragraphs in larger letters are headings. The largest size is the first level.</summary>
    private static double[] Headings(List<Paragraph> all, double body)
    {
        const int levels = 3, longest = 80;
        var found = all.Where(p => !p.Bullet && p.LineCount <= 2 && p.Size >= body * 1.12 && p.Text.Length <= longest && p.Text.Any(char.IsLetter)).ToList();
        var sizes = found.Select(p => p.Size).Distinct().OrderDescending().Take(levels).ToArray();
        foreach (var paragraph in found) paragraph.Heading = Array.IndexOf(sizes, paragraph.Size) + 1;
        return sizes;
    }

    /// <summary>Where the text starts and ends on most pages.</summary>
    private static (double Left, double Right) Edges(List<PageLayout> layouts, List<Segment>[] segments)
    {
        var lines = segments.SelectMany(s => Letters.Lines(s)).ToList();
        var width = layouts.Max(l => l.Size.Width);
        if (lines.Count == 0) return (width * 0.1, width * 0.9);
        double left = Usual(lines.Select(l => l.X), false), right = Usual(lines.Select(l => l.Right), true);
        return right - left > width * 0.3 ? (left, right) : (lines.Min(l => l.X), Math.Max(lines.Max(l => l.Right), width * 0.6));

        // The outermost place where several lines end. A single line may stick out.
        double Usual(IEnumerable<double> values, bool last)
        {
            var sorted = (last ? values.OrderDescending() : values.Order()).ToList();
            var needed = Math.Max(1, sorted.Count / 25);
            for (var i = 0; i + needed <= sorted.Count; i++)
                if (Math.Abs(sorted[i + needed - 1] - sorted[i]) < 2) return sorted[i];
            return sorted[0];
        }
    }
}
