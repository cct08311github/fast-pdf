using FastPdf.App;
using FastPdf.Engine;
using FastPdf.Ocr;
using Xunit;

namespace FastPdf.Tests;

/// <summary>Reading a scan says which lines and pages it could not read.</summary>
public sealed class ScanReportTests
{
    private static string Names(IEnumerable<int> pages) => string.Join("、", pages.Select(p => p + 1));

    private static ReadBox Box(string text, float sure) =>
        new(new Box(100, 100, 200, 20, 0), [.. text.Select(c => new ReadChar(c.ToString(), 0.5, sure, null))]);

    private static ReadLine Line(string text) => new(0, 0, 100, 10, 0, [.. text.Select(c => new ReadCharacter(c.ToString(), 0, 1))], 1);

    [Fact]
    public void Unsure_lines_are_counted_but_empty_boxes_are_not()
    {
        var (kept, leftOut) = PageReader.Sift([Box("清楚", 0.9f), Box("模糊", 0.3f), Box("", 0), Box("  ", 0.2f)]);
        Assert.Single(kept);
        Assert.Equal(1, leftOut);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void Stopping_at_the_most_lines_is_told(int most, bool expected)
    {
        const int width = 100, height = 100;
        var map = new float[width * height];
        foreach (var top in (int[])[10, 40, 70])
            for (var y = top; y < top + 10; y++) map.AsSpan(y * width + 10, 60).Fill(1);
        var boxes = LineFinder.Boxes(map, width, height, out var more, most);
        Assert.Equal(most, boxes.Count);
        Assert.Equal(expected, more);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_an_extra_readable_box_marks_the_page_unfinished(bool extra)
    {
        const int width = 96, height = 100;
        var map = new float[width * height];
        for (var y = 5; y < 16; y++) map.AsSpan(y * width + 8, 56).Fill(1);
        // One dot and a large but faint mark, both below the normal line criteria.
        map[32 * width + 13] = 1;
        for (var y = 45; y < 56; y++) map.AsSpan(y * width + 8, 56).Fill(0.4f);
        if (extra)
            for (var y = 74; y < 85; y++) map.AsSpan(y * width + 8, 56).Fill(1);
        var boxes = LineFinder.Boxes(map, width, height, out var more, most: 1);
        Assert.Single(boxes);
        Assert.Equal(extra, more);
    }

    [Theory]
    [InlineData("会議のお知らせ", 2, false)]
    [InlineData("電話番号コピー", 2, false)]
    [InlineData("ﾃﾚﾋﾞ", 1, false)]
    [InlineData("優の良品", 1, true)]
    [InlineData("店なな", 1, true)]
    [InlineData("ラメ", 19, false)]
    [InlineData("ラメ", 20, true)]
    [InlineData("", 0, false)]
    public void A_Japanese_page_preserves_the_recognized_characters(string sample, int pairs, bool traditional)
    {
        // One candidate for conversion and a mix of characters that also occur in Japanese.
        var text = string.Concat(Enumerable.Repeat("臺灣", pairs)) + "会" + sample;
        var chars = text.Select(c => new ReadChar(c.ToString(), 0, 1, c == '会' ? "會" : null)).ToArray();
        Assert.Equal(traditional, PageReader.PrefersTraditional(chars, c => c is "臺" or "灣"));
    }

    [Fact]
    public void The_result_names_pages_with_lines_left_out_or_not_finished()
    {
        var result = DocumentReader.Summarize([(0, new PageText([Line("好")], 2)), (1, new PageText([], 3)), (2, new PageText([Line("好")], 0, true)), (3, new PageText([]))]);
        Assert.Equal(2, result.PagesRead);
        Assert.Equal([0, 1], result.LeftOut);
        Assert.Equal(5, result.LinesLeftOut);
        Assert.Equal([2], result.Unfinished);
        Assert.Equal([3], result.NothingFound);
    }

    [Fact]
    public void A_page_of_unsure_lines_is_not_said_to_have_no_text()
    {
        var result = new ReadResult(0, 0, [], []) { LeftOut = [4], LinesLeftOut = 7 };
        foreach (var text in (string[])[ScanNotes.Describe(result, Names), ScanNotes.Nothing(result, Names)])
        {
            Assert.DoesNotContain("沒有找到", text);
            Assert.Contains("第 5 頁", text);
            Assert.Contains("7 行", text);
        }
    }

    [Fact]
    public void Messages_name_the_pages_that_need_a_look()
    {
        var result = new ReadResult(2, 10, [], []) { LeftOut = [0, 1], LinesLeftOut = 3, Unfinished = [1] };
        foreach (var text in (string[])[ScanNotes.Describe(result, Names), ScanNotes.Gaps(result, Names)])
        {
            Assert.Contains("第 1、2 頁", text);
            Assert.Contains("3 行", text);
            Assert.Contains("第 2 頁沒有讀完", text);
        }
    }
}
