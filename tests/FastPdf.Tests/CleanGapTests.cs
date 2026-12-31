using System.Text;
using FastPdf.Engine;
using Xunit;

namespace FastPdf.Tests;

/// <summary>What a clean copy removes, and what it says when it could not look everywhere.</summary>
public sealed class CleanGapTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fastpdf").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string At(string name) => Path.Combine(_dir, name);

    private static Qpdf Tool()
    {
        var path = Environment.GetEnvironmentVariable("FASTPDF_TEST_QPDF");
        Assert.SkipWhen(path is null, "FASTPDF_TEST_QPDF is not set.");
        return Qpdf.Shared = new Qpdf(path!);
    }

    private static byte[] Object(string text) => Encoding.Latin1.GetBytes(text);

    private static byte[] Content(string dictionary, string data) => MadeFile.Stream(dictionary, Object(data));

    /// <summary>One page per content. Objects from 20 on are free for the test; 5 is the font.</summary>
    private string Make(string[] contents, string resources = "<< /Font << /F 5 0 R >> >>", params (int Number, byte[] Body)[] more)
    {
        var objects = new SortedDictionary<int, byte[]>
        {
            [1] = Object("<< /Type /Catalog /Pages 2 0 R >>"),
            [2] = Object($"<< /Type /Pages /Count {contents.Length} /Kids [{string.Join(' ', contents.Select((_, i) => $"{100 + i * 2} 0 R"))}] >>"),
            [5] = Object("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
        };
        for (var i = 0; i < contents.Length; i++)
        {
            objects[100 + i * 2] = Object($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 200] /Resources {resources} /Contents {101 + i * 2} 0 R >>");
            objects[101 + i * 2] = Content("", contents[i]);
        }
        foreach (var (number, body) in more) objects[number] = body;
        var path = At($"{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, MadeFile.Pdf(objects));
        return path;
    }

    private static string Line(string text, string matrix = "1 0 0 1 10 100") => $"BT /F 10 Tf {matrix} Tm ({text}) Tj ET";

    private async Task<(HiddenData.Result Result, string Text)> Clean(string input)
    {
        var qpdf = Tool();
        var output = At("out.pdf");
        var result = await HiddenData.RemoveAsync(qpdf, input, output, default);
        var plain = At("out.qdf");
        await qpdf.RunAsync(["--qdf", "--object-streams=disable", "--decode-level=all", result.Changed ? output : input, plain], null);
        return (result, Encoding.Latin1.GetString(await File.ReadAllBytesAsync(plain)));
    }

    private static byte[] Picture(string mark) => Content("/Type /XObject /Subtype /Form /BBox [0 0 50 50] /Resources << >>", $"% {mark}\n0 0 40 40 re f");

    [Fact]
    public async Task A_resource_with_the_name_of_a_hidden_field_stays_in_a_list_of_its_own()
    {
        var file = Make(["/Metadata Do " + Line("x")], "<< /Font << /F 5 0 R >> /XObject 20 0 R >>",
            (20, Object("<< /Metadata 21 0 R >>")), (21, Picture("KEEPform")));
        var (result, text) = await Clean(file);
        Assert.Empty(result.UnclearPages);
        Assert.Contains("KEEPform", text);
        var doc = await PdfDocument.OpenAsync(file);
        var clean = await doc.SaveRedactedAsync(At("clean.pdf"), [new RedactionArea(0, new PageRect(200, 10, 20, 20))], false);
        Assert.Empty(clean.OtherPictures);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_hidden_field_goes_from_a_dictionary_that_is_called_like_a_list()
    {
        var file = Make(["/P0 scn " + Line("x")], "<< /Font << /F 5 0 R >> /Pattern << /P0 20 0 R >> >>",
            (20, Object("<< /Type /Pattern /PatternType 2 /Shading << /ShadingType 2 /ColorSpace /DeviceGray /Coords [0 0 1 1] /Function << /FunctionType 2 /Domain [0 1] /N 1 >> /Metadata 21 0 R >> >>")),
            (21, Content("/Type /Metadata /Subtype /XML", "<x>SECRETmetadata</x>")));
        var (_, text) = await Clean(file);
        Assert.DoesNotContain("SECRET", text);
        // The same in a copy that keeps the text of this page.
        var doc = await PdfDocument.OpenAsync(file);
        await doc.SaveRedactedAsync(At("clean.pdf"), [new RedactionArea(0, new PageRect(200, 10, 20, 20))], false);
        await doc.CloseAsync();
        var plain = At("clean.qdf");
        await Tool().RunAsync(["--qdf", "--object-streams=disable", "--decode-level=all", At("clean.pdf"), plain], null);
        Assert.DoesNotContain("SECRET", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(plain)));
    }

    [Fact]
    public async Task A_resource_that_is_really_a_hidden_field_makes_the_page_unclear()
    {
        var file = Make(["/Metadata Do " + Line("x")], "<< /Font << /F 5 0 R >> /XObject << /Metadata 21 0 R >> >>",
            (21, Content("/Type /Metadata /Subtype /XML", "<x>SECRETmetadata</x>")));
        var (result, _) = await Clean(file);
        Assert.Equal([0], result.UnclearPages);
    }

    [Theory]
    [InlineData("0912-345-678-9012", PersonalDataKind.Account)]
    [InlineData("4111 0212 3456 7890", PersonalDataKind.Account)]
    [InlineData("0912 345678 12345", PersonalDataKind.Account)]
    [InlineData("\u5361\u865f 4000 0223 4567 8904", PersonalDataKind.Card)]
    public void A_short_number_inside_a_long_one_does_not_hide_the_long_one(string text, PersonalDataKind kind)
    {
        var folded = FoldedText.FoldQuery(text);
        var match = Assert.Single(PersonalData.Find(folded));
        Assert.Equal((text[text.IndexOf(text.First(char.IsAsciiDigit))..], kind), (folded.Substring(match.Start, match.Length), match.Kind));
    }

    [Theory]
    [InlineData("+886912345678", "+886912345678", PersonalDataKind.Mobile)]
    [InlineData("0912345678", "0912345678", PersonalDataKind.Mobile)]
    [InlineData("02-2345-6789 #12345", "02-2345-6789#12345", PersonalDataKind.Phone)]
    [InlineData("+886-2-2345-6789", "+886-2-2345-6789", PersonalDataKind.Phone)]
    public void Phone_numbers_stay_phone_numbers(string text, string expected, PersonalDataKind kind)
    {
        var folded = FoldedText.FoldQuery(text);
        var match = Assert.Single(PersonalData.Find(folded));
        Assert.Equal((expected.Replace(" ", ""), kind), (folded.Substring(match.Start, match.Length).Replace(" ", ""), match.Kind));
    }

    [Fact]
    public void A_list_that_is_cut_off_says_so()
    {
        string Many(int count) => string.Join(' ', Enumerable.Range(0, count).Select(i => $"a{i}@b.tw"));
        Assert.Equal(2000, PersonalData.Find(Many(2000), out var more).Count);
        Assert.False(more);
        Assert.Equal(2000, PersonalData.Find(Many(2001), out more).Count);
        Assert.True(more);
    }

    [Fact]
    public async Task A_search_says_why_a_page_was_not_searched_completely()
    {
        var file = Make([Line(new string('z', 1000)), Line(new string('z', 1001)), "0 0 10 10 re f", Line("0912345678", "1 0 0 0 10 100")]);
        var doc = await PdfDocument.OpenAsync(file);
        Assert.Empty((await doc.SearchPageAsync(0, "z")).Gaps);
        Assert.Equal([SearchGapReason.TooMany], (await doc.SearchPageAsync(1, "z")).Gaps);
        Assert.Equal([SearchGapReason.NoText], (await doc.SearchPageAsync(2, "z")).Gaps);
        Assert.Equal([SearchGapReason.NoText], (await doc.SearchPageAsync(2, "z")).Gaps);
        Assert.Equal([SearchGapReason.Unplaced], (await doc.SearchPageAsync(3, "0912345678")).Gaps);
        Assert.Equal([SearchGapReason.NoText], (await doc.FindPersonalDataAsync(2)).Gaps);
        Assert.Equal([SearchGapReason.Unplaced], (await doc.FindPersonalDataAsync(3)).Gaps);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task A_page_that_cannot_be_read_is_reported()
    {
        var file = Make([Line("Again"), Line("Again")], more: (102, Object("42")));
        var doc = await PdfDocument.OpenAsync(file);
        Assert.Equal([SearchGapReason.Unreadable], (await doc.SearchPageAsync(1, "Again")).Gaps);
        Assert.Equal([SearchGapReason.Unreadable], (await doc.FindPersonalDataAsync(1)).Gaps);
        var under = await doc.FindUnmarkedAsync([new RedactionArea(1, new PageRect(0, 0, 300, 200))]);
        Assert.Contains(new SearchGap(1, SearchGapReason.Unreadable), under.Gaps);
        await doc.CloseAsync();
    }

    [Fact]
    public async Task Looking_for_marked_words_elsewhere_reports_what_it_could_not_see()
    {
        var file = Make([Line("Again"), Line(string.Concat(Enumerable.Repeat("Again ", 1001)), "0.05 0 0 1 10 100"), "0 0 10 10 re f"]);
        var doc = await PdfDocument.OpenAsync(file);
        var areas = (await doc.SearchPageAsync(0, "Again")).Hits.SelectMany(h => h.Rects).Select(r => new RedactionArea(0, r)).ToArray();
        var found = await doc.FindUnmarkedAsync(areas);
        Assert.Contains(new SearchGap(1, SearchGapReason.TooMany), found.Gaps);
        Assert.Contains(new SearchGap(2, SearchGapReason.NoText), found.Gaps);
        // Nothing is known about what a picture shows.
        var picture = await doc.FindUnmarkedAsync([new RedactionArea(2, new PageRect(0, 0, 50, 50))]);
        Assert.Equal([new SearchGap(2, SearchGapReason.NoText)], picture.Gaps);
        await doc.CloseAsync();
    }

    [Fact]
    public void Gaps_name_the_pages_and_the_reason()
    {
        var lines = SearchGaps.Describe([new(2, SearchGapReason.NoText), new(0, SearchGapReason.NoText), new(1, SearchGapReason.NoText), new(4, SearchGapReason.TooMany), new(4, SearchGapReason.TooMany)]);
        Assert.Equal(2, lines.Count);
        Assert.StartsWith("第 1-3 頁", lines[0]);
        Assert.StartsWith("第 5 頁", lines[1]);
        Assert.Contains("共 30 頁", Assert.Single(SearchGaps.Describe(Enumerable.Range(0, 30).Select(i => new SearchGap(i * 2, SearchGapReason.Unreadable)))));
    }

    [Fact]
    public void The_summary_lists_the_lines_and_pages_that_were_not_checked()
    {
        Assert.Empty(SearchGaps.Unfinished([], 0));
        var lines = SearchGaps.Unfinished([new(0, SearchGapReason.NoText), new(0, SearchGapReason.NoText)], 2);
        Assert.Equal(2, lines.Count);
        Assert.Contains("2 行", lines[0]);
        Assert.StartsWith("第 1 頁", lines[1]);
    }

    [Fact]
    public void An_incomplete_search_never_says_that_there_is_nothing()
    {
        Assert.Equal("沒有找到疑似個資，仍請自己再看一次。", SearchGaps.Status(0, 0, complete: true));
        Assert.StartsWith("還沒查完", SearchGaps.Status(0, 0, complete: false));
        Assert.StartsWith("還沒查完", SearchGaps.Status(3, 1, complete: false));
    }

    [Theory]
    [InlineData(double.NaN, 10, 10, 10)]
    [InlineData(10, double.NaN, 10, 10)]
    [InlineData(double.PositiveInfinity, 10, 10, 10)]
    [InlineData(10, double.NegativeInfinity, 10, 10)]
    [InlineData(10, 10, double.PositiveInfinity, 10)]
    [InlineData(10, 10, 10, double.PositiveInfinity)]
    public async Task Areas_at_no_real_place_are_refused(double x, double y, double width, double height)
    {
        Tool();
        var doc = await PdfDocument.OpenAsync(Make([Line("x")]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => doc.SaveRedactedAsync(At("clean.pdf"), [new RedactionArea(0, new PageRect(x, y, width, height))], false));
        await doc.CloseAsync();
    }

    [Fact]
    public void A_page_that_cannot_be_flattened_is_not_kept()
    {
        const int failed = 0, done = 1, nothing = 2;
        Assert.True(PdfDocument.TryFlatten(() => done, () => 2, _ => true));
        Assert.True(PdfDocument.TryFlatten(() => nothing, () => 0, _ => true));
        Assert.False(PdfDocument.TryFlatten(() => failed, () => 0, _ => true));
        Assert.False(PdfDocument.TryFlatten(() => done, () => 2, _ => false));
    }
}
