using FastPdf.Engine;
using FastPdf.Engine.Compare;
using Xunit;

namespace FastPdf.Tests;

/// <summary>A repeating title that moved while pages were appended.</summary>
public sealed class PageEdgeMoveTests
{
    private static List<PageWords> Titled(params (string Body, bool Title)[] pages) => [.. pages.Select(p =>
    {
        var page = new PageWords([], []);
        if (p.Title)
        {
            page.Lines.Add(new WordLine(0, 40));
            page.Words.Add(new PageWord("Guide", 0, 0));
        }
        page.Lines.Add(new WordLine(page.Words.Count, 400));
        page.Words.Add(new PageWord(p.Body, 0, 0));
        return page;
    })];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_title_that_moved_while_a_page_was_appended_is_reported(bool reverse)
    {
        var sizes = Enumerable.Repeat(new PageSize(595, 842), 5).ToArray();
        var before = (Titled(("A", true), ("B", true), ("C", false), ("D", false)), sizes[..4]);
        var after = (Titled(("A", false), ("B", true), ("C", true), ("D", false), ("E", false)), sizes);
        var (first, second) = PageEdges.Find(reverse ? after : before, reverse ? before : after, TestContext.Current.CancellationToken);
        Assert.Contains(first.Edges, e => e.Moved);
        Assert.Contains(second.Edges, e => e.Moved);
    }
}
