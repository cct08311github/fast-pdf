using FastPdf.Engine;
using FastPdf.Engine.Compare;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Finding what differs between two versions of a document.</summary>
public sealed class CompareTests(ITestOutputHelper output)
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    private async Task<ComparisonResult> Compare(string old, string @new)
    {
        var a = await PdfDocument.OpenAsync(Fixture(old));
        var b = await PdfDocument.OpenAsync(Fixture(@new));
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var result = await Comparison.RunAsync(a, b, ct: TestContext.Current.CancellationToken);
            output.WriteLine($"{Path.GetFileName(old)} {Path.GetFileName(@new)} {clock.ElapsedMilliseconds} ms, {result.Differences.Count} differences");
            foreach (var d in result.Differences.Take(60)) output.WriteLine($"{d.Kind}{(d.IsEdge ? " edge" : "")}{(d.IsPicture ? " picture" : "")} [{d.OldText}] -> [{d.NewText}] {Where(d.Old)} -> {Where(d.New)}");
            return result;
        }
        finally
        {
            await a.CloseAsync();
            await b.CloseAsync();
        }

        static string Where(IReadOnlyList<DifferencePlace> places) => string.Join("; ", places.Select(p => $"p{p.Page + 1} {string.Join(",", p.Rects.Take(3).Select(r => $"({r.X:F0},{r.Y:F0} {r.Width:F0}x{r.Height:F0})"))}"));
    }

    private static int[] Numbers(string text) => [.. text.Select(c => (int)c)];

    [Fact]
    public async Task Finds_every_change_of_a_contract_and_nothing_else()
    {
        var result = await Compare("contract-old.pdf", "contract-new.pdf");
        Assert.Equal([DifferenceKind.Changed, DifferenceKind.Added, DifferenceKind.Changed, DifferenceKind.Changed, DifferenceKind.Removed, DifferenceKind.Changed, DifferenceKind.Moved], result.Differences.Select(d => d.Kind));
        Assert.Equal([("委外合作契約書　初版", "委外合作契約書　修訂二版"), ("30", "45"), ("1,250,000", "1,320,000"), ("99.5", "99.9")],
            result.Differences.Where(d => d.Kind == DifferenceKind.Changed).Select(d => (d.OldText, d.NewText)));
        Assert.True(result.Differences[0].IsEdge);
        Assert.StartsWith("增訂條款　乙方不得", result.Differences[1].NewText);
        Assert.EndsWith("不在此限。", result.Differences[1].NewText);
        Assert.StartsWith("第四條", result.Differences[4].OldText);
        Assert.EndsWith("K024。", result.Differences[4].OldText);
        Assert.StartsWith("第五條", result.Differences[6].NewText);
        // Text that stayed the same is not listed because it now stands on another page, and page numbers never are.
        Assert.Equal((2, 1), (result.Differences[5].Old[0].Page, result.Differences[5].New[0].Page));
        // The side where nothing was has a place to look at, too.
        Assert.Equal(0, Assert.Single(result.Differences[1].Old[0].Rects).Width);
        Assert.All(result.Differences, d => Assert.True(d.Old.Concat(d.New).All(p => p.Rects.Count > 0 && p.Rects.All(r => r is { X: >= 0, Y: >= 0, Height: > 0 } && r.X + r.Width < 595 && r.Y + r.Height < 842))));
        Assert.Empty(result.OldWithoutText);
        Assert.False(result.More);
    }

    [Fact]
    public async Task Finds_changes_in_scans()
    {
        var result = await Compare("scan-old.pdf", "scan-new.pdf");
        Assert.Equal([DifferenceKind.Changed, DifferenceKind.Added, DifferenceKind.Changed], result.Differences.Select(d => d.Kind));
        Assert.All(result.Differences, d => Assert.True(d.IsPicture));
        // One digit of the sum, and a stamp on the page that is now the third one.
        var digit = Assert.Single(result.Differences[0].Old[0].Rects);
        Assert.InRange(digit.X, 97, 125);
        Assert.InRange(digit.Y, 610, 640);
        Assert.Equal(1, result.Differences[1].New[0].Page);
        Assert.Equal((1, 2), (result.Differences[2].Old[0].Page, result.Differences[2].New[0].Page));
        Assert.InRange(result.Differences[2].New[0].Rects[0].Width, 60, 125);
        Assert.Equal([0, 1], result.OldWithoutText);
    }

    [Theory]
    [InlineData("contract-old.pdf")]
    [InlineData("scan-old.pdf")]
    [InlineData("paper.pdf")]
    [InlineData("features.pdf")]
    public async Task A_document_equals_itself(string name) => Assert.Empty((await Compare(name, name)).Differences);

    [Fact]
    public async Task A_scan_is_compared_with_the_look_of_a_document()
    {
        var result = await Compare("contract-old.pdf", "scan-old.pdf");
        Assert.True(result.AsPictures);
        Assert.NotEmpty(result.Differences);
        Assert.All(result.Differences, d => Assert.True(d.IsPicture));
        Assert.Equal([0, 1], result.NewWithoutText);
        Assert.Empty(result.OldWithoutText);
    }

    [Fact]
    public void Edits_turn_the_first_sequence_into_the_second_one()
    {
        var random = new Random(7);
        for (var round = 0; round < 3000; round++)
        {
            var letters = random.Next(1, 40);
            var a = Enumerable.Range(0, random.Next(0, round % 10 == 0 ? 900 : 40)).Select(_ => random.Next(letters)).ToList();
            var b = a.ToList();
            for (var i = random.Next(0, 9); i > 0; i--)
            {
                var at = random.Next(b.Count + 1);
                var count = random.Next(0, 12);
                if (random.Next(2) == 0) b.InsertRange(at, Enumerable.Range(0, count).Select(_ => random.Next(letters)));
                else b.RemoveRange(at, Math.Min(count, b.Count - at));
            }
            var hunks = Differ.Compare([.. a], [.. b], (isNew, at) => at % 3, TestContext.Current.CancellationToken);
            VerifyEdits([.. a], [.. b], hunks);
        }
    }

    private static void VerifyEdits(int[] a, int[] b, List<Hunk> hunks)
    {
        var (x, y) = (0, 0);
        foreach (var h in hunks)
        {
            Assert.True(h.A0 >= x && h.B0 >= y && h.A1 >= h.A0 && h.B1 >= h.B0 && h.A1 + h.B1 > h.A0 + h.B0);
            Assert.Equal(h.A0 - x, h.B0 - y);
            Assert.True(a.AsSpan(x, h.A0 - x).SequenceEqual(b.AsSpan(y, h.B0 - y)));
            (x, y) = (h.A1, h.B1);
        }
        Assert.True(a.AsSpan(x).SequenceEqual(b.AsSpan(y)));
    }

    [Theory]
    [InlineData("甲方應於30日內付款", "乙方應於60日內付款", "甲>乙|3>6")]
    [InlineData("一二三。四五六。", "一二三。七八九。四五六。", ">七八九。")]
    [InlineData("新增一項。新增三項。", "新增一項。新增二項。新增三項。", ">新增二項。")]
    [InlineData("完全不同的句子", "ABCDEFG", "完全不同的句子>ABCDEFG")]
    [InlineData("", "全部都是新的", ">全部都是新的")]
    [InlineData("沒有改變", "沒有改變", "")]
    public void Changes_are_where_people_see_them(string old, string @new, string expected)
    {
        var hunks = Differ.Compare(Numbers(old), Numbers(@new), (isNew, at) => at == 0 || (isNew ? @new : old)[at - 1] == '。' ? 2 : 0, TestContext.Current.CancellationToken);
        Assert.Equal(expected, string.Join('|', hunks.Select(h => $"{old[h.A0..h.A1]}>{@new[h.B0..h.B1]}")));
    }

    [Fact]
    public void Long_documents_with_many_changes_take_little_time()
    {
        var random = new Random(3);
        var a = Enumerable.Range(0, 600_000).Select(_ => (int)(3000 * Math.Pow(random.NextDouble(), 3))).ToArray();
        var b = a.SelectMany(n => random.Next(12) switch { 0 => new[] { random.Next(3000) }, 1 => [], 2 => [n, random.Next(3000)], _ => [n] }).ToArray();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var hunks = Differ.Compare(a, b, null, TestContext.Current.CancellationToken);
        output.WriteLine($"{hunks.Count} changes, {clock.ElapsedMilliseconds} ms");
        int[] reversed = [.. a.Reverse()];
        var other = Differ.Compare(a, reversed, null, TestContext.Current.CancellationToken);
        output.WriteLine($"{other.Count} changes, {clock.ElapsedMilliseconds} ms");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30));
        VerifyEdits(a, b, hunks);
        VerifyEdits(a, reversed, other);
    }

    private Task<ComparisonResult> CompareEdges(int y, string oldFirst, string oldLast, string newFirst, string newLast) =>
        CompareEdges(y, [("Body", oldFirst), ("Body", oldLast)], [("Body", newFirst), ("Body", newLast)]);

    private Task<ComparisonResult> CompareEdges(int y, (string Body, string Edge)[] before, (string Body, string Edge)[] after)
    {
        string Content((string Body, string Edge) page) => $"BT /F 12 Tf 80 400 Td ({page.Body}) Tj ET\nBT /F 12 Tf 80 {y} Td ({page.Edge}) Tj ET";
        return ComparePages([.. before.Select(Content)], [.. after.Select(Content)]);
    }

    /// <summary>Compares two documents made of the drawing instructions of their pages.</summary>
    private async Task<ComparisonResult> ComparePages(string[] before, string[] after)
    {
        var folder = Directory.CreateTempSubdirectory("fastpdf").FullName;
        async Task<string> Make(string name, string[] pages)
        {
            static byte[] Bytes(string s) => System.Text.Encoding.Latin1.GetBytes(s);
            var kids = string.Join(' ', pages.Select((_, i) => $"{4 + 2 * i} 0 R"));
            var objects = new SortedDictionary<int, byte[]>
            {
                [1] = Bytes("<< /Type /Catalog /Pages 2 0 R >>"),
                [2] = Bytes($"<< /Type /Pages /Count {pages.Length} /Kids [{kids}] /MediaBox [0 0 595 842] /Resources << /Font << /F 3 0 R >> >> >>"),
                [3] = Bytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            };
            for (var i = 0; i < pages.Length; i++)
            {
                var page = 4 + 2 * i;
                objects[page] = Bytes($"<< /Type /Page /Parent 2 0 R /Contents {page + 1} 0 R >>");
                objects[page + 1] = MadeFile.Stream("", Bytes(pages[i]));
            }
            var path = Path.Combine(folder, name);
            await File.WriteAllBytesAsync(path, MadeFile.Pdf(objects), TestContext.Current.CancellationToken);
            return path;
        }
        try { return await Compare(await Make("old.pdf", before), await Make("new.pdf", after)); }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData(32, "1", "2", "3")]
    [InlineData(32, "Page 1", "Page 2", "Page 3")]
    [InlineData(800, "Report", "Report", "Report")]
    public async Task A_cover_without_an_edge_does_not_interfere_with_reflow(int y, string one, string two, string three)
    {
        (string, string)[] shorter = [("Cover", ""), ("Alpha Beta", one), ("Gamma Delta", two)];
        (string, string)[] longer = [("Cover", ""), ("Alpha", one), ("Beta Gamma", two), ("Delta", three)];
        Assert.Empty((await CompareEdges(y, shorter, longer)).Differences);
        Assert.Empty((await CompareEdges(y, longer, shorter)).Differences);
    }

    [Theory]
    [InlineData(32, "Total 10", "Total 11", "Total 99", "11", "99")]
    [InlineData(800, "Total 10", "Total 99", "Total 11", "99", "11")]
    [InlineData(32, "Total 10", "Total 10", "Total 11", "10", "11")]
    [InlineData(32, "1", "2", "99", "2", "99")]
    [InlineData(32, "Amount 10.50", "Amount 11.50", "Amount 19.50", "11.50", "19.50")]
    [InlineData(32, "Amount 1,000", "Amount 1,000", "Amount 1,001", "1,000", "1,001")]
    [InlineData(32, "ID 9007199254740992", "ID 9007199254740993", "ID 9007199254740992", "9007199254740993", "9007199254740992")]
    [InlineData(800, "2026-01-01", "2026-01-02", "2026-01-09", "02", "09")]
    [InlineData(32, "Total 1 Page 1", "Total 2 Page 2", "Total 9 Page 2", "2", "9")]
    public async Task A_value_changed_on_the_second_page_is_found_at_its_place(int y, string first, string before, string after, string was, string now)
    {
        var change = Assert.Single((await CompareEdges(y, first, before, first, after)).Differences);
        Assert.Equal(DifferenceKind.Changed, change.Kind);
        Assert.Equal((was, now), (change.OldText, change.NewText));
        Assert.Equal((1, 1), (Assert.Single(change.Old).Page, Assert.Single(change.New).Page));
    }

    [Theory]
    [InlineData("20", "21")]
    [InlineData("11", "10")]
    public async Task Totals_can_count_up_or_change_places(string first, string last)
    {
        var result = await CompareEdges(32, "Total 10", "Total 11", $"Total {first}", $"Total {last}");
        Assert.Equal([("10", first, 0, 0), ("11", last, 1, 1)], result.Differences.Select(d => (d.OldText, d.NewText, d.Old[0].Page, d.New[0].Page)));
    }

    [Theory]
    [InlineData("Total 10", "", DifferenceKind.Removed)]
    [InlineData("", "Total 10", DifferenceKind.Added)]
    public async Task A_total_missing_from_just_one_page_is_not_skipped(string oldLast, string newLast, DifferenceKind kind)
    {
        var result = await CompareEdges(32, "Total 10", oldLast, "Total 10", newLast);
        var change = Assert.Single(result.Differences);
        Assert.Equal(kind, change.Kind);
        Assert.Equal((oldLast, newLast), (change.OldText, change.NewText));
        Assert.Equal((1, 1), (Assert.Single(change.Old).Page, Assert.Single(change.New).Page));
    }

    [Fact]
    public async Task A_fixed_value_beside_a_page_number_is_reported_once()
    {
        var result = await CompareEdges(32, "Version 7 Page 1", "Version 7 Page 2", "Version 8 Page 1", "Version 8 Page 2");
        var change = Assert.Single(result.Differences);
        Assert.True(change.IsEdge);
        Assert.Equal(("Version 7 Page 1", "Version 8 Page 1"), (change.OldText, change.NewText));
    }

    private static List<PageWords> Pages(params string[][] pages) => [.. pages.Select(lines =>
    {
        var page = new PageWords([], []);
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0) continue;
            page.Lines.Add(new WordLine(page.Words.Count, i > 0 && i == lines.Length - 1 ? 800 : 40 + i * 20));
            foreach (var word in lines[i].Split(' ')) page.Words.Add(new PageWord(word, 0, 0));
        }
        return page;
    })];

    [Fact]
    public void Page_numbers_are_left_out_but_other_numbers_at_the_edge_are_not()
    {
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 3).ToArray();
        var old = Pages(["Report", "row 1", "text", "text", "total 100", "Page 1 of 3"], ["Report", "row 2", "text", "text", "total 200", "Page 2 of 3"], ["Report", "row 1", "text", "text", "total 900", "Page 3 of 3"]);
        // One page less, so that the numbers do not fit the place of the page any more.
        var @new = Pages(["Report", "row 1", "text", "text", "total 100", "Page 1 of 3"], ["Report", "row 1", "text", "text", "total 950", "Page 3 of 3"]);
        var (first, second) = PageEdges.Find((old, sizes), (@new, sizes), TestContext.Current.CancellationToken);
        Assert.All(first.Skip.Concat(second.Skip), skip => Assert.Equal([true, true, true, true, true], new[] { skip[0], skip[^4], skip[^3], skip[^2], skip[^1] }));
        Assert.All(first.Skip.Concat(second.Skip), skip => Assert.False(skip[^5] || skip[^6]));
        Assert.Contains(first.Edges, e => !e.Top && e.Words.SequenceEqual(["Page", "#", "of", "3"]));
        Assert.Contains(second.Edges, e => !e.Top && e.Words.SequenceEqual(["Page", "#", "of", "3"]));
    }

    [Theory]
    [InlineData("Page 1", "Page 2", "Page 1", "Page 1")]
    [InlineData("Page 1", "Page 2", "Page 2", "Page 1")]
    [InlineData("Page 1", "Page 2", "Page 1", "Page 99")]
    [InlineData("1 / A", "2 / A", "1 / A", "2 / A")]
    [InlineData("1 of 1", "2 of 1", "1 of 1", "2 of 1")]
    [InlineData("Page 1 of 1", "Page 2 of 1", "Page 1 of 1", "Page 2 of 1")]
    [InlineData("第 1 頁 共 1 頁", "第 2 頁 共 1 頁", "第 1 頁 共 1 頁", "第 2 頁 共 1 頁")]
    public void Unexpected_counters_are_kept_with_the_page(string a, string b, string c, string d)
    {
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 2).ToArray();
        var old = Pages(["text", a], ["text", b]);
        var next = Pages(["text", c], ["text", d]);
        var (first, second) = PageEdges.Find((old, sizes), (next, sizes), TestContext.Current.CancellationToken);
        Assert.All(first.Skip.Concat(second.Skip), skip => Assert.False(skip[^1]));
    }

    [Fact]
    public void A_duplicate_on_one_page_is_not_folded_into_a_single_heading()
    {
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 2).ToArray();
        var old = Pages(["Total 10", "body"], ["Total 10", "body"]);
        var next = Pages(["Total 10", "Total 10", "body"], ["Total 10", "body"]);
        var (first, second) = PageEdges.Find((old, sizes), (next, sizes), TestContext.Current.CancellationToken);
        Assert.All(first.Skip.Concat(second.Skip), skip => Assert.False(skip[0]));
        Assert.False(second.Skip[0][2]);
    }

    [Theory]
    [InlineData("1", "2", "#")]
    [InlineData("1 of 2", "2 of 2", "# of 2")]
    [InlineData("1 OF 2", "2 OF 2", "# OF 2")]
    [InlineData("第 1 頁", "第 2 頁", "第 # 頁")]
    [InlineData("PAGE 11", "PAGE 12", "PAGE #")]
    [InlineData("1 / 2", "2 / 2", "# / 2")]
    [InlineData("- 1 -", "- 2 -", "- # -")]
    public void Only_the_page_number_is_replaced_on_a_repeated_line(string first, string last, string expected)
    {
        var pages = Pages(["text", first], ["text", last]);
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 2).ToArray();
        var (old, _) = PageEdges.Find((pages, sizes), (pages, sizes), TestContext.Current.CancellationToken);
        Assert.Equal(expected.Split(' '), Assert.Single(old.Edges, e => !e.Top).Words);
    }

    [Fact]
    public void Section_identifiers_that_start_with_a_digit_are_separate_edges()
    {
        var pages = Pages(["body", "2A Results"], ["body", "2A Results"], ["body", "2B Results"], ["body", "2B Results"]);
        var sizes = Enumerable.Repeat(new PageSize(595, 842), pages.Count).ToArray();
        var (first, _) = PageEdges.Find((pages, sizes), (pages, sizes), TestContext.Current.CancellationToken);
        Assert.Equal(["2A", "2B"], first.Edges.Where(e => !e.Top).Select(e => e.Words[0]));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void Labeled_pages_can_retain_their_numbers_after_deletion(int remaining)
    {
        var pages = Pages(["body", "Page 1"], ["body", "Page 2"], ["body", "Page 3"], ["body", "Page 4"]);
        var sizes = Enumerable.Repeat(new PageSize(595, 842), pages.Count).ToArray();
        var next = remaining == 1 ? Pages(["body", "Page 4"]) : Pages(["body", "Page 1"], ["body", "Page 2"], ["body", "Page 4"]);
        var (first, second) = PageEdges.Find((pages, sizes), (next, sizes[..remaining]), TestContext.Current.CancellationToken);
        Assert.All(first.Skip.Concat(second.Skip), skip => Assert.True(skip[^1]));
    }

    [Theory]
    [InlineData("Report", "Notes")]
    [InlineData("2A", "2B")]
    public void Alternating_heads_survive_reflow(string odd, string even)
    {
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 5).ToArray();
        var pages = Pages([odd, "one"], [even, "two"], [odd, "three"], [even, "four"], [odd, "five"]);
        var (old, next) = PageEdges.Find((pages[..4], sizes[..4]), (pages, sizes), TestContext.Current.CancellationToken);
        Assert.All(old.Skip.Concat(next.Skip), skip => Assert.True(skip[0]));
        Assert.Equal([odd, even], next.Edges.Where(e => e.Top).Select(e => e.Words.Single()));
    }

    [Fact]
    public void Missing_an_amount_still_matters_when_the_document_grows()
    {
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 4).ToArray();
        var old = Pages(["body", "Total 10"], ["body", "Total 10"], ["body", "Total 10"]);
        var next = Pages(["body", "Total 10"], ["body"], ["body", "Total 10"], ["body", "Total 10"]);
        var (first, second) = PageEdges.Find((old, sizes[..3]), (next, sizes), TestContext.Current.CancellationToken);
        Assert.False(first.Skip[1][^1]);
        Assert.DoesNotContain(second.Edges, e => e.Words.Contains("Total"));
    }

    [Theory]
    [InlineData("Chapter A", "Chapter B")]
    [InlineData("2A", "2B")]
    [InlineData("Section 1.2.3", "Section 1.2.4")]
    public async Task Reflow_can_shift_a_section_boundary(string first, string second)
    {
        (string, string)[] a = [("Alpha", first), ("Beta Gamma", first), ("Delta", second), ("Omega", second)];
        (string, string)[] b = [("Alpha", first), ("Beta", first), ("Gamma", first), ("Delta", second), ("Omega", second)];
        Assert.Empty((await CompareEdges(800, a, b)).Differences);
        Assert.Empty((await CompareEdges(800, b, a)).Differences);
    }

    [Theory]
    [InlineData("Page 1", "Page 2", "Page 3")]
    [InlineData("Page | 1", "Page | 2", "Page | 3")]
    [InlineData("1 | Page", "2 | Page", "3 | Page")]
    public async Task A_back_cover_can_move_with_the_numbered_pages(string one, string two, string three)
    {
        (string, string)[] a = [("Alpha Beta", one), ("Gamma", two), ("End", "")];
        (string, string)[] b = [("Alpha", one), ("Beta", two), ("Gamma", three), ("End", "")];
        Assert.Empty((await CompareEdges(32, a, b)).Differences);
        Assert.Empty((await CompareEdges(32, b, a)).Differences);
    }

    [Theory]
    [InlineData("第 1 / 10 頁", "第 2 / 10 頁")]
    [InlineData("第 1 / 10 页", "第 2 / 10 页")]
    [InlineData("– 1 –", "– 2 –")]
    [InlineData("— 1 —", "— 2 —")]
    public void Common_page_labels_are_recognized(string one, string two)
    {
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 2).ToArray();
        var pages = Pages(["text", one], ["text", two]);
        var (first, _) = PageEdges.Find((pages, sizes), (pages, sizes), TestContext.Current.CancellationToken);
        Assert.Contains("#", Assert.Single(first.Edges, e => !e.Top).Words);
    }

    [Theory]
    [InlineData("1 2 3 1 2 3")]
    [InlineData("1 2 3 4 6")]
    public async Task Identical_labeled_sequences_do_not_interrupt_a_sentence(string numbers)
    {
        var labels = numbers.Split(' ').Select(n => "Page " + n).ToArray();
        var a = labels.Select((label, i) => (i == 0 ? "Alpha Beta" : "Gamma", label)).ToArray();
        var b = labels.Select((label, i) => (i == 0 ? "Alpha" : i == 1 ? "Beta Gamma" : "Gamma", label)).ToArray();
        Assert.Empty((await CompareEdges(32, a, b)).Differences);
    }

    [Fact]
    public void A_changed_number_in_a_restarted_sequence_is_still_a_difference()
    {
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 4).ToArray();
        var old = Pages(["text", "Page 1"], ["text", "Page 2"], ["text", "Page 1"], ["text", "Page 2"]);
        var next = Pages(["text", "Page 1"], ["text", "Page 2"], ["text", "Page 1"], ["text", "Page 99"]);
        var (first, second) = PageEdges.Find((old, sizes), (next, sizes), TestContext.Current.CancellationToken);
        Assert.False(first.Skip[3][^1]);
        Assert.False(second.Skip[3][^1]);
    }

    [Theory]
    [InlineData("Page {0} of {1}")]
    [InlineData("{0} / {1}")]
    public async Task A_changed_page_total_before_a_back_cover_is_reported_once(string format)
    {
        string Title(int number, int count) => string.Format(System.Globalization.CultureInfo.InvariantCulture, format, number, count);
        (string, string)[] a = [("Alpha Beta", Title(1, 2)), ("Gamma", Title(2, 2)), ("End", "")];
        (string, string)[] b = [("Alpha", Title(1, 3)), ("Beta", Title(2, 3)), ("Gamma", Title(3, 3)), ("End", "")];
        var added = Assert.Single((await CompareEdges(32, a, b)).Differences);
        var removed = Assert.Single((await CompareEdges(32, b, a)).Differences);
        Assert.True(added.IsEdge && removed.IsEdge);
        Assert.Equal((Title(1, 2), Title(1, 3)), (added.OldText, added.NewText));
        Assert.Equal((added.NewText, added.OldText), (removed.OldText, removed.NewText));
    }

    [Theory]
    [InlineData("ID 2A")]
    [InlineData("Report")]
    public void A_missing_occurrence_inside_a_run_is_kept_when_pages_are_added(string title)
    {
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 4).ToArray();
        var old = Pages(["body", title], ["body", title], ["body", title]);
        var next = Pages(["body", title], ["body"], ["body", title], ["body", title]);
        var (first, second) = PageEdges.Find((old, sizes[..3]), (next, sizes), TestContext.Current.CancellationToken);
        Assert.False(first.Skip[1][^1]);
        Assert.False(second.Skip[2][^1]);
    }

    [Fact]
    public async Task A_numbered_excerpt_can_reflow_without_hiding_a_new_value()
    {
        (string, string)[] a = [("Alpha Beta", "101"), ("Gamma", "102")];
        (string, string)[] b = [("Alpha", "101"), ("Beta Gamma", "102")];
        Assert.Empty((await CompareEdges(32, a, b)).Differences);
        var change = Assert.Single((await CompareEdges(32, "101", "102", "101", "199")).Differences);
        Assert.Equal(("102", "199"), (change.OldText, change.NewText));
    }

    [Fact]
    public async Task A_section_can_gain_a_page_before_the_next_section_restarts_numbering()
    {
        (string, string)[] a = [("A", "Page 1"), ("B", "Page 2"), ("C D", "Page 3"),
            ("E", "Page 1"), ("F", "Page 2"), ("G", "Page 3")];
        (string, string)[] b = [("A", "Page 1"), ("B", "Page 2"), ("C", "Page 3"), ("D", "Page 4"),
            ("E", "Page 1"), ("F", "Page 2"), ("G", "Page 3")];
        Assert.Empty((await CompareEdges(32, a, b)).Differences);
        Assert.Empty((await CompareEdges(32, b, a)).Differences);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Heading_boundaries_can_move_in_place_or_extend_a_one_page_section(bool sameCount)
    {
        const string x = "Chapter A", y = "Chapter B";
        (string, string)[] a = sameCount
            ? [("Alpha", x), ("Beta Gamma", x), ("Delta", y), ("Epsilon", y), ("Omega", y)]
            : [("Alpha", x), ("Beta Gamma", x), ("Delta Epsilon Omega", y)];
        (string, string)[] b = [("Alpha", x), ("Beta", x), ("Gamma", x), ("Delta", y), ("Epsilon Omega", y)];
        Assert.Empty((await CompareEdges(800, a, b)).Differences);
        Assert.Empty((await CompareEdges(800, b, a)).Differences);
    }

    [Theory]
    [InlineData("第 {0} 頁 共 {1} 頁")]
    [InlineData("共 {1} 页 第 {0} 页")]
    public void A_page_total_can_stand_on_either_side_of_the_number(string format)
    {
        string Title(int n, int total) => string.Format(System.Globalization.CultureInfo.InvariantCulture, format, n, total);
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 4).ToArray();
        var old = Pages(["body", Title(1, 2)], ["body", Title(2, 2)], ["end", ""]);
        var next = Pages(["body", Title(1, 3)], ["body", Title(2, 3)], ["body", Title(3, 3)], ["end", ""]);
        var (first, second) = PageEdges.Find((old, sizes[..3]), (next, sizes), TestContext.Current.CancellationToken);
        Assert.Equal(Title(1, 2).Replace('1', '#').Split(' '), Assert.Single(first.Edges, e => !e.Top).Words);
        Assert.Equal(Title(1, 3).Replace('1', '#').Split(' '), Assert.Single(second.Edges, e => !e.Top).Words);
    }

    [Theory]
    [InlineData("ID 2A")]
    [InlineData("Report")]
    public async Task A_run_cannot_shorten_without_a_replacement_or_a_change_in_page_count(string title)
    {
        (string, string)[] a = [("Alpha", title), ("Beta", title), ("Delta", title), ("End", "")];
        (string, string)[] b = [("Alpha", title), ("Beta", title), ("Delta", ""), ("End", "")];
        var loss = Assert.Single((await CompareEdges(32, a, b)).Differences);
        var gain = Assert.Single((await CompareEdges(32, b, a)).Differences);
        Assert.Equal((DifferenceKind.Removed, title, 2), (loss.Kind, loss.OldText, loss.Old[0].Page));
        Assert.Equal((DifferenceKind.Added, title, 2), (gain.Kind, gain.NewText, gain.New[0].Page));
    }

    [Theory]
    [InlineData("Report 2026", "")]
    [InlineData("1 Introduction", "2 Results")]
    [InlineData("Section 1.2", "Section 1.3")]
    public async Task A_number_in_a_running_title_can_move_with_its_section(string first, string second)
    {
        (string, string)[] a = [("Alpha Beta", first), ("Delta", first), ("End", second), ("Note", second)];
        (string, string)[] b = [("Alpha", first), ("Beta", first), ("Delta", first), ("End", second), ("Note", second)];
        Assert.Empty((await CompareEdges(800, a, b)).Differences);
        Assert.Empty((await CompareEdges(800, b, a)).Differences);
    }

    [Fact]
    public async Task More_front_matter_can_push_page_one_back()
    {
        (string, string)[] a = [("Cover", ""), ("Intro Index", ""), ("Alpha Beta", "1"), ("Delta", "2")];
        (string, string)[] b = [("Cover", ""), ("Intro", ""), ("Index", ""), ("Alpha", "1"), ("Beta Delta", "2")];
        Assert.Empty((await CompareEdges(32, a, b)).Differences);
        Assert.Empty((await CompareEdges(32, b, a)).Differences);
    }

    [Theory]
    [InlineData("Guide", "Guide")]
    [InlineData("Page 1", "Page 2")]
    public async Task A_whole_run_after_a_new_cover_is_preserved_when_body_text_changes(string first, string second)
    {
        (string, string)[] a = [("A", first), ("B", second)];
        (string, string)[] b = [("Cover", ""), ("A", first), ("C", second)];
        foreach (var (left, right) in new[] { (a, b), (b, a) })
        {
            var changes = (await CompareEdges(800, left, right)).Differences;
            Assert.NotEmpty(changes);
            Assert.Contains(changes, d => d.OldText.Contains("Cover") || d.NewText.Contains("Cover"));
            Assert.DoesNotContain(changes, d => d.IsEdge || d.OldText.Contains(first) || d.NewText.Contains(first)
                || d.OldText.Contains(second) || d.NewText.Contains(second));
        }
    }

    [Fact]
    public async Task A_literal_hash_is_not_a_page_number()
    {
        var result = await CompareEdges(32, "Page #", "Page #", "Page 1", "Page 2");
        var difference = Assert.Single(result.Differences);
        Assert.True(difference.IsEdge);
        Assert.Equal(("Page #", "Page 1"), (difference.OldText, difference.NewText));
    }

    [Fact]
    public async Task A_page_with_just_a_repeated_heading_still_compares_only_its_text()
    {
        (string, string)[] headings = [("", "Title"), ("", "Title")];
        var result = await CompareEdges(800, headings, headings);
        Assert.Empty(result.Differences);
        Assert.True(result.HasText);
        Assert.False(result.AsPictures);
    }

    [Theory]
    [InlineData("Same body", "")]
    [InlineData("Same body", "Page {0}")]
    [InlineData("", "Title")]
    [InlineData("", "Page {0}")]
    public async Task Indistinguishable_pages_have_no_guessed_location(string body, string label)
    {
        var longer = Enumerable.Range(1, 3).Select(i => (body, string.Format(System.Globalization.CultureInfo.InvariantCulture, label, i))).ToArray();
        var added = Assert.Single((await CompareEdges(32, longer[..2], longer)).Differences);
        var removed = Assert.Single((await CompareEdges(32, longer, longer[..2])).Differences);
        Assert.Equal((DifferenceKind.Added, DifferenceKind.Removed), (added.Kind, removed.Kind));
        foreach (var difference in new[] { added, removed })
        {
            Assert.Empty(difference.Old);
            Assert.Empty(difference.New);
            Assert.True(difference.IsTextPage);
            Assert.False(difference.IsPicture || difference.IsEdge);
        }
    }

    [Theory]
    [InlineData("Same body", "Page {0}", 1)]
    [InlineData("", "Page {0}", 1)]
    [InlineData("Same body", "Total {0}", 0)]
    [InlineData("Same body", "Total {0}", 1)]
    [InlineData("Same body", "Total {0}", 2)]
    public async Task The_extra_page_is_identified_by_its_preserved_labels(string body, string label, int extra)
    {
        var longer = Enumerable.Range(1, 3).Select(i => (body, string.Format(System.Globalization.CultureInfo.InvariantCulture, label, i))).ToArray();
        var shorter = longer.Where((_, i) => i != extra).ToArray();
        var added = Assert.Single((await CompareEdges(32, shorter, longer)).Differences);
        var removed = Assert.Single((await CompareEdges(32, longer, shorter)).Differences);
        Assert.Equal((DifferenceKind.Added, DifferenceKind.Removed), (added.Kind, removed.Kind));
        Assert.Equal(extra, Assert.Single(added.New).Page);
        Assert.Equal(extra, Assert.Single(removed.Old).Page);
    }

    [Fact]
    public async Task A_changed_total_is_reported_even_when_the_extra_page_cannot_be_located()
    {
        (string, string)[] a = [("Body", "Page 1 of 2"), ("Body", "Page 2 of 2")];
        (string, string)[] b = [("Body", "Page 1 of 3"), ("Body", "Page 2 of 3"), ("Body", "Page 3 of 3")];
        var changes = (await CompareEdges(32, a, b)).Differences;
        Assert.Equal(2, changes.Count);
        Assert.True(changes[0].IsEdge);
        Assert.Equal(("Page 1 of 2", "Page 1 of 3"), (changes[0].OldText, changes[0].NewText));
        Assert.Equal(DifferenceKind.Added, changes[1].Kind);
        Assert.True(changes[1].IsTextPage);
        Assert.Empty(changes[1].Old);
        Assert.Empty(changes[1].New);
    }

    [Theory]
    [InlineData("㉑", "21")]
    [InlineData("㉟", "35")]
    [InlineData("㊱", "36")]
    [InlineData("㊿", "50")]
    [InlineData("㊀", "一")]
    public void Comparing_circled_numbers_keeps_their_form_while_search_still_folds(string circled, string plain)
    {
        Assert.Equal(circled, FoldedText.Fold(1, _ => circled[0], exact: true).Text);
        Assert.Equal(plain, FoldedText.FoldQuery(circled));
    }

    [Fact]
    public async Task A_one_page_chapter_can_grow_without_changing_the_number_of_sections()
    {
        (string, string)[] a = [("Alpha Beta", "Page 1"), ("Delta", "Page 1"), ("Gamma", "Page 2"), ("End", "Page 3")];
        (string, string)[] b = [("Alpha", "Page 1"), ("Beta", "Page 2"), ("Delta", "Page 1"), ("Gamma", "Page 2"), ("End", "Page 3")];
        Assert.Empty((await CompareEdges(32, a, b)).Differences);
        Assert.Empty((await CompareEdges(32, b, a)).Differences);
    }

    [Fact]
    public async Task Replacing_an_identifier_without_moving_body_text_is_a_change()
    {
        (string, string)[] a = [("A", "ID 2A"), ("B", "ID 2A"), ("C", "ID 2A"), ("D", "ID 2B"), ("E", "ID 2B")];
        var b = a.ToArray();
        b[2] = ("C", "ID 2B");
        var change = Assert.Single((await CompareEdges(32, a, b)).Differences);
        Assert.Equal(("2A", "2B", 2), (change.OldText, change.NewText, change.Old[0].Page));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Edits_or_added_pages_do_not_explain_a_changed_identifier(bool added)
    {
        (string, string)[] left = [("A", "ID 2A"), ("B", "ID 2A"), ("C", "ID 2A"), ("D", "ID 2B"), ("E", "ID 2B")];
        (string, string)[] right = [.. left];
        right[2] = (added ? "C" : "C edited", "ID 2B");
        if (added) right = [.. right, ("F", "ID 2B")];
        var forward = (await CompareEdges(32, left, right)).Differences;
        var reverse = (await CompareEdges(32, right, left)).Differences;
        Assert.Contains(forward, d => d.OldText.Contains("2A") && d.Old.Any(p => p.Page == 2));
        Assert.Contains(reverse, d => d.NewText.Contains("2A") && d.New.Any(p => p.Page == 2));
    }

    [Fact]
    public async Task A_front_insertion_does_not_hide_an_amount_missing_at_the_end()
    {
        (string, string)[] a = [("A", "Total 10"), ("B", "Total 10"), ("C", "Total 10")];
        (string, string)[] b = [("X", "Total 10"), ("A", "Total 10"), ("B", "Total 10"), ("C", "")];
        Assert.Contains((await CompareEdges(32, a, b)).Differences, d => d.OldText.Contains("10") && d.Old.Any(p => p.Page == 2));
        Assert.Contains((await CompareEdges(32, b, a)).Differences, d => d.NewText.Contains("10") && d.New.Any(p => p.Page == 2));
        (string, string)[] cover = [.. a, ("End", "")];
        Assert.Equal("End", Assert.Single((await CompareEdges(32, a, cover)).Differences).NewText);
    }

    [Fact]
    public async Task Alternating_heads_can_end_before_a_back_cover()
    {
        (string, string)[] a = [("A", "Report"), ("B", "Note"), ("C D", "Report"), ("E", "Note"), ("End", "")];
        (string, string)[] b = [("A", "Report"), ("B", "Note"), ("C", "Report"), ("D", "Note"), ("E", "Report"), ("End", "")];
        Assert.Empty((await CompareEdges(800, a, b)).Differences);
        Assert.Empty((await CompareEdges(800, b, a)).Differences);
        b[2] = ("C", "");
        Assert.Contains((await CompareEdges(800, a, b)).Differences, d => d.OldText.Contains("Report"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void A_complete_numbered_section_can_be_appended_or_removed(int sections)
    {
        var labels = Enumerable.Range(0, sections * 4 + 3).Select(i => new[] { "body", $"Page {i % 4 + 1}" }).ToArray();
        var sizes = Enumerable.Repeat(new PageSize(595, 842), labels.Length).ToArray();
        var a = (Pages(labels[..^3]), sizes[..^3]);
        var b = (Pages(labels), sizes);
        var (first, second) = PageEdges.Find(a, b, TestContext.Current.CancellationToken);
        var (reverse, original) = PageEdges.Find(b, a, TestContext.Current.CancellationToken);
        Assert.All(first.Skip.Concat(second.Skip).Concat(reverse.Skip).Concat(original.Skip), skip => Assert.True(skip[^1]));
    }

    [Theory]
    [InlineData("Page ")]
    [InlineData("Internal Page ")]
    public async Task A_missing_last_label_is_not_just_renumbering(string prefix)
    {
        (string, string)[] a = [("A", prefix + "1"), ("B", prefix + "2"), ("C", prefix + "3"), ("D", prefix + "4")];
        var b = a.ToArray();
        b[3] = ("D", "");
        Assert.Contains((await CompareEdges(32, a, b)).Differences, d => d.OldText.Contains("4") && d.Old.Any(p => p.Page == 3));
        Assert.Contains((await CompareEdges(32, b, a)).Differences, d => d.NewText.Contains("4") && d.New.Any(p => p.Page == 3));
    }

    [Theory]
    [InlineData("Total 10")]
    [InlineData("Report")]
    public async Task A_page_without_body_text_can_lose_a_value(string edge)
    {
        (string, string)[] a = [("A", edge), ("B", edge), ("", edge), ("End", "")];
        var b = a.ToArray();
        b[2] = ("", "");
        Assert.Contains((await CompareEdges(32, a, b)).Differences, d => d.OldText.Contains(edge) && d.Old.Any(p => p.Page == 2));
        Assert.Contains((await CompareEdges(32, b, a)).Differences, d => d.NewText.Contains(edge) && d.New.Any(p => p.Page == 2));
    }

    [Fact]
    public async Task A_shared_unnumbered_insert_does_not_put_counters_into_the_body()
    {
        (string, string)[] a = [("A", "Page 1"), ("B", "Page 2"), ("Plate", ""), ("C D", "Page 4"), ("End", "Page 5")];
        (string, string)[] b = [("A", "Page 1"), ("B", "Page 2"), ("Plate", ""), ("C", "Page 4"), ("D", "Page 5"), ("End", "Page 6")];
        Assert.Empty((await CompareEdges(32, a, b)).Differences);
        Assert.Empty((await CompareEdges(32, b, a)).Differences);
    }

    [Theory]
    [InlineData("Total 10")]
    [InlineData("ID 2A")]
    public async Task A_repeating_value_moving_between_identical_pages_is_a_difference(string title)
    {
        (string, string)[] a = [("Body", title), ("Body", title), ("Body", ""), ("Body", "")];
        var b = a.Reverse().ToArray();
        var forward = (await CompareEdges(32, a, b)).Differences;
        var reverse = (await CompareEdges(32, b, a)).Differences;
        Assert.Equal([0, 1], forward.Where(d => d.OldText == title).Select(d => d.Old[0].Page));
        Assert.Equal([2, 3], forward.Where(d => d.NewText == title).Select(d => d.New[0].Page));
        Assert.Equal([2, 3], reverse.Where(d => d.OldText == title).Select(d => d.Old[0].Page));
        Assert.Equal([0, 1], reverse.Where(d => d.NewText == title).Select(d => d.New[0].Page));
    }

    [Fact]
    public async Task A_fixed_title_after_a_cover_can_survive_new_body_text()
    {
        (string, string)[] a = [("Cover", ""), ("A B", "Report"), ("C", "Report")];
        (string, string)[] b = [("Cover", ""), ("A", "Report"), ("New B", "Report"), ("C", "Report")];
        Assert.Equal("New", Assert.Single((await CompareEdges(800, a, b)).Differences).NewText);
        Assert.Equal("New", Assert.Single((await CompareEdges(800, b, a)).Differences).OldText);
    }

    [Fact]
    public async Task A_numbered_excerpt_can_gain_a_page()
    {
        (string, string)[] a = [("A B", "101"), ("C", "102")];
        (string, string)[] b = [("A", "101"), ("B", "102"), ("C", "103")];
        Assert.Empty((await CompareEdges(32, a, b)).Differences);
        Assert.Empty((await CompareEdges(32, b, a)).Differences);
    }

    [Fact]
    public void Changing_the_offset_of_unlabeled_numbers_is_a_difference()
    {
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 3).ToArray();
        var old = Pages(["cover"], ["body", "1"], ["body", "2"]);
        var next = Pages(["cover"], ["body", "2"], ["body", "3"]);
        var (first, second) = PageEdges.Find((old, sizes), (next, sizes), TestContext.Current.CancellationToken);
        Assert.All(first.Skip.Concat(second.Skip), skip => Assert.False(skip[^1]));
    }

    [Fact]
    public void A_number_sign_in_a_header_is_not_taken_for_a_number()
    {
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 4).ToArray();
        var pages = Pages(["item 5", "text", "text"], ["item #", "text", "text"], ["item 5", "text", "text"], ["item #", "text", "text"]);
        var (first, second) = PageEdges.Find((pages, sizes), (pages, sizes), TestContext.Current.CancellationToken);
        Assert.Equal(first.Edges.Count, second.Edges.Count);
        Assert.Contains(first.Edges, e => e.Words.SequenceEqual(["item", "#"]));
    }

    /// <summary>A page with many short lines on one row at the top and at the bottom, around its body.</summary>
    private static PageWords Crowded(int top, int bottom, IEnumerable<string> body)
    {
        var page = new PageWords([], []);
        void Add(double y, string word)
        {
            page.Lines.Add(new WordLine(page.Words.Count, y));
            page.Words.Add(new PageWord(word, 0, 0));
        }
        for (var i = 0; i < top; i++) Add(40, $"top{i}");
        page.Lines.Add(new WordLine(page.Words.Count, 400));
        page.Words.AddRange(body.Select(w => new PageWord(w, 0, 0)));
        for (var i = 0; i < bottom; i++) Add(800, $"low{i}");
        return page;
    }

    [Theory]
    [InlineData(40, 40)]
    [InlineData(41, 40)]
    [InlineData(40, 41)]
    public void A_side_with_too_many_lines_stays_in_the_text(int top, int bottom)
    {
        List<PageWords> pages = [Crowded(top, bottom, ["one"]), Crowded(top, bottom, ["two"])];
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 2).ToArray();
        var (first, _) = PageEdges.Find((pages, sizes), (pages, sizes), TestContext.Current.CancellationToken);
        Assert.Equal(top > 40 ? 0 : top, first.Edges.Count(e => e.Top));
        Assert.Equal(bottom > 40 ? 0 : bottom, first.Edges.Count(e => !e.Top));
        Assert.All(first.Skip, skip => Assert.Equal((top > 40 ? 0 : top) + (bottom > 40 ? 0 : bottom), skip.Count(s => s)));
    }

    [Fact]
    public void Many_repeating_lines_on_large_pages_are_compared_quickly()
    {
        const int count = 300;
        static List<PageWords> Make() => [.. Enumerable.Range(0, count).Select(p => Crowded(40, 40, Enumerable.Range(0, 5000).Select(w => $"w{p}.{w}")))];
        var (old, @new) = (Make(), Make());
        // One page more in front, so that every body has to be looked at.
        @new.Insert(0, Crowded(0, 0, ["cover"]));
        var sizes = Enumerable.Repeat(new PageSize(595, 842), count + 1).ToArray();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (first, second) = PageEdges.Find((old, sizes[..count]), (@new, sizes), TestContext.Current.CancellationToken);
        output.WriteLine($"{clock.ElapsedMilliseconds} ms");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"{clock.Elapsed}");
        Assert.Equal((80, 80), (first.Edges.Count, second.Edges.Count));
    }

    [Fact]
    public void Finding_the_repeating_lines_can_be_cancelled()
    {
        var pages = Pages(["Report", "body"], ["Report", "body"]);
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 2).ToArray();
        Assert.Throws<OperationCanceledException>(() => PageEdges.Find((pages, sizes), (pages, sizes), new CancellationToken(true)));
    }

    [Fact]
    public async Task A_document_with_very_many_lines_at_the_top_compares_them_as_text()
    {
        // Every other line a little lower, so that each one is a line of its own.
        static string Page(string body, int changed = -1) => $"BT /F 12 Tf 80 400 Td ({body}) Tj ET\n" + string.Concat(Enumerable.Range(0, 50).Select(i =>
            $"BT /F 6 Tf {20 + i * 11} {(i % 2 == 0 ? 820 : 808)} Td ({(i == changed ? "zz" : $"k{(char)('a' + i / 26)}{(char)('a' + i % 26)}")}) Tj ET\n"));
        var result = await ComparePages([Page("Alpha"), Page("Beta"), Page("Gamma")], [Page("Cover"), Page("Alpha"), Page("Beta", 7), Page("Gamma")]);
        Assert.All(result.Differences, d => Assert.False(d.IsEdge));
        Assert.Contains(result.Differences, d => d.OldText == "kah" && d.NewText == "zz");
    }

    [Fact]
    public async Task Each_of_several_moved_lines_of_a_page_keeps_its_text_and_place()
    {
        (string Text, int X, int Y)[] lines = [("Report", 80, 800), ("Draft copy", 300, 780), ("Total 10", 150, 32)];
        string With = "BT /F 12 Tf 80 400 Td (Body) Tj ET\n" + string.Concat(lines.Select(l => $"BT /F 12 Tf {l.X} {l.Y} Td ({l.Text}) Tj ET\n"));
        const string without = "BT /F 12 Tf 80 400 Td (Body) Tj ET";
        var result = await ComparePages([With, With, without, without], [without, without, With, With]);
        Assert.Equal(12, result.Differences.Count);
        Assert.All(result.Differences, d =>
        {
            var gone = d.Kind == DifferenceKind.Removed;
            var place = Assert.Single(gone ? d.Old : d.New);
            Assert.Contains(place.Page, gone ? new[] { 0, 1 } : [2, 3]);
            var line = Assert.Single(lines, l => l.Text == (gone ? d.OldText : d.NewText));
            Assert.InRange(place.Rects[0].X, line.X - 2, line.X + 3);
            Assert.InRange(place.Rects[0].Y, 842 - line.Y - 14, 842 - line.Y);
        });
        Assert.Equal(12, result.Differences.Select(d => (d.Kind, d.OldText, d.NewText, Page: d.Old.Concat(d.New).Single().Page)).Distinct().Count());
    }

    [Theory]
    [InlineData(40)]
    [InlineData(-40)]
    public void Something_new_at_the_edge_of_a_moved_scan_is_found(int moved)
    {
        const int side = 800;
        GrayPicture Draw(int by, bool stamped)
        {
            var pixels = new byte[side * side];
            pixels.AsSpan().Fill(255);
            void Box(int x, int y, int width, int height)
            {
                for (var v = y; v < y + height; v++) pixels.AsSpan(v * side + x, width).Clear();
            }
            for (var i = 0; i < 8; i++) Box(200 + i * 13 + by, 200 + i * 45 + by, 150 + i * 21, 12);
            // In the strip that the other scan does not have.
            if (stamped) Box(300, by > 0 ? 2 : side - 34, 120, 32);
            return new GrayPicture(pixels, side, side);
        }
        Assert.Empty(GrayPicture.Compare(Draw(0, false), Draw(moved, false), TestContext.Current.CancellationToken));
        var (_, found) = Assert.Single(GrayPicture.Compare(Draw(0, false), Draw(moved, true), TestContext.Current.CancellationToken));
        Assert.InRange(found.X * side, 260, 300);
        Assert.InRange((found.X + found.Width) * side, 420, 460);
        Assert.True(moved > 0 ? found.Y == 0 : found.Y + found.Height > 0.99);
    }

    [Fact]
    public async Task Hundreds_of_other_pages_without_text_are_compared_by_their_place()
    {
        const int count = 450;
        var folder = Directory.CreateTempSubdirectory("fastpdf").FullName;
        async Task<PdfDocument> Make(string name, params int[] marked)
        {
            byte[] Bytes(string text) => System.Text.Encoding.Latin1.GetBytes(text);
            var objects = new SortedDictionary<int, byte[]>
            {
                [1] = Bytes("<< /Type /Catalog /Pages 2 0 R >>"),
                [2] = Bytes($"<< /Type /Pages /Count {count} /Kids [{string.Join(' ', Enumerable.Range(10, count).Select(i => $"{i} 0 R"))}] >>"),
                [3] = MadeFile.Stream("", Bytes("10 10 30 30 re f")),
                [4] = MadeFile.Stream("", Bytes("10 10 30 30 re f 60 60 30 30 re f")),
            };
            for (var i = 0; i < count; i++) objects[10 + i] = Bytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents {(marked.Contains(i) ? 4 : 3)} 0 R >>");
            var path = Path.Combine(folder, name);
            await File.WriteAllBytesAsync(path, MadeFile.Pdf(objects), TestContext.Current.CancellationToken);
            return await PdfDocument.OpenAsync(path);
        }
        var (a, b) = (await Make("a.pdf"), await Make("b.pdf", 0, 200, count - 1));
        try
        {
            var result = await Comparison.RunAsync(a, b, null, TestContext.Current.CancellationToken);
            Assert.Equal([0, 200, count - 1], result.Differences.Select(d => d.New[0].Page));
        }
        finally
        {
            await a.CloseAsync();
            await b.CloseAsync();
            Directory.Delete(folder, true);
        }
    }
}
