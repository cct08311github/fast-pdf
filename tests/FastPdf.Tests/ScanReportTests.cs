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
