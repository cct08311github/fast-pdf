using System.Globalization;
using System.Text;

namespace FastPdf.Engine;

/// <summary>A character of a line that was read from a picture. Start and end are measured along the line.</summary>
public readonly record struct ReadCharacter(string Text, double Start, double End);

/// <summary>
/// A line of text that was read from a picture. X and Y are the corner where the line starts, on the side of the tops
/// of its characters. Angle is its direction, clockwise, in radians.
/// </summary>
public sealed record ReadLine(double X, double Y, double Width, double Height, double Angle, IReadOnlyList<ReadCharacter> Characters, double Sure)
{
    public string Text => string.Concat(Characters.Select(c => c.Text));

    public ReadLine Scale(double by) => new(X * by, Y * by, Width * by, Height * by, Angle, [.. Characters.Select(c => new ReadCharacter(c.Text, c.Start * by, c.End * by))], Sure);
}

public sealed partial class PdfDocument
{
    /// <summary>The pages where nothing can be searched, because the text is only part of a picture.</summary>
    public async Task<IReadOnlyList<int>> FindPagesWithoutTextAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var pages = new List<int>();
        for (var page = 0; page < PageCount; page++)
        {
            ct.ThrowIfCancellationRequested();
            if (!(await SearchPageAsync(page, "", ct).ConfigureAwait(false)).HasText) pages.Add(page);
            progress?.Report((page + 1.0) / PageCount);
        }
        return pages;
    }

    /// <summary>The colors of a page for reading its text, 4 bytes for every pixel, and how many pixels a point has.</summary>
    public async Task<(byte[] Pixels, int Width, int Height, double Scale)> PaintForReadingAsync(int page, CancellationToken ct = default)
    {
        const double Dpi = 200;
        const double MostSide = 4500;
        await LoadPageSizesAsync(ct).ConfigureAwait(false);
        var size = PageSizes[page];
        var dpi = Math.Min(Dpi, MostSide / Math.Max(size.Width, size.Height) * 72);
        var (pixels, width, height) = await PaintAsync(page, dpi, ct).ConfigureAwait(false);
        return (pixels, width, height, width / (double)size.Width);
    }

    /// <summary>
    /// Refuses the pages that text cannot be laid over, so that they are named before the long work of reading them.
    /// <see cref="AddReadTextAsync"/> checks again on what it writes to.
    /// </summary>
    public async Task CheckReadTextPagesAsync(IReadOnlyList<int> pages, CancellationToken ct = default)
    {
        var refused = await FindUnsupportedReadTextPagesAsync(pages, ct).ConfigureAwait(false);
        if (refused.Count == 0) return;
        var numbers = string.Join("、", PageRanges.Join(refused.Select(p => p + 1)));
        throw new ContentChangeException($"第 {numbers} 頁的裁切範圍可能造成文字移位，未開始辨識。");
    }

    /// <summary>Pages whose crop or trim box would move the text. Document-wide errors still stop the whole job.</summary>
    public async Task<IReadOnlyList<int>> FindUnsupportedReadTextPagesAsync(IReadOnlyList<int> pages, CancellationToken ct = default)
    {
        var file = TemporaryPath();
        try
        {
            await PdfWorker.Shared.RunAsync(PdfPriority.Visible, () =>
            {
                ThrowIfClosed();
                WriteTo(file);
            }, ct).ConfigureAwait(false);
            var refused = new List<int>();
            await CheckOverlayAsync(file, pages.Distinct().Order(), ct, refused).ConfigureAwait(false);
            return refused;
        }
        finally
        {
            TryDelete(file);
        }
    }

    /// <summary>
    /// Puts the text over the picture it was read from, without drawing it. It can then be searched, selected and copied.
    /// Places are in points from the top left of the page as it is shown. With a revision, nothing is written when the
    /// document was changed after that revision was taken.
    /// </summary>
    public async Task AddReadTextAsync(IReadOnlyList<(int Page, IReadOnlyList<ReadLine> Lines)> pages, CancellationToken ct = default, int? revision = null)
    {
        if (pages.Count == 0) throw new ArgumentException("No pages.", nameof(pages));
        if (!CanEditContent) throw new InvalidOperationException("這份 PDF 不允許修改內容。");
        var qpdf = Qpdf.Shared ?? throw new InvalidOperationException(NoTool);
        await LoadPageSizesAsync(ct).ConfigureAwait(false);
        var sorted = pages.OrderBy(p => p.Page).ToArray();
        await RewriteAsync(sorted[0].Page, true, async (input, output) =>
        {
            await CheckOverlayAsync(input, sorted.Select(p => p.Page), ct).ConfigureAwait(false);
            var layer = $"{output}.text";
            try
            {
                await File.WriteAllBytesAsync(layer, TextLayer.Write(sorted.Select(p => (PageSizes[p.Page], p.Lines)).ToArray()), ct).ConfigureAwait(false);
                var to = string.Join(',', PageRanges.Join(sorted.Select(p => p.Page + 1).ToArray()));
                await qpdf.RunAsync([input, "--overlay", layer, $"--to={to}", "--", output], _password, ct).ConfigureAwait(false);
            }
            finally
            {
                TryDelete(layer);
            }
        }, null, ct, revision).ConfigureAwait(false);
    }
}

