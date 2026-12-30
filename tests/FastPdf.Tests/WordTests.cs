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
    public Task A_private_use_character_is_text_even_where_a_page_field_could_be_written() =>
        WithMappedText("1 beginbfchar <41> <E000> endbfchar",
            "BT /F 16 Tf 96 500 Td (xAy) Tj ET", async doc =>
            {
                var word = await Convert(doc);
                Assert.Equal("x\uE000y", word.Text);
                Assert.Empty(word.Body.Descendants(W + "instrText"));
            });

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
            Assert.DoesNotContain((await doc.GetContentAsync(0)).Lines, item => item.Text.Contains('\uFFFD'));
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

    private static async Task<XElement> TableAcrossPages(params (string Left, string Right, string Font)[][] pages) =>
        Assert.Single(await TablesAt(500, pages));

    private static Task<List<XElement>> TablesAt(int bottom, params (string Left, string Right, string Font)[][] pages) =>
        TablesAt([.. Enumerable.Repeat(bottom, pages.Length)], pages);

    private static async Task<List<XElement>> TablesAt(int[] bottoms, params (string Left, string Right, string Font)[][] pages)
    {
        static byte[] Bytes(string s) => System.Text.Encoding.Latin1.GetBytes(s);
        var kids = string.Join(' ', pages.Select((_, i) => $"{7 + 2 * i} 0 R"));
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Bytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Bytes($"<< /Type /Pages /Count {pages.Length} /Kids [{kids}] >>"),
            [3] = Bytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
            [4] = Bytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>"),
            [5] = Bytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding /ToUnicode 6 0 R >>"),
            // In font C the two codes A and B stand for 甲 and 乙.
            [6] = MadeFile.Stream("", Bytes("begincmap 1 begincodespacerange <00> <FF> endcodespacerange 2 beginbfchar <41> <7532> <42> <4E59> endbfchar endcmap")),
        };
        for (var i = 0; i < pages.Length; i++)
        {
            var page = 7 + 2 * i;
            var rows = pages[i];
            var bottom = bottoms[i];
            var top = bottom + 50 * rows.Length;
            var divider = rows[0].Font == "M" ? top - 50 : top;
            var content = $"1 w 72 {bottom} 320 {top - bottom} re S 232 {bottom} m 232 {divider} l S\n";
            for (var r = 0; r < rows.Length; r++)
            {
                var y = top - 50 * r;
                var (left, right, font) = rows[r];
                if (r > 0) content += $"72 {y} m 392 {y} l S\n";
                // G represents a larger grouping title above the column labels.
                var size = font == "G" ? 15 : 12;
                if (font is "G" or "M") font = "B";
                content += $"BT /{font} {size} Tf 96 {y - 25} Td ({left}) Tj ET\nBT /{font} {size} Tf 256 {y - 25} Td ({right}) Tj ET\n";
            }
            objects[page] = Bytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F 3 0 R /B 4 0 R /C 5 0 R >> >> /Contents {page + 1} 0 R >>");
            objects[page + 1] = MadeFile.Stream("", Bytes(content));
        }
        var source = new MemorySource();
        source.Write(MadeFile.Pdf(objects));
        var doc = await PdfDocument.OpenAsync(source);
        try
        {
            var word = await Convert(doc);
            Assert.Equal(pages.Length, word.Summary.Pages);
            Assert.Empty(word.Summary.DamagedPages);
            Assert.Empty(word.Summary.PicturePages);
            return word.Tables.ToList();
        }
        finally { await doc.CloseAsync(); }
    }

    [Theory]
    [InlineData(630)]
    [InlineData(30)]
    public async Task Repeated_grid_rows_at_the_page_edges_stay_in_the_table(int bottom)
    {
        var table = Assert.Single(await TablesAt(bottom,
            [("123", "456", "F"), ("789", "012", "F")],
            [("123", "456", "F"), ("790", "013", "F")]));
        Assert.Equal<string[][]>([["123", "456"], ["789", "012"], ["123", "456"], ["790", "013"]], Cells(table));
        Assert.Empty(table.Descendants(W + "tblHeader"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_framed_running_head_is_not_a_row_in_a_table(bool wholePage)
    {
        var bottom = wholePage ? 760 : 72;
        List<Rule> rules = [new(40, 22, 550, 22, 1, default), new(40, 72, 550, 72, 1, default),
            new(40, 22, 40, bottom, 1, default), new(550, 22, 550, bottom, 1, default)];
        if (wholePage) rules.Add(new(40, bottom, 550, bottom, 1, default));
        else rules.Add(new(300, 22, 300, 72, 1, default));
        var page = new PageLayout(new PageSize(612, 792), [], rules, [], [], [], 0);
        static List<Segment> Text(string page) => [Label("Title", 60, 50), Label(page, 340, 50), Label("Body", 60, 260)];
        List<Segment>[] text = [Text("Page 1"), Text("Page 2")];
        var parts = Repeating.Take([page, page], text);
        Assert.All(parts, p => Assert.Single(p.Header));
        Assert.All(text, t => Assert.Equal("Body", Assert.Single(t).Text));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_grid_without_outer_sides_still_has_rows(bool divider)
    {
        List<Rule> rules = [new(40, 36, 550, 36, 1, default), new(40, 85, 550, 85, 1, default),
            new(40, 134, 550, 134, 1, default)];
        if (divider) rules.Add(new(300, 36, 300, 134, 1, default));
        var page = new PageLayout(new PageSize(612, 792), [], rules, [], [], [], 0);
        static List<Segment> Text(string value) => [Label("Item", 60, 57), Label("12", 340, 57), Label(value, 60, 115)];
        List<Segment>[] text = [Text("Alpha"), Text("Beta")];
        var parts = Repeating.Take([page, page], text);
        Assert.All(parts, p => Assert.Empty(p.Header));
        Assert.All(text, t => Assert.Equal(3, t.Count));
    }

    [Theory]
    [InlineData("")]
    [InlineData("%")]
    [InlineData("#")]
    public async Task A_heading_can_have_a_blank_or_symbol_beside_a_label(string left)
    {
        var table = await TableAcrossPages(
            [(left, "Count", "B"), ("Alpha", "12", "F")],
            [(left, "Count", "B"), ("Beta", "34", "F")]);
        Assert.Equal<string[][]>([[left, "Count"], ["Alpha", "12"], ["Beta", "34"]], Cells(table));
        Assert.Single(table.Descendants(W + "tblHeader"));
    }

    [Fact]
    public async Task A_blank_row_does_not_connect_two_short_tables()
    {
        var tables = await TablesAt(500,
            [("", "", "B"), ("Alpha", "12", "F")],
            [("", "", "B"), ("Beta", "34", "F")]);
        Assert.Equal(2, tables.Count);
        Assert.All(tables, t => Assert.Empty(t.Descendants(W + "tblHeader")));
    }

    [Fact]
    public async Task A_change_of_heading_at_a_page_break_starts_a_new_table()
    {
        var tables = await TablesAt([30, 630],
            [("Item", "Count", "B"), ("Alpha", "12", "F")],
            [("Name", "Price", "B"), ("Alpha", "12", "F")]);
        Assert.Equal(2, tables.Count);
    }

    [Fact]
    public async Task A_matching_bold_record_is_not_a_second_heading()
    {
        var table = await TableAcrossPages(
            [("Item", "Status", "B"), ("Alpha", "Open", "B"), ("Delta", "Closed", "F")],
            [("Item", "Status", "B"), ("Alpha", "Open", "B"), ("Beta", "Closed", "F")]);
        Assert.Equal<string[][]>([["Item", "Status"], ["Alpha", "Open"], ["Delta", "Closed"], ["Alpha", "Open"], ["Beta", "Closed"]], Cells(table));
        Assert.Single(table.Descendants(W + "tblHeader"));
    }

    [Theory]
    [InlineData(40, true)]
    [InlineData(40, false)]
    [InlineData(72, true)]
    [InlineData(72, false)]
    public void A_separate_grid_near_the_page_frame_does_not_take_the_running_text(int left, bool top)
    {
        List<Rule> rules = [new(40, 22, 550, 22, 1, default), new(40, 72, 550, 72, 1, default),
            new(40, 22, 40, 770, 1, default), new(550, 22, 550, 770, 1, default), new(40, 770, 550, 770, 1, default)];
        var y = top ? 150 : 680;
        rules.AddRange([new(left, y, 550, y, 1, default), new(left, y + 20, 550, y + 20, 1, default),
            new(250, y, 250, y + 20, 1, default)]);
        var page = new PageLayout(new PageSize(612, 792), [], rules, [], [], [], 0);
        List<Segment> Text(string value) => [Label("Page", 90, top ? 50 : 755), Label(value, 90, y + 12)];
        List<Segment>[] text = [Text("Alpha"), Text("Beta")];
        var parts = Repeating.Take([page, page], text);
        Assert.All(parts, p => Assert.Single(top ? p.Header : p.Footer));
        Assert.Equal(["Alpha", "Beta"], text.Select(t => Assert.Single(t).Text));
    }

    [Fact]
    public void The_first_row_can_have_no_top_border()
    {
        List<Rule> rules = [new(40, 85, 550, 85, 1, default), new(40, 134, 550, 134, 1, default),
            new(40, 36, 40, 134, 1, default), new(300, 36, 300, 134, 1, default), new(550, 36, 550, 134, 1, default)];
        var page = new PageLayout(new PageSize(612, 792), [], rules, [], [], [], 0);
        static List<Segment> Text(string value) => [Label("Item", 60, 57), Label("12", 340, 57), Label(value, 60, 115)];
        List<Segment>[] text = [Text("Alpha"), Text("Beta")];
        Assert.All(Repeating.Take([page, page], text), p => Assert.Empty(p.Header));
        Assert.All(text, t => Assert.Equal(3, t.Count));
    }

    [Fact]
    public async Task A_bold_group_label_can_start_the_continuation()
    {
        var table = Assert.Single(await TablesAt([30, 630],
            [("Item", "Count", "B"), ("Alpha", "12", "F")],
            [("Region B", "", "B"), ("Beta", "34", "F")]));
        Assert.Equal<string[][]>([["Item", "Count"], ["Alpha", "12"], ["Region B", ""], ["Beta", "34"]], Cells(table));
    }

    [Fact]
    public async Task A_larger_title_does_not_make_a_matching_bold_record_a_heading()
    {
        var table = await TableAcrossPages(
            [("Item", "Status", "G"), ("Alpha", "Open", "B"), ("Delta", "Closed", "F")],
            [("Item", "Status", "G"), ("Alpha", "Open", "B"), ("Beta", "Closed", "F")]);
        Assert.Single(table.Descendants(W + "tblHeader"));
        Assert.Equal(2, Cells(table).Count(row => row.SequenceEqual(["Alpha", "Open"])));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true, "第 {0} 頁，共 10 頁")]
    [InlineData(false, true, "第{0}頁/共10頁")]
    [InlineData(true, true, "Page {0}/10")]
    [InlineData(false, true, "Page: {0}")]
    [InlineData(true, true, "頁次 {0}/10")]
    [InlineData(false, true, "Page {0}", true)]
    [InlineData(true, true, "第{0}頁共10頁")]
    [InlineData(false, true, "（第{0}頁）")]
    [InlineData(false, true, "第{0}頁", false, false, true)]
    [InlineData(true, true, "Page {0}", false, true)]
    [InlineData(false, true, "Page {0}", false, true)]
    public void A_compact_numbered_header_or_footer_is_not_a_table_of_values(bool top, bool numbered, string format = "Page {0}",
        bool frame = false, bool close = false, bool fullWidth = false)
    {
        var y = top ? 20 : 700;
        List<Rule> rules = [new(40, y, 550, y, 1, default), new(40, y + 30, 550, y + 30, 1, default),
            new(40, y + 60, 550, y + 60, 1, default), new(40, y, 40, y + 60, 1, default),
            new(200, y, 200, y + 60, 1, default), new(360, y, 360, y + 60, 1, default), new(550, y, 550, y + 60, 1, default)];
        if (frame) rules.AddRange([new(20, 10, 20, 782, 1, default), new(590, 10, 590, 782, 1, default)]);
        var page = new PageLayout(new PageSize(612, 792), [], rules, [], [], [], 0);
        List<Segment> Text(int n) => [Label("Title", 60, y + 18), Label("Edition", 220, y + 18), Label("Note", 380, y + 18),
            Label("Book", 60, y + 48), Label("Part", 220, y + 48),
            Label(string.Format(System.Globalization.CultureInfo.InvariantCulture, numbered ? format : "Total {0}",
                fullWidth ? ((char)('０' + n)).ToString() : n.ToString(System.Globalization.CultureInfo.InvariantCulture)), 380, y + 48),
            Label(n == 1 ? "Body" : "More", 60, close ? top ? 95 : 692 : 350)];
        List<Segment>[] text = [Text(1), Text(2)];
        var parts = Repeating.Take([page, page], text);
        Assert.All(parts, p => Assert.Equal(numbered ? 2 : 0, (top ? p.Header : p.Footer).Count));
        Assert.All(text, t => Assert.Equal(numbered ? 1 : 7, t.Count));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.01)]
    [InlineData(1)]
    public void A_grid_drawn_cell_by_cell_can_have_rows_of_different_heights(double shift)
    {
        List<Rule> rules = [];
        foreach (var left in new[] { 40, 260 })
            foreach (var (y, height) in new[] { (70, 20), (90, 50) })
            {
                var x = y == 70 ? left : left + shift;
                rules.AddRange([new(x, y, x + 220, y, 1, default), new(x, y + height, x + 220, y + height, 1, default),
                    new(x, y, x, y + height, 1, default), new(x + 220, y, x + 220, y + height, 1, default)]);
            }
        var page = new PageLayout(new PageSize(612, 792), [], rules, [], [], [], 0);
        static List<Segment> Text(string label) => [Label("Item", 60, 85), Label("12", 300, 85), Label(label, 60, 114)];
        List<Segment>[] text = [Text("Alpha"), Text("Beta")];
        Assert.All(Repeating.Take([page, page], text), p => Assert.Empty(p.Header));
        Assert.All(text, t => Assert.Equal(3, t.Count));
    }

    [Fact]
    public void Text_between_a_closed_frame_and_a_separate_table_is_body_text()
    {
        List<Rule> rules = [new(40, 22, 550, 22, 1, default), new(40, 72, 550, 72, 1, default),
            new(40, 22, 40, 72, 1, default), new(550, 22, 550, 72, 1, default), new(40, 150, 550, 150, 1, default)];
        var page = new PageLayout(new PageSize(612, 792), [], rules, [], [], [], 0);
        static List<Segment> Text(string value) => [Label("Title", 90, 50), Label(value, 90, 100)];
        List<Segment>[] text = [Text("Alpha"), Text("Beta")];
        Assert.All(Repeating.Take([page, page], text), p => Assert.Single(p.Header));
        Assert.Equal(["Alpha", "Beta"], text.Select(t => Assert.Single(t).Text));
    }

    [Fact]
    public async Task A_heading_can_be_followed_by_a_group_or_a_final_bold_total()
    {
        var table = await TableAcrossPages(
            [("Item", "Count", "B"), ("Region A", "", "B"), ("Alpha", "12", "F")],
            [("Item", "Count", "B"), ("Region B", "", "B"), ("Beta", "34", "F")]);
        Assert.Single(table.Descendants(W + "tblHeader"));
        Assert.Equal<string[][]>([["Item", "Count"], ["Region A", ""], ["Alpha", "12"], ["Region B", ""], ["Beta", "34"]], Cells(table));
        table = await TableAcrossPages(
            [("Item", "Count", "B"), ("Alpha", "12", "F")],
            [("Item", "Count", "B"), ("Total", "12", "B")]);
        Assert.Single(table.Descendants(W + "tblHeader"));
        Assert.Equal<string[][]>([["Item", "Count"], ["Alpha", "12"], ["Total", "12"]], Cells(table));
    }

    [Fact]
    public async Task Different_years_in_bold_titles_keep_tables_separate_without_dropping_them()
    {
        var tables = await TablesAt([30, 630],
            [("Year 2024", "Count", "B"), ("Alpha", "12", "F")],
            [("Year 2025", "Count", "B"), ("Beta", "34", "F")]);
        Assert.Equal(2, tables.Count);
        Assert.Equal(["Year 2024", "Year 2025"], tables.Select(t => Cells(t)[0][0]));
    }

    [Fact]
    public async Task A_subtotal_at_the_start_of_a_page_does_not_start_another_table()
    {
        var table = Assert.Single(await TablesAt([30, 630],
            [("Item", "Count", "B"), ("Alpha", "12", "F")],
            [("Subtotal", "12", "B"), ("Beta", "34", "F")]));
        Assert.Equal<string[][]>([["Item", "Count"], ["Alpha", "12"], ["Subtotal", "12"], ["Beta", "34"]], Cells(table));
    }

    [Theory]
    [InlineData(1, 260, 1)]
    [InlineData(1, 500, 1)]
    [InlineData(2, 260, 0)]
    [InlineData(2, 500, 0)]
    [InlineData(3, 0, 3)]
    [InlineData(4, 0, 1)]
    public void Running_text_stays_outside_the_body_table(int sample, int end, int expected)
    {
        // 1: a rule above a title, 2: a title spanning columns, 3: a second
        // copy of the page number outside the grid, 4: an unboxed wide counter.
        List<Rule> rules = [];
        void H(int y) => rules.Add(new(40, y, 550, y, 1, default));
        void V(int x, int a, int b) => rules.Add(new(x, a, x, b, 1, default));
        if (sample <= 2) { H(60); H(end); V(40, 60, end); V(550, 60, end); }
        if (sample == 1) { H(30); H(90); V(300, 60, end); }
        if (sample == 2) { H(80); H(130); V(300, 80, end); }
        if (sample == 3) { H(20); H(50); H(80); V(200, 20, 80); }
        List<Segment> Text(int n) => sample switch
        {
            1 => [Label("Head", 60, 50), Label(n == 1 ? "Alpha" : "Beta", 60, 79)],
            2 => [Label("Group", 60, 74), Label("Values", 60, 115)],
            3 => [Label(n == 1 ? "1" : "2", 60, 11), Label("Title", 60, 38), Label(n == 1 ? "Page 1" : "Page 2", 60, 68)],
            _ => [Label(n == 1 ? "第１頁" : "第２頁", 60, 55)]
        };
        var page = new PageLayout(new PageSize(612, 792), [], rules, [], [], [], 0);
        List<Segment>[] text = [Text(1), Text(2)];
        var parts = Repeating.Take([page, page], text);
        Assert.Equal(expected, parts[0].Header.Count);
        Assert.Equal(expected, parts[1].Header.Count);
    }

    [Fact]
    public void A_small_logo_and_vertical_text_survive_a_larger_background()
    {
        var sheet = new PageRect(0, 0, 612, 600);
        var logo = new PageRect(120, 680, 15, 14);
        var angle = new PageRect(440, 701, 11, 34);
        var outside = Enumerable.Range(0, 38).Select(i => Label("x", 60 + 11 * i, 640).Glyphs[0]).ToArray();
        var page = new PageLayout(new PageSize(612, 792), outside, [], [],
            [new LayoutImage(sheet, 0), new LayoutImage(logo, 1)], [new PageRect(121, 684, 8, 6)], 0) { Tilted = [angle] };
        var pictures = PageBuilder.Pictures(page);
        Assert.Contains(pictures, item => item.WithText && item.Area == sheet);
        Assert.Contains(pictures, item => !item.WithText && item.Area == logo);
        Assert.Contains(pictures, item => item.WithText && item.Area.Height < 40 && PageBuilder.Touch(item.Area, angle, 0));
    }

    [Theory]
    [InlineData("•", false)]
    [InlineData("□ 同意", false)]
    [InlineData("✓ 同意", false)]
    [InlineData("- 500", false)]
    [InlineData("• 付款", true)]
    [InlineData("●", true)]
    public void A_cell_or_standalone_mark_keeps_its_first_character(string text, bool inCell)
    {
        var segment = new Segment([.. text.Select((ch, i) => Label(ch.ToString(), 60 + 10 * i, 50).Glyphs[0])]);
        var paragraph = Assert.Single(Paragraphs.Build(Letters.Lines([segment]), 60, 300, inCell));
        Assert.False(paragraph.Bullet);
        Assert.Equal(text, paragraph.Text);
    }

    [Theory]
    [InlineData("第 1 / 4 頁", "第 2 / 4 頁")]
    [InlineData("第１／４頁", "第２／４頁")]
    [InlineData("１", "２")]
    [InlineData("１／４", "２／４")]
    [InlineData("頁碼：1", "頁碼：2")]
    public void An_identified_counter_can_use_wide_digits_or_a_total(string first, string second)
    {
        var page = new PageLayout(new PageSize(612, 792), [], [], [], [], [], 0);
        List<Segment>[] input = [[Label(first, 64, 65)], [Label(second, 64, 65)]];
        var edges = Repeating.Take([page, page], input);
        var heads = edges.Select(e => Paragraphs.Build(e.Header, 60, 540)).ToArray();
        Assert.Equal(1, Repeating.MarkNumbers([(0, heads[0]), (1, heads[1])]));
        Assert.All(heads, ps => Assert.Single(Assert.Single(ps).Runs, r => r.IsPageNumber));
        Assert.Equal(first, heads[0][0].Text);
        Assert.Equal(second, heads[1][0].Text);
    }

    [Fact]
    public Task A_zero_padded_reference_cannot_become_an_unpadded_field() =>
        WithMargins(["Page 01", "Page 02", "Page 03", "Page 04"], _ => "", word =>
        {
            Assert.Equal("Page01BodyPage02BodyPage03BodyPage04Body", word.Text.Replace(" ", ""));
            Assert.Empty(word.Part("word/header1.xml").Descendants(W + "instrText"));
        });

    [Fact]
    public void Different_full_width_amounts_in_the_margin_are_not_page_numbers()
    {
        var page = new PageLayout(new PageSize(612, 792), [], [], [], [], [], 0);
        List<Segment>[] text = [[Label("Total １０", 60, 65)], [Label("Total ９９", 60, 65)]];
        Assert.All(Repeating.Take([page, page], text), p => Assert.Empty(p.Header));
        Assert.Equal(["Total １０", "Total ９９"], text.Select(t => Assert.Single(t).Text));
    }

    [Theory]
    [InlineData(true, "第１頁 Total 10", "第２頁 Total 20", "第３頁 Total 30", "第４頁 Total 40")]
    [InlineData(false, "Total 10 Page 1", "Total 20 Page 2", "Total 30 Page 3", "Total 40 Page 4")]
    [InlineData(true, "Total 1", "Total 2", "Total 3", "Total 4")]
    [InlineData(false, "-1", "-2", "-3", "-4")]
    public void A_changing_amount_is_not_a_page_number(bool top, string a, string b, string c, string d)
    {
        var page = new PageLayout(new PageSize(612, 792), [], [], [], [], [], 0);
        string[] lines = [a, b, c, d];
        List<Segment>[] text = [.. lines.Select(s => new List<Segment> { Label(s, 60, top ? 65 : 740) })];
        Assert.All(Repeating.Take([page, page, page, page], text), p => Assert.Empty(top ? p.Header : p.Footer));
        Assert.Equal(lines, text.Select(t => Assert.Single(t).Text));
    }

    [Theory]
    [InlineData("10", "20", "30", "40")]
    [InlineData("10", "10", "10", "40")]
    [InlineData("10", "20", "10", "30", "10", "40")]
    public Task Word_keeps_the_amount_on_every_page(params string[] totals) =>
        WithMargins([.. totals.Select((total, i) => $"Page {i + 1} Total {total}")], _ => "", word =>
        {
            Assert.Equal(string.Concat(totals.Select((total, i) => $"Page{i + 1}Total{total}Body")), word.Text.Replace(" ", ""));
            for (var i = 1; i <= 3; i++) Assert.DoesNotContain("Total", TextOf(word.Part($"word/header{i}.xml")));
        });

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public Task Page_numbers_at_both_edges_must_use_the_same_sequence(int offset) =>
        WithMargins(["Page 1 Total 50", "Page 2 Total 50", "Page 3 Total 50", "Page 4 Total 50"], n => $"Page {n + offset}", word =>
        {
            Assert.Contains("PAGE", word.Part("word/footer1.xml").ToString());
            if (offset == 0)
            {
                Assert.Contains("PAGE", word.Part("word/header1.xml").ToString());
                Assert.Contains("Total50", TextOf(word.Part("word/header1.xml")).Replace(" ", ""));
                Assert.Equal("BodyBodyBodyBody", word.Text);
            }
            else Assert.Equal(string.Concat(Enumerable.Range(1, 4).Select(n => $"Page{n}Total50Body")), word.Text.Replace(" ", ""));
        });

    [Fact]
    public Task Different_odd_and_even_amounts_have_their_own_templates() =>
        WithMargins(["Total 10", "Total 20", "Total 10", "Total 20", "Total 10", "Total 20"], _ => "", word =>
        {
            Assert.Equal("Total10", TextOf(word.Part("word/header1.xml")).Replace(" ", ""));
            Assert.Equal("Total20", TextOf(word.Part("word/header2.xml")).Replace(" ", ""));
            Assert.Equal("BodyBodyBodyBodyBodyBody", word.Text);
        });

    private static Task WithMargins(string[] headers, Func<int, string> footer, Action<Result> check)
    {
        static byte[] Bytes(string s) => System.Text.Encoding.ASCII.GetBytes(s);
        var kids = string.Join(' ', headers.Select((_, i) => $"{4 + 2 * i} 0 R"));
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Bytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Bytes($"<< /Type /Pages /Count {headers.Length} /Kids [{kids}] >>"),
            [3] = Bytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>")
        };
        for (var i = 0; i < headers.Length; i++)
        {
            var n = 4 + 2 * i;
            objects[n] = Bytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F 3 0 R >> >> /Contents {n + 1} 0 R >>");
            objects[n + 1] = MadeFile.Stream("", Bytes($"BT /F 12 Tf 60 742 Td ({headers[i]}) Tj 0 -300 Td (Body) Tj 0 -400 Td ({footer(i + 1)}) Tj ET"));
        }
        return WithPdf(MadeFile.Pdf(objects), async doc => check(await Convert(doc)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Only_the_numbered_grid_and_its_running_text_are_taken(int placement)
    {
        var top = placement is not (2 or 3);
        var y = top ? 20 : 700;
        List<Rule> rules = [new(40, y, 550, y, 1, default), new(40, y + 30, 550, y + 30, 1, default),
            new(40, y + 60, 550, y + 60, 1, default), new(200, y, 200, y + 60, 1, default)];
        if (placement < 4)
        {
            int border = top ? 92 : 696;
            rules.AddRange([new(40, border, 550, border, 1, default),
                new(200, Math.Min(border, 400), 200, Math.Max(border, 400), 1, default)]);
        }
        var page = new PageLayout(new PageSize(612, 792), [], rules, [], [], [], 0);
        List<Segment> Text(int n) => [Label("Title", 60, y + 18), Label("Edition", 220, y + 18),
            Label("Note", 60, y + 48), Label("Page " + n, 220, y + 48),
            Label(placement < 4 ? "Row " + n : "Book", 70, placement switch { 0 => 112, 1 => 99, 2 => 670, 3 => 691, 4 => 12, _ => 96 }),
            Label("Body", 60, 350)];
        List<Segment>[] text = [Text(1), Text(2)];
        var parts = Repeating.Take([page, page], text);
        Assert.All(parts, p => Assert.Equal(placement < 4 ? 2 : 3, (top ? p.Header : p.Footer).Count));
        Assert.All(text, t => Assert.Equal(placement < 4 ? 2 : 1, t.Count));
        if (placement < 4) Assert.All(text, t => Assert.Contains(t, s => s.Text.StartsWith("Row ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_grid_can_continue_at_the_top_without_repeating_the_first_row()
    {
        var table = Assert.Single(await TablesAt([30, 630],
            [("Alpha", "12", "F"), ("Beta", "34", "F")],
            [("Delta", "56", "F"), ("Total", "102", "B")]));
        Assert.Equal<string[][]>([["Alpha", "12"], ["Beta", "34"], ["Delta", "56"], ["Total", "102"]], Cells(table));
    }

    [Fact]
    public async Task The_last_row_of_a_single_page_grid_is_not_a_footer()
    {
        var table = Assert.Single(await TablesAt(30,
            [("Alpha", "12", "F"), ("Beta", "34", "F"), ("Total", "46", "F")]));
        Assert.Equal<string[][]>([["Alpha", "12"], ["Beta", "34"], ["Total", "46"]], Cells(table));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(30)]
    public async Task Short_tables_with_different_headings_are_independent(int bottom)
    {
        var tables = await TablesAt(bottom,
            [("Item", "Count", "B"), ("Alpha", "12", "F")],
            [("Name", "Price", "B"), ("Alpha", "12", "F")]);
        Assert.Collection(tables,
            first => Assert.Equal<string[][]>([["Item", "Count"], ["Alpha", "12"]], Cells(first)),
            second => Assert.Equal<string[][]>([["Name", "Price"], ["Alpha", "12"]], Cells(second)));
    }

    [Theory]
    [InlineData("123", "456", "F", "123", "456")]
    [InlineData("123", "456", "B", "123", "456")]
    [InlineData("A123", "B456", "B", "A123", "B456")]
    [InlineData("A²", "B³", "B", "A²", "B³")]
    [InlineData("Alpha", "456", "B", "Alpha", "456")]
    [InlineData("Alpha", "Beta", "F", "Alpha", "Beta")]
    [InlineData("A", "B", "C", "甲", "乙")]
    public async Task Equal_first_rows_are_kept_as_data(string left, string right, string font, string first, string second)
    {
        var table = await TableAcrossPages(
            [(left, right, font), ("789", "012", "F")],
            [(left, right, font), ("790", "012", "F")]);
        Assert.Equal<string[][]>([[first, second], ["789", "012"], [first, second], ["790", "012"]], Cells(table));
        Assert.Empty(table.Descendants(W + "tblHeader"));
    }

    [Fact]
    public async Task A_table_continues_through_a_page_with_only_repeated_data()
    {
        var table = await TableAcrossPages(
            [("123", "456", "F"), ("789", "012", "F")],
            [("123", "456", "F"), ("789", "012", "F")],
            [("123", "456", "F"), ("790", "012", "F")]);
        Assert.Equal<string[][]>([["123", "456"], ["789", "012"], ["123", "456"], ["789", "012"], ["123", "456"], ["790", "012"]], Cells(table));
        Assert.Empty(table.Descendants(W + "tblHeader"));
    }

    [Fact]
    public async Task Only_the_distinct_bold_heading_is_repeated_by_Word()
    {
        var table = await TableAcrossPages(
            [("Item", "Count", "B"), ("Alpha", "12", "F"), ("Beta", "34", "F")],
            [("Item", "Count", "B"), ("Alpha", "12", "F"), ("Gamma", "56", "F")]);
        Assert.Equal<string[][]>([["Item", "Count"], ["Alpha", "12"], ["Beta", "34"], ["Alpha", "12"], ["Gamma", "56"]], Cells(table));
        Assert.Single(table.Descendants(W + "tblHeader"));
    }

    [Theory]
    [InlineData("B", "F", "F")]
    [InlineData("F", "B", "F")]
    [InlineData("B", "B", "B")]
    public async Task A_heading_must_stand_out_on_both_pages(string first, string next, string body)
    {
        var table = await TableAcrossPages(
            [("Alpha", "Beta", first), ("Delta", "Gamma", body)],
            [("Alpha", "Beta", next), ("Gamma", "Delta", body)]);
        Assert.Equal<string[][]>([["Alpha", "Beta"], ["Delta", "Gamma"], ["Alpha", "Beta"], ["Gamma", "Delta"]], Cells(table));
        Assert.Empty(table.Descendants(W + "tblHeader"));
    }

    [Fact]
    public async Task Rows_of_the_same_weight_and_size_need_more_evidence_to_be_a_grouped_heading()
    {
        (string, string, string)[] rows = [("Group", "Totals", "B"), ("Item", "Count", "B"), ("Alpha", "12", "F")];
        var table = await TableAcrossPages(rows, rows, rows);
        Assert.Single(table.Descendants(W + "tblHeader"));
        Assert.Equal<string[][]>([["Group", "Totals"], ["Item", "Count"], ["Alpha", "12"],
            ["Item", "Count"], ["Alpha", "12"], ["Item", "Count"], ["Alpha", "12"]], Cells(table));
    }

    [Fact]
    public async Task A_two_row_heading_keeps_identical_rows_of_data_on_three_pages()
    {
        (string, string, string)[] rows = [("Group Totals", "", "M"), ("Item", "Count", "B"), ("Alpha", "12", "F")];
        var table = await TableAcrossPages(rows, rows, rows);
        Assert.Equal<string[][]>([["Group Totals"], ["Item", "Count"], ["Alpha", "12"], ["Alpha", "12"], ["Alpha", "12"]], Cells(table));
        Assert.Equal([true, true, false, false, false], table.Elements(W + "tr").Select(r => r.Descendants(W + "tblHeader").Any()));
    }

    [Fact]
    public async Task A_confirmed_heading_above_a_bold_total_is_not_added_to_the_data()
    {
        var table = await TableAcrossPages(
            [("Item", "Count", "B"), ("Alpha", "12", "F")],
            [("Item", "Count", "B"), ("Beta", "34", "F")],
            [("Item", "Count", "B"), ("Total", "46", "B")]);
        Assert.Equal<string[][]>([["Item", "Count"], ["Alpha", "12"], ["Beta", "34"], ["Total", "46"]], Cells(table));
        Assert.Single(table.Descendants(W + "tblHeader"));
    }

    [Fact]
    public async Task A_partial_match_cannot_shorten_an_established_heading()
    {
        (string, string, string)[] rows = [("Group Totals", "", "M"), ("Item", "Count", "B"), ("Alpha", "12", "F")];
        var table = await TableAcrossPages(rows, rows, [("Group Totals", "", "M"), ("Beta", "34", "F")]);
        Assert.Equal<string[][]>([["Group Totals"], ["Item", "Count"], ["Alpha", "12"], ["Alpha", "12"], ["Group Totals"], ["Beta", "34"]], Cells(table));
        Assert.Equal([true, true, false, false, false, false], table.Elements(W + "tr").Select(r => r.Descendants(W + "tblHeader").Any()));
    }

    [Theory]
    [InlineData(false, 1, 3)]
    [InlineData(true, 0, 4)]
    public void Plain_spaces_in_bold_labels_do_not_change_the_heading_but_a_vertical_merge_does(bool merged, int heads, int rows)
    {
        static Run Part(string text, bool bold) => new(text, new TextLook("Test", 12, bold, false, default), null, null, false);
        static Cell Content(bool starts, bool continues, params Run[] runs) => new()
        {
            Column = 0, StartsMerge = starts, ContinuesAbove = continues, Span = 2, Text = [new Paragraph { Area = default, Runs = [.. runs] }]
        };
        Table Make() => new()
        {
            Area = default, Widths = [80, 80],
            Rows = [(20, [Content(merged, false, Part("品", true), Part(" ", false), Part("名", true))]),
                    (20, [Content(false, merged, Part("甲", false))])]
        };
        static WordPage Page(Table t) => new()
        {
            Size = new PageSize(595, 842), Bands = [new Band { Left = 0, Right = 160, Top = 0, Columns = [[t]] }]
        };
        var table = Make();
        Flow.Connect([Page(table), Page(Make())]);
        Assert.Equal(heads, table.HeadRows);
        Assert.Equal(rows, table.Rows.Count);
    }

    [Theory]
    [InlineData("on", 1)]
    [InlineData("on.", 2)]
    [InlineData("short", 2)]
    public async Task A_paragraph_that_covers_a_whole_page_runs_on_to_the_third(string end, int paragraphs)
    {
        static byte[] Bytes(string s) => System.Text.Encoding.Latin1.GetBytes(s);
        const string full = "the quick brown fox jumps over the lazy dog and then it runs on and ";
        var pages = Enumerable.Range(1, 3).Select(p => Enumerable.Range(1, 4).Select(l => $"{full}{p}{l} on").ToArray()).ToArray();
        pages[1][3] = end == "short" ? "short" : $"{full}24 {end}";
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Bytes("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Bytes("<< /Type /Pages /Count 3 /Kids [4 0 R 6 0 R 8 0 R] >>"),
            [3] = Bytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
        };
        for (var i = 0; i < pages.Length; i++)
        {
            objects[4 + 2 * i] = Bytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F 3 0 R >> >> /Contents {5 + 2 * i} 0 R >>");
            objects[5 + 2 * i] = MadeFile.Stream("", Bytes(string.Concat(pages[i].Select((line, l) => $"BT /F 12 Tf 72 {500 - 14 * l} Td ({line}) Tj ET\n"))));
        }
        await WithPdf(MadeFile.Pdf(objects), async doc =>
        {
            var word = await Convert(doc);
            var text = word.Body.Descendants(W + "p").Select(TextOf).Where(t => t.Length > 0).ToList();
            Assert.Equal(paragraphs, text.Count);
            Assert.Equal(string.Join(' ', pages.SelectMany(p => p)), string.Join(' ', text));
        });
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
