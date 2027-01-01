using System.Text;

namespace FastPdf.Engine.Word;

/// <param name="PicturePages">Pages, counted from 0, that have no text that can be read, such as scans. They are pictures in the new document.</param>
/// <param name="DamagedPages">Pages, counted from 0, that could not be read. They are left empty.</param>
public sealed record WordExportResult(int Pages, IReadOnlyList<int> PicturePages, IReadOnlyList<int> DamagedPages, int Pictures)
{
    /// <summary>Set when the document is in place, but the file it replaced is still there under another name.</summary>
    public string? BackupNote { get; init; }
}

/// <summary>Turns a PDF document into a Word document that people can edit.</summary>
public static class WordExport
{
    private const double DotsPerPoint = 200 / 72.0;

    // Pictures and writing take long, so nothing here may return to the thread of the caller's window.
    public static Task<WordExportResult> SaveAsync(PdfDocument document, IReadOnlyList<int> pages, Stream target, IProgress<int>? progress = null, CancellationToken ct = default) =>
        Task.Run(() => ExportAsync(document, pages, target, progress, ct), ct);

    private static async Task<WordExportResult> ExportAsync(PdfDocument document, IReadOnlyList<int> pages, Stream target, IProgress<int>? progress, CancellationToken ct)
    {
        if (!document.CanCopyText) throw new InvalidOperationException("這份 PDF 不允許複製文字。");
        if (pages.Count == 0) throw new InvalidOperationException("沒有選擇任何頁面。");
        await document.LoadPageSizesAsync(ct);
        foreach (var index in pages)
            if (Math.Max(document.PageSizes[index].Width, document.PageSizes[index].Height) > DocxWriter.MostPoints)
                throw new InvalidOperationException($"第 {index + 1} 頁超過 Word 的頁面上限（邊長 55.88 公分），這份文件無法轉成 Word。");
        var layouts = new List<PageLayout>();
        var pictures = new List<List<Picture>>();
        var (scanned, damaged) = (new List<int>(), new List<int>());
        var count = 0;
        PdfDocument? flat = null;
        try
        {
            foreach (var index in pages)
            {
                PageLayout layout;
                List<Picture> found;
                try
                {
                    if (await document.HasLooseContentAsync(index, ct))
                    {
                        flat ??= await document.CopyAsync();
                        await flat.FlattenAsync(index, ct);
                        (layout, found) = await ReadAsync(flat, index, ct);
                    }
                    else (layout, found) = await ReadAsync(document, index, ct);
                }
                catch (DamagedPageException)
                {
                    (layout, found) = (new PageLayout(document.PageSizes[index], [], [], [], [], [], 0), []);
                    damaged.Add(index);
                }
                // Anything else is our failure or a limit. An empty page would pass it off as done.
                catch (InvalidOperationException e)
                {
                    throw new InvalidOperationException($"第 {index + 1} 頁無法轉換：{e.Message}", e);
                }
                if (layout.Glyphs.Count < 5 && found.Sum(p => p.Area.Width * p.Area.Height) > layout.Size.Width * layout.Size.Height * 0.4) scanned.Add(index);
                count += found.Count;
                layouts.Add(layout);
                pictures.Add(found);
                progress?.Report(layouts.Count);
            }
        }
        finally
        {
            if (flat is not null)
            {
                try { if (!ct.IsCancellationRequested) flat.ThrowIfIncomplete(); }
                finally { await flat.CloseAsync(); }
            }
        }
        document.ThrowIfIncomplete();
        if (damaged.Count == pages.Count) throw new InvalidOperationException("這些頁面已經損壞，讀不出內容。");
        ct.ThrowIfCancellationRequested();
        Write(layouts, pictures, target);
        ct.ThrowIfCancellationRequested();
        document.ThrowIfIncomplete();
        return new WordExportResult(pages.Count, scanned, damaged, count);
    }

