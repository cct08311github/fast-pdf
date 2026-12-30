using System.Text;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>What the searches for things to remove say about the places they did not look at.</summary>
public sealed class CleanNoticeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static byte[] Object(string text) => Encoding.Latin1.GetBytes(text);

    private static byte[] Content(string dictionary, string data) => MadeFile.Stream(dictionary, Object(data));

    private static string Line(string text, int y = 150) => $"BT /F 10 Tf 1 0 0 1 10 {y} Tm ({text}) Tj ET";

    private sealed record Page(string Content, string Annots = "");

    /// <summary>Objects from 20 on are free for the test; 5 is the font, 6 a picture, 7 a form that draws the picture.</summary>
    private Task<PdfDocument> Open(Page[] pages, params (int Number, byte[] Body)[] more)
    {
        const string resources = "<< /Font << /F 5 0 R >> /XObject << /Im 6 0 R /Fm 7 0 R >> >>";
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Object("<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [] /DR << /Font << /F 5 0 R >> >> /DA (/F 10 Tf 0 g) >> >>"),
            [2] = Object($"<< /Type /Pages /Count {pages.Length} /Kids [{string.Join(' ', pages.Select((_, i) => $"{100 + i * 2} 0 R"))}] >>"),
            [5] = Object("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
            [6] = Content("/Type /XObject /Subtype /Image /Width 8 /Height 8 /ColorSpace /DeviceGray /BitsPerComponent 8", new string('a', 64)),
            [7] = Content("/Type /XObject /Subtype /Form /BBox [0 0 300 200] /Resources << /XObject << /Im 6 0 R >> >>", "q 200 0 0 80 20 20 cm /Im Do Q"),
        };
        for (var i = 0; i < pages.Length; i++)
        {
            objects[100 + i * 2] = Object($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources {resources} /Contents {101 + i * 2} 0 R /Annots [{pages[i].Annots}] >>");
            objects[101 + i * 2] = Content("", pages[i].Content);
        }
        foreach (var (number, body) in more) objects[number] = body;
        var path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, MadeFile.Pdf(objects));
        return PdfDocument.OpenAsync(path);
    }

    private static byte[] Field(string type, string more) => Object($"<< /Type /Annot /Subtype /Widget /FT /{type} /T (f{Guid.NewGuid():N}) /DA (/F 10 Tf 0 g) /Rect [10 20 200 40] /F 4 {more} >>");

    private static byte[] Annot(string subtype, string more = "") => Object($"<< /Type /Annot /Subtype /{subtype} /Rect [10 50 200 70] /F 4 {more} >>");

    private static (int, byte[]) Drawing(int number, string data) =>
        (number, Content("/Type /XObject /Subtype /Form /BBox [0 0 190 20] /Resources << /Font << /F 5 0 R >> >>", data));

    private static async Task<RedactionArea[]> AreasOf(PdfDocument doc, int page, string text) =>
        [.. (await doc.SearchPageAsync(page, text)).Hits.SelectMany(h => h.Rects).Select(r => new RedactionArea(page, r))];

    [Theory]
    [InlineData("BT /F 10 Tf 2 5 Td (\0A\0B) Tj ET")]
    [InlineData("BT /F 10 Tf 2 5 Td (x\\() Tj ET")]
    public async Task Words_in_an_unusual_string_of_a_drawing_are_listed(string drawing)
    {
        var doc = await Open([new(Line("plain words"), "20 0 R")], (20, Annot("Stamp", "/AP << /N 21 0 R >>")), Drawing(21, drawing));
        Assert.Contains(SearchGapReason.FieldsOrNotes, (await doc.FindPersonalDataAsync(0)).Gaps);
        await doc.CloseAsync();
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(12, true)]
    public async Task A_page_with_too_much_drawing_in_its_notes_is_listed(int count, bool listed)
    {
        // Lines only, some 200,000 characters that all of the boxes share.
        var lines = string.Concat(Enumerable.Repeat("0 0 190 20 re S\n", 12_500));
        var more = Enumerable.Range(30, count).Select(n => (n, Annot("Square", "/AP << /N 21 0 R >>"))).Append(Drawing(21, lines)).ToArray();
        var doc = await Open([new(Line("plain words"), string.Join(' ', Enumerable.Range(30, count).Select(n => $"{n} 0 R")))], more);
        Assert.Equal(listed ? [SearchGapReason.FieldsOrNotes] : [], await doc.FindUnsearchedAsync(0));
        await doc.CloseAsync();
    }

    [Theory]
    [InlineData("field")]
    [InlineData("choice")]
    [InlineData("free text")]
    [InlineData("stamp")]
    public async Task A_page_with_words_in_fields_or_notes_is_listed(string kind)
    {
        var annot = kind switch
        {
            "field" => Field("Tx", "/V (A123456789)"),
            "choice" => Field("Ch", "/V (Taipei) /Opt [(Taipei)] /Ff 131072"),
            "free text" => Annot("FreeText", "/Contents (A123456789) /DA (/F 10 Tf 0 g)"),
            _ => Annot("Stamp", "/AP << /N 21 0 R >>"),
        };
        var doc = await Open([new(Line("plain words"), "20 0 R")], (20, annot), Drawing(21, "BT /F 10 Tf 2 5 Td (A123456789) Tj ET"));
        Assert.Contains(SearchGapReason.FieldsOrNotes, (await doc.FindPersonalDataAsync(0)).Gaps);
        await doc.CloseAsync();
    }

    [Theory]
    [InlineData("empty field")]
    [InlineData("check box")]
    [InlineData("note")]
    [InlineData("link")]
    [InlineData("highlight")]
    [InlineData("box")]
    [InlineData("hidden field")]
    public async Task Annotations_without_words_are_not_listed(string kind)
    {
        var annot = kind switch
        {
            "empty field" => Field("Tx", "/AP << /N 21 0 R >>"),
            "check box" => Field("Btn", "/V /Yes /AS /Yes"),
            "note" => Annot("Text", "/Contents (words)"),
            "link" => Annot("Link"),
            "highlight" => Annot("Highlight", "/C [1 1 0] /QuadPoints [10 70 200 70 10 50 200 50] /Contents (words)"),
            "box" => Annot("Square", "/AP << /N 21 0 R >>"),
            _ => Object("<< /Type /Annot /Subtype /Widget /FT /Tx /T (h) /V (words) /Rect [10 20 200 40] /F 2 >>"),
        };
        var doc = await Open([new(Line("plain words"), "20 0 R")], (20, annot), Drawing(21, kind == "box" ? "0 0 190 20 re S" : "/Tx BMC EMC"));
        Assert.Empty((await doc.FindPersonalDataAsync(0)).Gaps);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Marked_words_that_are_also_in_a_field_name_the_page_of_the_field()
    {
        var doc = await Open([new(Line("SECRET1")), new(Line("other"), "20 0 R")], (20, Field("Tx", "/V (SECRET1)")));
        var found = await doc.FindUnmarkedAsync(await AreasOf(doc, 0, "SECRET1"));
        Assert.Equal([new SearchGap(1, SearchGapReason.FieldsOrNotes)], found.Gaps);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task An_area_on_a_field_says_that_the_field_was_not_read()
    {
        var doc = await Open([new(Line("plain words"), "20 0 R")], (20, Field("Tx", "/V (SECRET1)")));
        var found = await doc.FindUnmarkedAsync([new RedactionArea(0, new PageRect(10, 160, 190, 20))]);
        Assert.Equal([new SearchGap(0, SearchGapReason.FieldsOrNotes)], found.Gaps);
        await doc.CloseAsync();
    }

    [Theory]
    [InlineData("q 200 0 0 80 20 20 cm /Im Do Q", true)]
    [InlineData("/Fm Do", true)]
    [InlineData("q 300 0 0 16 0 20 cm /Im Do Q", true)]
    [InlineData("q 32 0 0 32 20 20 cm /Im Do Q", false)]
    [InlineData("q 80 0 0 40 20 20 cm /Im Do Q", false)]
    public async Task A_picture_that_may_hold_words_is_listed(string picture, bool listed)
    {
        var doc = await Open([new(Line("plain words") + " " + picture)]);
        SearchGapReason[] expected = listed ? [SearchGapReason.Pictures] : [];
        Assert.Equal(expected, (await doc.FindPersonalDataAsync(0)).Gaps);
        Assert.Equal(expected.Select(r => new SearchGap(0, r)), (await doc.FindUnmarkedAsync(await AreasOf(doc, 0, "plain words"))).Gaps);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_picture_cut_into_strips_is_listed()
    {
        var strips = string.Join(' ', Enumerable.Range(0, 20).Select(i => $"q 280 0 0 10 10 {i * 10} cm /Im Do Q"));
        var doc = await Open([new(Line("plain words") + " " + strips)]);
        Assert.Equal([SearchGapReason.Pictures], (await doc.FindPersonalDataAsync(0)).Gaps);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_document_of_plain_text_has_nothing_left_to_check()
    {
        var doc = await Open([new(Line("SECRET1") + " 10 10 100 5 re f"), new(Line("SECRET1 again"))]);
        var found = await doc.FindUnmarkedAsync(await AreasOf(doc, 0, "SECRET1"));
        Assert.Single(found.Found);
        Assert.Empty(SearchGaps.Unfinished(found.Gaps, found.Skipped, found.TooShort));
        Assert.Empty((await doc.FindPersonalDataAsync(1)).Gaps);
        Assert.Empty(await doc.FindUnsearchedAsync(1));
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Marked_lines_that_are_too_short_are_counted_apart()
    {
        var doc = await Open([new(Line("AB") + " " + Line("SECRET1", 100) + " " + Line("7", 50))]);
        var found = await doc.FindUnmarkedAsync([.. await AreasOf(doc, 0, "AB"), .. await AreasOf(doc, 0, "SECRET1")]);
        Assert.Equal((0, 1), (found.Skipped, found.TooShort));
        // Also when nothing at all is left to look for.
        var all = await doc.FindUnmarkedAsync([.. await AreasOf(doc, 0, "AB"), .. await AreasOf(doc, 0, "7"), new RedactionArea(0, new PageRect(250, 0, 10, 10))]);
        Assert.Equal((0, 2), (all.Skipped, all.TooShort));
        var line = Assert.Single(SearchGaps.Unfinished(all.Gaps, all.Skipped, all.TooShort));
        Assert.Contains("2 行太短", line);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Text_under_an_area_says_that_the_page_has_too_much_text()
    {
        var doc = await Open([new(string.Join(' ', Enumerable.Range(0, 201).Select(i => $"BT /F 0.02 Tf 10 {i} Td ({new string('z', 10_000)}) Tj ET")))]);
        // Nothing to look for, so only the reading under the area sees the page.
        var found = await doc.FindUnmarkedAsync([new RedactionArea(0, new PageRect(250, 0, 10, 10))]);
        Assert.Contains(new SearchGap(0, SearchGapReason.TooLong), found.Gaps);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_match_of_which_only_a_part_has_a_place_is_listed_and_reported()
    {
        // The second half is drawn with no height, so it has no place on the page.
        var doc = await Open([new("BT /F 10 Tf 1 0 0 1 10 100 Tm (09123) Tj 1 0 0 0 35.02 100 Tm (45678) Tj ET")]);
        var search = await doc.SearchPageAsync(0, "0912345678");
        Assert.Single(search.Hits);
        Assert.Equal([SearchGapReason.Unplaced], search.Gaps);
        var personal = await doc.FindPersonalDataAsync(0);
        Assert.Single(personal.Hits);
        Assert.Equal([SearchGapReason.Unplaced], personal.Gaps);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_file_that_was_saved_is_not_reported_as_failed()
    {
        Assert.Null(await PdfDocument.KeptNoteAsync(Task.CompletedTask));
        Assert.Equal("kept", await PdfDocument.KeptNoteAsync(Task.FromException(new BackupKeptException("kept", saved: true))));
        await Assert.ThrowsAsync<BackupKeptException>(() => PdfDocument.KeptNoteAsync(Task.FromException(new BackupKeptException("lost", saved: false))));
    }
}