/// <summary>
/// Writes a PDF with invisible text. Its font has no shapes and no fixed characters, so it is tiny and works for every
/// language: the code of a character is its number in Unicode.
/// </summary>
internal static class TextLayer
{
    public static byte[] Write(IReadOnlyList<(PageSize Size, IReadOnlyList<ReadLine> Lines)> pages)
    {
        var file = new MemoryStream();
        var starts = new List<long>();
        Put("%PDF-1.7\n%\u00E2\u00E3\u00CF\u00D3\n");
        const int FirstPage = 9;
        Object("<< /Type /Catalog /Pages 2 0 R >>");
        Object($"<< /Type /Pages /Count {pages.Count} /Kids [{string.Join(' ', pages.Select((_, i) => $"{FirstPage + i * 2} 0 R"))}] >>");
        Object("<< /Type /Font /Subtype /Type0 /BaseFont /FastPdfRead /Encoding /Identity-H /DescendantFonts [4 0 R] /ToUnicode 8 0 R >>");
        Object("<< /Type /Font /Subtype /CIDFontType2 /BaseFont /FastPdfRead /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /FontDescriptor 5 0 R /DW 1000 /CIDToGIDMap 7 0 R >>");
        Object("<< /Type /FontDescriptor /FontName /FastPdfRead /Flags 4 /FontBBox [0 -200 1000 800] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 800 /StemV 80 /FontFile2 6 0 R >>");
        StreamObject(EmptyFont.Data, $"/Length1 {EmptyFont.Data.Length} ");
        // Every code shows the same empty glyph, number 1. Some programs ignore characters that use number 0.
        StreamObject([.. Enumerable.Range(0, 0x20000).Select(i => (byte)(i & 1))], "");
        // A range may only differ in its last byte, and a list may have at most a hundred. Some programs insist on that.
        var ranges = string.Join('\n', Enumerable.Range(0, 256).Select(i => $"<{i:X2}00> <{i:X2}FF> <{i:X2}00>").Chunk(100).Select(c => $"{c.Length} beginbfrange\n{string.Join('\n', c)}\nendbfrange"));
        StreamObject(Encoding.ASCII.GetBytes($"""
            /CIDInit /ProcSet findresource begin
            12 dict begin
            begincmap
            /CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def
            /CMapName /Adobe-Identity-UCS def
            /CMapType 2 def
            1 begincodespacerange
            <0000> <FFFF>
            endcodespacerange
            {ranges}
            endcmap
            CMapName currentdict /CMap defineresource pop
            end
            end
            """), "");
        for (var i = 0; i < pages.Count; i++)
        {
            var (size, lines) = pages[i];
            Object($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {N(size.Width)} {N(size.Height)}] /Resources << /Font << /F0 3 0 R >> >> /Contents {FirstPage + i * 2 + 1} 0 R >>");
            StreamObject(Encoding.ASCII.GetBytes(Content(size, lines)), "");
        }
        var table = file.Length;
        Put($"xref\n0 {starts.Count + 1}\n0000000000 65535 f \n");
        foreach (var start in starts) Put($"{start:D10} 00000 n \n");
        Put($"trailer\n<< /Size {starts.Count + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n");
        return file.ToArray();

        void Put(string text) => file.Write(Encoding.Latin1.GetBytes(text));
        void Object(string body)
        {
            starts.Add(file.Length);
            Put($"{starts.Count} 0 obj\n{body}\nendobj\n");
        }
        void StreamObject(byte[] data, string more)
        {
            var packed = new MemoryStream();
            using (var zip = new System.IO.Compression.ZLibStream(packed, System.IO.Compression.CompressionLevel.Optimal, true)) zip.Write(data);
            starts.Add(file.Length);
            Put($"{starts.Count} 0 obj\n<< {more}/Filter /FlateDecode /Length {packed.Length} >>\nstream\n");
            file.Write(packed.GetBuffer(), 0, (int)packed.Length);
            Put("\nendstream\nendobj\n");
        }
    }

