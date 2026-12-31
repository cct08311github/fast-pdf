using System.Buffers.Binary;
using System.Text;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Changing lines whose character codes are not one for one with their characters.</summary>
public sealed class LineCodeTests : IDisposable
{
    private readonly string _dir;

    public LineCodeTests()
    {
        var path = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(path is null, "FASTPDF_TEST_QPDF is not set.");
        Qpdf.Shared = new Qpdf(path!);
        _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private static byte[] Text(string text) => Encoding.Latin1.GetBytes(text);

    /// <summary>One page. Font F has one byte for a character, and font W has two. In both, code 1 is "fi" in one.</summary>
    private async Task<PdfDocument> Open(string content, bool overlapping = false)
    {
        const string wide = "3 beginbfchar <0001> <00660069> <0004> <D840DC0B> <0005> <D840DC0C> endbfchar 1 beginbfrange <0020> <007E> <0020> endbfrange";
        var narrow = overlapping
            ? "4 beginbfchar <01> <00660069> <04> <D840DC0B> <41> <D840> <42> <DC0B> endbfchar"
            : "7 beginbfchar <01> <00660069> <02> <FFFD> <03> <FFFD> <04> <D840DC0B> <05> <D840DC0C> <06> <D840> <07> <DC0B> endbfchar " +
              "1 beginbfrange <20> <7E> <0020> endbfrange";
        var widths = Enumerable.Range(1, 126).Select(i => overlapping && i == 65 ? 0 : 600);
        static string Map(string codes, string range) =>
            $"/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /A def /CMapType 2 def 1 begincodespacerange {range} endcodespacerange {codes} endcmap end end";
        var path = Path.Combine(_dir, "line.pdf");
        await File.WriteAllBytesAsync(path, MadeFile.Pdf(new SortedDictionary<int, byte[]>
        {
            [1] = Text("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Text("<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            [3] = Text("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 500 200] /Resources << /Font << /F 5 0 R /W 6 0 R /B 11 0 R >> >> /Contents 4 0 R >>"),
            [4] = MadeFile.Stream("", Text(content)),
            [5] = Text("<< /Type /Font /Subtype /TrueType /BaseFont /Arial /Encoding /WinAnsiEncoding /ToUnicode 9 0 R /FontDescriptor 10 0 R " +
                       $"/FirstChar 1 /LastChar 126 /Widths [{string.Join(' ', widths)}] >>"),
            [6] = Text("<< /Type /Font /Subtype /Type0 /BaseFont /Arial /Encoding /Identity-H /DescendantFonts [7 0 R] /ToUnicode 8 0 R >>"),
            [7] = Text("<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Arial /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /DW 600 /FontDescriptor 10 0 R >>"),
            [8] = MadeFile.Stream("", Text(Map(wide, "<0000> <FFFF>"))),
            [9] = MadeFile.Stream("", Text(Map(narrow, "<00> <FF>"))),
            [10] = Text("<< /Type /FontDescriptor /FontName /Arial /Flags 32 /FontBBox [0 -200 1000 900] /ItalicAngle 0 /Ascent 900 /Descent -200 /CapHeight 700 /StemV 80 >>"),
            // An older Chinese font: one byte for a Latin letter, two for a Chinese one.
            [11] = Text("<< /Type /Font /Subtype /Type0 /BaseFont /MingLiU /Encoding /ETen-B5-H /DescendantFonts [12 0 R] >>"),
            [12] = Text("<< /Type /Font /Subtype /CIDFontType2 /BaseFont /MingLiU /CIDSystemInfo << /Registry (Adobe) /Ordering (CNS1) /Supplement 0 >> /DW 1000 /FontDescriptor 10 0 R >>"),
        }));
        return await PdfDocument.OpenAsync(path);
    }

    private static string Wide(string text) => $"<{string.Concat(text.Select(c => ((int)c).ToString("X4")))}>";

    private static async Task<TextLine> Line(PdfDocument doc, string part) => Assert.Single((await doc.GetContentAsync(0)).Lines, l => l.Text.Contains(part));

    private readonly List<string> _asked = [];

    private IReadOnlyList<FontRun> Choose(string text, string like, bool bold, bool serif)
    {
        _asked.Add(text);
        return [new FontRun(text, EditingTests.Font, Measure(text))];
    }

    /// <summary>What follows only keeps its place when the real widths are known. They are in the tables cmap and hmtx.</summary>
    private static double Measure(string text)
    {
        var font = EditingTests.Font.Bytes;
        int Short(int at) => BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(at));
        int Long(int at) => BinaryPrimitives.ReadInt32BigEndian(font.AsSpan(at));
        int Table(string tag) => Enumerable.Range(0, Short(4)).Select(i => 12 + 16 * i).Where(r => Encoding.ASCII.GetString(font, r, 4) == tag).Select(r => Long(r + 8)).Single();
        var (map, metrics) = (Table("cmap"), Table("hmtx"));
        var (perEm, wide) = (Short(Table("head") + 18), Short(Table("hhea") + 34));
        var format4 = Enumerable.Range(0, Short(map + 2)).Select(i => map + Long(map + 4 + 8 * i + 4)).First(t => Short(t) == 4);
        var segments = Short(format4 + 6) / 2;
        return text.Sum(c =>
        {
            var segment = Enumerable.Range(0, segments).First(i => Short(format4 + 14 + 2 * i) >= c);
            var starts = format4 + 16 + 2 * segments + 2 * segment;
            var offset = starts + 4 * segments;
            var glyph = Short(offset) == 0 ? c + Short(starts + 2 * segments) & 0xFFFF : Short(offset + Short(offset) + 2 * (c - Short(starts)));
            // PDFium writes whole thousandths.
            return Math.Floor(Short(metrics + 4 * Math.Min(glyph, wide - 1)) * 1000.0 / perEm) / 1000;
        });
    }

    [Theory]
    [InlineData("F", "78047905")]
    [InlineData("W", "0078000400790005")]
    public async Task Editing_next_to_an_ideograph_keeps_its_code_after_saving(string font, string hex)
    {
        const string first = "\U0002000B", second = "\U0002000C";
        var doc = await Open($"BT /{font} 20 Tf 40 150 Td <{hex}> Tj ET");
        var source = Path.Combine(_dir, "line.pdf");
        var original = await File.ReadAllBytesAsync(source);
        var copy = Path.Combine(_dir, "copy.pdf");
        try
        {
            var line = await Line(doc, "x");
            Assert.Equal($"x{first}y{second}", line.Text);
            Assert.Single((await doc.SearchPageAsync(0, first)).Hits);
            await doc.ChangeLineAsync(line, $"x{first}x{second}", Choose);
            Assert.Equal($"x{first}x{second}", (await Line(doc, "x")).Text);
            await doc.ChangeLineAsync(await Line(doc, "x"), $"x{second}x{second}", Choose);
            Assert.Empty((await doc.SearchPageAsync(0, first)).Hits);
            await doc.UndoAsync();
            Assert.Equal($"x{first}x{second}", (await Line(doc, "x")).Text);
            await doc.RedoAsync();
            Assert.Equal($"x{second}x{second}", (await Line(doc, "x")).Text);
            await doc.ChangeLineAsync(await Line(doc, "x"), $"x{second}x", Choose);
            Assert.Empty(_asked);
            await doc.SaveAsAsync(copy, overwrite: false);
        }
        finally { await doc.CloseAsync(); }

        var saved = await PdfDocument.OpenAsync(copy);
        try
        {
            Assert.Equal($"x{second}x", (await Line(saved, "x")).Text);
            Assert.Single((await saved.SearchPageAsync(0, second)).Hits);
            Assert.Equal($"x{second}x", await saved.GetTextAsync((await saved.SelectPageAsync(0))!));
        }
        finally { await saved.CloseAsync(); }
        Assert.Equal(original, await File.ReadAllBytesAsync(source));
    }

    [Theory]
    [InlineData("<78060779> Tj")]
    [InlineData("[<7806> 600 <0779>] TJ")]
    public async Task Two_codes_are_read_together_but_not_rewritten_as_one(string show)
    {
        var doc = await Open($"BT /F 20 Tf 40 150 Td {show} ET");
        try
        {
            var line = await Line(doc, "x");
            Assert.Equal("x\U0002000By", line.Text);
            await Assert.ThrowsAsync<ContentChangeException>(() => doc.ChangeLineAsync(line, "x\U0002000Bx", Choose));
            Assert.Empty(_asked);
            Assert.Equal(line.Text, (await Line(doc, "x")).Text);
        }
        finally { await doc.CloseAsync(); }
    }

    [Theory]
    [InlineData("4142", "\U0002000B")]
    [InlineData("0104", "fi\U0002000B")]
    public async Task Uncertain_code_boundaries_do_not_allow_rewriting_an_ideograph(string hex, string expected)
    {
        // A and B share an origin but are separate one-byte codes. Code 1 is a ligature.
        var doc = await Open($"BT /F 20 Tf 40 150 Td <{hex}> Tj ET", overlapping: true);
        try
        {
            var line = await Line(doc, "\U0002000B");
            Assert.Equal(expected, line.Text);
            await Assert.ThrowsAsync<ContentChangeException>(() => doc.ChangeLineAsync(line, expected + "\U0002000B", Choose));
            Assert.Empty(_asked);
            Assert.Equal(expected, (await Line(doc, "\U0002000B")).Text);
            Assert.False(doc.IsModified);
        }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task Another_line_can_establish_the_code_width_for_a_line_of_ideographs()
    {
        const string first = "\U0002000B", second = "\U0002000C";
        var doc = await Open("BT /W 20 Tf 40 150 Td <00040005> Tj 0 -50 Td <00780079> Tj ET");
        try
        {
            var line = await Line(doc, first);
            Assert.Equal(first + second, line.Text);
            await doc.ChangeLineAsync(line, second + second, Choose);
            Assert.Empty(_asked);
            Assert.Equal(second + second, (await Line(doc, second)).Text);
            Assert.Equal("xy", (await Line(doc, "xy")).Text);
        }
        finally { await doc.CloseAsync(); }
    }

    [Fact]
    public async Task A_ligature_alone_does_not_make_a_font_look_like_one_byte_codes()
    {
        var doc = await Open($"BT /W 20 Tf 40 150 Td {Wide("abcde")} Tj ET BT /W 20 Tf 40 100 Td <0001> Tj ET");
        await doc.ChangeLineAsync(await Line(doc, "abcde"), "abcdeif", Choose);
        Assert.Equal("abcdeif", (await Line(doc, "abcde")).Text.Trim());
        Assert.Equal(["if"], _asked.Distinct());
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Text_that_is_typed_again_starts_where_it_started_and_so_does_what_follows()
    {
        var doc = await Open("BT /F 20 Tf 40 150 Td [(o\\001ce 100) -6000] TJ (behind) Tj 0 -50 Td [-4000 (o\\001ce 200) -6000] TJ (after) Tj ET");
        foreach (var (find, last) in new[] { ("100", "behind"), ("200", "after") })
        {
            var (line, next) = (await Line(doc, find), await Line(doc, last));
            var wanted = line.Text.Replace("00", "50");
            await doc.ChangeLineAsync(line, wanted, Choose);
            var (changed, still) = (await Line(doc, "50"), await Line(doc, last));
            Assert.Equal(wanted.Trim(), changed.Text.Trim());
            Assert.Equal(line.Bounds.X, changed.Bounds.X, 1.5);
            Assert.Equal(next.Bounds.X, still.Bounds.X, 0.2);
            await doc.UndoAsync();
        }
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Room_at_the_end_of_a_line_stays()
    {
        var doc = await Open($"BT /W 20 Tf 40 150 Td [{Wide("total 100")} -6000] TJ {Wide("after")} Tj ET");
        var next = await Line(doc, "after");
        await doc.ChangeLineAsync(await Line(doc, "total"), "total 1000", Choose);
        Assert.Equal("total 1000", (await Line(doc, "total")).Text.Trim());
        Assert.Equal(next.Bounds.X, (await Line(doc, "after")).Bounds.X, 0.2);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_font_with_codes_of_two_sizes_keeps_its_letters()
    {
        var doc = await Open("BT /B 20 Tf 40 150 Td (total 100) Tj ET BT /B 20 Tf 40 100 Td <A4A4A4E5A4A4A4E5A4A4> Tj ET");
        await doc.ChangeLineAsync(await Line(doc, "中"), "中文中文", Choose);
        Assert.Equal("中文中文", (await Line(doc, "中")).Text.Trim());
        Assert.Empty(_asked);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Room_next_to_an_empty_text_counts_too()
    {
        var doc = await Open($"BT /W 20 Tf 40 150 Td [<> -6000 {Wide("total 100")} <>] TJ {Wide(" after")} Tj ET BT /W 20 Tf 40 100 Td [{Wide("abc")} -6000 <>] TJ {Wide("xyz")} Tj ET");
        var (line, other) = (await Line(doc, "total"), await Line(doc, "abc"));
        await doc.ChangeLineAsync(line, line.Text.Trim().Replace("100", "200"), Choose);
        Assert.Equal(line.Bounds.X, (await Line(doc, "200")).Bounds.X, 0.5);
        await doc.ChangeLineAsync(await Line(doc, "abc"), other.Text.Trim().Replace("abc", "xbc"), Choose);
        Assert.Equal(other.Bounds.Width, (await Line(doc, "xbc")).Bounds.Width, 2.0);
        await doc.CloseAsync();
    }

    /// <summary>The letters of the line at the given baseline, and where each starts.</summary>
    private static async Task<(string Text, double[] X)> Places(PdfDocument doc)
    {
        var glyphs = (await doc.ReadLayoutAsync(0)).Glyphs.Where(g => !string.IsNullOrWhiteSpace(g.Text)).ToList();
        var first = glyphs.Where(g => Math.Abs(g.Baseline - glyphs.Min(o => o.Baseline)) < 1).OrderBy(g => g.X).ToList();
        return (string.Concat(first.Select(g => g.Text)), [.. first.Select(g => g.X)]);
    }

    private async Task Changed(string font, string show, string from, string to, string text, params double[] x)
    {
        string Code(string s) => font == "W" ? Wide(s) : $"({s})";
        show = string.Join(' ', show.Split(' ').Select(s => char.IsLetter(s[0]) ? Code(s) : s));
        var doc = await Open($"BT /{font} 20 Tf 40 150 Td [{show}] TJ {Code("EF")} Tj 0 -50 Td {Code("next")} Tj ET");
        try
        {
            var line = await Line(doc, "EF");
            var next = (await Line(doc, "next")).Bounds.X;
            Assert.Contains(from, line.Text);
            await doc.ChangeLineAsync(line, line.Text.Replace(from, to), Choose);
            var (now, places) = await Places(doc);
            Assert.Equal(text, now);
            Assert.Equal(x.Length, places.Length);
            for (var i = 0; i < x.Length; i++) Assert.Equal(x[i], places[i], 2);
            Assert.Equal(next, (await Line(doc, "next")).Bounds.X, 2);
        }
        finally { await doc.CloseAsync(); }
    }

    // Each letter is 12 wide, and -500 is a gap of 10.
    [Theory]
    [InlineData("F", "C", "A", "ABADEF", new double[] { 40, 52, 74, 86, 98, 110 })]
    [InlineData("W", "C", "A", "ABADEF", new double[] { 40, 52, 74, 86, 98, 110 })]
    [InlineData("F", "B", "A", "AACDEF", new double[] { 40, 52, 74, 86, 98, 110 })]
    [InlineData("W", "B", "A", "AACDEF", new double[] { 40, 52, 74, 86, 98, 110 })]
    [InlineData("F", "B", "AD", "AADCDEF", new double[] { 40, 52, 64, 86, 98, 110, 122 })]
    [InlineData("F", "C", "AB", "ABABDEF", new double[] { 40, 52, 74, 86, 98, 110, 122 })]
    [InlineData("F", "B", "BA", "ABACDEF", new double[] { 40, 52, 64, 86, 98, 110, 122 })]
    [InlineData("W", "B", "BA", "ABACDEF", new double[] { 40, 52, 64, 86, 98, 110, 122 })]
    [InlineData("F", "C", "", "ABDEF", new double[] { 40, 52, 74, 86, 98 })]
    [InlineData("W", "C", "", "ABDEF", new double[] { 40, 52, 74, 86, 98 })]
    [InlineData("F", "B", "", "ACDEF", new double[] { 40, 62, 74, 86, 98 })]
    public Task The_room_beside_changed_letters_stays(string font, string from, string to, string text, double[] x) =>
        Changed(font, "AB -500 CD", from, to, text, x);

    [Theory]
    [InlineData("AB -500 C -900 D")]
    [InlineData("AB -900 C -500 D")]
    public Task A_letter_removed_between_two_gaps_leaves_the_larger(string show) =>
        Changed("F", show, "C", "", "ABDEF", 40, 52, 82, 94, 106);

    [Theory]
    [InlineData("C", "中", "AB中DEF", false)]
    [InlineData("B", "B中", "AB中CDEF", true)]
    public async Task The_room_stays_beside_a_letter_from_another_font(string from, string to, string text, bool inserted)
    {
        var width = Measure("中") * 20;
        double[] x = inserted ? [40, 52, 64, 74 + width, 86 + width, 98 + width, 110 + width]
            : [40, 52, 74, 74 + width, 86 + width, 98 + width];
        await Changed("F", "AB -500 CD", from, to, text, x);
        Assert.NotEmpty(_asked);
    }

    [Fact]
    public async Task A_line_with_characters_nobody_can_name_is_not_typed_again()
    {
        var doc = await Open("BT /F 20 Tf 40 150 Td (o\\001ce \\002\\003 x) Tj ET");
        var line = await Line(doc, "ce");
        var at = line.Text.IndexOf('\uFFFD');
        Assert.Equal(2, line.Text.Count(c => c == '\uFFFD'));
        await Assert.ThrowsAsync<ContentChangeException>(() => doc.ChangeLineAsync(line, line.Text.Remove(at, 1), Choose));
        await doc.CloseAsync();
    }
}
