using System.IO.Compression;
using System.Xml.Linq;
using FastPdf.Engine;
using FastPdf.Engine.Word;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Turning PDF documents into Word documents.</summary>
public sealed class WordTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private sealed class Result(WordExportResult summary, byte[] file)
    {
        public WordExportResult Summary => summary;
        public XElement Body => Part("word/document.xml");
        public IEnumerable<XElement> Tables => Body.Descendants(W + "tbl");
        public string Text => TextOf(Body);

        public XElement Part(string name)
        {
            using var zip = new ZipArchive(new MemoryStream(file));
            using var stream = zip.GetEntry(name)!.Open();
            return XDocument.Load(stream).Root!;
        }

        public IEnumerable<string> Names()
        {
            using var zip = new ZipArchive(new MemoryStream(file));
            return [.. zip.Entries.Select(e => e.FullName)];
        }

        /// <summary>The paragraphs with a style, such as Heading1.</summary>
        public IEnumerable<string> Styled(string style) => Body.Descendants(W + "p")
            .Where(p => (string?)p.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val") == style).Select(TextOf);
    }

    private static string TextOf(XElement element) => string.Concat(element.Descendants(W + "t").Select(t => t.Value));
    private static string[][] Cells(XElement table) => [.. table.Elements(W + "tr").Select(r => r.Elements(W + "tc").Select(TextOf).ToArray())];

    private static async Task<Result> Convert(PdfDocument doc, params int[] pages)
    {
        var stream = new MemoryStream();
        var summary = await WordExport.SaveAsync(doc, pages.Length > 0 ? pages : [.. Enumerable.Range(0, doc.PageCount)], stream);
        return new Result(summary, stream.ToArray());
    }

    private static async Task<Result> Convert(string name, params int[] pages)
    {
        var doc = await PdfDocument.OpenAsync(Fixture(name));
        try { return await Convert(doc, pages); }
        finally { await doc.CloseAsync(); }
    }

    private static Task WithMappedText(string map, string content, Func<PdfDocument, Task> check)
    {
        static byte[] Bytes(string s) => System.Text.Encoding.Latin1.GetBytes(s);
        var pdf = MadeFile.Pdf(new()
        {
            [1] = Bytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Bytes("<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            [3] = Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F 4 0 R >> >> /Contents 5 0 R >>"),
            [4] = Bytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding /ToUnicode 6 0 R >>"),
            [5] = MadeFile.Stream("", Bytes(content)),
            [6] = MadeFile.Stream("", Bytes("/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /A def /CMapType 2 def " +
                $"1 begincodespacerange <00> <FF> endcodespacerange {map} endcmap end end")),
        });
        return WithPdf(pdf, check);
    }

    private static async Task WithPdf(byte[] pdf, Func<PdfDocument, Task> check)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pdf");
        try
        {
            await File.WriteAllBytesAsync(path, pdf, TestContext.Current.CancellationToken);
            var doc = await PdfDocument.OpenAsync(path);
            try { await check(doc); }
            finally { await doc.CloseAsync(); }
            Assert.Equal(pdf, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("\uFA6C", "\U000242EE")]
    [InlineData("\uFACF", "\U0002284A")]
    [InlineData("\uFAD0", "\U00022844")]
    [InlineData("\uFAD1", "\U000233D5")]
    [InlineData("\uFAD5", "\U00025249")]
    [InlineData("\uFAD6", "\U00025CD0")]
    [InlineData("\uFAD7", "\U00027ED3")]
    public Task Word_and_editable_text_keep_the_original_ideographs(string compatibility, string supplementary)
    {
        static string Hex(string s) => System.Convert.ToHexString(System.Text.Encoding.BigEndianUnicode.GetBytes(s));
        return WithMappedText($"2 beginbfchar <41> <{Hex(compatibility)}> <42> <{Hex(supplementary)}> endbfchar",
            "BT /F 20 Tf 96 500 Td (xABy) Tj ET", async doc =>
            {
                var expected = $"x{compatibility}{supplementary}y";
                var line = Assert.Single((await doc.GetContentAsync(0)).Lines);
                Assert.Equal(expected, line.Text);
                Assert.Equal([(0, 0), (0, 1), (0, 2), (0, 2), (0, 3)], line.Map);
                var glyphs = (await doc.ReadLayoutAsync(0)).Glyphs;
                Assert.Equal(["x", compatibility, supplementary, "y"], glyphs.Select(g => g.Text));
                var g = glyphs[2];
                Assert.True(g.X > glyphs[1].X && g.Right > g.X && g.X < glyphs[3].X);
                var point = ((g.X + glyphs[3].X) / 2, g.Baseline - 6);
                var selected = await doc.SelectTextAsync(0, point, point);
                Assert.NotNull(selected);
                Assert.Equal(supplementary, await doc.GetTextAsync(selected));
                var word = await Convert(doc);
                Assert.Empty(word.Summary.PicturePages);
                Assert.Empty(word.Summary.DamagedPages);
                Assert.Equal(expected, word.Text);
            });
    }

    [Fact]
    public Task Ideographs_near_the_page_edges_are_not_ornaments() =>
        WithMappedText("1 beginbfchar <41> <D840DC0B> endbfchar",
            "BT /F 16 Tf 96 740 Td (AAAA) Tj 0 -700 Td (AAAA) Tj ET", async doc =>
            {
                var word = await Convert(doc);
                Assert.Equal(string.Concat(Enumerable.Repeat("\U0002000B", 8)), word.Text);
            });

    [Fact]
    public Task Old_read_layers_can_put_the_two_halves_of_one_ideograph_in_separate_boxes()
    {
        // FastPdf has placed each UTF-16 unit of a scanned line with its own text matrix.
        const string original = "採購臺灣設備𠮷";
        var line = new ReadLine(100, 200, original.Length * 20, 20, 0,
            [.. original.Select((c, i) => new ReadCharacter(c.ToString(), i * 20, (i + 1) * 20))], 1);
        return WithPdf(TextLayer.Write([(new PageSize(612, 792), [line])]), async doc =>
        {
            var hit = Assert.Single((await doc.SearchPageAsync(0, "𠮷")).Hits);
            Assert.Equal("𠮷", hit.Snippet.Substring(hit.MatchStart, hit.MatchLength));
            Assert.InRange(hit.Rects.Min(r => r.X), 218, 222);
            Assert.InRange(hit.Rects.Max(r => r.X + r.Width), 258, 262);
            Assert.Equal(original, await doc.GetTextAsync((await doc.SelectPageAsync(0))!));
            Assert.Equal(original, string.Concat((await doc.ReadLayoutAsync(0)).Glyphs.Select(g => g.Text)));
            Assert.Equal(original, (await Convert(doc)).Text);
        });
    }

    [Fact]
    public Task The_length_of_an_ornament_counts_whole_characters() =>
        WithMappedText("1 beginbfchar <41> <D83DDD39> endbfchar",
            "BT /F 16 Tf 96 740 Td (AAAA) Tj 0 -700 Td (AAAAAAAA) Tj ET", async doc =>
                Assert.Equal(string.Concat(Enumerable.Repeat("\U0001F539", 4)), (await Convert(doc)).Text));

    [Fact]
    public Task Two_units_can_share_one_character_but_not_across_text_objects() =>
        WithMappedText("2 beginbfchar <41> <D840> <42> <DC0B> endbfchar",
            "BT /F 16 Tf 96 500 Td (AB) Tj 0 -40 Td (pA) Tj 0 -40 Td (Bq) Tj ET", async doc =>
            {
                var glyphs = (await doc.ReadLayoutAsync(0)).Glyphs;
                Assert.Equal(["\U0002000B", "p", "\uFFFD", "\uFFFD", "q"], glyphs.Select(g => g.Text));
                Assert.True(glyphs[0].Right - glyphs[0].X > 16);
                foreach (var x in new[] { glyphs[0].X + 5, glyphs[0].Right - 5 })
                {
                    var point = (x, glyphs[0].Baseline - 5);
                    var selection = await doc.SelectTextAsync(0, point, point);
                    Assert.NotNull(selection);
                    Assert.Equal("\U0002000B", await doc.GetTextAsync(selection));
                }
                Assert.Equal(["\U0002000B", "p\uFFFD", "\uFFFDq"], (await doc.GetContentAsync(0)).Lines.Select(l => l.Text));
                Assert.Equal("\U0002000Bp\uFFFD\uFFFDq", (await Convert(doc)).Text);
            });

    [Fact]
    public Task Adjacent_text_objects_cannot_complete_each_others_broken_character() =>
        WithMappedText("2 beginbfchar <41> <D840> <42> <DC0B> endbfchar",
            "BT /F 16 Tf 96 500 Td (pA) Tj (Bq) Tj ET", async doc =>
            {
                const string expected = "p\uFFFD\uFFFDq";
                var line = Assert.Single((await doc.GetContentAsync(0)).Lines);
                Assert.Equal(2, line.Parts.Length);
                Assert.Equal(expected, line.Text);
                Assert.Equal(expected, (await Convert(doc)).Text);
                Assert.Empty((await doc.SearchPageAsync(0, "\U0002000B")).Hits);
                var words = await doc.ReadWordsAsync(0, TestContext.Current.CancellationToken);
                Assert.Equal(expected, string.Concat(words.Words.Select(w => w.Text)));
                Assert.Equal(expected, await doc.GetTextAsync((await doc.SelectPageAsync(0))!));
            });

    [Fact]
    public Task A_broken_unit_does_not_hide_or_complete_a_neighbouring_pair() =>
        WithMappedText("3 beginbfchar <41> <D840> <42> <DC0B> <43> <0002> endbfchar",
            "BT /F 16 Tf 96 500 Td (AABACBABA) Tj (B) Tj ET", async doc =>
            {
                const string pair = "\U0002000B";
                var copy = await doc.GetTextAsync((await doc.SelectPageAsync(0))!);
                Assert.Equal("\uFFFD" + pair + "\uFFFD\uFFFD" + pair + "\uFFFD\uFFFD", copy);
                Assert.Equal(2, (await doc.SearchPageAsync(0, pair)).Hits.Count);
            });

    [Fact]
    public Task A_drag_in_either_direction_includes_the_whole_first_and_last_character() =>
        WithMappedText("2 beginbfchar <41> <D840DC0B> <42> <D840DC0C> endbfchar",
            "BT /F 16 Tf 96 500 Td (AxB) Tj ET", async doc =>
            {
                const string first = "\U0002000B", last = "\U0002000C";
                var glyphs = (await doc.ReadLayoutAsync(0)).Glyphs;
                Assert.Equal([first, "x", last], glyphs.Select(g => g.Text));
                var a = (glyphs[0].X + 3, glyphs[0].Baseline - 5);
                var b = (glyphs[2].X + 3, glyphs[2].Baseline - 5);
                foreach (var (from, to) in new[] { (a, b), (b, a) })
                {
                    var selection = await doc.SelectTextAsync(0, from, to);
                    Assert.NotNull(selection);
                    Assert.Equal(first + "x" + last, await doc.GetTextAsync(selection));
                }
                var hit = Assert.Single((await doc.SearchPageAsync(0, last)).Hits);
                Assert.Equal(last, hit.Snippet.Substring(hit.MatchStart, hit.MatchLength));
                Assert.Contains(hit.Rects, r => r.X <= b.Item1 && r.X + r.Width >= b.Item1);
                var result = await doc.ReadWordsAsync(0, TestContext.Current.CancellationToken);
                Assert.Equal(first + "x" + last, string.Concat(result.Words.Select(w => w.Text)));
            });

    [Fact]
    public Task A_heading_can_consist_entirely_of_supplementary_characters() =>
        WithMappedText("1 beginbfchar <41> <D840DC0B> endbfchar",
            "BT /F 24 Tf 96 650 Td (AAAA) Tj /F 12 Tf 0 -60 Td (The body of the document) Tj ET", async doc =>
                Assert.Equal(string.Concat(Enumerable.Repeat("\U0002000B", 4)), Assert.Single((await Convert(doc)).Styled("Heading1"))));

    [Theory(Timeout = 60_000)]
    [InlineData("40000000000000000")]
    [InlineData("90000000")]
    public async Task Text_far_beside_the_page_does_not_keep_the_export_busy_for_ever(string far)
    {
        static byte[] Value(string text) => System.Text.Encoding.Latin1.GetBytes(text);
        var lines = string.Concat(Enumerable.Range(0, 24).Select(i => $"BT /F 10 Tf 1 0 0 1 {far} {700 - i * 14} Tm (Text that nobody sees, number {i}) Tj ET\n"));
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(path, MadeFile.Pdf(new SortedDictionary<int, byte[]>
        {
            [1] = Value("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Value("<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            [3] = Value("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Resources << /Font << /F 4 0 R >> >> /Contents 5 0 R >>"),
            [4] = Value("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
            [5] = MadeFile.Stream("", Value(lines + "BT /F 10 Tf 20 20 Td (Here) Tj ET")),
        }), TestContext.Current.CancellationToken);
        var doc = await PdfDocument.OpenAsync(path);
        try { Assert.Contains("Here", (await Task.Run(() => Convert(doc), TestContext.Current.CancellationToken)).Text); }
        finally
        {
            await doc.CloseAsync();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Report_keeps_headings_lists_and_text()
    {
        var word = await Convert("report.pdf");
        Assert.Equal(4, word.Summary.Pages);
        Assert.Empty(word.Summary.PicturePages);
        Assert.Empty(word.Summary.DamagedPages);
        Assert.Contains("系統汰換計畫書", word.Styled("Heading1"));
        foreach (var heading in new[] { "一、計畫緣起", "二、實施方式", "三、預期效益" }) Assert.Contains(heading, word.Styled("Heading2").Concat(word.Styled("Heading3")));
        // Lines are joined to paragraphs, so a sentence is found in one piece.
        Assert.Contains(word.Body.Descendants(W + "p"), p => TextOf(p).StartsWith("為提升作業效率並降低人工錯誤", StringComparison.Ordinal) && TextOf(p).EndsWith("並保留舊系統三個月以備查詢。", StringComparison.Ordinal));
        Assert.Contains(word.Body.Descendants(W + "p"), p => p.Descendants(W + "numPr").Any() && TextOf(p) == "辦理教育訓練。");
        Assert.Contains(word.Body.Descendants(W + "r"), r => r.Descendants(W + "b").Any() && TextOf(r).Contains("重點工作須於期限內完成"));
        Assert.Contains("word/media/image1.png", word.Names());
    }

    [Fact]
    public async Task Repeated_lines_become_headers_and_footers_with_the_page_number()
    {
        var word = await Convert("report.pdf");
        Assert.Equal("系統汰換計畫書", TextOf(word.Part("word/header1.xml")));
        Assert.Contains("PAGE", string.Concat(word.Part("word/footer1.xml").DescendantsAndSelf().Select(e => e.Name == W + "instrText" ? e.Value : (string?)e.Attribute(W + "instr") ?? "")));
        Assert.DoesNotContain("第2頁", word.Text.Replace(" ", ""));
    }

    [Theory]
    [InlineData(1, 5, true)]
    [InlineData(3, 7, true)]
    [InlineData(3, 5, false)]
    public async Task Text_touching_a_table_stays_in_the_document_once(int titleInset, int noteOffset, bool grid)
    {
        // The title's baseline overlaps the top of the table. The note's ascenders overlap the bottom.
        var content = $"""
            1 w 72 500 320 100 re S
            {(grid ? "72 550 m 392 550 l S 232 500 m 232 600 l S" : "")}
            BT /F 12 Tf 96 {600 - titleInset} Td (Title) Tj ET
            BT /F 12 Tf 96 575 Td (Item) Tj ET
            BT /F 12 Tf 96 {500 - noteOffset} Td (Note) Tj ET
            """;
        static byte[] Bytes(string s) => System.Text.Encoding.Latin1.GetBytes(s);
        var pdf = MadeFile.Pdf(new()
        {
            [1] = Bytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Bytes("<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            [3] = Bytes("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F 4 0 R >> >> /Contents 5 0 R >>"),
            [4] = Bytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
            [5] = MadeFile.Stream("", Bytes(content)),
        });
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pdf");
        try
        {
            await File.WriteAllBytesAsync(path, pdf, TestContext.Current.CancellationToken);
            var doc = await PdfDocument.OpenAsync(path);
            Result word;
            try { word = await Convert(doc); }
            finally { await doc.CloseAsync(); }

            Assert.Equal(pdf, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            Assert.Empty(word.Summary.PicturePages);
            Assert.Empty(word.Summary.DamagedPages);
            Assert.Equal("TitleItemNote", word.Text);
            var paragraphs = word.Body.Element(W + "body")!.Elements(W + "p").Select(TextOf);
            Assert.Equal(["Title", "Note"], paragraphs.Where(s => s.Length > 0));
            var cells = Cells(Assert.Single(word.Tables));
            Assert.Equal(grid ? 2 : 1, cells.Length);
            Assert.Equal("Item", cells[0][0]);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(103.5, -1)]
    [InlineData(103.75, 0)]
    [InlineData(133.5, 0)]
    [InlineData(133.75, 1)]
    [InlineData(163.5, 1)]
    [InlineData(163.75, -1)]
    public void A_word_at_a_horizontal_rule_belongs_to_exactly_one_place(double baseline, int row)
    {
        var text = new List<Segment> { Label("X", 60, baseline), Label("A", 60, 117) };
        var table = TableFinder.FromRules([
            new(50, 100, 150, 100, 1, default), new(50, 130, 150, 130, 1, default),
            new(50, 160, 150, 160, 1, default), new(50, 100, 50, 160, 1, default),
            new(150, 100, 150, 160, 1, default),
        ], text, []);
        Assert.NotNull(table);
        Assert.Equal(2, table.Rows.Count);
        Assert.Equal(row < 0 ? "X" : "", string.Concat(text.Select(s => s.Text)));
        for (var i = 0; i < table.Rows.Count; i++)
        {
            var cell = Assert.Single(table.Rows[i].Cells);
            Assert.Equal(i == row ? 1 : 0, cell.Text.Sum(p => p.Text.Count(c => c == 'X')));
        }
    }

    private static List<Rule> Box() =>
    [
        new(50, 100, 150, 100, 1, default), new(50, 190, 150, 190, 1, default),
        new(50, 100, 50, 190, 1, default), new(150, 100, 150, 190, 1, default),
    ];

    private static Segment Label(string text, double x, double baseline) =>
        new([new Glyph(text, x, x + 10, baseline, new TextLook("Helvetica", 10, false, false, default))]);

    [Theory]
    [InlineData(20, 104, 104)]
    [InlineData(20, 102, 105)]
    [InlineData(160, 195, 193)]
    public void A_box_beside_its_label_is_a_field_not_a_table(double x, double label, double value)
    {
        var text = new List<Segment> { Label("L", x, label), Label("A", 60, value) };
        Assert.Null(TableFinder.FromRules(Box(), text, []));
        Assert.Equal(["L", "A"], text.Select(s => s.Text));
    }

    [Fact]
    public void An_empty_box_does_not_take_text_from_above_or_below()
    {
        var text = new List<Segment> { Label("T", 70, 101), Label("N", 70, 195) };
        Assert.Null(TableFinder.FromRules(Box(), text, []));
        Assert.Equal(["T", "N"], text.Select(s => s.Text));
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    public void Only_text_inside_a_box_can_establish_a_missing_column(int lines, int columns)
    {
        // Neither the title nor the note counts toward the three lines needed to infer columns.
        var text = new List<Segment>
        {
            Label("T", 60, 102), Label("U", 130, 102), Label("N", 60, 195), Label("O", 130, 195),
        };
        for (var i = 0; i < lines; i++)
        {
            text.Add(Label("L", 60, 120 + 20 * i));
            text.Add(Label("R", 130, 120 + 20 * i));
        }
        var table = TableFinder.FromRules(Box(), text, []);
        Assert.NotNull(table);
        Assert.Equal(columns, table.Widths.Length);
        Assert.Equal(["T", "U", "N", "O"], text.Select(s => s.Text));
        var exported = string.Concat(table.Rows.SelectMany(r => r.Cells).SelectMany(c => c.Text).Select(p => p.Text));
        Assert.Equal(lines, exported.Count(c => c == 'L'));
        Assert.Equal(lines, exported.Count(c => c == 'R'));
    }

    [Fact]
    public void A_word_at_a_partial_row_divider_stays_in_the_merged_cell_once()
    {
        var rules = Box();
        rules.Add(new(100, 100, 100, 190, 1, default));
        rules.Add(new(100, 145, 150, 145, 1, default));
        var text = new List<Segment> { Label("X", 60, 148.5), Label("A", 130, 120), Label("B", 130, 170) };
        var table = TableFinder.FromRules(rules, text, []);
        Assert.NotNull(table);
        Assert.Empty(text);
        Assert.Equal(2, table.Rows.Count);
        Assert.True(table.Rows[0].Cells[0].StartsMerge);
        Assert.True(table.Rows[1].Cells[0].ContinuesAbove);
        Assert.Empty(table.Rows[1].Cells[0].Text);
        Assert.Equal(["X", "A", "B"], table.Rows.SelectMany(r => r.Cells).SelectMany(c => c.Text).Select(p => p.Text));
    }

    [Theory]
    [InlineData(121.5, 0)]
    [InlineData(121.75, 1)]
    public void Text_on_a_row_boundary_can_span_inferred_columns(double baseline, int row)
    {
        var rules = Box();
        foreach (var y in new[] { 118, 136, 154, 172 }) rules.Add(new(50, y, 150, y, 1, default));
        var text = new List<Segment> { Label("X", 95, baseline) };
        // The last three rows establish a divider at x = 100. X straddles it.
        foreach (var y in new[] { 148, 166, 184 })
        {
            text.Add(Label("L", 55, y));
            text.Add(Label("R", 135, y));
        }
        var table = TableFinder.FromRules(rules, text, []);
        Assert.NotNull(table);
        Assert.Empty(text);
        Assert.Equal(2, table.Widths.Length);
        var span = Assert.Single(table.Rows[row].Cells);
        Assert.Equal(2, span.Span);
        Assert.Equal("X", Assert.Single(span.Text).Text);
        Assert.Equal(["X", "L", "R", "L", "R", "L", "R"],
            table.Rows.SelectMany(r => r.Cells).SelectMany(c => c.Text).Select(p => p.Text));
    }

    [Fact]
    public void Text_touching_the_frame_does_not_change_inferred_numeric_rows()
    {
        var text = new List<Segment> { Label("T", 55, 103.5), Label("N", 55, 193.75) };
        var digits = "123456789";
        var i = 0;
        foreach (var y in new[] { 103.75, 148.5, 193.5 })
            foreach (var x in new[] { 55, 95, 135 }) text.Add(Label(digits[i++].ToString(), x, y));
        var table = TableFinder.FromRules(Box(), text, []);
        Assert.NotNull(table);
        Assert.Equal(["T", "N"], text.Select(s => s.Text));
        Assert.Equal(3, table.Widths.Length);
        Assert.Equal(["123", "456", "789"], table.Rows.Select(r =>
            string.Concat(r.Cells.SelectMany(c => c.Text).Select(p => p.Text))));
    }

    [Fact]
    public async Task Table_with_lines_keeps_its_merged_cells()
    {
        var word = await Convert("report.pdf");
        var table = Assert.Single(word.Tables);
        var cells = Cells(table);
        Assert.Equal(["階段", "工作內容", "負責單位", "完成日"], cells[0]);
        Assert.Equal(["準備", "需求訪談與流程盤點，並彙整各單位意見", "資訊部", "1/31"], cells[1]);
        Assert.Equal(["", "採購與合約", "總務部", "2/28"], cells[2]);
        Assert.Equal(["合計經費", "1,234,500 元"], cells[4]);
        Assert.Equal(2, table.Descendants(W + "vMerge").Count());
        Assert.Equal("3", (string?)Assert.Single(table.Descendants(W + "gridSpan")).Attribute(W + "val"));
    }

    [Fact]
    public async Task Table_without_upright_lines_is_found_from_its_text()
    {
        var cells = Cells(Assert.Single((await Convert("finance.pdf")).Tables));
        Assert.Equal(8, cells.Length);
        Assert.All(cells, row => Assert.Equal(4, row.Length));
        Assert.Equal(["應收帳款淨額", "456,789", "512,300", "(55,511)"], cells[2]);
        Assert.Equal(["負債總計", "510,456", "548,020", "(37,564)"], cells[7]);
    }

    [Fact]
    public async Task Two_columns_are_read_one_after_the_other()
    {
        var word = await Convert("paper.pdf");
        Assert.Contains(word.Body.Descendants(W + "cols"), c => (string?)c.Attribute(W + "num") == "2");
        Assert.Empty(word.Tables);
        Assert.Equal(["1 Section title", "2 Section title", "3 Section title", "4 Section title", "5 Section title"], word.Styled("Heading2").Select(t => t.Trim()));
        // The first section goes on in the second column.
        Assert.Contains("complete audit trail for every change that a user makes. The new platform reduces", word.Text);
    }

    [Fact]
    public async Task Charts_and_patterns_become_pictures()
    {
        var chart = await Convert("chart.pdf", 0);
        Assert.InRange(chart.Summary.Pictures, 1, 3);
        Assert.Contains("一月", chart.Text);
        // The titles are in the pictures and must not be there twice.
        Assert.DoesNotContain("每月收支", chart.Text);
        // The gradual colours and the dots are one picture or two, and the photo is another.
        Assert.InRange((await Convert("shapes.pdf")).Summary.Pictures, 2, 3);
    }

    [Fact]
    public async Task Filled_in_forms_and_added_text_are_kept_but_notes_are_not()
    {
        var doc = await PdfDocument.OpenAsync(Fixture("form.pdf"));
        var name = (await doc.GetFieldsAsync(0)).First(f => f.Name == "name");
        await doc.SetFieldTextAsync(name, "王小明 Ming");
        await doc.AddNoteAsync(0, (300, 500), "只給自己看的註解", new PdfColor(255, 230, 60), "test");
        var before = (await doc.GetFieldsAsync(0)).Count;
        var word = await Convert(doc, 0);
        Assert.Contains("王小明 Ming", word.Text);
        Assert.Contains("Taipei", word.Text);
        Assert.DoesNotContain("只給自己看", word.Text);
        // The open document still has its fields.
        Assert.Equal(before, (await doc.GetFieldsAsync(0)).Count);
        Assert.Single(await doc.ListAnnotationsAsync(0));
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_damaged_page_is_reported_and_the_others_are_converted()
    {
        const string content = "BT /F1 12 Tf 72 700 Td (This page is fine) Tj ET";
        var path = Path.GetTempFileName();
        // The second page is a number instead of a page.
        await File.WriteAllTextAsync(path, $"""
            %PDF-1.4
            1 0 obj <</Type/Catalog/Pages 2 0 R>> endobj
            2 0 obj <</Type/Pages/Count 2/Kids[3 0 R 4 0 R]/MediaBox[0 0 595 842]>> endobj
            3 0 obj <</Type/Page/Parent 2 0 R/Contents 5 0 R/Resources<</Font<</F1 6 0 R>>>>>> endobj
            4 0 obj 12 endobj
            5 0 obj <</Length {content.Length}>> stream
            {content}
            endstream endobj
            6 0 obj <</Type/Font/Subtype/Type1/BaseFont/Helvetica>> endobj
            trailer <</Root 1 0 R/Size 7>>
            %%EOF
            """);
        var doc = await PdfDocument.OpenAsync(path);
        try
        {
            var word = await Convert(doc, 0, 1);
            Assert.Equal([1], word.Summary.DamagedPages);
            Assert.Contains("This page is fine", word.Text);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Convert(doc, 1));
        }
        finally
        {
            await doc.CloseAsync();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Only_the_chosen_pages_are_converted()
    {
        var word = await Convert("report.pdf", 1);
        Assert.Equal(1, word.Summary.Pages);
        Assert.Contains("二、實施方式", word.Text);
        Assert.DoesNotContain("一、計畫緣起", word.Text);
    }

    [Fact]
    public async Task Documents_that_forbid_copying_are_refused()
    {
        var doc = await PdfDocument.OpenAsync(Fixture("locked.pdf"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Convert(doc));
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Conversion_can_be_stopped()
    {
        var doc = await PdfDocument.OpenAsync(Fixture("big.pdf"));
        using var stop = new CancellationTokenSource();
        var stream = new MemoryStream();
        var progress = new Stopper(stop);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WordExport.SaveAsync(doc, [.. Enumerable.Range(0, doc.PageCount)], stream, progress, stop.Token));
        Assert.Equal(0, stream.Length);
        Assert.Equal(3, progress.Last);
        await doc.CloseAsync();
    }

    private sealed class Stopper(CancellationTokenSource stop) : IProgress<int>
    {
        public int Last { get; private set; }

        public void Report(int value)
        {
            Last = value;
            if (value == 3) stop.Cancel();
        }
    }
}