    private static async Task<(PageLayout, List<Picture>)> ReadAsync(PdfDocument document, int index, CancellationToken ct)
    {
        var layout = await document.ReadLayoutAsync(index, ct);
        var found = new List<Picture>();
        foreach (var (area, withText) in PageBuilder.Pictures(layout))
        {
            found.Add(new Picture { Area = area, Png = Png.Write(await document.ReadPictureAsync(index, area, DotsPerPoint, withText, ct)) });
            // Text in a drawing is part of its picture.
            if (withText) layout = layout with { Glyphs = [.. layout.Glyphs.Where(g => !(g.X > area.X && g.X < area.X + area.Width && g.Baseline > area.Y && g.Baseline < area.Y + area.Height + 1))] };
        }
        PageRect[] covers = [.. layout.Images.Select(i => i.Bounds), .. layout.Drawings];
        return (layout with { Glyphs = [.. layout.Glyphs.Select((g, i) =>
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            return Behind(g, layout.Fills, covers);
        }).Where(g => g.Look.Back != g.Look.Color)] }, found);
    }

    private static Glyph Behind(Glyph glyph, IReadOnlyList<(PageRect Area, PdfColor Color)> fills, PageRect[] covers)
    {
        const int light = 215;
        double x = (glyph.X + glyph.Right) / 2, y = glyph.Baseline - glyph.Size * 0.3;
        var fill = fills.LastOrDefault(f => f.Area.X <= x && f.Area.X + f.Area.Width >= x && f.Area.Y <= y && f.Area.Y + f.Area.Height >= y);
        var pale = glyph.Look.Color is { R: > light, G: > light, B: > light };
        var hasFill = fill.Area.Width > 0;
        if (!pale && (!hasFill || glyph.Look.Color != fill.Color)) return glyph;
        // Word may place the picture or shape elsewhere. Give pale letters a dark backing unless they already have one.
        var dark = hasFill && 0.299 * fill.Color.R + 0.587 * fill.Color.G + 0.114 * fill.Color.B < 128;
        if ((!pale || !dark) && covers.Any(c => c.X <= x && c.X + c.Width >= x && c.Y <= y && c.Y + c.Height >= y))
            return pale ? glyph with { Look = glyph.Look with { Back = new PdfColor(0, 0, 0) } } : glyph;
        // Without a picture, letters matching the fill are still left out later.
        return hasFill ? glyph with { Look = glyph.Look with { Back = fill.Color } } : glyph;
    }

    private static void Write(List<PageLayout> layouts, List<List<Picture>> pictures, Stream target)
    {
        var segments = layouts.Select(l => Letters.Segments(l.Glyphs, l.Rules, Pitch(l.Glyphs))).ToArray();
        var edges = Repeating.Take(layouts, segments);
        var (left, right) = Edges(layouts, segments);
        int? start;
        List<Paragraph>[] footers, headers;
        bool moved;
        do
        {
            // Moving either edge into the body can change the width available to the other.
            moved = false;
            start = null;
            footers = RunningText([.. edges.Select(e => e.Footer)], false);
            headers = RunningText([.. edges.Select(e => e.Header)], true);
        } while (moved);
        var result = new List<WordPage>();
        for (var i = 0; i < layouts.Count; i++)
        {
            var page = PageBuilder.Build(layouts[i], segments[i], pictures[i], left, right);
            page.Header.AddRange(headers[i]);
            page.Footer.AddRange(footers[i]);
            result.Add(page);
        }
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

        List<Paragraph>[] RunningText(List<TextLine>[] lines, bool top)
        {
            var text = lines.Select(l => Paragraphs.Build(l, left, right)).ToArray();
            var number = Repeating.MarkNumbers([.. text.Select((p, i) => (i, p))]);
            // Word uses one numbering sequence and one template each for the first, even and odd pages.
            // If even one value would be lost or repeated on the wrong page, leave these lines in the body.
            var fits = number is null || start is null || number == start;
            // The writer reuses the other side when a template is missing.
            if (text.Length > 2 && (text[1].Count == 0) != (text[2].Count == 0)) fits = false;
            for (var i = 3; fits && i < text.Length; i++)
                fits = text[i].Select(p => p.Template).SequenceEqual(text[i - 2].Select(p => p.Template));
            if (fits)
            {
                start ??= number;
                return text;
            }
            for (var i = 0; i < lines.Length; i++)
            {
                segments[i].InsertRange(top ? 0 : segments[i].Count, lines[i].SelectMany(l => l.Parts));
                lines[i].Clear();
                text[i].Clear();
            }
            moved = true;
            (left, right) = Edges(layouts, segments);
            return text;
        }

        string? Common(bool asian) => letters.Where(g => Letters.IsAsian(g.Text) == asian).GroupBy(g => g.Look.Font).OrderByDescending(g => g.Count()).Select(g => FontNames.Find(g.First().Look, asian)).FirstOrDefault();
    }

    /// <summary>The width of the letters when nearly all of them are equally wide, as on the lists of old printers.</summary>
    private static double Pitch(IReadOnlyList<Glyph> glyphs)
    {
        var letters = glyphs.Where(g => g.Text != " ").ToList();
        if (letters.Count < 50 || letters.Count(g => FontNames.Find(g.Look, false) == "Courier New") < letters.Count * 0.9) return 0;
        var widths = letters.Where(g => !Letters.IsAsian(g.Text)).GroupBy(g => Math.Round(g.Right - g.X, 1)).OrderByDescending(g => g.Count()).FirstOrDefault();
        const double least = 1;
        return widths is not null && widths.Count() > letters.Count * 0.7 && widths.Average(g => g.Right - g.X) is >= least and var width ? width : 0;
    }

    /// <summary>Short paragraphs in larger letters are headings. The largest size is the first level.</summary>
    private static double[] Headings(List<Paragraph> all, double body)
    {
        const int levels = 3, longest = 80;
        var found = all.Where(p => !p.Bullet && p.LineCount <= 2 && p.Size >= body * 1.12 &&
            p.Text.Length <= 2 * longest && p.Text.EnumerateRunes().Count() <= longest && p.Text.EnumerateRunes().Any(Rune.IsLetter)).ToList();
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