    private static string N(double value) => Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);

    private static string Content(PageSize page, IReadOnlyList<ReadLine> lines)
    {
        var text = new StringBuilder("BT\n3 Tr\n");
        var sizes = Sizes(lines);
        for (var i = 0; i < lines.Count; i++)
        {
            var (line, size) = (lines[i], sizes[i]);
            var (sin, cos) = Math.SinCos(line.Angle);
            var down = line.Height * 0.74;
            text.Append($"/F0 {N(size)} Tf\n");
            foreach (var c in line.Characters)
            {
                if (c.End <= c.Start || c.Text.Length == 0 || size <= 0) continue;
                var x = line.X + c.Start * cos - down * sin;
                var y = page.Height - (line.Y + c.Start * sin + down * cos);
                // Each character is made as wide as it is in the picture, so that a selection covers just that.
                var wide = (c.End - c.Start) / size / c.Text.Length;
                text.Append($"{N(cos * wide)} {N(-sin * wide)} {N(sin)} {N(cos)} {N(x)} {N(y)} Tm <");
                foreach (var unit in c.Text) text.Append(((int)unit).ToString("X4", CultureInfo.InvariantCulture));
                text.Append("> Tj\n");
            }
        }
        return text.Append("ET\n").ToString();
    }

    /// <summary>
    /// The font size of each line. Boxes around lines in the same size differ a little, so lines that are nearly alike get
    /// the same size, the one that most of their characters have.
    /// </summary>
    internal static double[] Sizes(IReadOnlyList<ReadLine> lines)
    {
        // Four fifths of the box is about the height of the characters in it.
        const double part = 0.8, alike = 1.25, close = 1.5;
        const int fewCharacters = 3;
        var sizes = new double[lines.Count];
        var order = Enumerable.Range(0, lines.Count).Where(i => lines[i].Characters.Count > fewCharacters).OrderBy(i => lines[i].Height).ToArray();
        for (var start = 0; start < order.Length;)
        {
            var end = start;
            while (end < order.Length && lines[order[end]].Height <= lines[order[start]].Height * alike) end++;
            var half = order[start..end].Sum(i => lines[i].Characters.Count) / 2;
            var middle = start;
            for (var seen = lines[order[start]].Characters.Count; seen <= half && middle < end - 1;) seen += lines[order[++middle]].Characters.Count;
            for (var i = start; i < end; i++) sizes[order[i]] = lines[order[middle]].Height * part;
            start = end;
        }
        // The box around one or two characters says little about their size.
        var known = order.Select(i => sizes[i]).Distinct().ToArray();
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Characters.Count > fewCharacters) continue;
            var own = lines[i].Height * part;
            var near = known.OrderBy(s => Math.Abs(Math.Log(s / own))).FirstOrDefault();
            sizes[i] = near > 0 && Math.Max(near / own, own / near) < close ? near : own;
        }
        return sizes;
    }
}
