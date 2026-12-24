using FastPdf.Engine;
using FastPdf.Preview;
using Xunit;

namespace FastPdf.Tests;

public class PreviewTests
{
    private static readonly PageSize A4 = new(595, 842), Wide = new(842, 595);

    [Fact]
    public void Pages_stand_below_each_other_and_fill_the_pane()
    {
        var layout = new PreviewLayout([A4, Wide, A4], 520, 1, margin: 10, gap: 10);
        Assert.Equal(520, layout.Width);
        Assert.Equal(500, layout.PageWidth(1));
        Assert.True(layout.PageWidth(0) < 500);
        Assert.Equal(10, layout.Top(0));
        Assert.Equal(layout.Top(1) + layout.PageHeight(1) + 10, layout.Top(2));
        Assert.Equal(layout.Top(2) + layout.PageHeight(2) + 10, layout.Height);
        Assert.Equal(1010, new PreviewLayout([A4], 510, 2, 5, 10).Width);
    }

    [Fact]
    public void Finds_the_page_at_a_height()
    {
        var layout = new PreviewLayout([A4, A4, A4], 300, 1, 10, 10);
        Assert.Equal(0, layout.PageAt(-5));
        Assert.Equal(0, layout.PageAt(0));
        Assert.Equal(0, layout.PageAt(layout.Top(0)));
        Assert.Equal(1, layout.PageAt(layout.Top(1) - 1));
        Assert.Equal(1, layout.PageAt(layout.Top(1) + 5));
        Assert.Equal(2, layout.PageAt(layout.Height));
        Assert.Equal(2, layout.PageAt(long.MaxValue));
    }

    [Fact]
    public void Extreme_pages_stay_within_limits()
    {
        var strange = Enumerable.Repeat(new PageSize(1, 200_000), 5000).Append(new PageSize(200_000, 1)).ToArray();
        var layout = new PreviewLayout(strange, 1, 5, 10, 10);
        Assert.True(layout.Height > 0);
        layout = new PreviewLayout(strange[..^1], 4000, 5, 10, 10);
        Assert.True(layout.Height > int.MaxValue);
        for (var page = 0; page < 3; page++)
        {
            var (width, height) = layout.DrawSize(page);
            Assert.InRange((long)width * height, 1, 8_100_000);
        }
        Assert.Equal((500, 707), new PreviewLayout([A4], 520, 1, 10, 10).DrawSize(0));
    }

    [Fact]
    public async Task Opens_a_document_that_is_not_a_file()
    {
        var source = new MemorySource();
        source.Write(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "big.pdf")));
        var document = await PdfDocument.OpenAsync(source);
        Assert.Equal(300, document.PageCount);
        await document.CloseAsync();
    }
}
